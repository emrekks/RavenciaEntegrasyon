import type { ApiAnswer } from '../../shared/api/api-answer'
import { useState } from 'react'
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { PanelSelect } from '../../shared/PanelSelect'
import { RrBadge, RrIcon, RrLogo, RrModal, RrThumb } from '../../shared/ui/rr-components'
import { notificationError, type NotificationDetail } from '../../shared/notifications'
import { allocateStock, totalUnits } from './return-stock-allocation'
import { formatIstanbul } from '../../shared/format-date'
import { formatPackageLabel } from '../../shared/package-label'
import { isFinishedEarlier, newIdempotencyKey, resendLeftOpen } from '../../shared/idempotency'
import { useSubmitLock } from '../../shared/hooks/useSubmitLock'
import type { ReturnReasonSummary } from './return-reference-presentation'
import { bulkApproveConfirmText, bulkDecisionCommand, bulkStartNotice, type BulkStartNotice } from './return-bulk-approve'
import { ReturnStockMasterSwitch } from './ReturnStockMasterSwitch'
import { isActionableReturnLine } from './return-claim-visibility'
import { finalizedWithFor, type FinalizedWith } from './return-finalized-with'
import { ReturnFinalizedWithChoice } from './ReturnFinalizedWithChoice'
import { queryKeys } from '../../shared/api/query-keys'
import { rememberStartedRun } from '../../shared/background-runs'

export type BulkDecisionLine = {
  id: string
  title: string
  imageUrl: string | null
  fallbackImageUrl?: string | null
  quantity: number
  sku: string
  barcode: string | null
  color: string | null
  size: string | null
  modelCode: string | null
  /** A reason given on this product line itself; the claim's reason covers the line otherwise. */
  reason: string | null
}

export type BulkDecisionItem = {
  id: string
  connectionId: string | null
  version: number
  orderNumber: string
  customerName: string
  orderedAt: string | null
  packageNumber: string | null
  platformCode: string
  platformName: string
  /** The reason the customer gave for the return; null when the marketplace sent none. */
  reason: ReturnReasonSummary | null
  lines: BulkDecisionLine[]
  /** What the customer asked for (REFUND or CHANGE); Hepsiburada only, null when the claim does not say. */
  customerRequest?: string | null
}

const isHepsiburada = (item: BulkDecisionItem) => item.platformCode.toUpperCase() === 'HEPSIBURADA'

// The return lines (claim items) of a claim: the ids the stock request has to name.
type DetailLine = NonNullable<ApiAnswer<'getReturnsById'>['lines']>[number]

type ProductGroup = { key: string; lines: { id: string; quantity: number }[]; units: number; mapped: boolean; display: BulkDecisionLine | undefined; fallbackTitle: string; fallbackImage: string | null }

type Props = {
  mode: 'APPROVE' | 'REJECT'
  items: BulkDecisionItem[]
  /** sent: the decision goes out, so the returns leave the selection; closed without one (Vazgeç), they stay picked. */
  onClose: (sent: boolean) => void
  /** The start's one notice (the end is the server's own notice), with the returns refused before anything was queued. */
  onDone: (notice: BulkStartNotice, details?: NotificationDetail[]) => void
}

