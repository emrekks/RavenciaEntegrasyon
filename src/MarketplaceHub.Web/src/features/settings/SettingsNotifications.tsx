import { useEffect, useState } from 'react'
import { NoticeToast } from '../../shared/components/NoticeToast'
import { appendNotification } from '../../shared/notifications'

const toastDurationMs = 5500

export type SettingsNoticeKind = 'success' | 'error' | 'info' | 'warning'
export type SettingsNoticeState = { message: string; kind: SettingsNoticeKind }

// Result message of a settings page, shown as the panel's standard notification. The caller always says whether it
// is a success, a failure or a note (W9): a server error text must never be guessed into a green success from its
// wording.
// Every notice object is one result: the same words again (the same step done twice) are a new object and show again.
export function SettingsNotice({ notice }: { notice: SettingsNoticeState }) {
  // Which showing this is, for the toast's own countdown; 0 while hidden.
  const [shown, setShown] = useState(0)
  useEffect(() => {
    appendNotification(notice.message, notice.kind)
    setShown(Date.now())
    const timeout = window.setTimeout(() => setShown(0), toastDurationMs)
    return () => window.clearTimeout(timeout)
  }, [notice])
  return shown ? <NoticeToast key={shown} {...notice} onClose={() => setShown(0)} durationMs={toastDurationMs} /> : null
}
