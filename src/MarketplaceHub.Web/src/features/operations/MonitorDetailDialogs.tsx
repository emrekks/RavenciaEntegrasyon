import { useState } from 'react'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { formatDateTime } from '../../shared/format-date'
import { PanelSelect } from '../../shared/PanelSelect'
import { RrModal } from '../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../elevated-role'
import { jobTitle } from './job-presentation'
import { Body, ErrorCell, Identity, OpenJob, PAGE_SIZE, PagedFoot, Product, money, openProduct, qs, useClampPage, useDebounced } from './monitor-detail-parts'
import './monitor-detail.css'
import { SearchInput } from '../../shared/components/SearchInput'

// Detail lists behind API Sağlık: the offers the automatic send cannot take, with their bulk "Sorun Yok" (opened from the
// Sorun cell's window; every other problem is listed in ProblemsView), and the Hata Oranı / Hız Sınırı cells of API Sağlığı
// (the attempts behind the numbers). Nothing here sends or retries anything; every figure comes from the stored data the cell counts.

type InvalidOffers = ApiAnswer<'getPriceStockMonitorByConnectionIdInvalidOffers'>
type NoProblem = ApiAnswer<'postPriceStockMonitorByConnectionIdInvalidOffersNoProblem'>
type Attempts = ApiAnswer<'getApiHealthSignalsByConnectionIdAttempts'>

const REASONS: Record<string, string> = {
  CHANNEL_OFFER_INVALID: 'Fiyat, KDV ya da teklif bilgisi eksik',
  HEPSIBURADA_LISTING_LINK_REQUIRED: 'Hepsiburada ilan bağlantısı gerekli',
  HEPSIBURADA_LISTING_CODE_INVALID: 'Hepsiburada satıcı stok kodu boşluklu ya da iki ilanda',
  PAZARAMA_BARCODE_INVALID: 'Pazarama barkodu geçersiz',
  PTTAVM_PRODUCT_CODE_MISSING: 'PttAVM ürün kodu eksik',
  PTTAVM_VARIANT_NAME_REPEATED: 'PttAVM adı iki seçenekte aynı'
}
export const reasonText = (code: string) => REASONS[code] ?? code
// One code covers several refusals (a missing price, KDV, code or size): the row says the one the send wrote for this offer. Only the
// plain price rule, written in field names, keeps the panel's own words.
const PRICE_RULE = /listPrice|satış fiyatı gerekir\.$/
export const offerReasonText = (code: string, summary?: string | null) => code !== 'CHANNEL_OFFER_INVALID' || !summary?.trim() ? reasonText(code)
  : PRICE_RULE.test(summary.trim()) ? 'Fiyat girilmemiş ya da liste fiyatı satış fiyatından düşük' : summary.trim()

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
  const [term, setTerm] = useDebounced(search.trim())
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
      <label className="rr-fld rr-search">
        <small>Ara</small>
        <SearchInput className="rr-in" aria-label="Gönderilemeyen tekliflerde ara" placeholder="Barkod, stok kodu veya ürün adı" value={search} onChange={event => { setSearch(event.target.value); setPage(1) }}
          onSearch={text => setTerm(text.trim())} />
      </label>
      <label className="rr-fld"><small>Sebep</small><PanelSelect ariaLabel="Sebep" value={reason} onChange={value => { setReason(value); setPage(1) }} width={320}
        options={
          [{ value: '', label: `Tüm Sebepler${data ? ` (${data.totalCount.toLocaleString('tr-TR')})` : ''}` }, ...(data?.reasons ?? []).map(item => ({ value: item.code, label: `${reasonText(item.code)} (${item.count.toLocaleString('tr-TR')})` }))]
        } />
        </label>
      {
        canMark && <button type="button"
          className="rr-btn md-bulk"
          disabled={
          pickedShown.length === 0 || mark.isPending
        }
          onClick={
          () => mark.mutate(pickedShown)
        }>Seçilenleri Sorun Yok İşaretle{pickedShown.length ? ` (${pickedShown.length.toLocaleString('tr-TR')})` : ''}
        </button>
      }
    </div>
    {mark.isError && <p className="rr-lead md-error" role="alert">{mark.error instanceof Error ? mark.error.message : 'İşaretlenemedi.'}</p>}
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap">
        <table className="md-tbl">
          <thead>
            <tr>
              {canMark && <th scope="col" className="md-pick"><input type="checkbox" className="rr-cb" aria-label="Bu sayfadaki teklifleri seç" checked={allPicked} onChange={() => setPicked(allPicked ? [] : shown)} /></th>}
              <th scope="col">Barkod / Stok Kodu</th>
              <th scope="col">Ürün</th>
              <th scope="col">Sebep</th>
              <th scope="col">Panel Fiyatı (Liste / Satış)</th>
              <th scope="col">Teklif Fiyatı (Liste / Satış)</th>
              <th scope="col" />
            </tr>
          </thead>
          <tbody>
        {data.items.map(item => <tr key={`${item.variantId}-${item.offerId ?? ''}`}>
          {canMark && <td className="md-pick"><input type="checkbox" className="rr-cb" aria-label={`${item.sku ?? item.barcode ?? 'Teklif'} seç`} checked={picked.includes(item.variantId)} onChange={() => toggle(item.variantId)} /></td>}
          <td><Identity barcode={item.barcode} sku={item.sku} /></td>
          <td><Product title={item.productTitle} variant={item.variantLabel} /></td>
          <td title={item.reasonSummary}>{offerReasonText(item.reasonCode, item.reasonSummary)}</td>
          <td className="md-num">{money(item.panelListPrice, item.currency)} / {money(item.panelSalePrice, item.currency)}</td>
          <td className="md-num">{money(item.offerListPrice, item.currency)} / {money(item.offerSalePrice, item.currency)}</td>
          <td className="md-act">{canMark && <button type="button" className="rr-btn rr-link" disabled={mark.isPending} onClick={() => mark.mutate([item.variantId])}>Sorun Yok</button>}{openProduct(item.productId)}</td></tr>)}
      </tbody></table></div>
      <PagedFoot page={data.page} pageSize={data.pageSize} total={data.filteredCount} shown={data.items.length} onPage={setPage} />
    </>}</Body>
  </>
}


