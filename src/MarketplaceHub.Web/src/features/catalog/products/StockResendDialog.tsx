// Ürünler › İşlemler / seçim çubuğu › Pazaryeri › "Zorla Yeniden Gönder" (owner, 30 Nov 2026; choices 15 Dec 2026: "hem fiyat hem
// stok seçip gönderelim"). The window asks what goes (Stok, or Stok ve Fiyat: the price in force with it; every opening starts on Stok)
// and where (the eligible marketplaces, all ticked; a closed one shown off with its reason). Before anything is
// sent the window shows, per marketplace whose automatic price/stock writes are open, every variant of the selected
// models with the panel stock that will be written, what the marketplace last confirmed, and why a variant does not go;
// skipped marketplaces are named with their reason. Gönder queues one job per marketplace (POST /products/stock-resend,
// sendWindowRequest: a second press with the same choices answers with the same jobs, a press after a refusal is a new
// request); the window then follows the jobs and
// says per marketplace what was applied, refused or is still unknown.
import { useEffect, useRef, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { newIdempotencyKey, sendWindowRequest } from '../../../shared/idempotency'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrError, RrIcon, RrLoading, RrLogo, RrModal } from '../../../shared/ui/rr-components'
import {
  bigPriceChangeMessage, chosenConnections, lastSentText, listPriceText, previewAnswersChoice, previewSummary, priceChangeSummary, priceText, rideAlongTitle, rideAlongVariantsText,
  rowPriceChange, rowShowsListPrice, rowStateText, sendButtonText, sendChangeParts, sendSummary, serverBehindMessage, stockChangeSummary, stockResendJobResult, stockResendModes, stockResendOutcomeLines, stockResendRows,
  type StockResendJobResult, type StockResendMode, type StockResendPreview, type StockResendQueued
} from './stock-resend'
import './stock-resend.css'

export type StockResendNotice = { title: string; message: string; kind: 'success' | 'error' | 'info' | 'warning'; lines: string[] }

type Followed = { jobId: string; name: string; platformCode: string; lineCount: number; result: StockResendJobResult | null }

const pollMs = 5_000

