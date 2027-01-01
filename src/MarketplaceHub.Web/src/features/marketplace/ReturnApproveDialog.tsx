import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useMemo, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { PanelSelect } from '../../shared/PanelSelect'
import { RrError, RrIcon, RrLoading, RrLogo, RrModal, RrThumb, titleTr } from '../../shared/ui/rr-components'
import { integrationNotificationTarget, isExternalWriteMessage, type NotificationTarget } from '../../shared/notifications'
import { decisionVerifying, openDecisionEnding } from './return-decision-outcome'
import { allocateStock, stockedUnits } from './return-stock-allocation'
import { formatIstanbul } from '../../shared/format-date'
import { formatPackageLabel } from '../../shared/package-label'
import { sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from '../../shared/idempotency'
import { useSubmitLock } from '../../shared/hooks/useSubmitLock'
import { finalizedWithFor, finalizedWithLabels, type FinalizedWith } from './return-finalized-with'
import { ReturnFinalizedWithChoice } from './ReturnFinalizedWithChoice'
import { ReturnStockMasterSwitch } from './ReturnStockMasterSwitch'
import { queryKeys } from '../../shared/api/query-keys'
import { messageOf } from '../../shared/message-of'

export type ReturnApproveRow = {
  id: string
  orderLineId: string
  title: string
  imageUrl: string | null
  fallbackImageUrl?: string | null
  quantity: number
  sku: string
  barcode: string | null
  color: string | null
  size: string | null
  modelCode: string | null
  hasInventoryMapping: boolean
}

export type ReturnApproveOrderInfo = {
  connectionId: string | null
  platformCode: string
  platformName: string
  orderNumber: string
  customer: string
  orderedAt: string | null
  packageNumber: string | null
  claimCode: string
  reason: string | null
}

type Props = {
  open: boolean
  claimId: string
  version: number
  marketplaceName: string
  order: ReturnApproveOrderInfo
  rows: ReturnApproveRow[]
  loading: boolean
  error: unknown
  // The marketplace decides the whole claim at once (Hepsiburada, Shopify; the server's wholeClaimDecision): every
  // product is approved together and the product choice is locked.
  wholeClaim?: boolean
  // Hepsiburada asks whether the approval is a refund or an exchange.
  finalizedWithChoice?: boolean
  // What the Hepsiburada customer asked for (REFUND or CHANGE); preselects the choice, null when the claim does not say.
  customerRequest?: string | null
  onClose: () => void
  onDone: (message: string, kind: 'success' | 'info' | 'error', details?: Array<{ label: string; value: string; tone?: 'success' | 'error' }>, target?: NotificationTarget | null, title?: string) => void
}

// One product with every return line (claim item) the marketplace opened for it. A product returned
// three times has three lines, and the dropdown picks how many of them are approved.
type ProductGroup = { key: string; rows: ReturnApproveRow[] }

function groupByProduct(rows: ReturnApproveRow[]): ProductGroup[] {
  const groups = new Map<string, ReturnApproveRow[]>()
  for (const row of rows) groups.set(row.orderLineId || row.id, [...(groups.get(row.orderLineId || row.id) ?? []), row])
  return Array.from(groups, ([key, items]) => ({ key, rows: items }))
}

const unitCount = (rows: ReturnApproveRow[]) => rows.reduce((sum, row) => sum + row.quantity, 0)

// The approval dialog: order summary on top, then one framed row per product with a unit dropdown
// and its own "put back in stock" switch, and a single confirmation.
// The stock clause of the approval notice, joined into its one sentence ("… iletildi ve stok 2 adet artırıldı."; owner,
// 18 Dec 2026). SIPARIS-STOK-5: when the approval went through but its stock could not be written now (the answer's
// stockPendingNextSync), the next read of the return adds it.
export function approvalStockSentence(stockRequested: boolean, added: number, pendingNextSync: boolean) {
  if (!stockRequested) return ''
  if (added > 0) return ` ve stok ${added.toLocaleString('tr-TR')} adet artırıldı`
  return pendingNextSync ? ', stok bir sonraki eşitlemede eklenecek' : ' ama stok artırılamadı; stok kararını iade detayından verin'
}

export function ReturnApproveDialog({ open, claimId, version, marketplaceName, order, rows, loading, error, wholeClaim = false, finalizedWithChoice = false, customerRequest = null, onClose, onDone }: Props) {
  const client = useQueryClient()
  const groups = useMemo(() => groupByProduct(rows), [rows])
  const [selected, setSelected] = useState<string[]>([])
  const [counts, setCounts] = useState<Record<string, number>>({})
  const [stockKeys, setStockKeys] = useState<string[]>([])
  // How many units of a product go back to stock (defaults to every approved unit).
  const [stockUnits, setStockUnits] = useState<Record<string, number>>({})
  // Hepsiburada: Para İadesi or Değişim, preselected from the customer's own request; nothing is sent without one.
  const [finalizedWith, setFinalizedWith] = useState<FinalizedWith | ''>(() => finalizedWithFor(customerRequest))
  const groupSignature = groups.map(group => `${group.key}:${group.rows.length}`).join('|')

  // Reset to "everything picked" whenever the dialog opens, its products change, or it shows another claim (two claims
  // with the same product lines would otherwise keep the previous claim's choices).
  useEffect(() => {
    setSelected(groups.map(group => group.key))
    setCounts(Object.fromEntries(groups.map(group => [group.key, group.rows.length])))
    setStockKeys([])
    setStockUnits({})
    setFinalizedWith(finalizedWithFor(customerRequest))
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `groupSignature` stands for `groups`
  }, [groupSignature, open, claimId, customerRequest])

  // The lines that will actually be approved: the first N of each selected product.
  const chosenByGroup = groups
    .filter(group => selected.includes(group.key))
    .map(group => ({ group, rows: group.rows.slice(0, Math.max(1, Math.min(counts[group.key] ?? group.rows.length, group.rows.length))) }))
  const chosenRows = chosenByGroup.flatMap(entry => entry.rows)
  const stockEntries = chosenByGroup
    .filter(entry => stockKeys.includes(entry.group.key) && entry.rows.every(row => row.hasInventoryMapping))
    .map(entry => ({ key: entry.group.key, rows: entry.rows, units: Math.max(1, Math.min(stockUnits[entry.group.key] ?? unitCount(entry.rows), unitCount(entry.rows))) }))
  const stockRequests = stockEntries.flatMap(entry => allocateStock(entry.rows.map(row => ({ id: row.id, quantity: row.quantity })), entry.units))
  const stockQuantity = stockEntries.reduce((sum, entry) => sum + entry.units, 0)
  // "Tümünü Stoğa Ekle": the picked products whose approved lines map to a local stock record (as each switch allows).
  const stockEligibleKeys = chosenByGroup.filter(entry => entry.rows.every(row => row.hasInventoryMapping)).map(entry => entry.group.key)

  const approving = useSubmitLock()
  const approve = useMutation({
    mutationFn: () => {
      const body = JSON.stringify({
        action: 'APPROVE',
        reasonCode: null,
        explanation: null,
        evidenceAssetIds: [],
        returnLineIds: chosenRows.map(row => row.id),
        finalizedWith: finalizedWithChoice ? finalizedWith || null : null,
        stockLines: stockRequests
      })
      // A retry after an HTTP answer (a refusal, say external writes off) gets a fresh key instead of the stored answer.
      return sendWithVersionedIdempotencyKey(
        versionedIdempotencyKey('return-action', claimId, version, body),
        key => hubApi<ApiAnswer<'postReturnsByIdActions'>>(`/returns/${claimId}/actions`, { method: 'POST', headers: { 'Idempotency-Key': key, 'If-Match': `"v${version}"` }, body })
      )
    },
    onSuccess: async result => {
      // The units the server actually put back (the return's stock decisions after the approval),
      // not the units that were asked for.
      const added = stockedUnits(result, stockRequests.map(request => request.returnLineId))
      const stockShort = stockRequests.length > 0 && added < stockQuantity
      const stock = approvalStockSentence(stockRequests.length > 0, added, result.stockPendingNextSync === true)
      onDone(`${order.orderNumber} siparişinin iade kabul kararı ${marketplaceName}’a iletildi${stock}.`, stockShort ? 'info' : 'success', [
        { label: 'Sipariş', value: `${order.orderNumber}, ${order.customer}`, tone: 'success' },
        ...chosenRows.map(row => ({ label: 'Ürün', value: `${row.title} (${row.quantity} adet)` })),
        ...(stockRequests.length > 0 ? [{ label: 'Stok', value: `+${added.toLocaleString('tr-TR')} / ${stockQuantity.toLocaleString('tr-TR')} adet stoğa eklendi`, tone: stockShort ? 'error' as const : 'success' as const }] : [])
      ], { href: `/returns?status=APPROVED&search=${encodeURIComponent(order.orderNumber.replace(/^#/, ''))}`, label: 'İadeyi Gör' })
      await Promise.all([
        client.invalidateQueries({ queryKey: queryKeys.return(claimId) }),
        client.invalidateQueries({ queryKey: queryKeys.returns() }),
        ...(added > 0 ? [client.invalidateQueries({ queryKey: queryKeys.products() })] : [])
      ])
      onClose()
    },
    onError: reason => {
      const message = messageOf(reason, 'İade kararı başlatılamadı.')
      const open = openDecisionEnding(reason)
      onDone(`${order.orderNumber} siparişinin iade kabul kararı${open ?? ` ${marketplaceName}’a iletilemedi`}: ${message}`, open ? 'info' : 'error', [
        { label: 'Sipariş', value: `${order.orderNumber}, ${order.customer}` },
        { label: 'Entegrasyon', value: order.platformName },
        { label: 'Neden', value: message, tone: open ? undefined : 'error' }
      ],
      isExternalWriteMessage(message) ? integrationNotificationTarget(order.connectionId, order.platformName) : { href: `/returns?search=${encodeURIComponent(order.orderNumber.replace(/^#/, ''))}`, label: 'İadeyi Gör' },
      open ? titleTr(`İade kabul kararı${open}`) : undefined)
      // The server reads the result itself and holds the return meanwhile: nothing is left to press here.
      if (open !== decisionVerifying) return
      void client.invalidateQueries({ queryKey: queryKeys.return(claimId) })
      void client.invalidateQueries({ queryKey: queryKeys.returns() })
      onClose()
    }
  })

  // One press, one decision: a second click before isPending is drawn sent the request again under the same key, and its
  // "still running" answer was told as a failed approval while the first went through (write-flow review, 20 Dec 2026).
  const approveOnce = () => {
    void approving.run(() => approve.mutateAsync()).catch(() => undefined)
  }
  const canSubmit = chosenRows.length > 0 && (!finalizedWithChoice || finalizedWith !== '')
  const toggle = (key: string) => setSelected(current => current.includes(key) ? current.filter(value => value !== key) : [...current, key])
  const toggleStock = (key: string) => setStockKeys(current => current.includes(key) ? current.filter(value => value !== key) : [...current, key])
  const allSelected = groups.length > 0 && selected.length === groups.length
  const orderFacts = [
    ['Müşteri', order.customer],
    ['Sipariş Tarihi', order.orderedAt ? formatIstanbul(order.orderedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : null],
    ['Paket No', formatPackageLabel(order.packageNumber)],
    ['İade Kodu', order.claimCode],
    ['İade Sebebi', order.reason]
  ].filter((fact): fact is [string, string] => Boolean(fact[1]))

  if (!open) return null
  return <RrModal
    crumb={`${order.platformName} İade`}
    title="Onaylamak İstediğiniz Ürünleri Seçiniz"
    size="lg"
    onClose={() => { if (!approve.isPending) onClose() }}
    foot={<>
      <span className="rr-note">{stockRequests.length > 0 && <>Stoğa Eklenecek: <b>+{stockQuantity.toLocaleString('tr-TR')} adet</b></>}</span>
      <button type="button" className="rr-btn" onClick={onClose} disabled={approve.isPending}>Vazgeç</button>
      <button data-write type="button" className="rr-btn rr-primary" disabled={approve.isPending || loading || !canSubmit} onClick={approveOnce}>{approve.isPending ? 'Gönderiliyor…' : 'Onayla'}</button>
    </>}
  >
    <section className="rr-osum" aria-label="Sipariş bilgileri">
      <span><RrLogo code={order.platformCode} />{order.orderNumber}</span>
      <dl>{orderFacts.map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}</dl>
    </section>
    {
      finalizedWithChoice ? <div className="rr-callout">
        <RrIcon name="info" />
        <span>Hepsiburada kararı bu talepteki tüm ürün satırlarına {finalizedWith ? finalizedWithLabels[finalizedWith].toLocaleLowerCase('tr-TR') : 'seçtiğiniz tür'} olarak uygulanır.</span>
      </div> : wholeClaim && <div className="rr-callout">
        <RrIcon name="info" />
        <span>{marketplaceName} kararı bu talepteki tüm ürün satırlarına uygulanır.</span>
      </div>
    }
    {finalizedWithChoice && <ReturnFinalizedWithChoice value={finalizedWith} customerRequest={customerRequest} disabled={approve.isPending} onChange={setFinalizedWith} />}
    {!loading && !error && groups.length > 1 && <ReturnStockMasterSwitch eligibleKeys={stockEligibleKeys} onKeys={stockKeys} skipped={chosenByGroup.length - stockEligibleKeys.length} disabled={approve.isPending} onChange={setStockKeys} />}
    {loading ? <RrLoading text="İade ürünleri yükleniyor…" /> : error ? <RrError error={error} /> : groups.length === 0 ? <p className="rr-lead">Bu iadede işlem bekleyen ürün kalmadı.</p> : <div className="rr-apr" role="table">
      <div className="rr-apr-h" role="row">
        <span role="columnheader">
          <label><input type="checkbox" className="rr-cb" checked={allSelected} disabled={wholeClaim} onChange={() => setSelected(allSelected ? [] : groups.map(group => group.key))} aria-label="Tüm ürünleri seç" />Bilgiler</label>
        </span>
        <span role="columnheader">Adet ve Stok</span>
      </div>
      {groups.map(group => {
        const first = group.rows[0]!
        const isSelected = selected.includes(group.key)
        const count = Math.max(1, Math.min(counts[group.key] ?? group.rows.length, group.rows.length))
        const picked = group.rows.slice(0, count)
        const mapped = picked.every(row => row.hasInventoryMapping)
        const stockOn = isSelected && stockKeys.includes(group.key) && mapped
        const canPickCount = group.rows.length > 1 && !wholeClaim
        // Codes first (barcode, stock code, model code), then the variant (colour, size).
        const facts = [['Barkod', first.barcode], ['Stok Kodu', first.sku], ['Model Kodu', first.modelCode], ['Renk', first.color], ['Beden', first.size]]
          .filter((fact): fact is [string, string] => Boolean(fact[1]))
        return <div className="rr-apr-r" role="row" key={group.key}>
          <label className="rr-apr-info" role="cell">
            <input type="checkbox" className="rr-cb" checked={isSelected} disabled={wholeClaim} onChange={() => toggle(group.key)} aria-label={`${first.title} işleme dahil`} />
            <RrThumb src={first.imageUrl} fallbackSrc={first.fallbackImageUrl} quantity={unitCount(group.rows)} large alt={first.title} />
            <span className="rr-ptext"><b>{first.title}</b>{facts.map(([label, value]) => <small key={label}>{label}: {value}</small>)}</span>
          </label>
          <div className="rr-apr-side" role="cell">
            {canPickCount
              ? <PanelSelect ariaLabel={
                `${first.title} onaylanacak adet`
              }
                value={
                String(count)
              }
                disabled={
                !isSelected
              }
                onChange={
                next => setCounts(current => ({ ...current, [group.key]: Number(next) }))
              }
                options={
                group.rows.map((_, index) => ({ value: String(index + 1), label: `${index + 1} Adet` }))
              } />
              : <span className="rr-qty-static">{unitCount(picked)} Adet</span>}
            <button type="button"
              role="switch"
              aria-checked={
              stockOn
            }
              disabled={
              !isSelected || !mapped
            }
              className={
              `rr-switch${stockOn ? ' rr-on' : ''}`
            }
              onClick={
              () => toggleStock(group.key)
            }
              title={
              mapped ? undefined : 'Bu ürün yerel stok kaydıyla eşleşmiyor.'
            }>
              <i aria-hidden="true" />
              <span>Stoğa Ekle</span>
            </button>
            {
              stockOn && unitCount(picked) > 1 && <PanelSelect ariaLabel={
                `${first.title} stoğa eklenecek adet`
              }
                value={
                String(Math.max(1, Math.min(stockUnits[group.key] ?? unitCount(picked), unitCount(picked))))
              }
                onChange={
                next => setStockUnits(current => ({ ...current, [group.key]: Number(next) }))
              }
                options={
                Array.from({ length: unitCount(picked) }, (_, index) => ({ value: String(index + 1), label: `${index + 1} Adet Stoğa Ekle` }))
              } />
            }
            {!mapped && <small style={{ color: 'var(--rr-subtle)', fontSize: 12 }}>Yerel stok kaydıyla eşleşmiyor.</small>}
          </div>
        </div>
      })}
    </div>}
  </RrModal>
}
