import { useEffect, useId, useLayoutEffect, useRef, useState, type ButtonHTMLAttributes, type ReactNode, type RefObject } from 'react'
import { UiIcon } from './UiIcon'
import { lockPageScroll } from '../hooks/useScrollLock'
import { TitleHint } from './TitleHint'

// The modal window behaviour (useDialogSurface) and the side drawer, apart from the other design-system pieces (DesignSystem.tsx,
// which re-exports both): the shell's first load needs these two (its windows, the mobile drawer); tabs, pagination, badges and
// buttons are page code.

export type ButtonVariant = 'primary' | 'secondary' | 'ghost' | 'danger'
export type ControlSize = 'sm' | 'md' | 'lg'
export type DialogSurfaceProps = {
  open: boolean; title: ReactNode; onClose: () => void; children: ReactNode; footer?: ReactNode; description?: ReactNode; className?: string
  /** What the window is for, behind a "?" beside its title; live facts stay in `description`. */
  hint?: ReactNode
  /** A click outside leaves the window open (unsaved changes); the cross and Escape still close it. */
  keepOpenOnOutsideClick?: boolean
}

const focusableSelector = 'a[href], button:not([disabled]), input:not([disabled]), select:not([disabled]), textarea:not([disabled]), summary, [tabindex]:not([tabindex="-1"])'

// Windows open on top of each other (a confirmation over an edit window): only the top one answers Escape and Tab.
const openSurfaces: object[] = []

// Visible for focus purposes; a fixed-position control has no offsetParent but does have a box. A control in an inert part
// takes no focus, so it is no end of the Tab cycle.
const isShown = (element: HTMLElement) => (element.offsetParent !== null || element.getClientRects().length > 0) && !element.closest('[inert]')

// The place of the last press, kept for the window it opens (usePressGuard).
let lastPress: MouseEvent | undefined
document.addEventListener('click', event => { lastPress = event }, true)

/**
 * The press that opens a window must not answer it too: a double tap on Kaydet confirmed the question it opened (on a phone both
 * buttons lie on the same pixels), and so did a held Enter. For half a second after a window opens, a press on the spot of the one
 * before it is dropped; in a window that asks (an alertdialog, useConfirmDialog) a press anywhere is, since a closing keyboard moves
 * the page under the finger. A key held down (repeat) never presses a button of a page with an open window. A press that has no
 * place (a screen reader's, a script's) passes. It listens from the commit on (a layout effect): a second tap that waited while the
 * window was drawn comes before any later effect.
 */
function usePressGuard(open: boolean, surfaceRef: RefObject<HTMLElement | null>) {
  useLayoutEffect(() => {
    if (!open) return
    const opening = lastPress
    let fresh = true
    window.setTimeout(() => { fresh = false }, 500)
    const guard = (event: MouseEvent | KeyboardEvent) => {
      if (event instanceof KeyboardEvent ? !(fresh || event.repeat) || !/^(Enter| )$/.test(event.key) || !(event.target instanceof HTMLButtonElement)
        : !fresh || !event.clientX || !(surfaceRef.current?.matches('[role=alertdialog],.rv-confirm-dialog')
          || opening && Math.hypot(event.clientX - opening.clientX, event.clientY - opening.clientY) < 40)) return
      event.preventDefault()
      event.stopPropagation()
    }
    const presses = ['mousedown', 'click', 'keydown'] as const
    for (const press of presses) document.addEventListener(press, guard, true)
    return () => { for (const press of presses) document.removeEventListener(press, guard, true) }
  }, [open, surfaceRef])
}

/**
 * Makes an element a modal window: focus moves in (to the element marked `data-autofocus`, else the first control) and
 * stays inside while Tab cycles, Escape closes, the page behind does not scroll, and focus returns to where it was.
 * Attach the returned ref to the window element (give it tabIndex={-1}).
 */
