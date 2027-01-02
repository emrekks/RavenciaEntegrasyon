// Entegrasyonlar › bağlantı › Veri Eşitleme › Kontrol Akışları, under its flow row › "Stok ve Fiyat Kontrolü" (owner, 30 Nov 2026; stock and price
// together and daily by default since 2 Dec 2026): the connection's schedule (the same stored schedule as its flow row on
// Veri Eşitleme), the run's progress with Durdur / Devam Et / Çalışmayı Bitir, and Başlat, which first shows the server's
// summary of what would be sent, prices included, and its Excel list, and sends nothing until the confirm button that
// names the numbers. Devam Et shows the same summary for what is left.
import { lazy, Suspense, useEffect, useId, useState, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { formatIstanbul } from '../../../shared/format-date'
import { PanelSelect } from '../../../shared/PanelSelect'
import { RrError, RrIcon, RrLoading, RrModal } from '../../../shared/ui/rr-components'
import { useLacksElevatedRole } from '../../elevated-role'
import { useIsHostWorkspace } from '../../host-workspace'
import {
  allowedMode, clockText, cycleLabel, cycleModeHint, cycleModeOptions, defaultCycleMode, frequencyOptionsFor, fullStockHint, fullStockRunTitle, fullStockTitleFor, methodsDiffer, modeHint, modeLabel, modeOptionsFor, phaseText, pttDiffNote, pttScheduleSentence, reopenedSchedule, endText, runFigures, runPercent, runStatusText, scheduleText, subDaily, weekdayOptions,
  type FullStockOverview
} from './full-stock-reconcile'
import './full-stock-reconcile.css'
import { messageOf } from '../../../shared/message-of'

// The dialogs and the nightly way's blocks load on demand (the window stays within its bundle budget).
const dialogs = () => import('./FullStockDialogs')
const ConfirmDialog = lazy(() => dialogs().then(module => ({ default: module.ConfirmDialog })))
const ResumeDialog = lazy(() => dialogs().then(module => ({ default: module.ResumeDialog })))
const MissingDialog = lazy(() => dialogs().then(module => ({ default: module.MissingDialog })))
const nightlyBlocks = () => import('./FullStockNightly')
const NightlyFigures = lazy(() => nightlyBlocks().then(module => ({ default: module.NightlyFigures })))
const NightlyBlock = lazy(() => nightlyBlocks().then(module => ({ default: module.NightlyBlock })))
const GateNote = lazy(() => nightlyBlocks().then(module => ({ default: module.GateNote })))
const GateWarning = lazy(() => nightlyBlocks().then(module => ({ default: module.GateWarning })))

// beforeOn: the support view asks before the control starts sending in a firm's store (support-send-asks.ts).
type PanelProps = { connectionId: string; onOpenWrites?: () => void; onClose: () => void; beforeOn?: () => Promise<boolean> }

/** The "Stok ve Fiyat Kontrolü" window of a flow row, built like the other flows' settings windows (SyncPolicyEditorModal). */
export function FullStockReconcilePanel(props: PanelProps) {
  const { onClose } = props
  const lacksRole = useLacksElevatedRole()
  if (lacksRole) return <FullStockWindow onClose={onClose}><p className="fsr-muted">Stok ve fiyat kontrolü yalnız hesap sahibi ve yöneticiler içindir.</p></FullStockWindow>
  return <FullStockReconcileBody {...props} />
}

type FullStockWindowProps = { onClose: () => void; platformCode?: string; frequency?: string; mode?: string; cycleMode?: string; foot?: ReactNode; locked?: boolean; children: ReactNode }
function FullStockWindow({ onClose, platformCode, frequency, mode, cycleMode, foot, locked, children }: FullStockWindowProps) {
  const title = fullStockTitleFor(frequency)
  return <RrModal title={title} hint={platformCode ? fullStockHint(platformCode, mode, cycleMode) : undefined} label={`${title} ayarları`} size="lg" flush locked={locked} modalClass="sync-policy-modal sp-sade fsr-window" onClose={onClose} foot={foot}><div className="sync-policy-modal-body">{children}</div></RrModal>
}

function FullStockReconcileBody({ connectionId, onOpenWrites, onClose, beforeOn }: PanelProps) {
  const client = useQueryClient()
  // Outside the installation's own workspace how often the control runs and its way are given (FullStockReconcilePolicy.GivenPace): only its switch, day and hour are set here.
  const isHost = useIsHostWorkspace()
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
    onError: reason => setError(messageOf(reason, 'İşlem yapılamadı.'))
  })
  // The schedule form: its values are the server's stored ones (the form only exists once they are read) and are saved with Ayarı Kaydet.
  const schedule = item?.schedule
  const [frequency, setFrequency] = useState(schedule?.frequency ?? 'OFF')
  const [hour, setHour] = useState(schedule?.hour ?? 0)
  const [minute, setMinute] = useState(schedule?.minute ?? 0)
  const [day, setDay] = useState(schedule?.dayOfWeek ?? 1)
  // Yöntem (plan of 2 Dec 2026, §6.1): how the nightly run works; owner and administrators only (this window's role rule).
  const [mode, setMode] = useState(allowedMode(overview.data?.[0]?.platformCode, schedule?.mode ?? 'FULL'))
  // Saatlik Tur Yöntemi (plan of 5 Dec 2026, S1): the hourly cycles' own method; the deep run keeps Yöntem.
  // A closed schedule has none: the one it was closed with (reopenedSchedule).
  const reopened = schedule && reopenedSchedule(schedule)
  const storedCycleMode = reopened?.cycleMode ?? defaultCycleMode
  const [cycleMode, setCycleMode] = useState(storedCycleMode)
  const [gateWarning, setGateWarning] = useState(false)
  // One Yöntem sets both while the day's deep run and the hourly cycles work alike; two selects only while they differ (owner, 6 Dec 2026).
  const [split, setSplit] = useState(methodsDiffer(schedule?.frequency ?? 'OFF', allowedMode(overview.data?.[0]?.platformCode, schedule?.mode ?? 'FULL'), schedule?.cycleMode ?? defaultCycleMode))
  useEffect(() => { if (schedule) { setSplit(methodsDiffer(schedule.frequency, allowedMode(overview.data?.[0]?.platformCode, schedule.mode ?? 'FULL'), schedule.cycleMode ?? defaultCycleMode)) } }, [schedule?.frequency, schedule?.mode, schedule?.cycleMode]) // eslint-disable-line react-hooks/exhaustive-deps
  useEffect(() => { if (schedule) { setFrequency(schedule.frequency); setHour(schedule.hour); setMinute(schedule.minute ?? 0); setDay(schedule.dayOfWeek); setMode(allowedMode(overview.data?.[0]?.platformCode, schedule.mode ?? 'FULL')); setCycleMode(storedCycleMode) } }, [schedule?.frequency, schedule?.hour, schedule?.minute, schedule?.dayOfWeek, schedule?.mode, schedule?.cycleMode]) // eslint-disable-line react-hooks/exhaustive-deps
  const save = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'putConnectionsByConnectionIdFullStockReconcileSchedule'>>(`/connections/${connectionId}/full-stock-reconcile/schedule`, { method: 'PUT', body: JSON.stringify({ frequency, hour, minute, dayOfWeek: day, ...(isHost ? { mode, ...(subDaily(frequency) ? { cycleMode } : {}) } : {}) }) }),
    onSuccess: () => { void refresh(); onClose() }
  })
  const formId = useId()
  if (overview.isLoading) return <FullStockWindow onClose={onClose}><RrLoading text="Okunuyor…" /></FullStockWindow>
  if (overview.isError || !item || !schedule) return <FullStockWindow onClose={onClose}><RrError error={overview.error} onRetry={() => void overview.refetch()} /></FullStockWindow>
  const run = item.run
  const open = run?.status === 'RUNNING' || run?.status === 'PAUSED'
  const minutes = [...new Set([...Array.from({ length: 12 }, (_, value) => value * 5), schedule.minute ?? 0])].sort((x, y) => x - y)
  const storedMode = allowedMode(item.platformCode, schedule.mode ?? 'FULL')
  const changed = frequency !== schedule.frequency || hour !== schedule.hour || minute !== (schedule.minute ?? 0) || day !== schedule.dayOfWeek || mode !== storedMode || subDaily(frequency) && cycleMode !== (schedule.cycleMode ?? defaultCycleMode)
  // A3: going to DIFF before the shadow nights meet the gate asks once more (never blocks; the owner decides).
  const gate = item.gate
  const submit = async () => {
    if (beforeOn && schedule.frequency === 'OFF' && frequency !== 'OFF' && !await beforeOn()) return
    if (mode === 'DIFF' && storedMode !== 'DIFF' && gate && !gate.ready) setGateWarning(true); else save.mutate()
  }
  const enabled = frequency !== 'OFF'
  const showSplit = split || methodsDiffer(frequency, mode, cycleMode)
  const chosen = { ...schedule, frequency, hour, minute, dayOfWeek: day }
  const lastRun = item.lastCompletedAt ? `, son çalışma ${formatIstanbul(item.lastCompletedAt, { dateStyle: 'short', timeStyle: 'short' })}` : ''
  const field = (key: string, label: string, value: string, onChange: (next: string) => void, options: Array<{ value: string; label: string; disabled?: boolean }>, title?: string) => <label htmlFor={`${formId}-${key}`} title={title}><span>{label}</span><PanelSelect id={`${formId}-${key}`} ariaLabel={label} value={value} onChange={onChange} options={options} /></label>
  const foot = <><button type="button" className="rr-btn sync-policy-run-now fsr-start" disabled={open || !item.automaticWritesOpen} title={!item.automaticWritesOpen ? 'Otomatik fiyat-stok yazması kapalı; önce açın.' : open ? 'Süren bir kontrol var.' : 'Akışı beklemeden şimdi çalıştırır.'} onClick={() => setConfirmOpen(true)}>Şimdi Çalıştır</button><span className="rr-note" role="alert">{save.isError ? (save.error instanceof Error ? save.error.message : 'Kaydedilemedi.') : ''}</span><button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button><button data-write="setting" type="submit" form={formId} className="rr-btn rr-primary" disabled={!changed || save.isPending}>{save.isPending ? 'Kaydediliyor…' : 'Ayarı Kaydet'}</button></>
  return <FullStockWindow onClose={onClose} platformCode={item.platformCode} frequency={schedule.frequency} mode={mode}
    cycleMode={subDaily(frequency) ? cycleMode : undefined} foot={foot} locked={save.isPending}>
    <form id={formId} className="sync-policy-modal-form fsr-form" onSubmit={event => { event.preventDefault(); void submit() }}>
      <label className="sync-policy-modal-state cs-switch-row"><span><strong>Otomatik Çalışma</strong><small>{!item.automaticWritesOpen ? 'Otomatik fiyat-stok yazması kapalı; açılınca kendi saatinde çalışır.' : 'Zamanlamadaki saatte kendiliğinden çalışır.'}</small></span><em className="cs-switch-state">{enabled && item.automaticWritesOpen ? 'Açık' : 'Kapalı'}</em><input data-write="setting" type="checkbox" role="switch" className="cs-switch" checked={enabled && item.automaticWritesOpen} disabled={!item.automaticWritesOpen} aria-label={fullStockTitleFor(schedule.frequency)} onChange={event => setFrequency(event.target.checked ? reopened!.frequency : 'OFF')} /></label>
      {item.platformCode === 'PTTAVM' && <p className="fsr-note" role="note"><RrIcon name="info" />{pttScheduleSentence}</p>}
      {(isHost || frequency !== 'OFF') && <div className="sync-policy-modal-fields">
        {isHost && field('frequency', 'Zamanlama', frequency, setFrequency, frequencyOptionsFor(item.platformCode))}
        {frequency === 'WEEKLY' && field('day', 'Gün', String(day), next => setDay(Number(next)), weekdayOptions.map(option => ({ value: String(option.value), label: option.label })))}
        {frequency !== 'OFF' && field('hour', 'Saat', String(hour), next => setHour(Number(next)), Array.from({ length: 24 }, (_, value) => ({ value: String(value), label: String(value).padStart(2, '0') })), subDaily(frequency) ? 'Günün derin kontrolü bu saatte; diğer turlar seçilen dakikada saatlik çalışır.' : undefined)}
        {frequency !== 'OFF' && field('minute', 'Dakika', String(minute), next => setMinute(Number(next)), minutes.map(value => ({ value: String(value), label: String(value).padStart(2, '0') })))}
        {isHost && !subDaily(frequency) && field('mode', 'Yöntem', mode, setMode, modeOptionsFor(item.platformCode), `${modeHint(mode)}${item.platformCode === 'PTTAVM' ? ` ${pttDiffNote}` : ''}`)}
        {isHost && subDaily(frequency) && !showSplit && field('both-mode', 'Yöntem', cycleMode, next => { setMode(next); setCycleMode(next) }, cycleModeOptions, cycleModeHint(cycleMode))}
        {isHost && subDaily(frequency) && showSplit && field('mode', 'Günlük Tur Yöntemi', mode, setMode, modeOptionsFor(item.platformCode), `${modeHint(mode)}${item.platformCode === 'PTTAVM' ? ` ${pttDiffNote}` : ''}`)}
        {isHost && subDaily(frequency) && showSplit && field('cycle-mode', 'Saatlik Tur Yöntemi', cycleMode, setCycleMode, cycleModeOptions, cycleModeHint(cycleMode))}
      </div>}
      {subDaily(frequency) && <p className="fsr-muted">{`${clockText(hour)} turu ayrıca okunamayan teklifleri gönderir ve günlük özeti çıkarır.`}</p>}
      {gate && (mode !== 'FULL' || storedMode !== 'FULL') && !(mode === 'DIFF' && storedMode === 'DIFF') &&<Suspense fallback={null}><GateNote gate={gate} platformCode={item.platformCode} /></Suspense>}
      <p className="sync-policy-modal-cadence"><strong>{enabled && item.automaticWritesOpen ? `${scheduleText(chosen, true)} çalışır${lastRun}` : scheduleText(chosen, item.automaticWritesOpen)}</strong>{!isHost && <span>Sıklığı ve yöntemi yazılımın yöneticisi belirler.</span>}</p>
      {!item.automaticWritesOpen && <p className="fsr-note" role="note"><RrIcon name="info" />Otomatik fiyat-stok yazması kapalıyken kontrol başlamaz.{onOpenWrites && <button type="button" className="rr-btn fsr-linkbtn" onClick={() => { onClose(); onOpenWrites() }}>Pazaryerine Yazma Ayarları</button>}</p>}
    </form>
    {run && <RunBlock run={run} busy={act.isPending} onCancel={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/stop` })} onResume={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/resume` })} onEnd={() => act.mutate({ path: `/connections/full-stock-reconcile/runs/${run.id}/end` })} onSent={() => void refresh()} />}
    {item.lastNightly?.nightly && <Suspense fallback={null}><NightlyBlock run={item.lastNightly} nightly={item.lastNightly.nightly} title={`Son ${modeLabel(item.lastNightly.mode)} Çalışması`} /></Suspense>}
    {error && <p className="fsr-error" role="alert">{error}</p>}
    {confirmOpen && <Suspense fallback={null}><ConfirmDialog connectionId={connectionId} defaultMode={storedMode} gate={gate} onClose={() => setConfirmOpen(false)} onStarted={() => { setConfirmOpen(false); void refresh() }} /></Suspense>}
    {gateWarning && gate && <Suspense fallback={null}><GateWarning gate={gate} busy={save.isPending} onCancel={() => setGateWarning(false)} onConfirm={() => { setGateWarning(false); save.mutate() }} /></Suspense>}
  </FullStockWindow>
}


