import { useEffect, useId, useLayoutEffect, useRef, useState, type FocusEvent as ReactFocusEvent, type MouseEvent as ReactMouseEvent, type PointerEvent as ReactPointerEvent, type ReactNode, type RefObject } from 'react'
import { createPortal } from 'react-dom'
import { UiIcon } from './UiIcon'
import { isTouchOnly } from '../touch-tips'
import { viewportBottomEdge } from '../viewport-clamp'
import './field-help.css'

// A field's explanation behind a small question mark next to its label: shown while the pointer is on the mark or it
// has keyboard focus, and toggled by a tap (a tap elsewhere or Esc closes it). The text stays in the page (hidden) so
// the field can name it with aria-describedby={fieldHelpId}.
export function FieldHelp({ id, label, children }: { id?: string; label: string; children: ReactNode }) {
  return <HelpMark id={id} idPrefix="field-help" ariaLabel={`${label}: açıklama`} className="field-help" tipClassName="field-help-tip" iconSize={14} tipWidth={280} edge={12} prefer="above">{children}</HelpMark>
}

type HelpMarkProps = {
  id?: string
  idPrefix: string
  // Undefined: the trigger keeps its own text as its name (a tag or a status ring) and the card only describes it.
  ariaLabel: string | undefined
  className: string
  tipClassName: string
  iconSize: number
  // The widest the card gets, and the least room kept between it and the window's edge.
  tipWidth: number
  edge: number
  // Centred over the mark and above it while there is room (a field), or under it starting at the mark (a title).
  prefer: 'above' | 'below'
  // What the button shows instead of the round info mark (the variant table's status light).
  mark?: ReactNode
  // 'span': the trigger is a focusable span instead of a button, so a tag, a mark or a status ring that already has its
  // own box and classes keeps its look and its place in the row (RowTip); `role` is that element's own role.
  as?: 'span'
  role?: string
  // With prefer "below": how far left of the mark the card starts (8 px for a round help mark, 0 for a tag or a mark that
  // is the element itself, so the card's left edge is the element's left edge).
  inset?: number
  // With `as` 'span': a press (click, tap, Enter, Space) does this instead of pinning the card open, and the card stays away
  // while the menu it opened is there (a platform mark of the products table).
  onPress?: () => void
  menuOpen?: boolean
  // The glyph in the round mark: a question mark (help) or an "i" (a note about the data beside the label).
  children: ReactNode
}

// The question mark and its card, shared by FieldHelp and TitleHint. The card is drawn on the page body with a fixed
// position, so a panel that clips its content cannot cut it, and it is kept inside the window on a phone.
export function HelpMark({ id, idPrefix, ariaLabel, className, tipClassName, iconSize, tipWidth, edge, prefer, mark, as, role, inset = 8, onPress, menuOpen, children }: HelpMarkProps) {
  const generated = useId()
  const tipId = id ?? `${idPrefix}-${generated}`
  const buttonRef = useRef<HTMLElement>(null)
  const tipRef = useRef<HTMLSpanElement>(null)
  // Open while hovered or focused; a click or tap pins it open (so a link in it can be followed) until a second click,
  // Esc or a press elsewhere. A touch screen ((hover: none)) opens it on a tap only: a pointer that reports itself as a
  // mouse there (some phones and stylus pens do) or the focus a tap leaves behind does not open it.
  const [hovered, setHovered] = useState(false)
  const [focused, setFocused] = useState(false)
  const [pinned, setPinned] = useState(false)
  const open = !menuOpen && (hovered || focused || pinned)
  const press = () => { if (onPress) { setPinned(false); setFocused(false); onPress() } else setPinned(value => !value) }
  const setOpen = (value: boolean) => { if (!value) { setHovered(false); setFocused(false); setPinned(false) } }
  const [place, setPlace] = useState<{ left: number; top: number; above: boolean } | null>(null)

  useLayoutEffect(() => {
    if (!open || !buttonRef.current) return
    const mark = buttonRef.current.getBoundingClientRect()
    const width = Math.min(tipWidth, window.innerWidth - edge * 2)
    const start = prefer === 'above' ? mark.left + mark.width / 2 - width / 2 : mark.left - inset
    const left = Math.max(edge, Math.min(start, window.innerWidth - width - edge))
    // The room under the mark ends at the phone's bottom dock, not at the window's edge.
    const above = prefer === 'above' ? mark.top > 140 : mark.bottom > viewportBottomEdge() - 160 && mark.top > 160
    setPlace({ left, top: above ? mark.top - 8 : mark.bottom + 8, above })
  }, [open, tipWidth, edge, prefer, inset])

  useEffect(() => {
    if (!open) return undefined
    const close = () => setOpen(false)
    const onKey = (event: KeyboardEvent) => { if (event.key === 'Escape') { event.stopPropagation(); close() } }
    const onPointer = (event: PointerEvent) => { const target = event.target as Node; if (!buttonRef.current?.contains(target) && !tipRef.current?.contains(target)) close() }
    document.addEventListener('keydown', onKey, true)
    document.addEventListener('pointerdown', onPointer, true)
    window.addEventListener('scroll', close, true)
    window.addEventListener('resize', close)
    return () => {
      document.removeEventListener('keydown', onKey, true)
      document.removeEventListener('pointerdown', onPointer, true)
      window.removeEventListener('scroll', close, true)
      window.removeEventListener('resize', close)
    }
  }, [open])

  const handlers = {
    onPointerEnter: (event: ReactPointerEvent<HTMLElement>) => { if (event.pointerType === 'mouse' && !isTouchOnly()) setHovered(true) },
    onPointerLeave: (event: ReactPointerEvent<HTMLElement>) => { if (event.pointerType === 'mouse') setHovered(false) },
    onFocus: (event: ReactFocusEvent<HTMLElement>) => { if (event.currentTarget.matches(':focus-visible') && !isTouchOnly()) setFocused(true) },
    onBlur: () => setFocused(false),
    onClick: (event: ReactMouseEvent<HTMLElement>) => { event.preventDefault(); event.stopPropagation(); press() },
  }
  const triggerClass = `${className}${open ? ' is-open' : ''}`
  return <>
    {as === 'span'
      ? <span ref={buttonRef} tabIndex={0} role={onPress ? 'button' : role} aria-haspopup={onPress ? 'menu' : undefined} aria-expanded={onPress ? Boolean(menuOpen) : undefined}
        className={triggerClass} aria-label={ariaLabel} aria-describedby={tipId} {...handlers}
        onKeyDown={event => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); press() } }}>{mark}</span>
      : <button ref={buttonRef as RefObject<HTMLButtonElement>} type="button" className={triggerClass} aria-label={ariaLabel} aria-describedby={tipId} aria-expanded={open} {...handlers}>
        {mark ?? <UiIcon name="infoCircle" size={iconSize} />}
      </button>}
    {
      createPortal(
        <span ref={tipRef} id={tipId} role="tooltip" className={`${tipClassName}${place?.above ? ' is-above' : ''}`} hidden={!open || !place} style={place ? { left: place.left, top: place.top } : undefined}>{children}</span>,
        document.body
      )
    }
  </>
}

// The text of a field's label with its help mark beside it, as one line above the control.
export function FieldLabel({ text, help, helpId }: { text: ReactNode; help?: ReactNode; helpId?: string }) {
  return <span className="field-label">{text}{help ? <FieldHelp id={helpId} label={typeof text === 'string' ? text : 'Alan'}>{help}</FieldHelp> : null}</span>
}
