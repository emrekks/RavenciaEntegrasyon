// Entegrasyonlar › bağlantı › Veri Eşitleme › Uzlaştırma Akışları, under its flow row › "Tam Stok ve Fiyat Uzlaştırma" (owner, 30 Nov 2026; stock and price
// together and daily by default since 2 Dec 2026): the connection's schedule (the same stored schedule as its flow row on
// Veri Eşitleme), the run's progress with Durdur / Devam Et / Çalışmayı Bitir, and Başlat, which first shows the server's
// summary of what would be sent, prices included, and its Excel list, and sends nothing until the confirm button that
// names the numbers. Devam Et shows the same summary for what is left.
import { useEffect, useRef, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, hubFile, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { TitleHint } from '../../../shared/components'
import { newIdempotencyKey, sendWindowRequest } from '../../../shared/idempotency'
import { RrError, RrIcon, RrLoading, RrModal } from '../../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../../elevated-role'
import {
  frequencyOptions, fullStockStartLabel, fullStockTitle, paceText, priceFigures, priceSentence, resumeText, endText, runFigures, runPercent, runStatusText, scheduleText, summaryFigures, weekdayOptions,
  type FullStockSummary,
  type FullStockOverview, type FullStockPreview
} from './full-stock-reconcile'
import './full-stock-reconcile.css'

function saveBlob(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url; anchor.download = fileName
  document.body.append(anchor); anchor.click(); anchor.remove()
  window.setTimeout(() => URL.revokeObjectURL(url), 10_000)
}

export function FullStockReconcilePanel({ connectionId, onOpenWrites }: { connectionId: string; onOpenWrites?: () => void }) {
  const lacksRole = useLacksElevatedRole()
  if (lacksRole) return <section className="panel fsr-panel"><h2>{fullStockTitle}</h2><p className="fsr-muted">Tam stok ve fiyat uzlaştırması yalnız hesap sahibi ve yöneticiler içindir.</p></section>
  return <FullStockReconcileBody connectionId={connectionId} onOpenWrites={onOpenWrites} />
}

function FullStockReconcileBody({ connectionId, onOpenWrites }: { connectionId: string; onOpenWrites?: () => void }) {
  const client = useQueryClient()
  const overview = useQuery({
    queryKey: queryKeys.fullStockReconcile(connectionId),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getConnectionsFullStockReconcile'>>(`/connections/full-stock-reconcile?connectionId=${connectionId}`, { signal }),
    refetchInterval: query => query.state.data?.[0]?.run?.status === 'RUNNING' ? 15_000 : false
  })
  const [confirmOpen, setConfirmOpen] = useState(false)
  const [error, setError] = useState('')
  const item = overview.data?.[0]
  const refresh = () => client.invalidateQueries({ queryKey: queryKeys.fullStockReconcile(connectionId) })
  const act = useMutation({
    mutationFn: ({ path }: { path: string }) => hubApi<ApiAnswer<'postConnectionsFullStockReconcileRunsByRunIdStop'>>(path, { method: 'POST', body: '{}' }),
    onSuccess: () => { setError(''); void refresh() },
    onError: reason => setError(reason instanceof Error ? reason.message : 'İşlem yapılamadı.')
  })
  if (overview.isLoading) return <section className="panel fsr-panel"><RrLoading text="Tam stok ve fiyat uzlaştırması okunuyor…" /></section>
  if (overview.isError || !item) return <section className="panel fsr-panel"><RrError error={overview.error} onRetry={() => void overview.refetch()} /></section>
  const run = item.run
  const open = run?.status === 'RUNNING' || run?.status === 'PAUSED'
  return <section className="panel fsr-panel" aria-labelledby={`fsr-title-${connectionId}`}>
    <div className="fsr-head">
      <div><h2 id={`fsr-title-${connectionId}`}>{fullStockTitle}<TitleHint label={fullStockTitle}>Paneldeki stoğu ve geçerli fiyatı, kaldığı yere bakmadan bu mağazadaki bütün bağlı tekliflere yeniden yazar; her satır otomatik gönderimin oluşturduğu satırın aynısıdır. Önce stoğu 0 olanlar gider.{item.platformCode === 'PTTAVM' ? ' PttAVM’ye fiyat stokla birlikte, ürün düzeyinde ve varyant farklarıyla yazılır.' : ''} Partiler normal gönderimle aynı yoldan gider; sonraki parti öncekinin sonucu kaydedilince, sipariş okuması ve kota beklenerek başlar.</TitleHint></h2><p className="fsr-muted">{scheduleText(item.schedule, item.automaticWritesOpen)}</p></div>
      <button type="button" className="fsr-start" disabled={open || !item.automaticWritesOpen} title={!item.automaticWritesOpen ? 'Otomatik fiyat-stok yazması kapalı; önce açın.' : open ? 'Süren bir uzlaştırma var.' : undefined} onClick={() => setConfirmOpen(true)}>{fullStockStartLabel}</button>
    </div>
    {!item.automaticWritesOpen && <p className="fsr-note" role="note"><RrIcon name="info" />Otomatik fiyat-stok yazması kapalıyken uzlaştırma başlamaz.{onOpenWrites && <button type="button" className="secondary fsr-linkbtn" onClick={onOpenWrites}>Pazaryerine Yazma</button>}</p>}
    {run && <RunBlock run={run} busy={act.isPending} onCancel={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/stop` })} onResume={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/resume` })} onEnd={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/end` })} onSent={() => void refresh()} />}
    {error && <p className="fsr-error" role="alert">{error}</p>}
    <ScheduleForm connectionId={connectionId} schedule={item.schedule} onSaved={() => void refresh()} />
    {confirmOpen && <ConfirmDialog connectionId={connectionId} onClose={() => setConfirmOpen(false)} onStarted={() => { setConfirmOpen(false); void refresh() }} />}
  </section>
}

function PriceBlock({ summary }: { summary: FullStockSummary }) {
  const sentence = priceSentence(summary)
  return <section className="fsr-prices" aria-label="Fiyat değişiklikleri"><h3>Fiyat</h3>{sentence && <p className="fsr-resume">{sentence}</p>}<p className="fsr-muted">Değişiklikler, pazaryerinin aynı kod için son onayladığı fiyata göre sayılır; onaylı fiyatı olmayan teklifin fiyatı ilk kez gönderilecek sayılır.</p><dl className="fsr-summary">{priceFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl></section>
}

// Devam Et's summary: what the remaining units send now, prices included, read from the server when the window opens.
function ResumeSummary({ runId }: { runId: string }) {
  const preview = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(runId), 'resume'],
    queryFn: ({ signal }) => hubApi<FullStockPreview>(`/connections/full-stock-reconcile/runs/${runId}/resume-preview`, { signal }),
    staleTime: 0, gcTime: 0, retry: false
  })
  const summary = preview.data?.connections[0]
  if (preview.isLoading) return <RrLoading text="Kalan teklifler hesaplanıyor…" />
  if (preview.isError || !summary) return <RrError error={preview.error} onRetry={() => void preview.refetch()} />
  return <><dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl><PriceBlock summary={summary} /><p className="fsr-muted">{summary.priceNote}</p><p className="fsr-resume"><b>{preview.data!.confirmText}</b></p></>
}

// Eksikleri Gönder (review of 2 Dec 2026): the server's summary of the missing offers first, as Başlat shows its own; of a
// scheduled run with prices, its held prices stay held unless the owner ticks them here.
function MissingDialog({ runId, onClose, onSent }: { runId: string; onClose: () => void; onSent: () => void }) {
  const [sendHeld, setSendHeld] = useState(false)
  const [error, setError] = useState('')
  const preview = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(runId), 'missing'],
    queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsFullStockReconcileRunsByRunIdMissingPreview'>>(`/connections/full-stock-reconcile/runs/${runId}/missing-preview`, { signal }),
    staleTime: 0, gcTime: 0, retry: false
  })
  const send = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postConnectionsFullStockReconcileRunsByRunIdSendMissing'>>(`/connections/full-stock-reconcile/runs/${runId}/send-missing`, { method: 'POST', body: JSON.stringify({ sendHeldPrices: sendHeld }) }),
    onSuccess: onSent,
    onError: reason => setError(reason instanceof Error ? reason.message : 'Gönderilemedi.')
  })
  const data = preview.data
  const summary = data?.preview.connections[0]
  const foot = <><span className="rr-note" role="status">{error}</span><button type="button" className="rr-btn" onClick={onClose} disabled={send.isPending}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={!summary || summary.toSend === 0 || send.isPending} onClick={() => send.mutate()}>{send.isPending ? 'Başlatılıyor…' : data?.preview.confirmText ?? 'Gönder'}</button></>
  return <RrModal crumb={fullStockTitle} title="Eksikleri Gönder" size="lg" modalClass="fsr-modal" locked={send.isPending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Eksik teklifler hesaplanıyor…" /> : preview.isError || !summary ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : <>
      <div className="rr-callout rr-warn" role="note"><RrIcon name="alert" /><span><b>{data!.preview.warning}</b> {data!.priceMode === 'STOCK' ? 'Bu çalışma yalnız stok gönderir.' : summary.priceNote}</span></div>
      <dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
      {data!.priceMode !== 'STOCK' && <PriceBlock summary={summary} />}
      {(data!.previouslyRefused ?? 0) > 0 && <section className="fsr-excluded" aria-label="Daha önce reddedilenler"><h3>{data!.previouslyRefused.toLocaleString('tr-TR')} teklif daha önce reddedildi, yeniden gönderilecek</h3><ul>{(data!.refusals ?? []).map(item => <li key={item.reason}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.reason}</span></li>)}</ul></section>}
      {data!.heldPrices > 0 && <label className="fsr-held"><input type="checkbox" checked={sendHeld} onChange={event => setSendHeld(event.target.checked)} /><span>{data!.heldPrices.toLocaleString('tr-TR')} teklifin zamanlanmış çalışmada bekletilen fiyatını da gönder; işaretlemezseniz yalnız stokları gider.</span></label>}
    </>}
  </RrModal>
}

function RunBlock({ run, busy, onCancel, onResume, onEnd, onSent }: { run: NonNullable<FullStockOverview['run']>; busy: boolean; onCancel: () => void; onResume: () => void; onEnd: () => void; onSent: () => void }) {
  // Devam Et shows what is left before anything continues (a paused run never continues by itself). A running run has
  // Durdur; a paused one Devam Et or Çalışmayı Bitir, which ends it for good (scan of 1 Dec 2026, O-6).
  const [confirmResume, setConfirmResume] = useState(false)
  const [confirmEnd, setConfirmEnd] = useState(false)
  const [missingOpen, setMissingOpen] = useState(false)
  const percent = runPercent(run)
  return <div className={`fsr-run fsr-run-${run.status.toLowerCase()}`}>
    <div className="fsr-run-head"><b>{runStatusText(run)}</b><span className="fsr-muted">{run.zero.toLocaleString('tr-TR')} teklif {run.status === 'RUNNING' || run.status === 'PAUSED' ? '0 yazılıyor' : 'için 0 planlandı'} · {run.neverSent.toLocaleString('tr-TR')} teklif daha önce hiç gönderilmemişti</span>
      <span className="fsr-run-actions">{run.status === 'PAUSED' && <button type="button" className="secondary" disabled={busy} onClick={() => setConfirmResume(true)}>Devam Et</button>}{run.status === 'PAUSED' && <button type="button" className="secondary danger" disabled={busy} onClick={() => setConfirmEnd(true)}>Çalışmayı Bitir</button>}{run.status === 'RUNNING' && <button type="button" className="secondary danger" disabled={busy} onClick={onCancel}>Durdur</button>}{(run.status === 'INCOMPLETE' || run.status === 'COMPLETED' && run.missing > 0) && <button type="button" className="secondary" disabled={busy} onClick={() => setMissingOpen(true)}>Eksikleri Gönder</button>}</span></div>
    <span className="fsr-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-label="Tam stok ve fiyat uzlaştırması ilerlemesi"><i style={{ width: `${percent}%` }} /></span>
    <dl className="fsr-figs">{runFigures(run).map(figure => <div key={figure.label}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
    {run.pauseReason && <p className="fsr-note" role="note"><RrIcon name="alert" />{run.pauseReason}</p>}
    {run.paceHalved && <p className="fsr-note" role="note"><RrIcon name="info" />Pazaryeri istek sınırı yanıtı verdi; bu çalışmanın hızı yarıya indirildi.</p>}
    {run.priceMode === 'STOCK' && (run.status === 'RUNNING' || run.status === 'PAUSED') && <p className="fsr-muted">Bu çalışma yalnız stok gönderir; başlatıldığı biçimde biter.</p>}
    {(run.priceHeld ?? 0) > 0 && <p className="fsr-muted">{run.priceHeldReason === 'PRICE_GUARD' ? 'Fiyat değişikliği beklenenden fazla olduğu için bu çalışma stokları gönderdi, fiyatları bekletti.' : `${run.priceHeld.toLocaleString('tr-TR')} teklifin fiyatı ilk gönderim için onayınızı bekliyor; stokları gönderildi.`}</p>}
    {(run.status === 'INCOMPLETE' || run.status === 'COMPLETED' && run.missing > 0) && <p className="fsr-note" role="note"><RrIcon name="alert" />{`${run.missing.toLocaleString('tr-TR')} teklif başarıyla gönderilemedi; Eksikleri Gönder yalnız hâlâ eksik olanları gönderir.`}</p>}
    {run.status === 'CANCELLED' && <p className="fsr-muted">{Math.max(0, run.planned - run.processed).toLocaleString('tr-TR')} teklif gönderilmeden kaldı; göndermek için yeni bir uzlaştırma başlatın.</p>}
    {confirmResume && <RrModal crumb={fullStockTitle} title="Uzlaştırmayı Sürdür" size="lg" modalClass="fsr-modal" onClose={() => setConfirmResume(false)} foot={<><button type="button" className="rr-btn" onClick={() => setConfirmResume(false)}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={busy} onClick={() => { setConfirmResume(false); onResume() }}>Devam Et</button></>}><p className="fsr-resume">{resumeText(run)}</p><ResumeSummary runId={run.id} /></RrModal>}
    {missingOpen && <MissingDialog runId={run.id} onClose={() => setMissingOpen(false)} onSent={() => { setMissingOpen(false); onSent() }} />}
    {confirmEnd && <RrModal crumb={fullStockTitle} title="Çalışmayı Bitir" size="sm" onClose={() => setConfirmEnd(false)} foot={<><button type="button" className="rr-btn" onClick={() => setConfirmEnd(false)}>Vazgeç</button><button type="button" className="rr-btn rr-danger" disabled={busy} onClick={() => { setConfirmEnd(false); onEnd() }}>Çalışmayı Bitir</button></>}><p className="fsr-resume">{endText(run)}</p></RrModal>}
    <p className="fsr-muted">Satır satır sonuçlar: <a className="fsr-link" href="/jobs">İşlem Takibi</a> › Loglar › Fiyat-Stok Gönderimleri, tetikleyici “Tam Uzlaştırma”.</p>
  </div>
}

function ScheduleForm({ connectionId, schedule, onSaved }: { connectionId: string; schedule: FullStockOverview['schedule']; onSaved: () => void }) {
  const [frequency, setFrequency] = useState(schedule.frequency)
  const [hour, setHour] = useState(schedule.hour)
  const [minute, setMinute] = useState(schedule.minute ?? 0)
  const [day, setDay] = useState(schedule.dayOfWeek)
  useEffect(() => { setFrequency(schedule.frequency); setHour(schedule.hour); setMinute(schedule.minute ?? 0); setDay(schedule.dayOfWeek) }, [schedule.frequency, schedule.hour, schedule.minute, schedule.dayOfWeek])
  const save = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'putConnectionsByConnectionIdFullStockReconcileSchedule'>>(`/connections/${connectionId}/full-stock-reconcile/schedule`, { method: 'PUT', body: JSON.stringify({ frequency, hour, minute, dayOfWeek: day }) }),
    onSuccess: onSaved
  })
  const minutes = [...new Set([...Array.from({ length: 12 }, (_, value) => value * 5), schedule.minute ?? 0])].sort((a, b) => a - b)
  const changed = frequency !== schedule.frequency || hour !== schedule.hour || minute !== (schedule.minute ?? 0) || day !== schedule.dayOfWeek
  return <form className="fsr-schedule" onSubmit={event => { event.preventDefault(); save.mutate() }}>
    <label><span>Zamanlama</span><select value={frequency} onChange={event => setFrequency(event.target.value)}>{frequencyOptions.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}</select></label>
    {frequency === 'WEEKLY' && <label><span>Gün</span><select value={day} onChange={event => setDay(Number(event.target.value))}>{weekdayOptions.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}</select></label>}
    {frequency !== 'OFF' && <label><span>Saat</span><select value={hour} onChange={event => setHour(Number(event.target.value))}>{Array.from({ length: 24 }, (_, value) => <option key={value} value={value}>{String(value).padStart(2, '0')}</option>)}</select></label>}
    {frequency !== 'OFF' && <label><span>Dakika</span><select value={minute} onChange={event => setMinute(Number(event.target.value))}>{minutes.map(value => <option key={value} value={value}>{String(value).padStart(2, '0')}</option>)}</select></label>}
    <button type="submit" className="secondary" disabled={!changed || save.isPending}>{save.isPending ? 'Kaydediliyor…' : 'Kaydet'}</button>
    {save.isError && <small role="alert" className="fsr-error">{save.error instanceof Error ? save.error.message : 'Kaydedilemedi.'}</small>}
  </form>
}

function ConfirmDialog({ connectionId, onClose, onStarted }: { connectionId: string; onClose: () => void; onStarted: () => void }) {
  // This opening of the window; a press after a refusal is a new request (sendWindowRequest).
  const windowId = useRef(newIdempotencyKey())
  const [exporting, setExporting] = useState(false)
  const [error, setError] = useState('')
  const preview = useQuery({
    queryKey: queryKeys.fullStockReconcilePreview(connectionId),
    queryFn: ({ signal }) => hubApi<FullStockPreview>('/connections/full-stock-reconcile/preview', { method: 'POST', body: JSON.stringify({ connectionIds: [connectionId] }), signal }),
    staleTime: 0, gcTime: 0, retry: false
  })
  const start = useMutation({
    mutationFn: () => {
      const body = JSON.stringify({ connectionIds: [connectionId] })
      return sendWindowRequest('full-stock-reconcile', windowId.current, body, key => hubApi<ApiAnswer<'postConnectionsFullStockReconcileRuns'>>('/connections/full-stock-reconcile/runs', { method: 'POST', headers: { 'Idempotency-Key': key }, body }))
    },
    onSuccess: onStarted,
    onError: reason => setError(reason instanceof Error ? reason.message : 'Başlatılamadı.')
  })
  async function exportList() {
    setExporting(true); setError('')
    try {
      const file = await hubFile(`/connections/full-stock-reconcile/preview.xlsx?connectionIds=${connectionId}`)
      saveBlob(file.blob, file.fileName ?? 'tam-stok-fiyat-uzlastirma.xlsx')
    } catch (reason) {
      setError(reason instanceof ApiRequestError || reason instanceof Error ? reason.message : 'Liste indirilemedi.')
    } finally { setExporting(false) }
  }
  const data = preview.data
  const summary = data?.connections[0]
  const canStart = Boolean(summary?.eligible && !summary.activeRunId && summary.toSend > 0)
  const foot = <><span className="rr-note" role="status">{error}</span><button type="button" className="rr-btn" onClick={onClose} disabled={start.isPending}>Vazgeç</button><button type="button" className="rr-btn" onClick={() => void exportList()} disabled={!canStart || exporting}><RrIcon name="download" />{exporting ? 'Hazırlanıyor…' : 'Excel’e Aktar'}</button><button type="button" className="rr-btn rr-primary" disabled={!canStart || start.isPending} onClick={() => start.mutate()}>{start.isPending ? 'Başlatılıyor…' : data?.confirmText ?? 'Gönder'}</button></>
  return <RrModal crumb="Veri Eşitleme" title={fullStockStartLabel} desc={summary ? `${summary.displayName} · ${paceText(summary)}` : 'Gönderilecek stok ve fiyat hesaplanıyor…'} size="lg" modalClass="fsr-modal" locked={start.isPending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Gönderilecek stok ve fiyat hesaplanıyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : data && summary ? <>
      <div className="rr-callout rr-warn" role="note"><RrIcon name="alert" /><span><b>{data.warning}</b> {summary.priceNote}</span></div>
      {!summary.eligible ? <p className="fsr-note" role="note"><RrIcon name="info" />{summary.skipReason}</p> : summary.activeRunId ? <p className="fsr-note" role="note"><RrIcon name="info" />Bu bağlantıda süren bir uzlaştırma var.</p> : <>
        <dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
        <PriceBlock summary={summary} />
        {summary.excluded.length > 0 && <section className="fsr-excluded" aria-label="Gönderilmeyecekler"><h3>Gönderilmeyecekler</h3><ul>{summary.excluded.map(item => <li key={item.reason}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.reason}</span></li>)}</ul></section>}
      </>}
    </> : null}
  </RrModal>
}
