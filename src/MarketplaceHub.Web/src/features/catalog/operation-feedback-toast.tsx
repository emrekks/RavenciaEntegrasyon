import { useEffect, useId, useMemo } from 'react'
import { useToastStack } from '../../shared/components/toast-stack-context'
import { appendNotification, normalizeNotificationKind, noticeRecord, type NotificationContext, type NotificationDetail } from '../../shared/notifications'
import type { ToastAction, ToastInput } from '../../shared/toast-stack'
import type { ToastReport } from '../../shared/toast-report'

export const OPERATION_FEEDBACK_TOAST_DURATION_MS = 3500

export type OperationFeedback = {
  message: string
  kind: 'success' | 'error' | 'info' | 'warning'
  persistent?: boolean
  /** A structured result (save + publish): its own title, one line per marketplace, and its own reading time. */
  title?: string
  lines?: readonly string[]
  /** The same result as one block per marketplace; the toast draws it instead of the lines, the history keeps the lines. */
  report?: ToastReport
  durationMs?: number
  /** A slot in the toast column: the next feedback with the same key takes this one's place (a running save its result). */
  key?: string
  /** What the notification history keeps beyond the toast: marketplace, store, the product or order, the failure code. */
  context?: NotificationContext
  /**
   * Whether the history keeps it whatever its wording: true for a final result, false for a "still running" note (the
   * wording policy then decides). Unset, a finished warning (a skipped card, a partial result) is kept.
   */
  record?: boolean
  /** A button on the toast that leads to the fix ("Düzelt"); the history keeps the message only. */
  action?: ToastAction
}

// One line per marketplace ("Pazarama: 3 kart kuyruğa alındı") becomes one Ayrıntı row named after the marketplace.
function feedbackLineDetails(lines: readonly string[] | undefined): NotificationDetail[] {
  return (lines ?? []).map(line => {
    const match = /^([^:]{2,32}):\s+(.+)$/su.exec(line.trim())
    return match ? { label: match[1].trim(), value: match[2].trim() } : { label: 'Sonuç', value: line.trim() }
  })
}

/** The toast's notification: its own title, the sentence, and whatever the screen knows about where and what. */
export function recordOperationFeedback(feedback: OperationFeedback) {
  const context = feedback.context ?? {}
  // A result drawn as blocks keeps the blocks (the history draws them as the toast did) instead of a row per line.
  const details = [...(feedback.report ? [] : feedbackLineDetails(feedback.lines)), ...(context.details ?? [])]
  // D-8: the wording policy keeps no warning, so a finished warning or partial result is recorded here, as the job
  // outcome notices do; a persistent one is work in progress and stays a toast.
  const record = noticeRecord(feedback.record ?? context.record, `${feedback.title ?? context.title ?? ''} ${feedback.message}`, feedback.kind, feedback.persistent)
  return appendNotification({ ...context, title: feedback.title ?? context.title, message: feedback.message, kind: feedback.kind, details: details.length > 0 ? details : undefined, report: feedback.report, record })
}

/** How an operation's feedback looks as a toast. */
export function operationFeedbackToast(feedback: OperationFeedback): ToastInput {
  // A structured result names its own tone: "kuyruğa alındı" in a line must not turn a started publication blue.
  const kind = feedback.title ? feedback.kind : normalizeNotificationKind(feedback.message, feedback.kind)
  return {
    // A persistent info toast is work in progress; a persistent warning or error (a partial or refused send) is a finished result
    // that stays until closed, also after its screen is left.
    kind: feedback.persistent && feedback.kind === 'info' ? 'pending' : kind,
    title: feedback.title ?? (/yayın uyarısı/iu.test(feedback.message) ? 'Yayın Uyarısı' : undefined),
    message: feedback.message,
    lines: feedback.lines,
    report: feedback.report,
    ...(feedback.action ? { action: feedback.action } : {}),
    durationMs: feedback.persistent ? undefined : feedback.durationMs ?? OPERATION_FEEDBACK_TOAST_DURATION_MS,
    key: feedback.key
  }
}

/**
 * Feedback of a screen's operations in the shell's toast column: each one lands below the toasts already shown and goes
 * to the notification history. A running (pending) toast the screen left on screen is taken away when it closes.
 */
export function useOperationFeedbackToasts() {
  const stack = useToastStack()
  const owner = useId()
  useEffect(() => () => stack.dismissWhere(item => item.owner === owner && item.kind === 'pending'), [stack, owner])
  return useMemo(() => ({
    show: (feedback: OperationFeedback) => {
      recordOperationFeedback(feedback)
      stack.show({ ...operationFeedbackToast(feedback), owner })
    },
    /** A result that arrives after the screen may be gone (a followed marketplace job): no owner, so it is not taken away. */
    showDetached: (feedback: OperationFeedback) => {
      recordOperationFeedback(feedback)
      stack.show(operationFeedbackToast(feedback))
    },
    /** Takes away the toast in a key's slot. */
    dismiss: (key: string) => stack.dismissKey(key),
    /** Takes away the error toasts this screen showed (the form was edited after them). */
    dismissErrors: () => stack.dismissWhere(item => item.owner === owner && item.kind === 'error')
  }), [stack, owner])
}
