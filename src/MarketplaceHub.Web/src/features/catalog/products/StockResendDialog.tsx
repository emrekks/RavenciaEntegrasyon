// Ürünler › İşlemler / Toplu İşlemler › "Stoğu Pazaryerlerine Yeniden Gönder" (owner, 30 Nov 2026). Before anything is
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
  lastSentText, previewSummary, priceText, rideAlongTitle, rideAlongVariantsText, rowStateText, sendButtonText, sendableConnections, stockResendJobResult, stockResendOutcomeLines, stockResendRows,
  type StockResendJobResult, type StockResendPreview, type StockResendQueued
} from './stock-resend'
import './stock-resend.css'

export type StockResendNotice = { title: string; message: string; kind: 'success' | 'error' | 'info' | 'warning'; lines: string[] }

type Followed = { jobId: string; name: string; platformCode: string; lineCount: number; result: StockResendJobResult | null }

const pollMs = 5_000

export function StockResendDialog({ productIds, onClose, onDone }: { productIds: string[]; onClose: () => void; onDone: (notice: StockResendNotice) => void }) {
  // This opening of the window: pressing Gönder again with the same choices (a slow answer, a double click) replays the
  // same jobs; after a refusal (jobs still running) the next press is a new request.
  const windowId = useRef(newIdempotencyKey())
  const preview = useQuery({
    queryKey: queryKeys.stockResendPreview([...productIds].sort().join(',')),
    queryFn: ({ signal }) => hubApi<StockResendPreview>('/products/stock-resend/preview', { method: 'POST', body: JSON.stringify({ productIds }), signal }),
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
  const skippedPreview = data?.connections.filter(connection => !connection.eligible) ?? []
  const current = eligible.find(connection => connection.connectionId === tab) ?? eligible[0]
  const rows = current ? stockResendRows(current, zeroOnly) : []
  const settled = followed?.every(item => item.result?.settled) ?? false
  const needsConfirmation = Boolean(data?.requiresRideAlongAcknowledgement) && !rideAlongConfirmed
  const pricedTab = current?.platformCode === 'PTTAVM'
  const columns = pricedTab ? 7 : 5

  async function send() {
    if (!data || sending || needsConfirmation || !sendableConnections(data).length) return
    setSending(true)
    setSendError('')
    try {
      const body = JSON.stringify({ productIds, acknowledgeRideAlong: rideAlongConfirmed })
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
    onDone({ title: bad ? 'Stok Yeniden Gönderimi Tamamlanamadı' : partial ? 'Stok Yeniden Gönderimi Kısmen Uygulandı' : 'Stok Yeniden Gönderildi', message: lines.join(' '), kind: bad ? 'error' : partial ? 'warning' : 'success', lines })
  }, [followed, settled, onDone])

  const foot = followed
    ? <>
      <span className="rr-note" role="status">{settled ? 'Tüm pazaryerlerinin sonucu geldi.' : 'Sonuçlar bekleniyor; pencereyi kapatabilirsiniz, İşlem Takibi’nde sürer.'}</span>
      <button type="button" className="rr-btn rr-primary" onClick={onClose}>Kapat</button>
    </>
    : <>
      <span className="rr-note" role="status">{sendError || (needsConfirmation ? 'Seçmediğiniz kartların da gönderileceğini onaylayın.' : '')}</span>
      <button type="button" className="rr-btn" onClick={onClose} disabled={sending}>Vazgeç</button>
      <button type="button"
        className="rr-btn rr-primary"
        disabled={
        !data || sending || needsConfirmation || !sendableConnections(data).length
      }
        onClick={
        () => void send()
      }>
        {sending ? 'Gönderiliyor…' : data ? sendButtonText(data) : 'Stoğu Gönder'}
      </button>
    </>

  return <RrModal crumb="Ürünler" title="Stoğu Pazaryerlerine Yeniden Gönder" desc={data ? previewSummary(data) : 'Seçili modellerin varyantları okunuyor…'} size="xl" modalClass="srs-modal" locked={sending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Gönderilecek stok hesaplanıyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : data && !followed ? <>
      <div className="rr-callout rr-warn srs-warn"
        role="note">
        <RrIcon name="alert" />
        <span><b>{data.warning}</b> {data.priceNote} Rezerve stok ve güvenlik stoğu düşülerek gönderilir; hiçbir zaman eksi gitmez. Bir seferde en fazla {data.maxModels} model gönderilir.</span>
      </div>
      {
        skippedPreview.length > 0 && <div className="srs-skipped"
          aria-label="Atlanan pazaryerleri">
          {skippedPreview.map(connection => <span key={connection.connectionId} className="srs-skip"><RrLogo code={connection.platformCode} /><b>{connection.displayName}</b><small>{connection.skipReason}</small></span>)}
        </div>
      }
      {eligible.length === 0 ? <p className="srs-empty">Otomatik fiyat-stok yazması açık bir pazaryeri yok; gönderilecek bir şey bulunmadı.</p> : <>
        <div className="srs-bar">
          <div className="rr-seg"
            role="tablist"
            aria-label="Pazaryerleri">
            {
              eligible.map(connection => <button key={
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
        {current?.priceNote && <p className="srs-price" role="note"><RrIcon name="info" />{current.priceNote}</p>}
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
            {rows.length === 0 ? <tr><td colSpan={columns} className="srs-empty">{zeroOnly ? 'Stoğu 0 olan varyant yok.' : 'Varyant yok.'}</td></tr> : rows.map(row => <tr key={row.variantId} className={row.state === 'SEND' ? undefined : 'srs-off'}>
            <td><b className="rr-num">{row.sku}</b>{row.cardStatus === 'ARCHIVED' && <span className="srs-tag">Arşivli</span>}</td>
            <td className={`srs-num${row.available === 0 ? ' srs-zero-val' : ''}`}>{row.available.toLocaleString('tr-TR')}</td>
            <td className="srs-num">{row.quantity == null ? '—' : row.quantity.toLocaleString('tr-TR')}</td>
            <td className={row.lastSentAt ? undefined : 'srs-never'}>{lastSentText(row)}</td>
            {pricedTab && <><td className="srs-num">{priceText(row.salePrice)}</td><td className="srs-num">{priceText(row.lastSentSalePrice)}</td></>}
            <td title={row.reason ?? undefined}>{rowStateText(row)}{row.reason && row.state !== 'NOT_LINKED' && <small>{row.reason}</small>}</td>
          </tr>)}</tbody>
        </table></div>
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
