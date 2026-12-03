import { lazy, Suspense, useState } from 'react'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { formatDateTime } from '../../shared/format-date'
import { PanelSelect } from '../../shared/PanelSelect'
import { RrLoading, RrModal } from '../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../elevated-role'
import { jobTitle } from './job-presentation'
import { Body, ErrorCell, Identity, OpenJob, PAGE_SIZE, PagedFoot, Product, money, openProduct, qs, useClampPage, useDebounced } from './monitor-detail-parts'
import './monitor-detail.css'
// The failed-push and lost-link tabs (with "Görüldü", "Eşleştirmeyi Kaldır" and its undo) load when one opens.
const FailedPushesTab = lazy(() => import('./MonitorProblemTabs').then(module => ({ default: module.FailedPushesTab })))
const LostLinksTab = lazy(() => import('./MonitorProblemTabs').then(module => ({ default: module.LostLinksTab })))

// Read-only detail lists behind the cells of API Sağlık: the Sorun cell of Entegrasyon Durumu (offers not sent, failed and
// review-waiting pushes, listings the marketplace lost) and the Hata Oranı / Hız Sınırı cells of API Sağlığı (the attempts
// behind the numbers). Nothing here sends or retries anything; every figure comes from the stored data the cell counts.

type InvalidOffers = ApiAnswer<'getPriceStockMonitorByConnectionIdInvalidOffers'>
type NoProblem = ApiAnswer<'postPriceStockMonitorByConnectionIdInvalidOffersNoProblem'>
type Attempts = ApiAnswer<'getApiHealthSignalsByConnectionIdAttempts'>

const REASONS: Record<string, string> = {
  CHANNEL_OFFER_INVALID: 'Fiyat girilmemiş ya da liste fiyatı satış fiyatından düşük',
  HEPSIBURADA_LISTING_LINK_REQUIRED: 'Hepsiburada ilan bağlantısı gerekli',
  PAZARAMA_BARCODE_INVALID: 'Pazarama barkodu geçersiz'
}
export const reasonText = (code: string) => REASONS[code] ?? code

const SIDES: Record<string, string> = { marketplace: 'Pazaryeri tarafı', ours: 'Bizim taraf', rateLimited: 'Kota sınırı', workflowOther: 'İş akışı beklemesi / diğer' }
export const sideText = (value: string) => SIDES[value] ?? value


// "Sorun Yok" (owner, 24 Nov 2026): the owner and administrators hide an offer they accept as it is. Only the panel's record
// closes; nothing goes to the marketplace and no price changes. It comes back once the offer's values change and the
// automatic send still cannot take it.
function useMarkNoProblem(connectionId: string, onDone: () => void) {
  const client = useQueryClient()
  return useMutation({
    mutationFn: (variantIds: string[]) => hubApi<NoProblem>(`/price-stock-monitor/${connectionId}/invalid-offers/no-problem`, { method: 'POST', body: JSON.stringify({ variantIds }) }),
    onSuccess: async () => { onDone(); await client.invalidateQueries({ queryKey: queryKeys.priceStockMonitor() }) }
  })
}

