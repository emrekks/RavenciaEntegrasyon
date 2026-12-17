import { useEffect } from 'react'
import { useToastStack } from '../shared/components/toast-stack-context'
import { takeStartedRun } from '../shared/background-runs'
import { backgroundRunPrefix, readNotificationHistory, subscribeNotificationHistory } from '../shared/notifications'

// The end of a background run this browser started (a bulk return decision) comes as a toast in the shell's column, on
// whatever screen is open: the bell holds the server's notice ("background-run:{run}"), this only shows it once. A run another
// person or device started stays a bell entry here.
export function BackgroundRunEndToast() {
  const stack = useToastStack()
  useEffect(() => {
    const look = () => {
      for (const notice of readNotificationHistory()) {
        if (!notice.id.startsWith(backgroundRunPrefix) || !takeStartedRun(notice.id)) continue
        stack.show({ kind: notice.kind, title: notice.title, message: notice.message, key: notice.id, durationMs: notice.kind === 'error' ? undefined : 8000 })
      }
    }
    look()
    return subscribeNotificationHistory(look)
  }, [stack])
  return null
}
