import { useContext, useEffect, useLayoutEffect, useState } from 'react'
import { createPortal } from 'react-dom'
import { ToastViewportContext } from '../shared/components/toast-stack-context'
import { UiIcon } from '../shared/components/UiIcon'
import { useMediaQuery } from '../shared/hooks/useMediaQuery'
import { ownBuildEntry, watchForNewBuild } from '../shared/new-build'
import { knownReleaseNoteIds, readCardNotes, type CardNotes } from '../shared/release-notes'
import { openReleaseNotes } from '../shared/release-notes-seen'
import { useRootMark } from '../shared/root-mark'
import { RrModal } from '../shared/ui/rr-modal'
import './new-build-notice.css'

// "Yeni Sürüm Hazır" when the server runs a newer build than this tab: a compact card at the bottom centre of the screen (above the
// phone's dock) with what the new build brings ("Bu sürümde", the release notes this build did not know; when it brings none, "Son Değişiklikler",
// the newest notes of the server's list: shared/release-notes.ts),
// Yenile and Sonra (owner, 18 Dec 2026); "Tüm Sürüm Notları" opens the window with every release. Sonra hides it until a still newer build; it never reloads by itself. A list that is empty or cannot be
// read leaves the card without its list. It is not drawn while a window or the phone's menu is open (new-build-notice.css), and the bell
// does not keep it.

/** The lines the card shows before "+N Değişiklik Daha": four, two on a phone so the card stays compact (18 Dec 2026). */
export const releaseNoteLinesShown = { wide: 4, phone: 2 }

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

type Notes = CardNotes & { entry: string }

// On a phone the page keeps room under its content for the card (html[data-rv-new-build]): its height, as drawn.
function useCardSpace(card: HTMLElement | null) {
  useLayoutEffect(() => {
    if (!card) return
    const root = document.documentElement
    const write = () => root.style.setProperty('--rv-new-build-space', `${Math.ceil(card.getBoundingClientRect().height)}px`)
    write()
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(write)
    observer?.observe(card)
    return () => { observer?.disconnect(); root.style.removeProperty('--rv-new-build-space') }
  }, [card])
}

export function NewBuildNotice({ own = ownBuildEntry, reload = reloadPage, known = knownReleaseNoteIds }: { own?: string | null; reload?: () => void; known?: readonly string[] }) {
  const viewport = useContext(ToastViewportContext)
  const [waiting, setWaiting] = useState<string | null>(null)
  const [later, setLater] = useState<string | null>(null)
  const [notes, setNotes] = useState<Notes | null>(null)
  const [open, setOpen] = useState(false)
  const [asking, setAsking] = useState(false)
  const [card, setCard] = useState<HTMLElement | null>(null)
  const shownLines = useMediaQuery('(max-width: 760px)') ? releaseNoteLinesShown.phone : releaseNoteLinesShown.wide
  useEffect(() => own ? watchForNewBuild(own, setWaiting) : undefined, [own])
  useEffect(() => {
    if (!waiting) return
    let live = true
    void readCardNotes(known).then(card => {
      if (!live) return
      setNotes({ entry: waiting, ...card })
      setOpen(false)
    })
    return () => { live = false }
  }, [waiting, known])
  const leave = () => { leaving = true; reload() }
  // Drawn once the notes were read (or could not be): the card does not grow under the eye.
  const shown = waiting !== null && waiting !== later && notes?.entry === waiting
  useRootMark('data-rv-new-build', shown ? '' : null)
  useCardSpace(shown && viewport ? card : null)
  if (!viewport || !shown) return null
  const lines = notes.lines
  const hidden = lines.length - shownLines
  const visible = open || hidden <= 0 ? lines : lines.slice(0, shownLines)
  return <>
    {createPortal(<section ref={setCard} className={`rv-build-card${lines.length ? ' has-notes' : ''}`} role="status" aria-label="Yeni Sürüm Hazır">
      <div className="rv-build-head">
        <span className="rv-build-icon" aria-hidden="true"><UiIcon name="refresh" size={16} /></span>
        <strong>Yeni Sürüm Hazır</strong>
        <button type="button" className="rv-build-later" onClick={() => setLater(waiting)}>Sonra</button>
        <button type="button" className="rv-build-reload" onClick={() => hasUnsavedWork() ? setAsking(true) : reload()}>Yenile</button>
      </div>
      {lines.length > 0 && <div className="rv-build-notes">
        <span className="rv-build-label">{notes.label}</span>
        <ul>{visible.map((line, index) => <li key={index}>{line}</li>)}</ul>
        <div className="rv-build-links">
          {hidden > 0 && !open && <button type="button" className="rv-build-more" aria-expanded="false" onClick={() => setOpen(true)}>+{hidden} Değişiklik Daha</button>}
          <button type="button" className="rv-build-more" onClick={openReleaseNotes}>Tüm Sürüm Notları</button>
        </div>
      </div>}
    </section>, viewport)}
    {asking && <RrModal title="Kaydedilmemiş Değişiklikler" size="sm" onClose={() => setAsking(false)} foot={<>
      <span className="rr-note" />
      <button type="button" className="rr-btn" onClick={() => setAsking(false)} data-autofocus>Sayfada Kal</button>
      <button type="button" className="rr-btn rr-solid" onClick={leave}>Değişiklikleri Bırak</button>
    </>}><p className="rr-lead">Kaydedilmemiş değişiklikler var. Sayfayı yenilerseniz bu değişiklikler kaybolur.</p></RrModal>}
  </>
}
