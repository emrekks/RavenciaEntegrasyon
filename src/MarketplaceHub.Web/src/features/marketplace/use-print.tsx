import { useState } from 'react'
import { MessageToast } from '../../shared/components/NoticeToast'
import { isNativeApp } from '../../shared/native-app'

/**
 * A window's Yazdır button: `print` runs a printPage() or printHtml() call and resolves whether printing was started. In the app a
 * failure is told by `printNotice` (drawn inside the window); a browser shows its own dialog and says nothing here, as always.
 */
export function usePrint() {
  const [failed, setFailed] = useState(false)
  const print = async (run: () => Promise<boolean>) => {
    setFailed(false)
    const started = await run().catch(() => false)
    if (!started && isNativeApp()) setFailed(true)
    return started
  }
  return { print, printNotice: failed && <MessageToast kind="error" message="Yazdırma başlatılamadı." onClose={() => setFailed(false)} /> }
}