// The offers the automatic send cannot take, with their prices and the bulk "Sorun Yok" (the Sorunlar window's link to them).
export function PriceStockProblemDialog({ connectionId, displayName, invalidOffers, onClose }: { connectionId: string; displayName: string; invalidOffers: number; onClose: () => void }) {
  return <RrModal crumb="API Sağlık"
    title={
    `Gönderilemeyen Teklifler: ${displayName} (${invalidOffers.toLocaleString('tr-TR')})`
  }
    size="xl"
    modalClass="md-modal"
    onClose={
    onClose
  }
    foot={
    <button type="button" className="rr-btn" onClick={onClose}>Kapat</button>
  }>
    <InvalidOffersTab connectionId={connectionId} />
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
  const title = `${kind === 'rateLimit' ? 'Hız Sınırı' : 'Hata Oranı'}: ${displayName} (son 24 saat)`
  return <RrModal crumb="API Sağlığı" title={title} size="xl" modalClass="md-modal" onClose={onClose} foot={<button type="button" className="rr-btn" onClick={onClose}>Kapat</button>}>
    <dl className="md-totals">
      <div><dt>Toplam deneme</dt><dd className="rr-num">{count(totals?.attempts)}</dd></div>
      <div><dt>Pazaryeri tarafı</dt><dd className="rr-num">{count(totals?.remoteSide)}</dd></div>
      <div><dt>Bizim taraf</dt><dd className="rr-num">{count(totals?.ourSide)}</dd></div>
      <div><dt>Kota sınırı</dt><dd className="rr-num">{count(totals?.rateLimited)}</dd></div>
    </dl>
    <p className="rr-lead md-lead">Oran = (pazaryeri tarafı + bizim taraf + kota sınırı) ÷ toplam deneme; iş akışı beklemesi orana katılmaz{
        totals?.workflowWait ? ` (${count(totals.workflowWait)} deneme)` : ''
      }. Pazaryeri tarafı: sunucu hatası, zaman aşımı, ağ. Bizim taraf: pazaryerinin reddettiği istekler.</p>
    <div className="md-filters"><label className="rr-fld"><small>Taraf</small><PanelSelect ariaLabel="Taraf" value={side} onChange={value => { setSide(value); setPage(1) }} width={260}
      options={[{ value: '', label: 'Tüm Başarısız Denemeler' }, ...(data?.classes ?? ['marketplace', 'ours', 'rateLimited', 'workflowOther']).map(value => ({ value, label: sideText(value) }))]} /></label></div>
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap"><table className="md-tbl"><thead><tr><th scope="col">Zaman</th><th scope="col">İş</th><th scope="col">Hata</th><th scope="col">Taraf</th><th scope="col" /></tr></thead><tbody>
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