export function StockResendDialog({ productIds, onClose, onDone }: { productIds: string[]; onClose: () => void; onDone: (notice: StockResendNotice) => void }) {
  // This opening of the window: pressing Gönder again with the same choices (a slow answer, a double click) replays the
  // same jobs; after a refusal (jobs still running) the next press is a new request.
  const windowId = useRef(newIdempotencyKey())
  // Review of 15 Dec 2026: the window always opens on Stok. "Stok ve Fiyat" writes prices on live marketplaces, so it is
  // chosen at every opening and never remembered.
  const [mode, setMode] = useState<StockResendMode>('stock')
  // The marketplaces the owner unticked (every eligible one is ticked when the window opens).
  const [excluded, setExcluded] = useState<ReadonlySet<string>>(() => new Set())
  const preview = useQuery({
    queryKey: queryKeys.stockResendPreview(`${[...productIds].sort().join(',')}|${mode}`),
    queryFn: ({ signal }) => hubApi<StockResendPreview>('/products/stock-resend/preview', { method: 'POST', body: JSON.stringify({ productIds, includePrice: mode === 'price' }), signal }),
    placeholderData: previous => previous,
    staleTime: 0,
    gcTime: 0,
    retry: false
  })
  const [tab, setTab] = useState<string | null>(null)
  const [zeroOnly, setZeroOnly] = useState(false)
  // The owner's tick that a PTT AVM product may carry the cards he did not select (the server refuses them without it).
  const [rideAlongConfirmed, setRideAlongConfirmed] = useState(false)
  const [sending, setSending] = useState(false)
  const [sendError, setSendError] = useState('')
  const [followed, setFollowed] = useState<Followed[] | null>(null)
  const [skipped, setSkipped] = useState<StockResendQueued['skipped']>([])
  const reported = useRef(false)

  const data = preview.data
  const eligible = data?.connections.filter(connection => connection.eligible) ?? []
  const chosen = data ? chosenConnections(data, excluded) : []
  const tabs = eligible.filter(connection => !excluded.has(connection.connectionId))
  const current = tabs.find(connection => connection.connectionId === tab) ?? tabs[0]
  const rows = current ? stockResendRows(current, zeroOnly) : []
  const settled = followed?.every(item => item.result?.settled) ?? false
  // The cards a PTT AVM product carries beyond the selection need the tick only while that marketplace is chosen.
  const needsConfirmation = chosen.some(connection => (connection.rideAlong?.length ?? 0) > 0) && !rideAlongConfirmed
  const pricedTab = current?.platformCode === 'PTTAVM' || mode === 'price'
  const toggle = (id: string) => setExcluded(previous => { const next = new Set(previous); if (next.has(id)) next.delete(id); else next.add(id); return next })
  const columns = pricedTab ? 7 : 5
  // A line that does not go is muted; one whose price differs from the last confirmed one is toned as a warning.
  const rowClass = (row: (typeof rows)[number]) => row.state !== 'SEND' ? 'srs-off' : pricedTab && rowPriceChange(row).kind === 'changed' ? 'srs-price-changed' : undefined
  // The answer in hand is the one for these choices, read by a server that knows them (previewAnswersChoice).
  const answered = !!data && !preview.isPlaceholderData && !preview.isFetching
  const understood = answered && previewAnswersChoice(data, mode, chosen.map(connection => connection.connectionId))
  const prices = mode === 'price' && understood ? priceChangeSummary(chosen) : null
  // The line above Gönder (owner, 16 Dec 2026): in how many rows the stock changes, then the price part on Stok ve Fiyat.
  const changes = understood ? sendChangeParts(stockChangeSummary(chosen), prices) : []

  async function send() {
    if (!data || sending || needsConfirmation || !chosen.length || !understood) return
    setSending(true)
    setSendError('')
    try {
      // Exactly what the window shows: the choice and the ticked marketplaces (the server refuses one it cannot write).
      const body = JSON.stringify({ productIds, acknowledgeRideAlong: rideAlongConfirmed, includePrice: mode === 'price', connectionIds: chosen.map(connection => connection.connectionId) })
      const queued = await sendWindowRequest('stock-resend', windowId.current, body, key => hubApi<ApiAnswer<'postProductsStockResend'>>('/products/stock-resend', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
      setSkipped(queued.skipped)
      setFollowed(queued.jobs.map(job => ({ jobId: job.jobId, name: job.displayName, platformCode: job.platformCode, lineCount: job.lineCount, result: null })))
    } catch (reason) {
      setSendError(reason instanceof Error ? reason.message : 'Gönderim başlatılamadı.')
    } finally {
      setSending(false)
    }
  }

  // Each job is read until it settles: its status and the send log's per-line answers (İşlem Takibi reads the same).
  useEffect(() => {
    if (!followed || settled) return
    let cancelled = false
    const read = async () => {
      const next = await Promise.all(followed.map(async item => {
        if (item.result?.settled) return item
        try {
          const [detail, summary] = await Promise.all([
            hubPoll<ApiAnswer<'getJobsById'>>(`/jobs/${item.jobId}`),
            hubPoll<ApiAnswer<'getJobsByIdChangesSummary'>>(`/jobs/${item.jobId}/changes/summary`)
          ])
          return { ...item, result: stockResendJobResult(detail.job.status, detail.job.lastErrorCode, detail.job.lastErrorSummary, summary.counts) }
        } catch {
          return item
        }
      }))
      if (!cancelled) setFollowed(next)
    }
    const timer = window.setTimeout(() => void read(), followed.some(item => item.result) ? pollMs : 1_000)
    return () => { cancelled = true; window.clearTimeout(timer) }
  }, [followed, settled])

  useEffect(() => {
    if (!followed || !settled || reported.current) return
    reported.current = true
    const results = followed.map(item => ({ name: item.name, result: item.result! }))
    const bad = results.some(item => item.result.state === 'failed')
    const partial = results.some(item => item.result.state !== 'done')
    const lines = stockResendOutcomeLines(results)
    const what = mode === 'price' ? 'Stok ve Fiyat' : 'Stok'
    onDone({ title: bad ? `${what} Gönderimi Tamamlanamadı` : partial ? `${what} Gönderimi Kısmen Uygulandı` : `${what} Pazaryerine Gönderildi`, message: lines.join(' '), kind: bad ? 'error' : partial ? 'warning' : 'success', lines })
  }, [followed, settled, onDone, mode])

  // The plain line before Gönder: what goes where ("12 ürün · 96 varyant · Stok ve Fiyat · 6 pazaryeri").
  const footNote = data && !chosen.length && eligible.length ? 'En az bir pazaryeri seçin.' : data ? sendSummary(data, mode, chosen.length) : ''
  const marketText = (connection: StockResendPreview['connections'][number]) =>
    `${connection.sendCount.toLocaleString('tr-TR')} satır${mode === 'price' ? `, ${connection.priceCount.toLocaleString('tr-TR')} fiyatlı` : ''}`
  const foot = followed
    ? <>
      <span className="rr-note" role="status">{settled ? 'Tüm pazaryerlerinin sonucu geldi.' : 'Sonuçlar bekleniyor; pencereyi kapatabilirsiniz, İşlem Takibi’nde sürer.'}</span>
      <button type="button" className="rr-btn rr-primary" onClick={onClose}>Kapat</button>
    </>
    : <>
      <span className="rr-note" role="status">{sendError || (answered && !understood ? serverBehindMessage : needsConfirmation ? 'Seçmediğiniz kartların da gönderileceğini onaylayın.' : footNote)}</span>
      <button type="button" className="rr-btn" onClick={onClose} disabled={sending}>Vazgeç</button>
      <button type="button"
        className="rr-btn rr-primary"
        disabled={
        !data || sending || needsConfirmation || !chosen.length || !understood
      }
        onClick={
        () => void send()
      }>
        {sending ? 'Gönderiliyor…' : data ? sendButtonText(data, excluded, mode) : 'Gönder'}
      </button>
    </>

  return <RrModal crumb="Ürünler" title="Zorla Yeniden Gönder" desc={data ? previewSummary(data) : 'Seçili modellerin varyantları okunuyor…'} size="xl" modalClass="srs-modal" locked={sending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Gönderilecek stok hesaplanıyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : data && !followed ? <>
      <div className="rr-callout rr-warn srs-warn"
        role="note">
        <RrIcon name="alert" />
        <span><b>{data.warning}</b> {data.priceNote} Rezerve stok ve güvenlik stoğu düşülerek gönderilir; hiçbir zaman eksi gitmez. Bir seferde en fazla {data.maxModels} model gönderilir.</span>
      </div>
      <section className="srs-choice" aria-labelledby="srs-what">
        <h3 id="srs-what">Ne Gönderilsin?</h3>
        <div className="rr-seg" role="radiogroup" aria-labelledby="srs-what">
          {stockResendModes.map(([value, label]) => <button key={value} type="button" role="radio" aria-checked={mode === value} className={mode === value ? 'rr-on' : undefined} onClick={() => setMode(value)}>{label}</button>)}
        </div>
        <small>Yalnız fiyat gönderilemez: n11, Pazarama ve PttAVM fiyatı stokla birlikte alır.</small>
      </section>
      <fieldset className="srs-choice srs-markets">
        <legend>Hangi Pazaryerleri?</legend>
        {data.connections.map(connection => {
          const open = connection.eligible && connection.sendCount > 0
          return <label key={connection.connectionId} className={open ? 'srs-market' : 'srs-market srs-market-off'} title={connection.skipReason ?? undefined}>
            <input type="checkbox" className="rr-cb" disabled={!open} checked={open && !excluded.has(connection.connectionId)} onChange={() => toggle(connection.connectionId)} />
            {connection.platformCode && <RrLogo code={connection.platformCode} />}
            <span><b>{connection.displayName || 'Bağlantı'}</b><small>{open ? marketText(connection) : connection.skipReason ?? 'Gönderilecek bağlı varyant yok.'}</small></span>
          </label>
        })}
      </fieldset>
      {eligible.length === 0 ? <p className="srs-empty">Otomatik fiyat-stok yazması açık bir pazaryeri yok; gönderilecek bir şey bulunmadı.</p> : <>
        <div className="srs-bar">
          <div className="rr-seg"
            role="tablist"
            aria-label="Pazaryerleri">
            {
              tabs.map(connection => <button key={
                connection.connectionId
              }
                type="button"
                role="tab"
                aria-selected={
                connection === current
              }
                className={
                connection === current ? 'rr-on' : undefined
              }
                onClick={
                () => setTab(connection.connectionId)
              }>
                <RrLogo code={connection.platformCode} />
                {connection.displayName}
                <span className="srs-count">{connection.sendCount}</span>
              </button>)
            }
          </div>
          <label className="srs-zero"><input type="checkbox" className="rr-cb" checked={zeroOnly} onChange={event => setZeroOnly(event.target.checked)} />Yalnız Stoğu 0 Olanlar</label>
        </div>
        {current?.priceNote && current.priceNote !== data.priceNote && <p className="srs-price" role="note"><RrIcon name="info" />{current.priceNote}</p>}
        {current && (current.rideAlong?.length ?? 0) > 0 && <section className="rr-callout rr-warn srs-ride" aria-labelledby="srs-ride-title"><RrIcon name="alert" /><div>
          <b id="srs-ride-title">{rideAlongTitle(current.displayName)}</b>
          <ul>
            {
              current.rideAlong!.map(card => <li key={
                card.productId
              }>
                <span className="srs-ride-card">
                  <b>{card.title}</b>
                  {card.brandName && <span className={card.otherBrand ? 'srs-tag srs-tag-warn' : 'srs-tag'}>{card.otherBrand ? `Farklı marka: ${card.brandName}` : card.brandName}</span>}
                  {!card.brandName && card.otherBrand && <span className="srs-tag srs-tag-warn">Farklı marka: markasız</span>}
                  {card.cardStatus === 'ARCHIVED' && <span className="srs-tag">Arşivli</span>}
                </span>
                <small>{rideAlongVariantsText(card.variants)}</small>
              </li>)
            }
          </ul>
          <label className="srs-ack"><input type="checkbox" className="rr-cb" checked={rideAlongConfirmed} onChange={event => setRideAlongConfirmed(event.target.checked)} />Bu kartların da gönderilmesini onaylıyorum</label>
        </div></section>}
        <div className="srs-tblwrap"><table className="srs-tbl">
          <thead>
            <tr>
              <th scope="col">Varyant Kodu</th>
              <th scope="col" className="srs-num">Panelde Kullanılabilir</th>
              <th scope="col" className="srs-num">Gönderilecek</th>
              <th scope="col">Son Gönderilen</th>
              {pricedTab && <><th scope="col" className="srs-num">Gönderilecek Fiyat</th><th scope="col" className="srs-num">Son Gönderilen Fiyat</th></>}
              <th scope="col">Durum</th>
            </tr>
          </thead>
          <tbody>
            {rows.length === 0 ? <tr><td colSpan={columns} className="srs-empty">{zeroOnly ? 'Stoğu 0 olan varyant yok.' : 'Varyant yok.'}</td></tr> : rows.map(row => <tr key={row.variantId} className={rowClass(row)}>
            <td><b className="rr-num">{row.sku}</b>{row.cardStatus === 'ARCHIVED' && <span className="srs-tag">Arşivli</span>}</td>
            <td className={`srs-num${row.available === 0 ? ' srs-zero-val' : ''}`}>{row.available.toLocaleString('tr-TR')}</td>
            <td className="srs-num">{row.quantity == null ? '—' : row.quantity.toLocaleString('tr-TR')}</td>
            <td className={row.lastSentAt ? undefined : 'srs-never'}>{lastSentText(row)}</td>
            {pricedTab && <>
              <td className="srs-num">{priceText(row.salePrice)}{rowShowsListPrice(row) && <small>{listPriceText(row.listPrice)}</small>}</td>
              <td className="srs-num">{priceText(row.lastSentSalePrice)}{rowShowsListPrice(row) && <small>{listPriceText(row.lastSentListPrice)}</small>}</td>
            </>}
            <td title={row.reason ?? row.priceNote ?? undefined}>{rowStateText(row)}{row.reason && row.state !== 'NOT_LINKED' && <small>{row.reason}</small>}{mode === 'price' && row.priceNote && <small>{row.priceNote}</small>}</td>
          </tr>)}</tbody>
        </table></div>
        {changes.length > 0 && <div className="srs-prices" role="note" aria-label="Değişiklik Özeti">
          <ul>{changes.map(part => <li key={part}>{part}</li>)}</ul>
          {prices?.big &&<p className="rr-callout rr-warn"><RrIcon name="alert" /><b>{bigPriceChangeMessage}</b></p>}
        </div>}
      </>}
    </> : followed ? <section className="srs-result" aria-live="polite">
      <ul>
        {
          followed.map(item => <li key={
            item.jobId
          }
            className={
            `srs-r-${item.result?.state ?? 'running'}`
          }>
            <RrLogo code={item.platformCode} />
            <span><b>{item.name}</b><small>{item.result?.label ?? 'Sırada'} · {item.lineCount.toLocaleString('tr-TR')} satır</small></span>
            <span className="srs-figs">
              <span>Uygulandı <b className="rr-num">{item.result?.applied ?? 0}</b></span>
              <span>Reddedildi <b className="rr-num">{item.result?.rejected ?? 0}</b></span>
              <span>Belirsiz <b className="rr-num">{item.result?.unknown ?? 0}</b></span>
            </span>
            <a className="rr-btn rr-link" href={`/jobs?ara=${encodeURIComponent(item.jobId)}`}>İşlem Takibi’nde Aç</a>
          </li>)
        }
      </ul>
      {skipped.length > 0 && <div className="srs-skipped">{skipped.map(item => <span key={item.connectionId} className="srs-skip"><RrLogo code={item.platformCode} /><b>{item.displayName}</b><small>{item.reason}</small></span>)}</div>}
    </section> : null}
  </RrModal>
}
