import { useContext, useEffect, useRef, useState, type CSSProperties } from 'react'
import { createPortal } from 'react-dom'
import { appendNotification, notificationError, type NotificationContext } from '../notifications'
import { composeNotice } from '../notice-copy'
import { finishedEarlierTitle, isFinishedEarlier, isStillRunning, stillRunningTitle } from '../idempotency'
import { isAbortedRequest } from '../api/abort'
import type { ToastReport } from '../toast-report'
import type { ToastAction } from '../toast-stack'
import { ToastReportView } from './ToastReportView'
import { ToneIcon } from './ToneIcon'
import { ToastViewportContext } from './toast-stack-context'
import { UiIcon } from './UiIcon'
import './notice-toast.css'
import { messageOf } from '../message-of'

export type NoticeToastKind = 'success' | 'error' | 'info' | 'warning' | 'pending'

// A top-right notification of the panel. Inside the shell it is drawn into the shared toast column, below the toasts
// already shown. Tone shows only in the icon tile and the countdown bar, the card itself always follows the theme.
export function NoticeToast({ kind, message, lines, report, title, action, onClose, onExpandedChange, durationMs, className }: {
  kind: NoticeToastKind
  message: string
  /** Several outcomes (one per marketplace) shown as a list instead of one run-on paragraph. */
  lines?: readonly string[]
  /** The same outcomes as one block per marketplace with short rows (toast-report.ts); drawn instead of `lines`. */
  report?: ToastReport
  title?: string
  /** A button that leads to the fix ("Düzelt"): it runs, then the toast closes. */
  action?: ToastAction
  onClose?: () => void
  /** Whether a row of the report is open, so the owner of the timer can hold it while it is read. */
  onExpandedChange?: (expanded: boolean) => void
  durationMs?: number
  className?: string
}) {
  const failed = kind === 'error'
  const several = !!lines && lines.length > 1
  // Title and body follow the wording policy (notice-copy.ts): a body never repeats its title.
  const copy = composeNotice(kind, title, several || report ? '' : lines?.[0] ?? message)
  const viewport = useContext(ToastViewportContext)
  const toast = <div
    className={['app-toast', `app-toast-${kind}`, report && 'app-toast-report', className].filter(Boolean).join(' ')}
    role={failed ? 'alert' : 'status'}
    aria-live={failed ? 'assertive' : 'polite'}
    aria-busy={kind === 'pending' || undefined}
    style={durationMs ? { '--app-toast-duration': `${durationMs}ms` } as CSSProperties : undefined}
  >
    <span className="app-toast-icon" aria-hidden="true">
      {kind === 'pending'
        ? <svg className="app-toast-spinner"
          viewBox="0 0 24 24"
          width="20"
          height="20"
          fill="none"
          stroke="currentColor"
          strokeWidth="2.25"
          strokeLinecap="round">
          <circle cx="12" cy="12" r="8.5" opacity=".25" />
          <path d="M12 3.5a8.5 8.5 0 0 1 8.5 8.5" />
        </svg>
        : <ToneIcon kind={kind} />}
    </span>
    <div className="app-toast-content">
      <strong>{copy.title}</strong>
      {several && !report
        ? <ul className="app-toast-lines">{lines.map((line, index) => <li key={index}>{line}</li>)}</ul>
        : !report && copy.body && <p>{copy.body}</p>}
    </div>
    {onClose && <button type="button" className="app-toast-close" onClick={onClose} aria-label="Bildirimi kapat"><UiIcon name="close" size={16} /></button>}
    {report && <ToastReportView report={report} onExpandedChange={onExpandedChange} />}
    {action && <div className="app-toast-actions"><button type="button" className="app-toast-action" onClick={() => { action.run(); onClose?.() }}>{action.label}</button></div>}
    {(durationMs || kind === 'pending') && <span className="app-toast-track" aria-hidden="true"><span className="app-toast-progress" /></span>}
  </div>
  return viewport ? createPortal(toast, viewport) : toast
}

// A plain message in the tone its caller names (A-7, scan 25 Nov 2026): the tone used to be guessed from the wording,
// and a marketplace's own error text rarely holds the words the check looks for, so a refusal showed green. The caller names the kind.
export function MessageToast({ message, onClose, kind }: { message: string; onClose: () => void; kind: 'success' | 'error' | 'info' | 'warning' }) {
  const durationMs = kind === 'info' ? 7000 : 5500
  const onCloseRef = useRef(onClose)
  useEffect(() => { onCloseRef.current = onClose })
  useEffect(() => {
    const timeout = window.setTimeout(() => onCloseRef.current(), durationMs)
    return () => window.clearTimeout(timeout)
  }, [message, durationMs])
  return <NoticeToast key={`${kind}:${message}`} kind={kind} message={message} onClose={onClose} durationMs={durationMs} />
}

/** An action's error as a toast that also goes to the notification history; it hides itself after eight seconds. */
export function ErrorToast({ error, title, onDismiss, context }: { error: unknown; title?: string; onDismiss?: () => void; context?: NotificationContext }) {
  // A request the panel stopped itself (the query left the screen, sign-out) did not fail: no toast, no history entry.
  const message = error && !isAbortedRequest(error) ? messageOf(error, 'İşlem tamamlanamadı.') : ''
  const [hiddenMessage, setHiddenMessage] = useState('')
  const contextRef = useRef(context)
  const errorRef = useRef(error)
  useEffect(() => { contextRef.current = context; errorRef.current = error })
  // "Still running" (409 IDEMPOTENCY_IN_PROGRESS) is not a failure: the first attempt is being handled, so it is told
  // in an information tone under its own title. So is "done, answer not kept".
  const calmTitle = isStillRunning(error) ? stillRunningTitle : isFinishedEarlier(error) ? finishedEarlierTitle : undefined
  useEffect(() => {
    if (!message) return
    // The title says what failed ("Kategoriler Yüklenemedi"); the server's code goes to the Ayrıntı rows.
    appendNotification({ ...contextRef.current, title: calmTitle ?? title ?? contextRef.current?.title, message, kind: calmTitle ? 'info' : 'error', code: contextRef.current?.code ?? notificationError(errorRef.current, message).code })
    const timeout = window.setTimeout(() => setHiddenMessage(message), 8000)
    return () => window.clearTimeout(timeout)
  }, [message, title, calmTitle])
  // Cleared: the same failure later is a new one and shows again.
  if (!message && hiddenMessage) setHiddenMessage('')
  if (!message || hiddenMessage === message) return null
  return <NoticeToast kind={calmTitle ? 'info' : 'error'} title={calmTitle ?? title} message={message} durationMs={8000} onClose={() => { setHiddenMessage(message); onDismiss?.() }} />
}
