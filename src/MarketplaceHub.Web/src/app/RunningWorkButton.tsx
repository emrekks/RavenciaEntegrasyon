import { Suspense, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ErrorBoundary } from '../shared/components/ErrorBoundary'
import { lazyPage } from '../shared/lazy-page'
import { UiIcon } from '../shared/components/UiIcon'
import { backgroundRunsQuery, runningRuns, runningSendList, runningSendsQuery, startedRunsEvent } from '../shared/background-runs'
import { useDismissable } from '../shared/hooks/useDismissable'
import { lockPageScroll } from '../shared/hooks/useScrollLock'
import { pollUnlessRealtime, realtimeBellBackupPollMs } from '../shared/realtime-connection'
import { startedSendsEvent } from '../shared/started-sends'
import { followNotificationBell } from './notification-history-placement'
import './running-work-button.css'

// The list inside the popover: its own chunk (with its own stylesheet), loaded ahead when the pointer or focus reaches the button.
const RunningWorkList = lazyPage(() => import('./RunningWorkList').then(module => ({ default: module.RunningWorkList })))

// How often the runs and the sends are read: every 15 s while one is going on, otherwise the slow poll realtime announcements
// replace (a return job's change reads the runs again at once, queryKeys.backgroundRuns is part of the returns' key family; a
// job's change reads the sends, which are under the jobs root).
const idlePoll = pollUnlessRealtime(60_000, realtimeBellBackupPollMs)

// The Çalışanlar button (owner, 18 Dec 2026: an icon of its own right of the bell, "arka plan işlemi gibi" animation): the
// "background tasks" glyph stays still; while background work runs a thin ring turns around it (a static partial ring under
// reduced motion) and a count shows like the bell's. A press opens a small popover of the same family as the bell's (Esc and a press outside close it); like
// the bell's it is drawn on the document body: the top bar moves with a transform, which would make "fixed" follow the bar.
export function RunningWorkButton({ onNavigate }: { onNavigate: (href: string) => void }) {
  const [open, setOpen] = useState(false)
  const wrapRef = useRef<HTMLDivElement>(null)
  const popoverRef = useRef<HTMLDivElement>(null)
  const client = useQueryClient()
  const runs = useQuery({ ...backgroundRunsQuery, refetchInterval: query => runningRuns(query.state.data).length > 0 ? 15_000 : idlePoll() })
  const sends = useQuery({ ...runningSendsQuery, refetchInterval: query => runningSendList(query.state.data).length > 0 ? 15_000 : idlePoll() })
  // Only the work going on now (owner, 20 Dec 2026: "sonuçlar bildirim kutusunda olsun, buradan kalksın"): a run that ended
  // leaves the list and the count as soon as it is read, its result is the bell's notice. A failed or odd answer never takes
  // the top bar down: no runs, no sends.
  const runList = runningRuns(runs.data)
  const sendList = runningSendList(sends.data)
  const running = runList.length + sendList.length
  // Opening reads both again unless they were just read: what the popover lists is what goes on now.
  const toggle = () => {
    if (!open) for (const queryKey of [backgroundRunsQuery.queryKey, runningSendsQuery.queryKey]) void client.refetchQueries({ queryKey, exact: true, stale: true })
    setOpen(!open)
  }
  // A screen started a send and follows it: read the sends at once, so the count shows it. The same for a run of invoices.
  useEffect(() => {
    const read = () => void client.invalidateQueries({ queryKey: runningSendsQuery.queryKey, exact: true })
    const readRuns = () => void client.invalidateQueries({ queryKey: backgroundRunsQuery.queryKey, exact: true })
    window.addEventListener(startedSendsEvent, read)
    window.addEventListener(startedRunsEvent, readRuns)
    return () => { window.removeEventListener(startedSendsEvent, read); window.removeEventListener(startedRunsEvent, readRuns) }
  }, [client])
  useDismissable(open, [wrapRef, popoverRef], () => setOpen(false))
  // Placed under the button before the browser paints (a phone's sheet is placed by CSS, like the bell's).
  useLayoutEffect(() => open ? followNotificationBell(() => wrapRef.current, () => popoverRef.current) : undefined, [open])
  // On a phone the popover is a card over a dimmed page: the page behind does not scroll. The focus moves into it so Tab reaches its buttons.
  useEffect(() => {
    if (!open) return undefined
    popoverRef.current?.focus({ preventScroll: true })
    return typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 760px)').matches ? lockPageScroll(true) : undefined
  }, [open])
  const preload = () => void RunningWorkList.preload()
  return <div ref={wrapRef} className="rv-topbar-notifications rv-topbar-running">
    <button type="button"
      className={`rv-topbar-notification-trigger rv-topbar-running-trigger${running > 0 ? ' is-running' : ''}`}
      aria-label="Çalışanlar"
      title={running > 0 ? `Çalışanlar: ${running} iş sürüyor` : 'Çalışan iş yok'}
      aria-haspopup="dialog"
      aria-expanded={open}
      aria-controls="rv-running-popover"
      onPointerEnter={preload}
      onFocus={preload}
      onClick={toggle}>
      {running > 0 && <svg className="rv-running-ring" viewBox="0 0 36 36" aria-hidden="true" focusable="false">
        <circle className="rv-running-ring-track" cx="18" cy="18" r="15" />
        <circle className="rv-running-ring-arc" cx="18" cy="18" r="15" />
      </svg>}
      <UiIcon name="tasks" size={18} />
      {running > 0 && <span key={running} className="rv-topbar-running-count" aria-label={`${running} çalışan işlem`}>{running > 99 ? '99+' : running}</span>}
    </button>
    {open && createPortal(<>
      <div className="rv-notification-dim" aria-hidden="true" onClick={() => setOpen(false)} />
      <div ref={popoverRef} id="rv-running-popover" className="rv-notification-history rv-running-popover" role="dialog" aria-label="Çalışanlar" tabIndex={-1}>
        <div className="rv-running-heading"><span className="rv-running-title"><strong>Çalışanlar</strong>{running > 0 && <b aria-label={`${running} çalışan işlem`}>{running}</b>}</span></div>
        <ErrorBoundary title="Çalışanlar Açılamadı">
          <Suspense fallback={null}><RunningWorkList runs={runList} sends={sendList} loading={runs.isLoading || sends.isLoading} onOpen={href => { setOpen(false); onNavigate(href) }} /></Suspense>
        </ErrorBoundary>
      </div>
    </>, document.body)}
  </div>
}