function InvalidOffersTab({ connectionId }: { connectionId: string }) {
  const [search, setSearch] = useState(''); const [reason, setReason] = useState(''); const [page, setPage] = useState(1)
  const [picked, setPicked] = useState<string[]>([])
  const canMark = !useLacksElevatedRole()
  const term = useDebounced(search.trim())
  const query = useQuery({ queryKey: queryKeys.priceStockMonitor('invalid-offers', connectionId, term, reason, page), placeholderData: keepPreviousData,
    queryFn: ({ signal }) => hubPoll<InvalidOffers>(`/price-stock-monitor/${connectionId}/invalid-offers?${qs({ search: term, reason, page, pageSize: PAGE_SIZE })}`, { signal }) })
  const data = query.data
  useClampPage(data, data?.filteredCount, page, setPage)
  const mark = useMarkNoProblem(connectionId, () => setPicked([]))
  const shown = data?.items.map(item => item.variantId) ?? []
  const pickedShown = picked.filter(id => shown.includes(id))
  const allPicked = shown.length > 0 && pickedShown.length === shown.length
  const toggle = (id: string) => setPicked(current => current.includes(id) ? current.filter(value => value !== id) : [...current, id])
  return <>
    <div className="md-filters">
      <label className="rr-fld rr-search"><small>Ara</small><input className="rr-in" aria-label="Gönderilemeyen tekliflerde ara" placeholder="Barkod, stok kodu veya ürün adı" value={search} onChange={event => { setSearch(event.target.value); setPage(1) }} /></label>
      <label className="rr-fld"><small>Sebep</small><PanelSelect ariaLabel="Sebep" value={reason} onChange={value => { setReason(value); setPage(1) }} width={320}
        options={[{ value: '', label: `Tüm Sebepler${data ? ` (${data.totalCount.toLocaleString('tr-TR')})` : ''}` }, ...(data?.reasons ?? []).map(item => ({ value: item.code, label: `${reasonText(item.code)} (${item.count.toLocaleString('tr-TR')})` }))]} /></label>
      {canMark && <button type="button" className="rr-btn md-bulk" disabled={pickedShown.length === 0 || mark.isPending} onClick={() => mark.mutate(pickedShown)}>Seçilenleri Sorun Yok İşaretle{pickedShown.length ? ` (${pickedShown.length.toLocaleString('tr-TR')})` : ''}</button>}
    </div>
    {mark.isError && <p className="rr-lead md-error" role="alert">{mark.error instanceof Error ? mark.error.message : 'İşaretlenemedi.'}</p>}
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap"><table className="md-tbl"><thead><tr>{canMark && <th className="md-pick"><input type="checkbox" className="rr-cb" aria-label="Bu sayfadaki teklifleri seç" checked={allPicked} onChange={() => setPicked(allPicked ? [] : shown)} /></th>}<th>Barkod / Stok Kodu</th><th>Ürün</th><th>Sebep</th><th>Panel Fiyatı (Liste / Satış)</th><th>Teklif Fiyatı (Liste / Satış)</th><th /></tr></thead><tbody>
        {data.items.map(item => <tr key={`${item.variantId}-${item.offerId ?? ''}`}>
          {canMark && <td className="md-pick"><input type="checkbox" className="rr-cb" aria-label={`${item.sku ?? item.barcode ?? 'Teklif'} seç`} checked={picked.includes(item.variantId)} onChange={() => toggle(item.variantId)} /></td>}
          <td><Identity barcode={item.barcode} sku={item.sku} /></td>
          <td><Product title={item.productTitle} variant={item.variantLabel} /></td>
          <td title={item.reasonSummary}>{reasonText(item.reasonCode)}</td>
          <td className="md-num">{money(item.panelListPrice, item.currency)} / {money(item.panelSalePrice, item.currency)}</td>
          <td className="md-num">{money(item.offerListPrice, item.currency)} / {money(item.offerSalePrice, item.currency)}</td>
          <td className="md-act">{canMark && <button type="button" className="rr-btn rr-link" disabled={mark.isPending} onClick={() => mark.mutate([item.variantId])}>Sorun Yok</button>}{openProduct(item.productId)}</td></tr>)}
      </tbody></table></div>
      <PagedFoot page={data.page} pageSize={data.pageSize} total={data.filteredCount} shown={data.items.length} onPage={setPage} />
    </>}</Body>
  </>
}


/** The Sorun cell's counts: the unseen ones (the cell's number) and, apart, the open ones marked "Görüldü". */
export type ProblemCounts = { invalidOffers: number; failedPushes: number; manualReview: number; notFoundLinks: number; rejectedLinks: number; seenFailedPushes?: number; seenManualReview?: number; seenLinks?: number; unlinkedLinks?: number }
export const problemTotal = (counts: ProblemCounts) => counts.invalidOffers + counts.failedPushes + counts.manualReview + counts.notFoundLinks + counts.rejectedLinks