// The bulk decision runs in the background (owner, 17 Dec 2026: "arka planda yapsın, yarıda kesilme olmaz"): Onayla / Reddet
// closes the window at once and sends ONE request (POST /returns/bulk-actions) with each return's decision, the same body the
// instant decision takes, and the version shown here. The server queues one job per return and tells the end in its notice.
export function ReturnBulkDecisionDialog({ mode, items: selectedItems, onClose, onDone }: Props) {
  const client = useQueryClient()
  // The list refreshes meanwhile; keep the cards that were confirmed.
  const [items] = useState(selectedItems)
  const approving = mode === 'APPROVE'
  const [stockKeys, setStockKeys] = useState<string[]>([])
  const [stockUnits, setStockUnits] = useState<Record<string, number>>({})
  // Hepsiburada approves each claim as a refund or an exchange: preselected from what the customer asked for, and
  // chosen by hand where the claim does not say (nothing is sent until every Hepsiburada claim has its choice).
  const [finalized, setFinalized] = useState<Record<string, FinalizedWith | ''>>(() => Object.fromEntries(items.filter(isHepsiburada).map(item => [item.id, finalizedWithFor(item.customerRequest)])))
  const finalizedMissing = approving && items.some(item => isHepsiburada(item) && !finalized[item.id])
  const [reasonId, setReasonId] = useState('')
  const [explanation, setExplanation] = useState('')
  const [running, setRunning] = useState(false)
  const runLock = useSubmitLock()
  // Approving asks once more ("2 sipariş ve 2 ürün onaylanacak…") before anything is sent.
  const [confirming, setConfirming] = useState(false)
  const singlePlatform = new Set(items.map(item => item.platformCode.toUpperCase())).size === 1

  // Stock is chosen per product, so the claim details give the line ids and whether each product maps to stock.
  const details = useQueries({
    queries: items.map(item => ({
      queryKey: queryKeys.return(item.id),
      queryFn: ({ signal }) => hubApi<ApiAnswer<'getReturnsById'>>(`/returns/${item.id}`, { signal }),
      enabled: approving,
      staleTime: 15_000
    }))
  })
  const detailsLoading = approving && details.some(detail => detail.isLoading)
  // A return whose detail could not be read has no stock choice and no known lines: nothing is approved until it is read.
  const unread = approving ? items.filter((_, index) => details[index]?.isLoadingError) : []
  const groupsFor = (item: BulkDecisionItem, index: number): ProductGroup[] => {
    const lines = (details[index]?.data?.lines ?? []).filter(isActionableReturnLine)
    const byProduct = new Map<string, DetailLine[]>()
    for (const line of lines) byProduct.set(line.orderLineId, [...(byProduct.get(line.orderLineId) ?? []), line])
    return Array.from(byProduct, ([orderLineId, group]) => {
      const sources = group.map(line => ({ id: line.id, quantity: line.remainingQuantity > 0 ? line.remainingQuantity : line.quantity }))
      return { key: `${item.id}:${orderLineId}`, lines: sources, units: totalUnits(sources), mapped: group.every(line => line.hasInventoryMapping), display: item.lines.find(line => line.id === orderLineId), fallbackTitle: group[0]!.title, fallbackImage: group[0]!.imageUrl }
    })
  }
  const allGroups = items.map((item, index) => groupsFor(item, index))
  const unitsFor = (group: ProductGroup) => Math.max(1, Math.min(stockUnits[group.key] ?? group.units, group.units))
  const stockTotal = allGroups.flat().filter(group => stockKeys.includes(group.key) && group.mapped).reduce((sum, group) => sum + unitsFor(group), 0)
  // The units each return approves: its waiting lines once the details arrive, the listed lines until then.
  const confirmText = bulkApproveConfirmText(items.map((item, index) => {
    const groups = allGroups[index] ?? []
    return { platformCode: item.platformCode, orderNumber: item.orderNumber, units: groups.length > 0 ? groups.reduce((sum, group) => sum + group.units, 0) : item.lines.reduce((sum, line) => sum + line.quantity, 0) }
  }))

  // Rejecting needs a reason the marketplace accepts without evidence files. The reasons come from the
  // first selected return; a reason a later return does not accept is reported on that return only.
  const reasons = useQuery({
    queryKey: queryKeys.returnReasons('bulk', items[0]?.id),
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getReturnsByIdRejectionReasons'>>(`/returns/${items[0]!.id}/rejection-reasons`, { signal }),
    enabled: !approving && singlePlatform && items.length > 0,
    retry: false
  })
  const usableReasons = (reasons.data ?? []).filter(reason => !reason.evidenceRequired)
  const canReject = singlePlatform && reasonId !== '' && explanation.trim().length > 0 && explanation.trim().length <= 500
  // Stock lines are read from the details: nothing is sent before they arrived.
  const cancel = () => onClose(false)
  const canSubmit = items.length > 0 && !detailsLoading && !unread.length && (approving ? !finalizedMissing : canReject)

  // One request for every return; the window closes at once and the start is told as one notice. Nothing goes to a
  // marketplace from here: the server's jobs send each decision as the instant decision does.
  // One run at a time: a second click before `running` is drawn started a second run under a new key (write-flow review,
  // 20 Dec 2026).
  const run = () => runLock.run(startRun)
  async function startRun() {
    setRunning(true)
    const body = JSON.stringify({
      action: mode,
      items: items.map((item, index) => ({
        claimId: item.id,
        expectedVersion: item.version,
        label: item.orderNumber,
        command: bulkDecisionCommand(approving, {
          finalizedWith: isHepsiburada(item) ? finalized[item.id] || null : null,
          stockLines: approving ? (allGroups[index] ?? []).filter(group => stockKeys.includes(group.key) && group.mapped).flatMap(group => allocateStock(group.lines, unitsFor(group))) : [],
          reasonCode: reasonId,
          explanation
        })
      }))
    })
    onClose(true)
    try {
      const answer = await hubApi<ApiAnswer<'postReturnsBulkActions'>>('/returns/bulk-actions', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('return-bulk') }, body })
      if (answer.runId) rememberStartedRun(answer.runId)
      const refused = (answer.refused ?? []).map(item => ({ label: item.label, message: item.message }))
      onDone(bulkStartNotice(approving, answer.queued?.length ?? 0, refused), refused.map(item => ({ label: item.label, value: item.message, tone: 'error' as const })))
    } catch (reason) {
      // Only a refusal the server wrote (a 4xx) says that nothing was started; no answer, or a server error, leaves it open: the
      // run may have started (also when only the client's own resend was refused), so the owner looks at Çalışanlar instead of starting it again.
      const { status, code } = (reason ?? {}) as { status?: unknown; code?: unknown }
      const refused = typeof status === 'number' && status >= 400 && status < 500 && code !== 'IDEMPOTENCY_IN_PROGRESS' && code !== 'IDEMPOTENCY_RESULT_UNKNOWN' && !resendLeftOpen(reason)
      const failure = notificationError(reason, 'Toplu karar başlatılamadı.')
      // "Done, answer not kept" is no refusal either: the run was started.
      if (isFinishedEarlier(reason)) onDone({
        kind: 'info',
        title: approving ? 'Toplu İade Onayı İsteği Tamamlandı' : 'Toplu İade Reddi İsteği Tamamlandı',
        message: 'İstek tamamlandı ama yanıtı saklanmadı; iadelerin sonucunu Çalışanlar sekmesinde görün.',
      })
      else onDone(refused
        ? { kind: 'error', title: approving ? 'Toplu İade Onayı Başlatılamadı' : 'Toplu İade Reddi Başlatılamadı', message: `Hiçbir iade gönderilmedi: ${failure.message}` }
        : { kind: 'error', title: approving ? 'Toplu İade Onayı Yanıtı Alınamadı' : 'Toplu İade Reddi Yanıtı Alınamadı', message: 'Cevap alınamadı; Çalışanlar sekmesine bakın.' })
    }
    await Promise.all([client.invalidateQueries({ queryKey: queryKeys.returns() }), client.invalidateQueries({ queryKey: queryKeys.backgroundRuns() })]).catch(() => undefined)
  }

  const toggleStock = (key: string) => setStockKeys(current => current.includes(key) ? current.filter(value => value !== key) : [...current, key])

  const mixedReject = !approving && !singlePlatform
  return <><RrModal
    crumb="Aksiyon Bekleyen İadeler"
    title={approving ? 'Toplu İade Onayı' : 'Toplu İade Reddi'}
    desc={`${items.length} iade seçildi. ${approving ? 'Onayla' : 'Reddet'} dediğinizde pencere kapanır, iadeler arka planda pazar yerine gönderilir; başladığında ve bittiğinde bildirim gelir.`}
    hint={approving ? undefined : 'Kanıt dosyası gerektiren ret nedenleri toplu retle kullanılamaz, bu yüzden listede görünmez.'}
    size={mixedReject ? 'md' : 'lg'}
    locked={running}
    onClose={() => { if (!running) cancel() }}
    foot={<><span className="rr-note">{finalizedMissing ? <>Hepsiburada iadeleri için <b>Para İadesi / Değişim</b> seçin.</> : approving && stockTotal > 0 && <>Stoğa Eklenecek: <b>+{stockTotal.toLocaleString('tr-TR')} adet</b></>}</span><button type="button" className="rr-btn" onClick={cancel} disabled={running}>Vazgeç</button><button type="button" className={`rr-btn ${approving ? 'rr-primary' : 'rr-solid'}`} disabled={running || !canSubmit} onClick={() => approving ? setConfirming(true) : void run()}>{approving ? `${items.length} İadeyi Onayla` : `${items.length} İadeyi Reddet`}</button></>}
  >
    {mixedReject && <div className="rr-callout rr-danger"><RrIcon name="alert" /><span>Toplu ret için tek bir pazar yerinin iadelerini seçin. Ret nedenleri pazar yerine göre değişir.</span></div>}
    {!approving && singlePlatform && <>
      <div className="rr-dgrid">
        <label className="rr-fld"><small>Ret Nedeni</small>
          <PanelSelect value={reasonId} onChange={setReasonId} disabled={running || reasons.isLoading} ariaLabel="Ret Nedeni" placeholder={reasons.isLoading ? 'Nedenler Yükleniyor…' : 'Ret Nedeni Seçin'}
            options={usableReasons.map(reason => ({ value: reason.id, label: reason.name }))} />
        </label>
        <label className="rr-fld rr-full"><small>Açıklama</small>
          <textarea className="rr-in" value={explanation} maxLength={500} rows={3} disabled={running} onChange={event => setExplanation(event.target.value)} placeholder="Müşteriye iletilecek ret açıklaması" />
          <em className="rr-num">{explanation.trim().length} / 500</em>
        </label>
      </div>
      {reasons.isError && <div className="rr-callout rr-danger"><RrIcon name="alert" /><span>Ret nedenleri alınamadı. Pencereyi kapatıp tekrar deneyin.</span></div>}
      {reasons.data && usableReasons.length === 0 && <div className="rr-callout rr-danger"><RrIcon name="alert" /><span>Bu iadeler için kanıt dosyası gerektirmeyen bir ret nedeni yok. Bu iadeleri tek tek reddedin.</span></div>}
    </>}
    {unread.length > 0 && <div className="rr-callout rr-danger" role="alert"><RrIcon name="alert" /><span>{unread.map(item => item.orderNumber).join(', ')} iadesinin ayrıntısı okunamadı; stok seçimi yapılamadığı için onay gönderilmez.{' '}
      <button type="button" className="rr-btn rr-link" onClick={() => details.forEach(detail => { if (detail.isLoadingError) void detail.refetch() })}>Yeniden Dene</button></span></div>}
    {approving && allGroups.flat().length > 1 && <ReturnStockMasterSwitch eligibleKeys={allGroups.flat().filter(group => group.mapped).map(group => group.key)} onKeys={stockKeys}
      skipped={allGroups.flat().filter(group => !group.mapped).length} disabled={running} onChange={setStockKeys} />}
    {!mixedReject && items.map((item, index) => {
      const groups = allGroups[index] ?? []
      const loadingDetail = approving && details[index]?.isLoading
      const products = groups.length > 0
        ? groups.map(group => ({ group, line: group.display ?? { id: group.key, title: group.fallbackTitle, imageUrl: group.fallbackImage, quantity: group.units, sku: '', barcode: null, color: null, size: null, modelCode: null, reason: null } }))
        : item.lines.map(line => ({ group: undefined, line }))
      return <article className="rr-ocard" key={item.id}>
        <header>
          <RrLogo code={item.platformCode} />
          <div><b>{item.orderNumber}</b><span className="rr-osfacts"><span>Müşteri: <b>{item.customerName}</b></span>{item.orderedAt && <span>Sipariş Tarihi: <b className="rr-num">{formatIstanbul(item.orderedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })}</b></span>}{formatPackageLabel(item.packageNumber) && <span>Paket No: <b className="rr-num">{formatPackageLabel(item.packageNumber)}</b></span>}</span></div>
          <RrBadge label="Bekliyor" />
        </header>
        {approving && isHepsiburada(item) && <div className="rr-finalized-row"><ReturnFinalizedWithChoice value={finalized[item.id] ?? ''} customerRequest={item.customerRequest} disabled={running} subject={item.orderNumber} onChange={value => setFinalized(current => ({ ...current, [item.id]: value }))} /></div>}
        <section>
          {products.map(({ group, line }) => {
            const facts = [['Barkod', line.barcode], ['Stok Kodu', line.sku], ['Model Kodu', line.modelCode], ['Renk', line.color], ['Beden', line.size]].filter((fact): fact is [string, string] => Boolean(fact[1]))
            const units = group?.units ?? line.quantity
            const stockOn = Boolean(group && stockKeys.includes(group.key) && group.mapped)
            // The line's own reason when it has one, else the claim's; nothing when the marketplace gave none.
            const reason = line.reason ? { label: line.reason, note: null, sellerFault: false } : item.reason
            return <div className="rr-bcard-p" key={group?.key ?? line.id}>
              <RrThumb src={line.imageUrl} fallbackSrc={line.fallbackImageUrl} quantity={units} large alt={line.title} />
              <span className="rr-ptext"><b>{line.title}</b>{facts.map(([label, value]) => <small key={label}>{label}: {value}</small>)}{reason && <small className="rr-preason">İade Sebebi: <b className={reason.sellerFault ? 'rr-fault' : undefined} title={reason.sellerFault ? 'Satıcı kaynaklı iade: iade masrafları satıcıya yansıtılır.' : undefined}>{reason.label}</b></small>}{reason?.note && <small className="rr-preason">{reason.note[0]}: {reason.note[1]}</small>}</span>
              {approving && <div className="rr-stockctl">
                <button type="button" role="switch" aria-checked={stockOn} disabled={running || !group || !group.mapped} className={`rr-switch${stockOn ? ' rr-on' : ''}`} onClick={() => group && toggleStock(group.key)} title={loadingDetail ? 'İade ayrıntıları yükleniyor…' : group && !group.mapped ? 'Bu ürün yerel stok kaydıyla eşleşmiyor.' : undefined}><i aria-hidden="true" /><span>Stoğa Ekle</span></button>
                {stockOn && group && group.units > 1 && <PanelSelect ariaLabel={`${line.title} stoğa eklenecek adet`} disabled={running} value={String(unitsFor(group))} onChange={next => setStockUnits(current => ({ ...current, [group.key]: Number(next) }))} options={Array.from({ length: group.units }, (_, number) => ({ value: String(number + 1), label: `${number + 1} Adet Stoğa Ekle` }))} />}
              </div>}
            </div>
          })}
        </section>
      </article>
    })}
  </RrModal>
    {confirming && <RrModal
      crumb="Toplu İade Onayı"
      title="İadeleri Onayla"
      size="sm"
      locked={running}
      onClose={() => { if (!running) setConfirming(false) }}
      foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={running} onClick={() => setConfirming(false)}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={running} onClick={() => void run()}>Onayla</button></>}
    >
      <p className="rr-confirm-q">{confirmText}</p>
      {stockTotal > 0 && <p className="rr-lead">Stoğa Eklenecek: <b>+{stockTotal.toLocaleString('tr-TR')} adet</b></p>}
    </RrModal>}
  </>
}
