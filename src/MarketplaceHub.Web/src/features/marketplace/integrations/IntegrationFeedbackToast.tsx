import { useEffect } from 'react'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { appendNotification, inferNotificationTarget, isExternalWriteMessage, notificationLinks } from '../../../shared/notifications'
import { IntegrationFeedback } from '../shared'

// A connection's notices name the connection: its marketplace and store come from the connection already loaded.
export function IntegrationFeedbackToast({ feedback, connectionId, onClose }: { feedback: IntegrationFeedback | null; connectionId?: string; onClose: () => void }) {
  useEffect(() => {
    if (!feedback) return
    const scopedConnectionId = feedback.context?.connectionId ?? connectionId
    // A notice about the connection itself opens that connection, not the list of every integration.
    const inferred = inferNotificationTarget(feedback.message)
    const connectionTarget = scopedConnectionId && (
      !inferred || inferred.href === '/integrations'
    ) ? {
      href: notificationLinks.connection(scopedConnectionId, isExternalWriteMessage(feedback.message) ? 'yaz' : undefined),
      label: 'Entegrasyona Git'
    } : undefined
    const target = feedback.target !== undefined ? feedback.target : feedback.context?.target !== undefined ? feedback.context.target : connectionTarget
    appendNotification({ ...feedback.context, connectionId: scopedConnectionId, title: feedback.title ?? feedback.context?.title, message: feedback.message, kind: feedback.kind, target, details: feedback.details ?? feedback.context?.details })
  }, [feedback, connectionId])
  if (!feedback) return null
  return <NoticeToast key={`${feedback.kind}:${feedback.message}`} kind={feedback.kind} title={feedback.title} message={feedback.message} onClose={onClose} durationMs={5000} />
}
