import { useRef, useState } from 'react'
import { MessageToast } from '../../shared/components/NoticeToast'
import { isNativeApp } from '../../shared/native-app'

/**
 * A window's Yazdır button: `print` runs a printPage() or printHtml() call and resolves whether this press started printing; a press
 * while the last one is still pending does nothing. Printing that did not start (a popup the browser blocked, a failure in the app) is
 * told by `printNotice` (drawn inside the window); an error thrown in a browser goes on to the console.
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
      if (!started) setFailed(true)
      return started
    } catch (error) {
      if (!isNativeApp()) throw error
      setFailed(true)
      return false
    } finally { pending.current = false }
  }
  return { print, printNotice: failed && <MessageToast kind="error" message={`Yazdırma başlatılamadı.${isNativeApp() ? '' : ' Tarayıcı yeni pencereyi engelledi; bu siteye açılır pencere izni verin.'}`} onClose={() => setFailed(false)} /> }
}
