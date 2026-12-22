import { useRef, useState } from 'react'
import { MessageToast } from '../../shared/components/NoticeToast'
import { isNativeApp } from '../../shared/native-app'

/**
 * A window's Yazdır button: `print` runs a printPage() or printHtml() call and resolves whether this press started printing; a press
 * while the last one is still pending does nothing. In the app a failure is told by `printNotice` (drawn inside the window); a
 * browser shows its own dialog, and an error there is thrown on to the console.
 */
export function usePrint() {
  const [failed, setFailed] = useState(false)
  const pending = useRef(false)
  const print = async (run: () => Promise<boolean>) => {
    if (pending.current) return false
    pending.current = true
    setFailed(false)
    try {
      const started = await run()
      if (!started && isNativeApp()) setFailed(true)
      return started
    } catch (error) {
      if (!isNativeApp()) throw error
      setFailed(true)
      return false
    } finally { pending.current = false }
  }
  return { print, printNotice: failed && <MessageToast kind="error" message="Yazdırma başlatılamadı." onClose={() => setFailed(false)} /> }
}