// The Sorun cell's window: the title count is the cell's number; a tab per kind of problem, each with its own count.
export function PriceStockProblemDialog({ connectionId, displayName, counts, onClose, onOpenJob }: { connectionId: string; displayName: string; counts: ProblemCounts; onClose: () => void; onOpenJob?: (jobId: string) => void }) {
  // A job opened from here opens over this window, which stays as it is underneath (page, search and scroll kept).
  const openJob = onOpenJob
  // A tab per kind with open problems, seen ones included (they are listed under Görülenler); its number is the unseen ones.
  const tabs = [
    { id: 'invalid', label: 'Gönderilemeyen Teklif', count: counts.invalidOffers, seen: 0 },
    { id: 'failed', label: 'Başarısız Gönderim', count: counts.failedPushes, seen: counts.seenFailedPushes ?? 0 },
    { id: 'review', label: 'İnceleme Bekleyen', count: counts.manualReview, seen: counts.seenManualReview ?? 0 },
    // Removed links are no problem: they keep the tab only while there is something to undo from it.
    { id: 'lost', label: 'Kayıp Bağlantı', count: counts.notFoundLinks + counts.rejectedLinks, seen: (counts.seenLinks ?? 0) + (counts.unlinkedLinks ?? 0) }
  ].filter(tab => tab.count + tab.seen > 0)
  const [active, setActive] = useState(tabs[0]?.id ?? 'invalid')
  const current = tabs.find(tab => tab.id === active) ?? tabs[0]
  const total = problemTotal(counts)
  const seen = (counts.seenFailedPushes ?? 0) + (counts.seenManualReview ?? 0) + (counts.seenLinks ?? 0)
  const title = `${tabs.length === 1 && current ? current.label.replace('Teklif', 'Teklifler') : 'Sorunlar'} · ${displayName} (${total.toLocaleString('tr-TR')}${seen ? ` · ${seen.toLocaleString('tr-TR')} görüldü` : ''})`
  return <RrModal crumb="API Sağlık" title={title} size="xl" modalClass="md-modal" onClose={onClose} foot={<button type="button" className="rr-btn" onClick={onClose}>Kapat</button>}>
    {tabs.length > 1 && <div className="md-tabs" role="tablist" aria-label="Sorun türü">{tabs.map(tab => <button key={tab.id} type="button" role="tab" aria-selected={tab.id === current?.id} className={tab.id === current?.id ? 'md-on' : undefined} title={tab.seen ? `${tab.seen.toLocaleString('tr-TR')} görüldü` : undefined} onClick={() => setActive(tab.id)}>{tab.label}<span className="rr-num">{tab.count.toLocaleString('tr-TR')}</span></button>)}</div>}
    <p className="rr-lead md-lead">Buradan pazaryerine bir şey gönderilmez veya yeniden denenmez. Göz simgesi (Görüldü) sorunu kapatmaz, yalnız sayaçlardan çıkarır; koşul düzelince sorun kendiliğinden kapanır, yeniden olursa yeniden sayılır.{current?.id === 'invalid' ? ' "Sorun Yok" yalnız satırı gizler; teklifin değerleri değişip yine gönderilemezse satır geri gelir.' : ''}{current?.id === 'lost' ? ' Eşleştirmeyi Kaldır pazaryerine bir şey göndermez, yalnız bu varyanta gönderimi durdurur; Kaldırılanlar listesinden geri alınır.' : ''}</p>
    {current?.id === 'invalid' && <InvalidOffersTab key="invalid" connectionId={connectionId} />}
    <Suspense fallback={<RrLoading />}>
    {current?.id === 'failed' && <FailedPushesTab key="failed" connectionId={connectionId} kind="failed" onOpenJob={openJob} />}
    {current?.id === 'review' && <FailedPushesTab key="review" connectionId={connectionId} kind="manual-review" onOpenJob={openJob} />}
    {current?.id === 'lost' && <LostLinksTab key="lost" connectionId={connectionId} unlinkedCount={counts.unlinkedLinks ?? 0} />}
    </Suspense>
  </RrModal>
}

