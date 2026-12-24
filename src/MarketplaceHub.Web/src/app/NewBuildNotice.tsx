import { useContext, useEffect, useLayoutEffect, useState } from 'react'
import { createPortal } from 'react-dom'
import { ToastViewportContext } from '../shared/components/toast-stack-context'
import { UiIcon } from '../shared/components/UiIcon'
import { ownBuildEntry, watchForNewBuild } from '../shared/new-build'
import { useRootMark } from '../shared/root-mark'
import { RrModal } from '../shared/ui/rr-modal'
import './new-build-notice.css'

// "Yeni Sürüm Hazır" when the server runs a newer build than this tab: one thin line at the bottom centre of the screen (above the phone's
// dock) with Yenile alone; what the build brings is in the Sürüm Notları window (owner, 24 Dec 2026). It stays until the page is reloaded
// and never reloads by itself. It is not drawn while a window or the phone's menu is open or a page's own bar of buttons is
// at the bottom edge (new-build-notice.css), and the bell does not keep it.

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

// On a phone the page keeps room under its content for the card (html[data-rv-new-build]): its height, as last drawn. A window that hides it does not take the
// room back, or a page scrolled to its end would jump.
function useCardSpace(card: HTMLElement | null) {
  useLayoutEffect(() => {
    if (!card) return
    const root = document.documentElement
    const write = () => {
      const height = Math.ceil(card.getBoundingClientRect().height)
      if (height) root.style.setProperty('--rv-new-build-space', `${height}px`)
    }
    write()
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(write)
    observer?.observe(card)
    return () => { observer?.disconnect(); root.style.removeProperty('--rv-new-build-space') }
  }, [card])
}

export function NewBuildNotice({ own = ownBuildEntry, reload = reloadPage }: { own?: string | null; reload?: () => void }) {
  const viewport = useContext(ToastViewportContext)
  const [waiting, setWaiting] = useState<string | null>(null)
  const [asking, setAsking] = useState(false)
  const [card, setCard] = useState<HTMLElement | null>(null)
  useEffect(() => own ? watchForNewBuild(own, setWaiting) : undefined, [own])
  const leave = () => { leaving = true; reload() }
  const shown = waiting !== null
  useRootMark('data-rv-new-build', shown ? '' : null)
  useCardSpace(shown && viewport ? card : null)
  if (!viewport || !shown) return null
  return <>
    {createPortal(<section ref={setCard} className="rv-build-card" role="status" aria-label="Yeni Sürüm Hazır">
      <UiIcon name="refresh" size={16} />
      <span>Yeni Sürüm Hazır</span>
      <button type="button" className="rv-build-reload" onClick={() => hasUnsavedWork() ? setAsking(true) : reload()}>Yenile</button>
    </section>, viewport)}
    {asking && <RrModal title="Kaydedilmemiş Değişiklikler" size="sm" onClose={() => setAsking(false)} foot={<>
      <span className="rr-note" />
      <button type="button" className="rr-btn" onClick={() => setAsking(false)} data-autofocus>Sayfada Kal</button>
      <button type="button" className="rr-btn rr-solid" onClick={leave}>Değişiklikleri Bırak</button>
    </>}><p className="rr-lead">Kaydedilmemiş değişiklikler var. Sayfayı yenilerseniz bu değişiklikler kaybolur.</p></RrModal>}
  </>
}