function RunBlock({ run, busy, onCancel, onResume, onEnd, onSent }: { run: NonNullable<FullStockOverview['run']>; busy: boolean; onCancel: () => void; onResume: () => void; onEnd: () => void; onSent: () => void }) {
  // Devam Et shows what is left before anything continues (a paused run never continues by itself). A running run has
  // Durdur; a paused one Devam Et or Çalışmayı Bitir, which ends it for good (scan of 1 Dec 2026, O-6).
  const [confirmResume, setConfirmResume] = useState(false)
  const [confirmEnd, setConfirmEnd] = useState(false)
  const [missingOpen, setMissingOpen] = useState(false)
  const percent = runPercent(run)
  return <section className={`sync-policy-modal-telemetry fsr-run fsr-run-${run.status.toLowerCase()}`} aria-label="Son kontrol">
    <h3>{runStatusText(run)}{cycleLabel(run.nightly) ? `, ${cycleLabel(run.nightly)}` : ''}{run.mode && run.mode !== 'FULL' ? `, ${modeLabel(run.mode)}` : ''}{phaseText(run) ? `, ${phaseText(run)}` : ''}</h3>
    <div className="fsr-run-body"><div className="fsr-run-head"><span className="fsr-muted">{run.zero.toLocaleString('tr-TR')} teklif {run.status === 'RUNNING' || run.status === 'PAUSED' ? '0 yazılıyor' : 'için 0 planlandı'}, {run.neverSent.toLocaleString('tr-TR')} teklif daha önce hiç gönderilmemişti</span>
      <span className="fsr-run-actions">{run.status === 'PAUSED' && <button type="button" className="rr-btn" disabled={busy} onClick={() => setConfirmResume(true)}>Devam Et</button>}{run.status === 'PAUSED' && <button type="button" className="rr-btn rr-danger" disabled={busy} onClick={() => setConfirmEnd(true)}>Çalışmayı Bitir</button>}{run.status === 'RUNNING' && <button type="button" className="rr-btn rr-danger" disabled={busy} onClick={onCancel}>Durdur</button>}{(run.status === 'INCOMPLETE' || run.status === 'COMPLETED' && run.missing > 0) && <button type="button" className="rr-btn" disabled={busy} onClick={() => setMissingOpen(true)}>Eksikleri Gönder</button>}</span></div>
    <span className="fsr-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-label="Stok ve fiyat kontrolü ilerlemesi"><i style={{ width: `${percent}%` }} /></span>
    <dl>{runFigures(run).map(figure => <div key={figure.label}><dt>{figure.label}</dt><dd>{figure.value}</dd></div>)}</dl>
    {run.pauseReason && <p className="fsr-note" role="note"><RrIcon name="alert" />{run.pauseReason}</p>}
    {run.paceHalved && <p className="fsr-note" role="note"><RrIcon name="info" />Pazaryeri istek sınırı yanıtı verdi; bu çalışmanın hızı yarıya indirildi.</p>}
    {run.priceMode === 'STOCK' && (run.status === 'RUNNING' || run.status === 'PAUSED') && <p className="fsr-muted">Bu çalışma yalnız stok gönderir; başlatıldığı biçimde biter.</p>}
    {(run.priceHeld ?? 0) > 0 && run.priceHeldReason === 'PRICE_GUARD' && <p className="fsr-muted">{`${run.priceHeld!.toLocaleString('tr-TR')} teklifin fiyatı pazaryerindekinden çok farklı olduğu için bekletildi, ötekiler gönderildi.`}</p>}
    {(run.status === 'INCOMPLETE' || run.status === 'COMPLETED' && run.missing > 0) && <p className="fsr-note" role="note"><RrIcon name="alert" />{`${run.missing.toLocaleString('tr-TR')} teklif başarıyla gönderilemedi; Eksikleri Gönder yalnız hâlâ eksik olanları gönderir.`}</p>}
    {run.status === 'CANCELLED' && <p className="fsr-muted">{Math.max(0, run.planned - run.processed).toLocaleString('tr-TR')} teklif gönderilmeden kaldı; göndermek için yeni bir kontrol başlatın.</p>}
    {confirmResume && <Suspense fallback={null}><ResumeDialog run={run} busy={busy} onClose={() => setConfirmResume(false)} onResume={onResume} /></Suspense>}
    {missingOpen && <Suspense fallback={null}><MissingDialog runId={run.id} onClose={() => setMissingOpen(false)} onSent={() => { setMissingOpen(false); onSent() }} /></Suspense>}
    {confirmEnd && <RrModal crumb={fullStockRunTitle} title="Çalışmayı Bitir" size="sm" onClose={() => setConfirmEnd(false)} foot={<><button type="button" className="rr-btn" onClick={() => setConfirmEnd(false)}>Vazgeç</button><button type="button" className="rr-btn rr-danger" disabled={busy} onClick={() => { setConfirmEnd(false); onEnd() }}>Çalışmayı Bitir</button></>}><p className="fsr-resume">{endText(run)}</p></RrModal>}
    {run.nightly && <Suspense fallback={null}><NightlyFigures run={run} nightly={run.nightly} /></Suspense>}
    <p className="fsr-muted">Satır satır sonuçlar: <a className="fsr-link" href="/jobs">İşlem Takibi</a> › Loglar › Fiyat-Stok Gönderimleri, tetikleyici “Stok ve Fiyat Kontrolü”.</p>
  </div></section>
}
