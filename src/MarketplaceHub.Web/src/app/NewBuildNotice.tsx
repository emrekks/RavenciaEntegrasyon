import { useContext, useEffect, useState } from 'react'
import { createPortal } from 'react-dom'
import { ToastViewportContext } from '../shared/components/toast-stack-context'
import { UiIcon } from '../shared/components/UiIcon'
import { ownBuildEntry, watchForNewBuild } from '../shared/new-build'
import { useRootMark } from '../shared/root-mark'
import { RrModal } from '../shared/ui/rr-components'

// "Yeni Sürüm Hazır · Yenile" in the toast column when the server runs a newer build than this tab. It stays until it is closed (then
// only a still newer build brings it back) and never reloads by itself. It is a small pill at the bottom centre of the screen, above the phone's
// dock on a phone (the page then keeps room for it under its content: html[data-rv-new-build]), and is not drawn while a window or the
// phone's menu is open (notice-toast.css). It is no notification: the bell does not keep it.

const reloadPage = () => window.location.reload()

// Set once the panel's own question was answered with "leave". This listener is put on the window before any screen's guard: the browser
// runs them in that order (capture does not come first for this event in Chrome), so it keeps the guards from asking again.
let leaving = false
window.addEventListener('beforeunload', event => { if (leaving) event.stopImmediatePropagation() })

// The guards of the open screens answer the browser's "leave the page?" event; asked here first, so the panel's own window puts the
// question (iPhone browsers put none) and the browser does not put it a second time.
function hasUnsavedWork() {
  const question = new Event('beforeunload', { cancelable: true })
  window.dispatchEvent(question)
  return question.defaultPrevented
}

export function NewBuildNotice({ own = ownBuildEntry, reload = reloadPage }: { own?: string | null; reload?: () => void }) {
  const viewport = useContext(ToastViewportContext)
  const [waiting, setWaiting] = useState<string | null>(null)
  const [closed, setClosed] = useState<string | null>(null)
  const [asking, setAsking] = useState(false)
  useEffect(() => own ? watchForNewBuild(own, setWaiting) : undefined, [own])
  const leave = () => { leaving = true; reload() }
  const shown = waiting !== null && waiting !== closed
  useRootMark('data-rv-new-build', shown ? '' : null)
  if (!viewport || !shown) return null
  return <>
    {createPortal(<div className="app-toast app-toast-build" role="status">
      <UiIcon name="refresh" size={18} />
      <strong>Yeni Sürüm Hazır</strong>
      <button type="button" className="app-toast-action" onClick={() => hasUnsavedWork() ? setAsking(true) : reload()}>Yenile</button>
      <button type="button" className="app-toast-close" aria-label="Yeni sürüm uyarısını kapat" onClick={() => setClosed(waiting)}><UiIcon name="close" size={16} /></button>
    </div>, viewport)}
    {asking && <RrModal title="Kaydedilmemiş Değişiklikler" size="sm" onClose={() => setAsking(false)} foot={<>
      <span className="rr-note" />
      <button type="button" className="rr-btn" onClick={() => setAsking(false)} data-autofocus>Sayfada Kal</button>
      <button type="button" className="rr-btn rr-solid" onClick={leave}>Değişiklikleri Bırak</button>
    </>}><p className="rr-lead">Kaydedilmemiş değişiklikler var. Sayfayı yenilerseniz bu değişiklikler kaybolur.</p></RrModal>}
  </>
}
