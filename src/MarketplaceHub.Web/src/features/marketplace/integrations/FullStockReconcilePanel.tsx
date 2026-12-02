// Entegrasyonlar › bağlantı › Veri Eşitleme › Uzlaştırma Akışları, under its flow row › "Tam Stok ve Fiyat Uzlaştırma" (owner, 30 Nov 2026; stock and price
// together and daily by default since 2 Dec 2026): the connection's schedule (the same stored schedule as its flow row on
// Veri Eşitleme), the run's progress with Durdur / Devam Et / Çalışmayı Bitir, and Başlat, which first shows the server's
// summary of what would be sent, prices included, and its Excel list, and sends nothing until the confirm button that
// names the numbers. Devam Et shows the same summary for what is left.
import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, hubFile, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { newIdempotencyKey, sendWindowRequest } from '../../../shared/idempotency'
import { PanelSelect } from '../../../shared/PanelSelect'
import { RrError, RrIcon, RrLoading, RrModal } from '../../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../../elevated-role'
import {
  frequencyOptions, fullStockHint, fullStockStartLabel, fullStockTitle, paceText, priceFigures, priceSentence, resumeText, endText, runFigures, runPercent, runStatusText, scheduleText, summaryFigures, weekdayOptions,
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

/** The "Tam Stok ve Fiyat Uzlaştırma" window of a flow row, built like the other flows' settings windows (SyncPolicyEditorModal). */
export function FullStockReconcilePanel({ connectionId, onOpenWrites, onClose }: { connectionId: string; onOpenWrites?: () => void; onClose: () => void }) {
  const lacksRole = useLacksElevatedRole()
  if (lacksRole) return <FullStockWindow onClose={onClose}><p className="fsr-muted">Tam stok ve fiyat uzlaştırması yalnız hesap sahibi ve yöneticiler içindir.</p></FullStockWindow>
  return <FullStockReconcileBody connectionId={connectionId} onOpenWrites={onOpenWrites} onClose={onClose} />
}

function FullStockWindow({ onClose, platformCode, foot, locked, children }: { onClose: () => void; platformCode?: string; foot?: ReactNode; locked?: boolean; children: ReactNode }) {
  return <RrModal title={fullStockTitle} hint={platformCode ? fullStockHint(platformCode) : undefined} label={`${fullStockTitle} ayarları`} size="md" flush locked={locked} modalClass="sync-policy-modal sp-sade fsr-window" onClose={onClose} foot={foot}><div className="sync-policy-modal-body">{children}</div></RrModal>
}

function FullStockReconcileBody({ connectionId, onOpenWrites, onClose }: { connectionId: string; onOpenWrites?: () => void; onClose: () => void }) {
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
  // The schedule form: its values are the server's stored ones (the form only exists once they are read) and are saved with Ayarı Kaydet.
  const schedule = item?.schedule
  const [frequency, setFrequency] = useState(schedule?.frequency ?? 'OFF')
  const [hour, setHour] = useState(schedule?.hour ?? 0)
  const [minute, setMinute] = useState(schedule?.minute ?? 0)
  const [day, setDay] = useState(schedule?.dayOfWeek ?? 1)
  useEffect(() => { if (schedule) { setFrequency(schedule.frequency); setHour(schedule.hour); setMinute(schedule.minute ?? 0); setDay(schedule.dayOfWeek) } }, [schedule?.frequency, schedule?.hour, schedule?.minute, schedule?.dayOfWeek]) // eslint-disable-line react-hooks/exhaustive-deps
  const save = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'putConnectionsByConnectionIdFullStockReconcileSchedule'>>(`/connections/${connectionId}/full-stock-reconcile/schedule`, { method: 'PUT', body: JSON.stringify({ frequency, hour, minute, dayOfWeek: day }) }),
    onSuccess: () => { void refresh(); onClose() }
  })
  const formId = useId()
  if (overview.isLoading) return <FullStockWindow onClose={onClose}><RrLoading text="Okunuyor…" /></FullStockWindow>
  if (overview.isError || !item || !schedule) return <FullStockWindow onClose={onClose}><RrError error={overview.error} onRetry={() => void overview.refetch()} /></FullStockWindow>
  const run = item.run
  const open = run?.status === 'RUNNING' || run?.status === 'PAUSED'
  const minutes = [...new Set([...Array.from({ length: 12 }, (_, value) => value * 5), schedule.minute ?? 0])].sort((x, y) => x - y)
  const changed = frequency !== schedule.frequency || hour !== schedule.hour || minute !== (schedule.minute ?? 0) || day !== schedule.dayOfWeek
  const enabled = frequency !== 'OFF'
  const chosen = { ...schedule, frequency, hour, minute, dayOfWeek: day }
  const lastRun = item.lastCompletedAt ? ` · son çalışma ${new Date(item.lastCompletedAt).toLocaleString('tr-TR', { dateStyle: 'short', timeStyle: 'short' })}` : ''
  const field = (key: string, label: string, value: string, onChange: (next: string) => void, options: Array<{ value: string; label: string }>) => <label htmlFor={`${formId}-${key}`}><span>{label}</span><PanelSelect id={`${formId}-${key}`} ariaLabel={label} value={value} onChange={onChange} options={options} /></label>
  const foot = <><button type="button" className="rr-btn sync-policy-run-now fsr-start" disabled={open || !item.automaticWritesOpen} title={!item.automaticWritesOpen ? 'Otomatik fiyat-stok yazması kapalı; önce açın.' : open ? 'Süren bir uzlaştırma var.' : 'Akışı beklemeden şimdi çalıştırır.'} onClick={() => setConfirmOpen(true)}>Şimdi Çalıştır</button><span className="rr-note" role="alert">{save.isError ? (save.error instanceof Error ? save.error.message : 'Kaydedilemedi.') : ''}</span><button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button><button type="submit" form={formId} className="rr-btn rr-primary" disabled={!changed || save.isPending}>{save.isPending ? 'Kaydediliyor…' : 'Ayarı Kaydet'}</button></>
  return <FullStockWindow onClose={onClose} platformCode={item.platformCode} foot={foot} locked={save.isPending}>
    <form id={formId} className="sync-policy-modal-form fsr-form" onSubmit={event => { event.preventDefault(); save.mutate() }}>
      <label className="sync-policy-modal-state cs-switch-row"><span><strong>Otomatik Çalışma</strong><small>{!item.automaticWritesOpen ? 'Otomatik fiyat-stok yazması kapalı; açılınca kendi saatinde çalışır.' : 'Zamanlamadaki saatte kendiliğinden çalışır.'}</small></span><em className="cs-switch-state">{enabled && item.automaticWritesOpen ? 'Açık' : 'Kapalı'}</em><input type="checkbox" role="switch" className="cs-switch" checked={enabled && item.automaticWritesOpen} disabled={!item.automaticWritesOpen} aria-label={fullStockTitle} onChange={event => setFrequency(event.target.checked ? (schedule.frequency === 'OFF' ? 'DAILY' : schedule.frequency) : 'OFF')} /></label>
      <div className="sync-policy-modal-fields">
        {field('frequency', 'Zamanlama', frequency, setFrequency, frequencyOptions)}
        {frequency === 'WEEKLY' && field('day', 'Gün', String(day), next => setDay(Number(next)), weekdayOptions.map(option => ({ value: String(option.value), label: option.label })))}
        {frequency !== 'OFF' && field('hour', 'Saat', String(hour), next => setHour(Number(next)), Array.from({ length: 24 }, (_, value) => ({ value: String(value), label: String(value).padStart(2, '0') })))}
        {frequency !== 'OFF' && field('minute', 'Dakika', String(minute), next => setMinute(Number(next)), minutes.map(value => ({ value: String(value), label: String(value).padStart(2, '0') })))}
      </div>
      <p className="sync-policy-modal-cadence"><strong>{enabled && item.automaticWritesOpen ? `${scheduleText(chosen, true)} çalışır${lastRun}` : scheduleText(chosen, item.automaticWritesOpen)}</strong><span>Gece çalışması ilk kez gidecek fiyatı göndermez; onayınız için bekletir.</span></p>
      {!item.automaticWritesOpen && <p className="fsr-note" role="note"><RrIcon name="info" />Otomatik fiyat-stok yazması kapalıyken uzlaştırma başlamaz.{onOpenWrites && <button type="button" className="rr-btn fsr-linkbtn" onClick={() => { onClose(); onOpenWrites() }}>Pazaryerine Yazma Ayarları</button>}</p>}
    </form>
    {run && <RunBlock run={run} busy={act.isPending} onCancel={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/stop` })} onResume={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/resume` })} onEnd={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/end` })} onSent={() => void refresh()} />}
    {error && <p className="fsr-error" role="alert">{error}</p>}
    {confirmOpen && <ConfirmDialog connectionId={connectionId} onClose={() => setConfirmOpen(false)} onStarted={() => { setConfirmOpen(false); void refresh() }} />}
  </FullStockWindow>
}

function PriceBlock({ summary }: { summary: FullStockSummary }) {
  const sentence = priceSentence(summary)
  return <section className="fsr-prices" aria-label="Fiyat değişiklikleri"><h3>Fiyat</h3>{sentence && <p className="fsr-resume">{sentence}</p>}<p className="fsr-muted">Değişiklikler, pazaryerinin aynı kod için son onayladığı fiyata göre sayılır; onaylı fiyatı olmayan teklifin fiyatı ilk kez gönderilecek sayılır.</p><dl className="fsr-summary">{priceFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl></section>
}

// Devam Et's window: what the remaining units send now, prices included, read from the server when the window opens.
// Its Devam Et stays shut until that summary is in (not while it loads or failed), as Başlat's does.
function ResumeDialog({ run, busy, onClose, onResume }: { run: NonNullable<FullStockOverview['run']>; busy: boolean; onClose: () => void; onResume: () => void }) {
  const preview = useQuery({
    queryKey: [...queryKeys.fullStockReconcilePreview(run.id), 'resume'],
    queryFn: ({ signal }) => hubApi<FullStockPreview>(`/connections/full-stock-reconcile/runs/${run.id}/resume-preview`, { signal }),
    staleTime: 0, gcTime: 0, retry: false
  })
  const summary = preview.data?.connections[0]
  const ready = preview.isSuccess && Boolean(summary) && !preview.isFetching
  const body = preview.isLoading ? <RrLoading text="Kalan teklifler hesaplanıyor…" />
    : preview.isError || !summary ? <RrError error={preview.error} onRetry={() => void preview.refetch()} />
      : <ResumeFigures summary={summary} confirmText={preview.data!.confirmText} />
  return <RrModal crumb={fullStockTitle} title="Uzlaştırmayı Sürdür" size="lg" modalClass="fsr-modal" onClose={onClose} foot={<><button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button><button type="button" className="rr-btn rr-primary" disabled={busy || !ready} onClick={() => { onClose(); onResume() }}>Devam Et</button></>}><p className="fsr-resume">{resumeText(run)}</p>{body}</RrModal>
}

function ResumeFigures({ summary, confirmText }: { summary: FullStockSummary; confirmText: string }) {
  return <><dl className="fsr-summary">{summaryFigures(summary).map(figure => <div key={figure.label} className={figure.tone === 'warn' ? 'fsr-warn' : undefined}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl><PriceBlock summary={summary} /><p className="fsr-muted">{summary.priceNote}</p><p className="fsr-resume"><b>{confirmText}</b></p></>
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
  return <section className={`sync-policy-modal-telemetry fsr-run fsr-run-${run.status.toLowerCase()}`} aria-label="Son uzlaştırma">
    <h3>{runStatusText(run)}</h3>
    <div className="fsr-run-body"><div className="fsr-run-head"><span className="fsr-muted">{run.zero.toLocaleString('tr-TR')} teklif {run.status === 'RUNNING' || run.status === 'PAUSED' ? '0 yazılıyor' : 'için 0 planlandı'} · {run.neverSent.toLocaleString('tr-TR')} teklif daha önce hiç gönderilmemişti</span>
      <span className="fsr-run-actions">{run.status === 'PAUSED' && <button type="button" className="rr-btn" disabled={busy} onClick={() => setConfirmResume(true)}>Devam Et</button>}{run.status === 'PAUSED' && <button type="button" className="rr-btn rr-danger" disabled={busy} onClick={() => setConfirmEnd(true)}>Çalışmayı Bitir</button>}{run.status === 'RUNNING' && <button type="button" className="rr-btn rr-danger" disabled={busy} onClick={onCancel}>Durdur</button>}{(run.status === 'INCOMPLETE' || run.status === 'COMPLETED' && run.missing > 0) && <button type="button" className="rr-btn" disabled={busy} onClick={() => setMissingOpen(true)}>Eksikleri Gönder</button>}</span></div>
    <span className="fsr-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-label="Tam stok ve fiyat uzlaştırması ilerlemesi"><i style={{ width: `${percent}%` }} /></span>
    <dl>{runFigures(run).map(figure => <div key={figure.label}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
    {run.pauseReason && <p className="fsr-note" role="note"><RrIcon name="alert" />{run.pauseReason}</p>}
    {run.paceHalved && <p className="fsr-note" role="note"><RrIcon name="info" />Pazaryeri istek sınırı yanıtı verdi; bu çalışmanın hızı yarıya indirildi.</p>}
    {run.priceMode === 'STOCK' && (run.status === 'RUNNING' || run.status === 'PAUSED') && <p className="fsr-muted">Bu çalışma yalnız stok gönderir; başlatıldığı biçimde biter.</p>}
    {(run.priceHeld ?? 0) > 0 && <p className="fsr-muted">{run.priceHeldReason === 'PRICE_GUARD' ? 'Fiyat değişikliği beklenenden fazla olduğu için bu çalışma stokları gönderdi, fiyatları bekletti.' : `${run.priceHeld.toLocaleString('tr-TR')} teklifin fiyatı ilk gönderim için onayınızı bekliyor; stokları gönderildi.`}</p>}
    {(run.status === 'INCOMPLETE' || run.status === 'COMPLETED' && run.missing > 0) && <p className="fsr-note" role="note"><RrIcon name="alert" />{`${run.missing.toLocaleString('tr-TR')} teklif başarıyla gönderilemedi; Eksikleri Gönder yalnız hâlâ eksik olanları gönderir.`}</p>}
    {run.status === 'CANCELLED' && <p className="fsr-muted">{Math.max(0, run.planned - run.processed).toLocaleString('tr-TR')} teklif gönderilmeden kaldı; göndermek için yeni bir uzlaştırma başlatın.</p>}
    {confirmResume && <ResumeDialog run={run} busy={busy} onClose={() => setConfirmResume(false)} onResume={onResume} />}
    {missingOpen && <MissingDialog runId={run.id} onClose={() => setMissingOpen(false)} onSent={() => { setMissingOpen(false); onSent() }} />}
    {confirmEnd && <RrModal crumb={fullStockTitle} title="Çalışmayı Bitir" size="sm" onClose={() => setConfirmEnd(false)} foot={<><button type="button" className="rr-btn" onClick={() => setConfirmEnd(false)}>Vazgeç</button><button type="button" className="rr-btn rr-danger" disabled={busy} onClick={() => { setConfirmEnd(false); onEnd() }}>Çalışmayı Bitir</button></>}><p className="fsr-resume">{endText(run)}</p></RrModal>}
    <p className="fsr-muted">Satır satır sonuçlar: <a className="fsr-link" href="/jobs">İşlem Takibi</a> › Loglar › Fiyat-Stok Gönderimleri, tetikleyici “Tam Uzlaştırma”.</p>
  </div></section>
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