// The Hata Oranı and Hız Sınırı cells' window: the four numbers behind the rate, the formula, then the failed attempts.
export function ApiHealthAttemptsDialog({ connectionId, displayName, kind, onClose, onOpenJob }: { connectionId: string; displayName: string; kind: 'errorRate' | 'rateLimit'; onClose: () => void; onOpenJob?: (jobId: string) => void }) {
  const openJob = onOpenJob
  const [side, setSide] = useState(kind === 'rateLimit' ? 'rateLimited' : ''); const [page, setPage] = useState(1)
  const query = useQuery({ queryKey: queryKeys.apiHealthSignals('attempts', connectionId, side, page), placeholderData: keepPreviousData,
    queryFn: ({ signal }) => hubPoll<Attempts>(`/api-health-signals/${connectionId}/attempts?${qs({ class: side, page, pageSize: PAGE_SIZE })}`, { signal }) })
  const data = query.data
  useClampPage(data, data?.totalCount, page, setPage)
  const totals = data?.totals
  const count = (value: number | undefined) => value == null ? '—' : value.toLocaleString('tr-TR')
  const title = `${kind === 'rateLimit' ? 'Hız Sınırı' : 'Hata Oranı'} · ${displayName} (son 24 saat)`
  return <RrModal crumb="API Sağlığı" title={title} size="xl" modalClass="md-modal" onClose={onClose} foot={<button type="button" className="rr-btn" onClick={onClose}>Kapat</button>}>
    <dl className="md-totals">
      <div><dt>Toplam deneme</dt><dd className="rr-num">{count(totals?.attempts)}</dd></div>
      <div><dt>Pazaryeri tarafı</dt><dd className="rr-num">{count(totals?.remoteSide)}</dd></div>
      <div><dt>Bizim taraf</dt><dd className="rr-num">{count(totals?.ourSide)}</dd></div>
      <div><dt>Kota sınırı</dt><dd className="rr-num">{count(totals?.rateLimited)}</dd></div>
    </dl>
    <p className="rr-lead md-lead">Oran = (pazaryeri tarafı + bizim taraf + kota sınırı) ÷ toplam deneme; iş akışı beklemesi orana katılmaz{totals?.workflowWait ? ` (${count(totals.workflowWait)} deneme)` : ''}. Pazaryeri tarafı: sunucu hatası, zaman aşımı, ağ. Bizim taraf: pazaryerinin reddettiği istekler.</p>
    <div className="md-filters"><label className="rr-fld"><small>Taraf</small><PanelSelect ariaLabel="Taraf" value={side} onChange={value => { setSide(value); setPage(1) }} width={260}
      options={[{ value: '', label: 'Tüm Başarısız Denemeler' }, ...(data?.classes ?? ['marketplace', 'ours', 'rateLimited', 'workflowOther']).map(value => ({ value, label: sideText(value) }))]} /></label></div>
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap"><table className="md-tbl"><thead><tr><th>Zaman</th><th>İş</th><th>Hata</th><th>Taraf</th><th /></tr></thead><tbody>
        {data.items.map(item => <tr key={`${item.jobId}-${item.attemptedAt}`}>
          <td className="md-nowrap">{formatDateTime(item.attemptedAt)}</td>
          <td>{jobTitle(item.jobType)}</td>
          <td title={item.errorSummary ?? undefined}><ErrorCell code={item.errorCode} summary={item.errorSummary} /></td>
          <td>{sideText(item.class)}</td>
          <td className="md-act"><OpenJob jobId={item.jobId} onOpenJob={openJob} /></td></tr>)}
      </tbody></table></div>
      <PagedFoot page={data.page} pageSize={data.pageSize} total={data.totalCount} shown={data.items.length} onPage={setPage} />
    </>}</Body>
  </RrModal>
}
