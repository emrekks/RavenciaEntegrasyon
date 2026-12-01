// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Tam Stok Uzlaştırma" (owner, 30 Nov 2026): the connection's schedule
// (Kapalı by default), the run's progress with Durdur / Devam Et, and Başlat, which first shows the server's summary of
// what would be sent (and its Excel list) and sends nothing until the confirm button that names the numbers.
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
  frequencyOptions, fullStockStartLabel, paceText, resumeText, endText, runFigures, runPercent, runStatusText, scheduleText, summaryFigures, weekdayOptions,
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

export function FullStockReconcilePanel({ connectionId }: { connectionId: string }) {
  const lacksRole = useLacksElevatedRole()
  if (lacksRole) return <section className="panel fsr-panel"><h2>Tam Stok Uzlaştırma</h2><p className="fsr-muted">Tam stok uzlaştırma yalnız hesap sahibi ve yöneticiler içindir.</p></section>
  return <FullStockReconcileBody connectionId={connectionId} />
}

function FullStockReconcileBody({ connectionId }: { connectionId: string }) {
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
  if (overview.isLoading) return <section className="panel fsr-panel"><RrLoading text="Tam stok uzlaştırma okunuyor…" /></section>
  if (overview.isError || !item) return <section className="panel fsr-panel"><RrError error={overview.error} onRetry={() => void overview.refetch()} /></section>
  const run = item.run
  const open = run?.status === 'RUNNING' || run?.status === 'PAUSED'
  return <section className="panel fsr-panel" aria-labelledby={`fsr-title-${connectionId}`}>
    <div className="fsr-head">
      <div><h2 id={`fsr-title-${connectionId}`}>Tam Stok Uzlaştırma<TitleHint label="Tam Stok Uzlaştırma">Paneldeki stoğu, kaldığı yere bakmadan bu mağazadaki bütün bağlı tekliflere yeniden yazar. Önce stoğu 0 olanlar gider. Fiyatlar değişmez (PttAVM stoğu fiyatsız almadığı için orada geçerli fiyat da gider). Normal gönderimle aynı sırayla, kota ve sipariş okuması beklenerek, 15 dakikada bir parti halinde çalışır.</TitleHint></h2><p className="fsr-muted">{scheduleText(item.schedule)}</p></div>
      <button type="button" className="fsr-start" disabled={open || !item.automaticWritesOpen} title={!item.automaticWritesOpen ? 'Otomatik fiyat-stok yazması kapalı; önce açın.' : open ? 'Süren bir uzlaştırma var.' : undefined} onClick={() => setConfirmOpen(true)}>{fullStockStartLabel}</button>
    </div>
    {!item.automaticWritesOpen && <p className="fsr-note" role="note"><RrIcon name="info" />Otomatik fiyat-stok yazması kapalıyken tam uzlaştırma başlamaz ve süren tur bekler.</p>}
    {run && <RunBlock run={run} busy={act.isPending} onCancel={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/stop` })} onResume={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/resume` })} onEnd={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/end` })} />}
    {error && <p className="fsr-error" role="alert">{error}</p>}
    <ScheduleForm connectionId={connectionId} schedule={item.schedule} onSaved={() => void refresh()} />
    {confirmOpen && <ConfirmDialog connectionId={connectionId} onClose={() => setConfirmOpen(false)} onStarted={() => { setConfirmOpen(false); void refresh() }} />}
  </section>
}

function RunBlock({ run, busy, onCancel, onResume, onEnd }: { run: NonNullable<FullStockOverview['run']>; busy: boolean; onCancel: () => void; onResume: () => void; onEnd: () => void }) {
  // Devam Et shows what is left before anything continues (a paused run never continues by itself). A running run has
  // Durdur; a paused one Devam Et or Çalışmayı Bitir, which ends it for good (scan of 1 Dec 2026, O-6).
  const [confirmResume, setConfirmResume] = useState(false)
  const [confirmEnd, setConfirmEnd] = useState(false)
  const percent = runPercent(run)
  return <div className={`fsr-run fsr-run-${run.status.toLowerCase()}`}>
    <div className="fsr-run-head"><b>{runStatusText(run)}</b><span className="fsr-muted">{run.zero.toLocaleString('tr-TR')} teklif {run.status === 'RUNNING' || run.status === 'PAUSED' ? '0 yazılıyor' : 'için 0 planlandı'} · {run.neverSent.toLocaleString('tr-TR')} teklif daha önce hiç gönderilmemişti</span>
      <span className="fsr-run-actions">{run.status === 'PAUSED' && <button type="button" className="secondary" disabled={busy} onClick={() => setConfirmResume(true)}>Devam Et</button>}{run.status === 'PAUSED' && <button type="button" className="secondary danger" disabled={busy} onClick={() => setConfirmEnd(true)}>Çalışmayı Bitir</button>}{run.status === 'RUNNING' && <button type="button" className="secondary danger" disabled={busy} onClick={onCancel}>Durdur</button>}</span></div>
    <span className="fsr-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-label="Tam stok uzlaştırma ilerlemesi"><i style={{ width: `${percent}%` }} /></span>
    <dl className="fsr-figs">{runFigures(run).map(figure => <div key={figure.label}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
    {run.pauseReason && <p className="fsr-note" role="note"><RrIcon name="alert" />{run.pauseReason}</p>}
    {run.status === 'CANCELLED' && <p className="fsr-muted">{Math.max(0, run.planned - run.processed).toLocaleString('tr-TR')} teklif gönderilmeden kaldı; göndermek için yeni bir tam stok uzlaştırması başlatın.</p>}
    {confirmResume && <RrModal crumb="Tam Stok Uzlaştırma" title="Uzlaştırmayı Sürdür" size="sm" onClose={() => setConfirmResume(false)} foot={<><button type="button" className="rr-btn" onClick={() => setConfirmResume(false)}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={busy} onClick={() => { setConfirmResume(false); onResume() }}>Devam Et</button></>}><p className="fsr-resume">{resumeText(run)}</p></RrModal>}
    {confirmEnd && <RrModal crumb="Tam Stok Uzlaştırma" title="Çalışmayı Bitir" size="sm" onClose={() => setConfirmEnd(false)} foot={<><button type="button" className="rr-btn" onClick={() => setConfirmEnd(false)}>Vazgeç</button><button type="button" className="rr-btn rr-danger" disabled={busy} onClick={() => { setConfirmEnd(false); onEnd() }}>Çalışmayı Bitir</button></>}><p className="fsr-resume">{endText(run)}</p></RrModal>}
    <p className="fsr-muted">Satır satır sonuçlar: <a className="fsr-link" href="/jobs">İşlem Takibi</a> › Loglar › Fiyat-Stok Gönderimleri, tetikleyici “Tam Uzlaştırma”.</p>
  </div>
}

function ScheduleForm({ connectionId, schedule, onSaved }: { connectionId: string; schedule: FullStockOverview['schedule']; onSaved: () => void }) {
  const [frequency, setFrequency] = useState(schedule.frequency)
  const [hour, setHour] = useState(schedule.hour)
  const [day, setDay] = useState(schedule.dayOfWeek)
  useEffect(() => { setFrequency(schedule.frequency); setHour(schedule.hour); setDay(schedule.dayOfWeek) }, [schedule.frequency, schedule.hour, schedule.dayOfWeek])
  const save = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'putConnectionsByConnectionIdFullStockReconcileSchedule'>>(`/connections/${connectionId}/full-stock-reconcile/schedule`, { method: 'PUT', body: JSON.stringify({ frequency, hour, dayOfWeek: day }) }),
    onSuccess: onSaved
  })
  const changed = frequency !== schedule.frequency || hour !== schedule.hour || day !== schedule.dayOfWeek
  return <form className="fsr-schedule" onSubmit={event => { event.preventDefault(); save.mutate() }}>
    <label><span>Zamanlama</span><select value={frequency} onChange={event => setFrequency(event.target.value)}>{frequencyOptions.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}</select></label>
    {frequency === 'WEEKLY' && <label><span>Gün</span><select value={day} onChange={event => setDay(Number(event.target.value))}>{weekdayOptions.map(option => <option key={option.value} value={option.value}>{option.label}</option>)}</select></label>}
    {frequency !== 'OFF' && <label><span>Saat</span><select value={hour} onChange={event => setHour(Number(event.target.value))}>{Array.from({ length: 24 }, (_, value) => <option key={value} value={value}>{`${String(value).padStart(2, '0')}:00`}</option>)}</select></label>}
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
      saveBlob(file.blob, file.fileName ?? 'tam-stok-uzlastirma.xlsx')
    } catch (reason) {
      setError(reason instanceof ApiRequestError || reason instanceof Error ? reason.message : 'Liste indirilemedi.')
    } finally { setExporting(false) }
  }
  const data = preview.data
  const summary = data?.connections[0]
  const canStart = Boolean(summary?.eligible && !summary.activeRunId && summary.toSend > 0)
  const foot = <><span className="rr-note" role="status">{error}</span><button type="button" className="rr-btn" onClick={onClose} disabled={start.isPending}>Vazgeç</button><button type="button" className="rr-btn" onClick={() => void exportList()} disabled={!canStart || exporting}><RrIcon name="download" />{exporting ? 'Hazırlanıyor…' : 'Excel’e Aktar'}</button><button type="button" className="rr-btn rr-primary" disabled={!canStart || start.isPending} onClick={() => start.mutate()}>{start.isPending ? 'Başlatılıyor…' : data?.confirmText ?? 'Gönder'}</button></>
  return <RrModal crumb="Pazaryerine Yazma" title={fullStockStartLabel} desc={summary ? `${summary.displayName} · ${paceText(summary)}` : 'Gönderilecek stok hesaplanıyor…'} size="lg" modalClass="fsr-modal" locked={start.isPending} onClose={onClose} foot={foot}>
    {preview.isLoading ? <RrLoading text="Gönderilecek stok hesaplanıyor…" /> : preview.isError ? <RrError error={preview.error} onRetry={() => void preview.refetch()} /> : data && summary ? <>
      <div className="rr-callout rr-warn" role="note"><RrIcon name="alert" /><span><b>{data.warning}</b> {summary.priceNote}</span></div>
      {!summary.eligible ? <p className="fsr-note" role="note"><RrIcon name="info" />{summary.skipReason}</p> : summary.activeRunId ? <p className="fsr-note" role="note"><RrIcon name="info" />Bu bağlantıda süren bir tam stok uzlaştırması var.</p> : <>
        <dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
        {summary.excluded.length > 0 && <section className="fsr-excluded" aria-label="Gönderilmeyecekler"><h3>Gönderilmeyecekler</h3><ul>{summary.excluded.map(item => <li key={item.reason}><b>{item.count.toLocaleString('tr-TR')}</b><span>{item.reason}</span></li>)}</ul></section>}
      </>}
    </> : null}
  </RrModal>
}