export function useDialogSurface<T extends HTMLElement = HTMLElement>(open: boolean, onClose: () => void): RefObject<T | null> {
  const surfaceRef = useRef<T>(null)
  const previousFocusRef = useRef<HTMLElement | null>(null)
  const onCloseRef = useRef(onClose)
  useEffect(() => { onCloseRef.current = onClose }, [onClose])
  usePressGuard(open, surfaceRef)

  useEffect(() => {
    if (!open) return
    const entry = {}
    openSurfaces.push(entry)
    previousFocusRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null
    const onKeyDown = (event: KeyboardEvent) => {
      if (openSurfaces[openSurfaces.length - 1] !== entry || event.defaultPrevented) return
      if (event.key === 'Escape') {
        event.preventDefault()
        onCloseRef.current()
        return
      }
      if (event.key !== 'Tab') return
      const focusable = Array.from(surfaceRef.current?.querySelectorAll<HTMLElement>(focusableSelector) ?? []).filter(isShown)
      if (!focusable.length) {
        event.preventDefault()
        surfaceRef.current?.focus()
        return
      }
      const first = focusable[0]
      const last = focusable[focusable.length - 1]
      // The surface itself takes focus when the window opens: Shift+Tab from there would leave the window, so it wraps to
      // the last control like Shift+Tab from the first; focus that has got outside the window is brought back too.
      const active = document.activeElement
      const outside = !surfaceRef.current?.contains(active)
      if (event.shiftKey && (active === first || active === surfaceRef.current || outside)) {
        event.preventDefault()
        last.focus()
      } else if (!event.shiftKey && outside) {
        event.preventDefault()
        first.focus()
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault()
        first.focus()
      }
    }
    // body and the app's own scroller (main) hold still behind the window
    // A full-screen phone sheet covers the page itself: no body overflow lock for it (it lifts fixed bottoms in a Home Screen app, useScrollLock.ts hold).
    const unlockScroll = lockPageScroll(true, surfaceRef.current?.classList.contains('rr-sheet-full') ? { hold: false } : undefined)
    document.addEventListener('keydown', onKeyDown)
    window.requestAnimationFrame(() => {
      const surface = surfaceRef.current
      if (!surface || surface.contains(document.activeElement)) return
      const first = surface.querySelector<HTMLElement>('[data-autofocus]') ?? surface.querySelector<HTMLElement>(focusableSelector)
      ;(first ?? surface).focus()
    })
    return () => {
      const index = openSurfaces.indexOf(entry)
      if (index >= 0) openSurfaces.splice(index, 1)
      unlockScroll()
      document.removeEventListener('keydown', onKeyDown)
      window.requestAnimationFrame(() => previousFocusRef.current?.focus())
    }
  }, [open])

  return surfaceRef
}

export function Drawer({ open, title, onClose, children, footer, description, className, hint }: DialogSurfaceProps) {
  const dialogRef = useDialogSurface(open, onClose)
  const titleId = useId()
  const descriptionId = useId()
  // A drawer that closes slides back out before it unmounts (rv-closing, 220 ms), as it slid in.
  const [shown, setShown] = useState(open)
  const [closing, setClosing] = useState(false)
  if (open && (!shown || closing)) { setShown(true); setClosing(false) }
  if (!open && shown && !closing) setClosing(true)
  useEffect(() => {
    if (!closing) return
    const timer = window.setTimeout(() => { setShown(false); setClosing(false) }, 220)
    return () => window.clearTimeout(timer)
  }, [closing])
  return shown ? <div className={`rv-overlay rv-drawer-overlay${closing ? ' rv-closing' : ''}`} role="presentation" onMouseDown={event => { if (event.target === event.currentTarget) onClose() }}><aside ref={dialogRef}
    className={['rv-drawer', className].filter(Boolean).join(' ')} role="dialog" aria-modal="true" aria-labelledby={titleId} aria-describedby={description ? descriptionId : undefined} tabIndex={-1}><header><div><h2
    id={titleId}>{title}{hint ? <TitleHint label={typeof title === 'string' ? title : 'Pencere'}>{hint}</TitleHint> : null}</h2>{description ? <p id={descriptionId}>{description}</p> : null}</div><IconButton label="Kapat" variant="ghost"
    onClick={onClose}><UiIcon name="close" /></IconButton></header><div className="rv-drawer-body">{children}</div>{footer ? <footer>{footer}</footer> : null}</aside></div> : null
}

export function IconButton({ label, size = 'md', variant = 'ghost', type = 'button', children, className, ...props }: ButtonHTMLAttributes<HTMLButtonElement> & { label: string; size?: ControlSize; variant?: ButtonVariant }) {
  return <button {...props} type={type} aria-label={label} title={props.title ?? label} className={['rv-icon-button', `rv-icon-button-${size}`, `rv-icon-button-${variant}`, className].filter(Boolean).join(' ')}>{children}</button>
}
