import { useEffect, useEffectEvent, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { api, ApiRequestError, backgroundPollHeaders, type Me } from '../shared/api'
import { onViewOnlyTold, supportViewOnlyTitle, tellViewOnly, type SupportView } from '../shared/support-view'
// With the strip, so that the way back needs no download of its own.
import '../shared/support-leave'
import './support-strip.css'

// The strip over a firm's panel while the installation's administrator looks at it (Admin Paneli, Yönet, Paneline Gir): whose panel this
// is, that only its settings may be changed, the time left and the way back. It stands over every window and works while one is open.
const tickMs = 1_000
const lookEveryMs = 60_000
const lateLookEveryMs = 10_000
const toldMs = 5_000

/** The time left as the strip says it: whole minutes, the last one in seconds. */
export function timeLeft(endsAt: string, now = Date.now()) {
  const seconds = Math.max(0, Math.ceil((Date.parse(endsAt) - now) / 1000))
  return seconds >= 60 ? `${Math.min(60, Math.ceil(seconds / 60))} dk` : `${seconds} sn`
}

const closedControl = (target: Element) => { const control = target.closest('[data-write]'); return control?.getAttribute('data-write') === 'setting' ? null : control }

/** onLeave(true): the browser is out of the firm's panel already, there is nothing to end. */
export function SupportStrip({ view, onLeave }: { view: SupportView; onLeave: (ownOpen?: boolean) => void }) {
  const [left, setLeft] = useState(() => timeLeft(view.endsAt))
  const [told, setTold] = useState(0)
  const stripRef = useRef<HTMLDivElement>(null)

  // The server's clock decides, not this device's: it is asked every minute (it also ends after 15 idle minutes) and when the time is up.
  const look = useEffectEvent(async () => {
    const late = Date.parse(view.endsAt) <= Date.now()
    try {
      const { support } = await api<Me>('/me', { headers: backgroundPollHeaders })
      if (support?.tenantName !== view.tenantName) onLeave(true)
    } catch (error) {
      // Without an answer the firm's page stays only while its time lasts.
      if (late || error instanceof ApiRequestError && error.status === 401) onLeave()
    }
  })
  useEffect(() => {
    let looked = Date.now()
    const tick = () => {
      setLeft(timeLeft(view.endsAt))
      if (document.visibilityState !== 'visible') return
      const wait = Date.parse(view.endsAt) > Date.now() ? lookEveryMs : looked < Date.parse(view.endsAt) ? 0 : lateLookEveryMs
      if (Date.now() - looked < wait) return
      looked = Date.now()
      void look()
    }
    const shown = () => { if (document.visibilityState === 'visible') { looked = 0; tick() } }
    const timer = window.setInterval(tick, tickMs)
    document.addEventListener('visibilitychange', shown)
    return () => { window.clearInterval(timer); document.removeEventListener('visibilitychange', shown) }
  }, [view.endsAt])

  // A control that changes something carries data-write (on itself or around it): here its press is taken before the screen hears it.
  // One that changes a setting carries data-write="setting" (settingWrite) and works.
  useEffect(() => {
    const locked = (event: Event) => event.target instanceof Element ? closedControl(event.target) : null
    const refuse = (event: Event) => { if (!locked(event)) return; event.preventDefault(); event.stopPropagation(); tellViewOnly() }
    const mark = (event: Event) => { const control = locked(event); if (!control || control.ariaDisabled === 'true') return; control.setAttribute('aria-disabled', 'true'); control.setAttribute('title', supportViewOnlyTitle) }
    for (const name of ['click', 'submit']) document.addEventListener(name, refuse, true)
    for (const name of ['pointerover', 'focusin']) document.addEventListener(name, mark, true)
    return () => {
      for (const name of ['click', 'submit']) document.removeEventListener(name, refuse, true)
      for (const name of ['pointerover', 'focusin']) document.removeEventListener(name, mark, true)
    }
  }, [])
  useEffect(() => onViewOnlyTold(() => setTold(count => count + 1)), [])
  useEffect(() => {
    if (!told) return
    const timer = window.setTimeout(() => setTold(0), toldMs)
    return () => window.clearTimeout(timer)
  }, [told])

  // The phone's filter sheets and some tips open in the browser's top layer, over any z-index: the strip stands there too, always last.
  useEffect(() => {
    const strip = stripRef.current
    if (!strip || typeof strip.showPopover !== 'function') return
    strip.showPopover()
    const raise = (event: Event) => { if (event.target !== strip && (event as ToggleEvent).newState === 'open' && strip.isConnected) { strip.hidePopover(); strip.showPopover() } }
    document.addEventListener('toggle', raise, true)
    return () => document.removeEventListener('toggle', raise, true)
  }, [])

  return createPortal(<div ref={stripRef} className="rv-support-strip" popover="manual" role="region" aria-label="Firma Paneli">
    <svg width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d="M12 3l7 3v5c0 4.5-3 8.2-7 10-4-1.8-7-5.5-7-10V6l7-3z" /></svg>
    <span className="rv-support-who"><strong title={view.tenantName}>{view.tenantName}</strong><small>Yalnız Ayarlar Değişir</small></span>
    <span className="rv-support-left"><span className="rv-support-left-word">Kalan </span>{left}</span>
    <button type="button" className="rv-support-leave" onClick={() => onLeave()}>Kendi Panelime Dön</button>
    {told > 0 && <span key={told} className="rv-support-told" role="alert">{supportViewOnlyTitle}</span>}
  </div>, document.body)
}
