import type { ApiAnswer } from '../../shared/api/api-answer'
import { useState } from 'react'
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { PanelSelect } from '../../shared/PanelSelect'
import { RrBadge, RrIcon, RrLogo, RrModal, RrThumb } from '../../shared/ui/rr-components'
import { integrationNotificationTarget, isExternalWriteMessage, type NotificationTarget } from '../../shared/notifications'
import { allocateStock, stockedUnits, totalUnits } from './return-stock-allocation'
import { formatIstanbul } from '../../shared/format-date'
import { formatPackageLabel } from '../../shared/package-label'
import { sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from '../../shared/idempotency'
import type { ReturnReasonSummary } from './return-reference-presentation'
import { bulkApproveConfirmText, bulkApproveFailureText, bulkDecisionParallelPerStore, runBoundedByGroup } from './return-bulk-approve'
import { ReturnStockMasterSwitch } from './ReturnStockMasterSwitch'
import { isActionableReturnLine } from './return-claim-visibility'
import { finalizedWithFor, type FinalizedWith } from './return-finalized-with'
import { ReturnFinalizedWithChoice } from './ReturnFinalizedWithChoice'
import { queryKeys } from '../../shared/api/query-keys'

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

type Outcome = { id: string; ok: boolean; message: string }
// The return lines (claim items) of a claim: the ids the stock request has to name.
type DetailLine = NonNullable<ApiAnswer<'getReturnsById'>['lines']>[number]

type ProductGroup = { key: string; lines: { id: string; quantity: number }[]; units: number; mapped: boolean; display: BulkDecisionLine | undefined; fallbackTitle: string; fallbackImage: string | null }

type Props = {
  mode: 'APPROVE' | 'REJECT'
  items: BulkDecisionItem[]
  onClose: () => void
  onDone: (message: string, kind: 'success' | 'info' | 'error', details?: Array<{ label: string; value: string; tone?: 'success' | 'error' }>, target?: NotificationTarget | null, counts?: BulkDecisionCounts) => void
}

export type BulkDecisionCounts = { done: number; failed: number }

// The notification title of a bulk decision. Some done and some refused reads "Kısmen Tamamlandı" (scan D-11), though
// the notice stays red: one refused return is a failure to read (owner, 7 Nov 2026).
export function bulkDecisionTitle(mode: 'APPROVE' | 'REJECT', kind: 'success' | 'info' | 'error', counts?: BulkDecisionCounts) {
  const what = `Toplu İade ${mode === 'APPROVE' ? 'Kabulü' : 'Reddi'}`
  if (counts && counts.done > 0 && counts.failed > 0) return `${what} Kısmen Tamamlandı`
  return `${what} ${kind === 'success' ? 'İletildi' : kind === 'error' ? 'İletilemedi' : 'Kısmen Tamamlandı'}`
}

// The bulk decision's progress while it runs: n/N with a bar (the window stays locked until every return has its result).
function RunProgress({ done, total }: { done: number; total: number }) {
  return <div className="rr-bulk-progress" role="status"><progress value={done} max={Math.max(1, total)} aria-label="Gönderilen iadeler" /><span className="rr-num">{done.toLocaleString('tr-TR')} / {total.toLocaleString('tr-TR')}</span></div>
}

// Sends one decision per selected return, up to three of one store at a time and stores side by side. Every return keeps
// its own idempotency key, so a retry can never decide the same claim twice, and one failure never stops the others.
export function ReturnBulkDecisionDialog({ mode, items: selectedItems, onClose, onDone }: Props) {
  const client = useQueryClient()
  // The list refreshes while the decisions run; keep the cards that were confirmed.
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
  // Approving asks once more ("2 sipariş ve 2 ürün onaylanacak…") before anything is sent.
  const [confirming, setConfirming] = useState(false)
  const [outcomes, setOutcomes] = useState<Outcome[]>([])
  const finished = !running && outcomes.length > 0
  const failed = outcomes.filter(outcome => !outcome.ok)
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
  const canSubmit = items.length > 0 && (approving ? !finalizedMissing : canReject)

  async function run() {
    setRunning(true)
    const results: Outcome[] = []
    // Units the server reports as put back in stock, summed over the returns that went through.
    let stocked = 0
    // Up to three returns of one store at a time, stores side by side (bulkDecisionParallelPerStore); each keeps its own
    // idempotency key, so a retry never decides a claim twice, and a failure is that return's own outcome.
    await runBoundedByGroup(items, item => item.connectionId ?? item.platformCode.toUpperCase(), bulkDecisionParallelPerStore, async item => {
      const index = items.indexOf(item)
      try {
        const stockLines = (allGroups[index] ?? []).filter(group => stockKeys.includes(group.key) && group.mapped).flatMap(group => allocateStock(group.lines, unitsFor(group)))
        const body = JSON.stringify(approving
          ? { action: 'APPROVE', reasonCode: null, explanation: null, evidenceAssetIds: [], finalizedWith: isHepsiburada(item) ? finalized[item.id] || null : null, stockLines }
          : { action: 'REJECT', reasonCode: reasonId, explanation: explanation.trim(), evidenceAssetIds: [], finalizedWith: null })
        const answer = await sendWithVersionedIdempotencyKey(versionedIdempotencyKey('return-action', item.id, item.version, body), key => hubApi<ApiAnswer<'postReturnsByIdActions'>>(`/returns/${item.id}/actions`, {
          method: 'POST',
          headers: { 'Idempotency-Key': key, 'If-Match': `"v${item.version}"` },
          body
        }))
        if (approving) stocked += stockedUnits(answer, stockLines.map(line => line.returnLineId))
        return { id: item.id, ok: true, message: approving ? 'Onaylandı' : 'Reddedildi' }
      } catch (reason) {
        return { id: item.id, ok: false, message: reason instanceof Error ? reason.message : approving ? 'İade onaylanamadı.' : 'İade reddedilemedi.' }
      }
    }, (_, outcome) => { results.push(outcome); setOutcomes([...results]) })
    // An approval closes every popup when it ends and reports through the toast; a rejection keeps its result screen.
    if (!approving) setRunning(false)
    // ['returns'] does not reach the detail cache (['return', id]): each decided claim's detail is read again, or its
    // next action would send the old version in If-Match and get 409.
    await Promise.all([client.invalidateQueries({ queryKey: queryKeys.returns() }), ...items.map(item => client.invalidateQueries({ queryKey: queryKeys.return(item.id) })), ...(stocked > 0 ? [client.invalidateQueries({ queryKey: queryKeys.products() })] : [])]).catch(() => undefined)
    const okCount = results.filter(outcome => outcome.ok).length
    const failCount = results.length - okCount
    const noun = approving ? 'onaylandı' : 'reddedildi'
    const stockText = approving && stockTotal > 0 ? ` Stok ${stocked.toLocaleString('tr-TR')} adet artırıldı${stocked < stockTotal ? ` (istenen ${stockTotal.toLocaleString('tr-TR')})` : ''}.` : ''
    const failureText = approving ? ` ${bulkApproveFailureText(results.filter(outcome => !outcome.ok).map(outcome => ({ orderNumber: items.find(item => item.id === outcome.id)?.orderNumber ?? outcome.id, message: outcome.message })))}` : ''
    onDone(failCount === 0
      ? `${okCount} iadenin ${approving ? 'kabul' : 'ret'} kararı pazar yerine iletildi.${stockText}`
      : `Toplu ${approving ? 'iade kabulünde' : 'iade retinde'} ${okCount}/${results.length} iade ${noun}, ${failCount} iade tamamlanamadı.${stockText}${failureText} Ayrıntılar bildirimde listelendi.`, failCount === 0 && stocked >= (approving ? stockTotal : 0) ? 'success' : failCount > 0 ? 'error' : 'info',
      [
        ...items.map(item => {
          const result = results.find(entry => entry.id === item.id)
          return { label: item.orderNumber, value: `${item.customerName} · ${item.platformName} · ${result?.ok ? (approving ? 'Onaylandı' : 'Reddedildi') : result?.message ?? 'Gönderilmedi'}`, tone: result?.ok ? 'success' as const : 'error' as const }
        }),
        ...(approving && stockTotal > 0 ? [{ label: 'Stok', value: `+${stocked.toLocaleString('tr-TR')} / ${stockTotal.toLocaleString('tr-TR')} adet stoğa eklendi`, tone: stocked < stockTotal ? 'error' as const : 'success' as const }] : []),
        ...(!approving ? [{ label: 'Ret Nedeni', value: usableReasons.find(reason => reason.id === reasonId)?.name ?? reasonId }] : [])
      ], bulkTarget(results), { done: okCount, failed: failCount })
    if (approving) onClose()
  }

  // Failures from a closed write switch lead to that integration; everything else to the matching returns tab.
  function bulkTarget(results: Outcome[]): NotificationTarget {
    const writeFailures = items.filter(item => results.some(result => result.id === item.id && !result.ok && isExternalWriteMessage(result.message)))
    if (writeFailures.length > 0) {
      const connections = new Set(writeFailures.map(item => item.connectionId))
      return connections.size === 1 ? integrationNotificationTarget(writeFailures[0]!.connectionId, writeFailures[0]!.platformName) : { href: '/integrations', label: 'Entegrasyonlara Git' }
    }
    return approving ? { href: '/returns?status=APPROVED', label: 'Onaylanan İadelere Git' } : { href: '/returns?status=REJECTED', label: 'Reddedilen İadelere Git' }
  }

  const toggleStock = (key: string) => setStockKeys(current => current.includes(key) ? current.filter(value => value !== key) : [...current, key])

  const mixedReject = !approving && !singlePlatform && !finished
  return <><RrModal
    crumb="Aksiyon Bekleyen İadeler"
    title={approving ? 'Toplu İade Onayı' : 'Toplu İade Reddi'}
    desc={`${items.length} iade seçildi. ${approving ? 'Onayla' : 'Reddet'} dediğinizde her iade pazar yerine gönderilir; her iadenin sonucu ayrı bildirilir.`}
    hint={approving ? undefined : 'Kanıt dosyası gerektiren ret nedenleri toplu retle kullanılamaz, bu yüzden listede görünmez.'}
    size={mixedReject ? 'md' : 'lg'}
    locked={running}
    onClose={() => { if (!running) onClose() }}
    foot={finished
      ? <><span className="rr-note" /><button type="button" className="rr-btn rr-primary" onClick={onClose}>Kapat</button></>
      : <><span className="rr-note">{finalizedMissing ? <>Hepsiburada iadeleri için <b>Para İadesi / Değişim</b> seçin.</> : approving && stockTotal > 0 && <>Stoğa Eklenecek: <b>+{stockTotal.toLocaleString('tr-TR')} adet</b></>}</span><button type="button" className="rr-btn" onClick={onClose} disabled={running}>Vazgeç</button><button type="button" className={`rr-btn ${approving ? 'rr-primary' : 'rr-solid'}`} disabled={running || !canSubmit} onClick={() => approving ? setConfirming(true) : void run()}>{running ? `Gönderiliyor… (${outcomes.length}/${items.length})` : approving ? `${items.length} İadeyi Onayla` : `${items.length} İadeyi Reddet`}</button></>}
  >
    {finished && <div className={`rr-callout${failed.length ? ' rr-danger' : ''}`}><RrIcon name={failed.length ? 'alert' : 'info'} /><span><b>{failed.length === 0 ? `${outcomes.length} iade ${approving ? 'onaylandı' : 'reddedildi'}.` : `${outcomes.length - failed.length} iade ${approving ? 'onaylandı' : 'reddedildi'}, ${failed.length} iade ${approving ? 'onaylanamadı' : 'reddedilemedi'}.`}</b> Ayrıntılar bildirimde listelendi.</span></div>}
    {mixedReject && <div className="rr-callout rr-danger"><RrIcon name="alert" /><span>Toplu ret için tek bir pazar yerinin iadelerini seçin. Ret nedenleri pazar yerine göre değişir.</span></div>}
    {!finished && !approving && singlePlatform && <>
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
    {approving && !finished && allGroups.flat().length > 1 && <ReturnStockMasterSwitch eligibleKeys={allGroups.flat().filter(group => group.mapped).map(group => group.key)} onKeys={stockKeys}
      skipped={allGroups.flat().filter(group => !group.mapped).length} disabled={running} onChange={setStockKeys} />}
    {running && <RunProgress done={outcomes.length} total={items.length} />}
    {!mixedReject && items.map((item, index) => {
      const outcome = outcomes.find(entry => entry.id === item.id)
      const groups = allGroups[index] ?? []
      const loadingDetail = approving && details[index]?.isLoading
      const stockLocked = running || finished
      const products = groups.length > 0
        ? groups.map(group => ({ group, line: group.display ?? { id: group.key, title: group.fallbackTitle, imageUrl: group.fallbackImage, quantity: group.units, sku: '', barcode: null, color: null, size: null, modelCode: null, reason: null } }))
        : item.lines.map(line => ({ group: undefined, line }))
      const state = outcome ? (outcome.ok ? (approving ? 'Onaylandı' : 'Reddedildi') : null) : running ? 'Sırada' : 'Bekliyor'
      return <article className="rr-ocard" key={item.id}>
        <header>
          <RrLogo code={item.platformCode} />
          <div><b>{item.orderNumber}</b><span className="rr-osfacts"><span>Müşteri: <b>{item.customerName}</b></span>{item.orderedAt && <span>Sipariş Tarihi: <b className="rr-num">{formatIstanbul(item.orderedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })}</b></span>}{formatPackageLabel(item.packageNumber) && <span>Paket No: <b className="rr-num">{formatPackageLabel(item.packageNumber)}</b></span>}</span></div>
          {/* eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex -- tooltip trigger: focusable so keyboards can read the failure */}
          {state ? <RrBadge label={state} /> : <span className="rr-reason-tip" tabIndex={0}><RrBadge label="İşlem Tamamlanamadı" tone="bad" /><span className="rr-reason-pop" role="tooltip"><b>İşlem Tamamlanamadı</b>{outcome?.message}</span></span>}
        </header>
        {approving && isHepsiburada(item) && <div className="rr-finalized-row"><ReturnFinalizedWithChoice value={finalized[item.id] ?? ''} customerRequest={item.customerRequest} disabled={running || finished} subject={item.orderNumber} onChange={value => setFinalized(current => ({ ...current, [item.id]: value }))} /></div>}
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
                <button type="button" role="switch" aria-checked={stockOn} disabled={stockLocked || !group || !group.mapped} className={`rr-switch${stockOn ? ' rr-on' : ''}`} onClick={() => group && toggleStock(group.key)} title={loadingDetail ? 'İade ayrıntıları yükleniyor…' : group && !group.mapped ? 'Bu ürün yerel stok kaydıyla eşleşmiyor.' : undefined}><i aria-hidden="true" /><span>Stoğa Ekle</span></button>
                {stockOn && group && group.units > 1 && <PanelSelect ariaLabel={`${line.title} stoğa eklenecek adet`} disabled={stockLocked} value={String(unitsFor(group))} onChange={next => setStockUnits(current => ({ ...current, [group.key]: Number(next) }))} options={Array.from({ length: group.units }, (_, number) => ({ value: String(number + 1), label: `${number + 1} Adet Stoğa Ekle` }))} />}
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
      foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={running} onClick={() => setConfirming(false)}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={running} onClick={() => void run()}>{running ? `Onaylanıyor… (${outcomes.length}/${items.length})` : 'Onayla'}</button></>}
    >
      <p className="rr-confirm-q">{confirmText}</p>
      {stockTotal > 0 && <p className="rr-lead">Stoğa Eklenecek: <b>+{stockTotal.toLocaleString('tr-TR')} adet</b></p>}
      {running && <RunProgress done={outcomes.length} total={items.length} />}
    </RrModal>}
  </>
}
