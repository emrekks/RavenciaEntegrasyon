// Ürünler › İşlemler / seçim çubuğu › Pazaryeri › "Stok ve Fiyatı Gönder" (owner, 30 Nov 2026; renamed with three
// choices 18 Dec 2026: "İster tek stok, ister fiyat, ister ikisi de"). The window asks what goes (Stok, Fiyat or Stok ve Fiyat;
// every opening starts on Stok) and where (the eligible marketplaces, all ticked; a closed one shown off with its reason).
// Before anything is sent it shows, per marketplace, what changes there: what the marketplace is last known to hold
// ("Pazaryerinde", the reading time written once above the table; "Bilinmiyor" when it was never read) against what goes from the panel, and why a
// variant does not go. A store that takes the price only with its stock says so in one line. Gönder queues one job per
// marketplace (POST /products/stock-resend, sendWindowRequest: a second press with the same choices answers with the same
// jobs, a press after a refusal is a new request); the window then follows the jobs and says per marketplace what was
// applied, refused or is still unknown.
import { useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { newIdempotencyKey, sendWindowRequest } from '../../../shared/idempotency'
import { queryKeys } from '../../../shared/api/query-keys'
import { useGrowingRows } from '../../../shared/growing-rows'
import { useMediaQuery } from '../../../shared/hooks/useMediaQuery'
import { useSubmitLock } from '../../../shared/hooks/useSubmitLock'
import { RrError, RrIcon, RrLoading, RrLogo, RrModal } from '../../../shared/ui/rr-components'
import {
  bigPriceChangeMessage, chosenConnections, connectionPairs, knownAtText, knownSourceText, pairStateText, previewAnswersChoice, previewSummary, priceChangeSummary, priceText, priceWithStockText,
  readingBasis, rideAlongTitle, rideAlongVariantsText, rowPriceChange, rowStockChange, rowVerdict, sendButtonText, sendChangeParts, sendSummary, serverBehindMessage, stockChangeSummary, stockResendJobResult,
  stockResendKind, stockResendModeLabel, stockResendModes, stockResendOutcomeLines, stockResendRows, stockText,
  type PairChange, type StockResendJobResult, type StockResendMode, type StockResendPreview, type StockResendQueued, type StockResendRow
} from './stock-resend'
import './stock-resend.css'
import { messageOf } from '../../../shared/message-of'

// settledJobIds: the jobs it tells (every one, once all settled), so the server does not tell them a second time.
export type StockResendNotice = { title: string; message: string; kind: 'success' | 'error' | 'info' | 'warning'; lines: string[]; settledJobIds: string[] }

type Followed = { jobId: string; name: string; platformCode: string; lineCount: number; result: StockResendJobResult | null }

const pollMs = 5_000

// "Pazaryerinde": the value alone; the reading time is written once above the table, and a value read at another time
// carries a small clock (its full time and source stay in the title). Never read: "Bilinmiyor", muted.
function KnownCell({ value, at, source, format, basis }: { value: number | null | undefined; at: string | null | undefined; source: string | null | undefined; format: (value: number) => string; basis: string | null }) {
  if (value == null) return <td className="srs-num srs-unknown" title={knownSourceText(null, null)}>Bilinmiyor</td>
  const other = !!at && knownAtText(at) !== basis
  return <td className="srs-num" title={knownSourceText(source, at)}><span className="srs-val">{other && <RrIcon name="clock" />}{format(value)}</span></td>
}

// "Gönderilecek": bold in the theme colour when it differs from the marketplace, muted when it is the same.
function SendCell({ row, change, format, title, extra }: { row: StockResendRow; change: PairChange; format: (value: number | null | undefined) => string; title?: string; extra?: ReactNode }) {
  const tone = change.kind === 'changed' ? 'srs-send-changed' : change.kind === 'same' ? 'srs-send-same' : undefined
  return <td className={tone ? `srs-num ${tone}` : 'srs-num'} title={title}>{row.state === 'SEND' ? format(change.next) : '—'}{extra}</td>
}

// What a marketplace tab says on hover: its row count, its own price note and the sentences of the general note that name it.
function tabTitle(count: string, own: string | null | undefined, note: string, name: string): string {
  const named = name ? note.split(/(?<=\.)\s+/u).filter(part => part.includes(name)) : []
  return [count, own, ...named].filter((part, index, all) => part && all.indexOf(part) === index).join('. ').replace(/\.\./gu, '.')
}

export function StockResendDialog({ productIds, onClose, onDone }: { productIds: string[]; onClose: () => void; onDone: (notice: StockResendNotice) => void }) {
  // This opening of the window: pressing Gönder again with the same choices (a slow answer, a double click) replays the
  // same jobs; after a refusal (jobs still running) the next press is a new request.
  const windowId = useRef(newIdempotencyKey())
  // Review of 15 Dec 2026: the window always opens on Stok. A price writes on live marketplaces, so it is chosen at every
  // opening and never remembered.
  const [mode, setMode] = useState<StockResendMode>('stock')
  // The marketplaces the owner unticked (every eligible one is ticked when the window opens).
  const [excluded, setExcluded] = useState<ReadonlySet<string>>(() => new Set())
  const preview = useQuery({
    queryKey: queryKeys.stockResendPreview(`${[...productIds].sort().join(',')}|${mode}`),
    queryFn: ({ signal }) => hubApi<StockResendPreview>('/products/stock-resend/preview', { method: 'POST', read: true, body: JSON.stringify({ productIds, kind: stockResendKind(mode), includePrice: mode !== 'stock' }), signal }),
    placeholderData: previous => previous,
    staleTime: 0,
    gcTime: 0,
    retry: false
  })
  const phone = useMediaQuery('(max-width: 760px)')
  const [tab, setTab] = useState<string | null>(null)
  const [changesOnly, setChangesOnly] = useState(false)
  const [zeroOnly, setZeroOnly] = useState(false)
  // The owner's tick that a PTT AVM product may carry the cards he did not select (the server refuses them without it).
  const [rideAlongConfirmed, setRideAlongConfirmed] = useState(false)
  const [sending, setSending] = useState(false)
  const [sendError, setSendError] = useState('')
  const [followed, setFollowed] = useState<Followed[] | null>(null)
  const [skipped, setSkipped] = useState<StockResendQueued['skipped']>([])
  const reported = useRef(false)
  // A second click before the first one's state is drawn starts nothing (a double click sent the request twice: the second,
  // under the same key, was answered "still running" and showed that as the window's error while the first went through).
  const sendLock = useSubmitLock()

  const data = preview.data
  const eligible = data?.connections.filter(connection => connection.eligible) ?? []
  const chosen = data ? chosenConnections(data, excluded) : []
  const current = eligible.find(connection => connection.connectionId === tab) ?? eligible.find(connection => !excluded.has(connection.connectionId)) ?? eligible[0]
  const pairs = current ? connectionPairs(current) : { stock: true, price: false }
  const both = pairs.stock && pairs.price
  const zeroStockOnly = zeroOnly && pairs.stock
  // Sorted once a choice, not at every tick: 33 models are 2.000 rows a marketplace.
  const rows = useMemo(() => current ? stockResendRows(current, { changesOnly, zeroOnly: zeroStockOnly }) : [], [current, changesOnly, zeroStockOnly])
  const settled = followed?.every(item => item.result?.settled) ?? false
  // The cards a PTT AVM product carries beyond the selection need the tick only while that marketplace is chosen.
  const needsConfirmation = chosen.some(connection => (connection.rideAlong?.length ?? 0) > 0) && !rideAlongConfirmed
  const toggle = (id: string) => setExcluded(previous => { const next = new Set(previous); if (next.has(id)) next.delete(id); else next.add(id); return next })
  // The answer in hand is the one for these choices, read by a server that knows them (previewAnswersChoice).
  const answered = !!data && !preview.isPlaceholderData && !preview.isFetching
  const understood = answered && previewAnswersChoice(data, mode, chosen.map(connection => connection.connectionId))
  const prices = understood && chosen.some(connection => connectionPairs(connection).price) ? priceChangeSummary(chosen) : null
  // The line above Gönder (owner, 16 and 18 Dec 2026): in how many rows the stock and the price actually change.
  const changes = understood ? sendChangeParts(stockChangeSummary(chosen), prices) : []
  const withStock = mode === 'price' && data ? priceWithStockText(chosen) : ''
  const columns = phone ? 2 : both ? 6 : 4
  const basis = useMemo(() => readingBasis(rows, { stock: pairs.stock, price: pairs.price }), [rows, pairs.stock, pairs.price])
  const table = useGrowingRows(rows, columns)

  async function send() {
    if (!data || sending || needsConfirmation || !chosen.length || !understood || !sendLock.take()) return
    setSending(true)
    setSendError('')
    try {
      // Exactly what the window shows: the choice and the ticked marketplaces (the server refuses one it cannot write).
      const body = JSON.stringify({ productIds, acknowledgeRideAlong: rideAlongConfirmed, kind: stockResendKind(mode), includePrice: mode !== 'stock', connectionIds: chosen.map(connection => connection.connectionId) })
      const queued = await sendWindowRequest('stock-resend', windowId.current, body, key => hubApi<ApiAnswer<'postProductsStockResend'>>('/products/stock-resend', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
      setSkipped(queued.skipped)
      setFollowed(queued.jobs.map(job => ({ jobId: job.jobId, name: job.displayName, platformCode: job.platformCode, lineCount: job.lineCount, result: null })))
    } catch (reason) {
      setSendError(messageOf(reason, 'Gönderim başlatılamadı.'))
    } finally {
      sendLock.release()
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
    const what = stockResendModeLabel(mode)
    onDone({ title: bad ? `${what} Gönderimi Tamamlanamadı` : partial ? `${what} Gönderimi Kısmen Uygulandı` : `${what} Pazaryerine Gönderildi`, message: lines.join(' '), kind: bad ? 'error' : partial ? 'warning' : 'success', lines,
      settledJobIds: followed.map(item => item.jobId) })
  }, [followed, settled, onDone, mode])

  // The plain line before Gönder: what goes where ("12 renk kartı, 96 varyant, Stok ve Fiyat, 6 pazaryeri").
  const footNote = data && !chosen.length && eligible.length ? 'En az bir pazaryeri seçin.' : data ? sendSummary(data, mode, chosen.length) : ''
  const marketText = (connection: StockResendPreview['connections'][number]) => {
    const parts = [`${connection.sendCount.toLocaleString('tr-TR')} satır`]
    if (mode !== 'stock') parts.push(`${connection.priceCount.toLocaleString('tr-TR')} fiyatlı`)
    if (mode === 'price' && connection.writesStock !== false) parts.push('stokla birlikte')
    return parts.join(', ')
  }
  const foot = followed
    ? <>
      <span className="rr-note" role="status">{settled ? 'Tüm pazaryerlerinin sonucu geldi.' : 'Sonuçlar bekleniyor; pencereyi kapatabilirsiniz, İşlem Takibi’nde sürer.'}</span>
      <button type="button" className="rr-btn rr-primary" onClick={onClose}>Kapat</button>
    </>
    : <>
      <span className="rr-note" role="status">{sendError || (answered && !understood ? serverBehindMessage : needsConfirmation ? 'Seçmediğiniz kartların da gönderileceğini onaylayın.' : footNote)}</span>
      <button type="button" className="rr-btn" onClick={onClose} disabled={sending}>Vazgeç</button>
      <button data-write type="button" className="rr-btn rr-primary" disabled={!data || sending || needsConfirmation || !chosen.length || !understood} onClick={() => void send()}>
        {sending ? 'Gönderiliyor…' : data ? sendButtonText(data, excluded, mode) : 'Gönder'}
      </button>
    </>

  // A row's Durum: one short badge (title: the pairs in full, or why the row does not go).
  const stateCell = (row: StockResendRow): ReactNode => {
    const verdict = rowVerdict(row, pairs)
    const details = verdict.kind === 'off'
      ? row.reason ?? ''
      : [pairs.stock && pairStateText(rowStockChange(row), value => value.toLocaleString('tr-TR')), pairs.price && pairStateText(rowPriceChange(row), priceText)]
        .filter(Boolean).map((text, index, all) => both && all.length > 1 ? `${index === 0 ? 'Stok' : 'Fiyat'}: ${text}` : text).join('; ')
    return <td title={details || undefined}>
      <span className={`srs-badge srs-badge-${verdict.kind}`}>{verdict.label}</span>
      {verdict.kind === 'off' && row.reason && row.state !== 'NOT_LINKED' && <small className="srs-why">{row.reason}</small>}
    </td>
  }
  const emptyText = changesOnly ? 'Değişecek satır yok.' : zeroOnly ? 'Stoğu 0 olan varyant yok.' : 'Varyant yok.'
  const rowClass = (row: StockResendRow) => row.state !== 'SEND' ? 'srs-off' : changed(row) ? 'srs-changed' : undefined
  const changed = (row: StockResendRow) => (pairs.stock && rowStockChange(row).kind === 'changed') || (pairs.price && rowPriceChange(row).kind === 'changed')
  const listPrice = (row: StockResendRow) => row.state === 'SEND' && row.salePrice != null && row.listPrice != null && row.listPrice !== row.salePrice ? priceText(row.listPrice) : undefined
  const head = phone
    ? <tr><th scope="col">Varyant</th><th scope="col">Durum</th></tr>
    : both
      ? <>
        <tr><th scope="col" rowSpan={2}>Varyant</th><th scope="colgroup" colSpan={2} className="srs-grp">Stok</th><th scope="colgroup" colSpan={2} className="srs-grp">Fiyat</th><th scope="col" rowSpan={2}>Durum</th></tr>
        <tr><th scope="col" className="srs-num">Pazaryerinde</th><th scope="col" className="srs-num">Gönderilecek</th><th scope="col" className="srs-num">Pazaryerinde</th><th scope="col" className="srs-num">Gönderilecek</th></tr>
      </>
      : <tr><th scope="col">Varyant</th><th scope="col" className="srs-num">Pazaryerinde</th><th scope="col" className="srs-num">Gönderilecek</th><th scope="col">Durum</th></tr>
  const valueCells = (row: StockResendRow) => {
    const list = listPrice(row)
    return <>
      {pairs.stock && <><KnownCell value={row.marketQuantity} at={row.marketQuantityAt} source={row.marketQuantitySource} format={stockText} basis={basis?.key ?? null} /><SendCell row={row} change={rowStockChange(row)} format={stockText} /></>}
      {pairs.price && <><KnownCell value={row.marketSalePrice} at={row.marketPriceAt} source={row.marketPriceSource} format={priceText} basis={basis?.key ?? null} />
        <SendCell row={row} change={rowPriceChange(row)} format={priceText} title={list ? `Liste fiyatı ${list}` : undefined} extra={list && <small className="srs-list">Liste {list}</small>} /></>}
    </>
  }

  return <RrModal crumb="Ürünler" title="Stok ve Fiyatı Gönder" desc={data ? previewSummary(data) : 'Seçili modellerin varyantları okunuyor…'} size="xl" modalClass="srs-modal" locked={sending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Gönderilecekler hesaplanıyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : data && !followed ? <>
      <section className="srs-choice" aria-labelledby="srs-what">
        <h3 id="srs-what">Ne Gönderilsin?</h3>
        <div className="rr-seg" role="radiogroup" aria-labelledby="srs-what">
          {stockResendModes.map(([value, label]) => <button key={value} type="button" role="radio" aria-checked={mode === value} className={mode === value ? 'rr-on' : undefined} onClick={() => setMode(value)}>{label}</button>)}
        </div>
        {withStock && <small className="srs-with-stock" role="note">{withStock}</small>}
      </section>
      <fieldset className="srs-choice srs-markets">
        <legend>Hangi Pazaryerleri?</legend>
        <div className="srs-tablist" role="tablist" aria-label="Pazaryerleri">
          {data.connections.map(connection => {
            const open = connection.eligible && connection.sendCount > 0
            const name = connection.displayName || 'Bağlantı'
            const off = !connection.eligible
            const selected = connection === current
            return <div key={connection.connectionId} role="presentation"
              className={`srs-tab${selected ? ' rr-on' : ''}${off || excluded.has(connection.connectionId) ? ' srs-tab-off' : ''}`}
              title={off ? connection.skipReason ?? 'Gönderilecek bağlı varyant yok.' : tabTitle(marketText(connection), connection.priceNote, data.priceNote, connection.displayName)}
            >
              <input type="checkbox" className="rr-cb" aria-label={`${name} gönderime dahil`} disabled={!open} checked={open && !excluded.has(connection.connectionId)} onChange={() => toggle(connection.connectionId)} />
              <button type="button" role="tab" aria-selected={selected} disabled={off} onClick={() => setTab(connection.connectionId)}>
                {connection.platformCode && <RrLogo code={connection.platformCode} />}
                <b>{name}</b>
                {off ? <small>Kapalı</small> : <span className="srs-count">{connection.sendCount}</span>}
              </button>
            </div>
          })}
        </div>
      </fieldset>
      {eligible.length === 0 ? <p className="srs-empty">Otomatik fiyat-stok yazması açık bir pazaryeri yok; gönderilecek bir şey bulunmadı.</p> : <>
        {current?.priceNote && current.priceNote !== data.priceNote && <p className="srs-price" role="note"><RrIcon name="info" />{current.priceNote}</p>}
        {current && (current.rideAlong?.length ?? 0) > 0 && <section className="rr-callout rr-warn srs-ride" aria-labelledby="srs-ride-title"><RrIcon name="alert" /><div>
          <b id="srs-ride-title">{rideAlongTitle(current.displayName)}</b>
          <ul>
            {current.rideAlong!.map(card => <li key={card.productId}>
              <span className="srs-ride-card">
                <b>{card.title}</b>
                {card.brandName && <span className={card.otherBrand ? 'srs-tag srs-tag-warn' : 'srs-tag'}>{card.otherBrand ? `Farklı marka: ${card.brandName}` : card.brandName}</span>}
                {!card.brandName && card.otherBrand && <span className="srs-tag srs-tag-warn">Farklı marka: markasız</span>}
                {card.cardStatus === 'ARCHIVED' && <span className="srs-tag">Arşivli</span>}
              </span>
              <small>{rideAlongVariantsText(card.variants)}</small>
            </li>)}
          </ul>
          <label className="srs-ack"><input type="checkbox" className="rr-cb" checked={rideAlongConfirmed} onChange={event => setRideAlongConfirmed(event.target.checked)} />Bu kartların da gönderilmesini onaylıyorum</label>
        </div></section>}
        <div className="srs-tools">
          <span className="srs-filters">
            <label className="srs-zero" title="Pazaryerindeki değeri gönderilecekten farklı ya da bilinmeyen satırlar">
              <input type="checkbox" className="rr-cb" checked={changesOnly} onChange={event => setChangesOnly(event.target.checked)} />Yalnız Değişecekler
            </label>
            {pairs.stock && <label className="srs-zero"><input type="checkbox" className="rr-cb" checked={zeroOnly} onChange={event => setZeroOnly(event.target.checked)} />Yalnız Stoğu 0 Olanlar</label>}
          </span>
          {!phone && basis && <span className="srs-basis" role="note">Pazaryerindeki değerler: {basis.text}</span>}
        </div>
        <div className="srs-tblwrap"><table className={both && !phone ? 'srs-tbl srs-two' : 'srs-tbl'}>
          <thead>{head}</thead>
          <tbody>{rows.length === 0 ? <tr><td colSpan={columns} className="srs-empty">{emptyText}</td></tr> : table.shown.map(row => <tr key={row.variantId} className={rowClass(row)}>
            <td className="srs-sku"><b className="rr-num">{row.sku}</b>{row.cardStatus === 'ARCHIVED' && <span className="srs-tag">Arşivli</span>}</td>
            {!phone && valueCells(row)}
            {stateCell(row)}
          </tr>)}{table.pending}</tbody>
        </table></div>
        {changes.length > 0 && <div className="srs-prices" role="note" aria-label="Değişiklik Özeti">
          <ul>{changes.map(part => <li key={part}>{part}</li>)}</ul>
          {prices?.big && <p className="rr-callout rr-warn"><RrIcon name="alert" /><b>{bigPriceChangeMessage}</b></p>}
        </div>}
      </>}
    </> : followed ? <section className="srs-result" aria-live="polite">
      <ul>
        {followed.map(item => <li key={item.jobId} className={`srs-r-${item.result?.state ?? 'running'}`}>
          <RrLogo code={item.platformCode} />
          <span><b>{item.name}</b><small>{item.result?.label ?? 'Sırada'}, {item.lineCount.toLocaleString('tr-TR')} satır</small></span>
          <span className="srs-figs">
            <span>Uygulandı <b className="rr-num">{item.result?.applied ?? 0}</b></span>
            <span>Reddedildi <b className="rr-num">{item.result?.rejected ?? 0}</b></span>
            <span>Belirsiz <b className="rr-num">{item.result?.unknown ?? 0}</b></span>
          </span>
          <a className="rr-btn rr-link" href={`/jobs?ara=${encodeURIComponent(item.jobId)}`}>İşlem Takibi’nde Aç</a>
        </li>)}
      </ul>
      {skipped.length > 0 && <div className="srs-skipped">{skipped.map(item => <span key={item.connectionId} className="srs-skip"><RrLogo code={item.platformCode} /><b>{item.displayName}</b><small>{item.reason}</small></span>)}</div>}
    </section> : null}
  </RrModal>
}
