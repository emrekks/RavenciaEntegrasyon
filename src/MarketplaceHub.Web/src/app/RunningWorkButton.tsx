import { lazy, Suspense, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { useQuery } from '@tanstack/react-query'
import { UiIcon } from '../shared/components'
import { backgroundRunsQuery, runningRunCount } from '../shared/background-runs'
import { useDismissable } from '../shared/hooks/useDismissable'
import { lockPageScroll } from '../shared/hooks/useScrollLock'
import { pollUnlessRealtime, realtimeBellBackupPollMs } from '../shared/realtime-connection'
import { followNotificationBell } from './notification-history-placement'
import './running-work-button.css'

// The list inside the popover: its own chunk (with its own stylesheet), loaded ahead when the pointer or focus reaches the button.
const loadRunningWorkList = () => import('./RunningWorkList')
const RunningWorkList = lazy(() => loadRunningWorkList().then(module => ({ default: module.RunningWorkList })))

// How often the runs are read: every 15 s while one is going on, otherwise the slow poll realtime announcements replace
// (a return job's change reads them again at once, queryKeys.backgroundRuns is part of the returns' key family).
const idlePoll = pollUnlessRealtime(60_000, realtimeBellBackupPollMs)

// The Çalışanlar button (owner, 18 Dec 2026: "Çalışanları bir başka icon yap, bildirimlerin sağında olsun, animasyonu olsun
// dönsün"): right of the bell. Idle it is a still icon; while background work runs the icon turns slowly and a count shows
// like the bell's. A press opens a small popover of the same family as the bell's (Esc and a press outside close it); like
// the bell's it is drawn on the document body: the top bar moves with a transform, which would make "fixed" follow the bar.
export function RunningWorkButton({ onNavigate }: { onNavigate: (href: string) => void }) {
  const [open, setOpen] = useState(false)
  const wrapRef = useRef<HTMLDivElement>(null)
  const popoverRef = useRef<HTMLDivElement>(null)
  const runs = useQuery({ ...backgroundRunsQuery, refetchInterval: query => runningRunCount(query.state.data) > 0 ? 15_000 : idlePoll() })
  // A failed or odd answer never takes the top bar down: no runs.
  const runList = Array.isArray(runs.data) ? runs.data : []
  const running = runningRunCount(runList)
  useDismissable(open, [wrapRef, popoverRef], () => setOpen(false))
  // Placed under the button before the browser paints (a phone's sheet is placed by CSS, like the bell's).
  useLayoutEffect(() => open ? followNotificationBell(() => wrapRef.current, () => popoverRef.current) : undefined, [open])
  // On a phone the popover is a card over a dimmed page: the page behind does not scroll. The focus moves into it so Tab reaches its buttons.
  useEffect(() => {
    if (!open) return undefined
    popoverRef.current?.focus({ preventScroll: true })
    return typeof window.matchMedia === 'function' && window.matchMedia('(max-width: 760px)').matches ? lockPageScroll(true) : undefined
  }, [open])
  const preload = () => void loadRunningWorkList()
  return <div ref={wrapRef} className="rv-topbar-notifications rv-topbar-running">
    <button type="button"
      className={`rv-topbar-notification-trigger rv-topbar-running-trigger${running > 0 ? ' is-running' : ''}`}
      aria-label="Çalışanlar"
      title="Çalışanlar"
      aria-haspopup="dialog"
      aria-expanded={open}
      aria-controls="rv-running-popover"
      onPointerEnter={preload}
      onFocus={preload}
      onClick={() => setOpen(current => !current)}>
      <UiIcon name="refresh" size={18} />
      {running > 0 && <span className="rv-topbar-running-count" aria-label={`${running} çalışan işlem`}>{running > 99 ? '99+' : running}</span>}
    </button>
    {open && createPortal(<>
      <div className="rv-notification-dim" aria-hidden="true" onClick={() => setOpen(false)} />
      <div ref={popoverRef} id="rv-running-popover" className="rv-notification-history rv-running-popover" role="dialog" aria-label="Çalışanlar" tabIndex={-1}>
        <div className="rv-running-heading"><span className="rv-running-title"><strong>Çalışanlar</strong>{running > 0 && <b aria-label={`${running} çalışan işlem`}>{running}</b>}</span></div>
        <Suspense fallback={null}><RunningWorkList runs={runList} loading={runs.isLoading} onOpen={href => { setOpen(false); onNavigate(href) }} /></Suspense>
      </div>
    </>, document.body)}
  </div>
}
