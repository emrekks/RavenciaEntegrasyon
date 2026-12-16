import { scrollbarAt } from '../../../shared/scrollbar-visibility'
import { HELD_ATTR, TIP_CLOSE_EVENT, fitTip, isTouchOnly, keepTouchTip, unfitTip } from '../../../shared/touch-tips'

// The variant stock table of a product row ("7 seçenek / 28 varyant").
//
// On a wide screen it is placed on the window, not inside the list's scroll box (which cut off every colour past the
// box's edge): under its row, or above it when the window has more room there, in the browser's top layer
// (popover="manual") so no sticky card, tab bar or sidebar covers it.
// Phones and tablets (up to 1024 px) show the list as cards: there the table opens inside its card at the card's width
// (products-responsive.css, tablet-catalog.css), under its trigger, and fitTip only moves it above the trigger when the
// window has no room below (down to a phone's bottom dock, which it never runs under), or over the trigger when neither
// side holds it. A fixed position written here on a wider screen is taken off there.
//
// Open and close, one table at a time:
// - it opens when the pointer enters "N seçenek" or Tab brings the keyboard focus to the cell (a focus given back by a
//   closed dialog, a click or the window coming back to the front never opens it);
// - it closes when the pointer has left both "N seçenek" and the table for CLOSE_DELAY ms, when the cell loses focus
//   without the pointer on it, on Esc, a scroll outside the table, a press outside it, a resize, the window losing
//   focus, and when another row's table opens.
// A manual popover never closes by itself and its fixed place does not follow a scroll, so every one of these has to
// close it here; before this, a focus without the pointer opened it and nothing but a blur closed it again.
// A click (or Enter / Space) on the cell PINS the table (toggleVariantTipPin): it then stays open when the pointer leaves or the
// cell loses focus, and closes only on a press outside it, Esc, another click on the cell or another row being pinned; a
// scroll outside it moves it with its row. The pin lives here, not in the row's props, so no row re-renders for it.
// A number marked as counted (ProductVariantCell) pins it the same way, and while a mark is left ([data-tip-held]) the window losing
// focus, a resize or its row scrolling out of the window does not close it: the marks would be lost. It is placed again instead, kept
// inside the window. A press inside the table never reaches the cell's own button, which stands beside it. Closing sends
// TIP_CLOSE_EVENT to the cell, which drops its marks.
// Touch screens ((hover: none)) are left to touch-tips.ts: a tap toggles it, a tap elsewhere closes it.

export const CLOSE_DELAY = 150
// Set on a cell whose table was closed while the pointer may still be on it, so the CSS :hover rule does not show the
// table again at its stale place; taken off when the pointer enters again.
export const SHUT_ATTR = 'data-vtip-shut'

let open: HTMLElement | null = null
let pinned: HTMLElement | null = null
let hovered: HTMLElement | null = null
let closeTimer: ReturnType<typeof setTimeout> | null = null

const tipOf = (anchor: HTMLElement) => anchor.querySelector<HTMLElement>(':scope > .rr-vtip')
// "N seçenek", the cell's button: it has the focus and says whether the table is open.
const buttonOf = (anchor: HTMLElement) => anchor.querySelector<HTMLElement>(':scope > .rr-varcell') ?? anchor
const held = () => open !== null && tipOf(open)?.hasAttribute(HELD_ATTR) === true

function cancelClose() {
  if (closeTimer !== null) clearTimeout(closeTimer)
  closeTimer = null
}

function hidePopover(tip: HTMLElement) {
  if (typeof tip.hidePopover === 'function' && tip.matches(':popover-open')) tip.hidePopover()
}

function place(anchor: HTMLElement, tip: HTMLElement) {
  if (window.matchMedia('(max-width: 1024px)').matches) {
    hidePopover(tip)
    // Everything written here is inline style; fitTip's own translate is taken off by its unfitTip, so the whole attribute can go.
    tip.removeAttribute('style')
    anchor.removeAttribute('data-up')
    fitTip(anchor, tip)
    return
  }
  unfitTip(tip)
  if (typeof tip.showPopover === 'function') {
    tip.setAttribute('popover', 'manual')
    if (!tip.matches(':popover-open')) tip.showPopover()
  }
  const edge = 8, offset = 6
  const own = anchor.getBoundingClientRect()
  Object.assign(tip.style, { position: 'fixed', transform: 'none', right: 'auto', bottom: 'auto', maxHeight: 'none', margin: '0' })
  // scrollHeight leaves the borders out, and max-height of a border-box element counts them: without them a table that fits scrolls by their width.
  const cs = getComputedStyle(tip)
  const borders = cs.boxSizing === 'border-box' ? (parseFloat(cs.borderTopWidth) || 0) + (parseFloat(cs.borderBottomWidth) || 0) : 0
  const needed = (tip.scrollHeight || 260) + borders
  const below = window.innerHeight - own.bottom - offset - edge
  const above = own.top - offset - edge
  const up = below < needed && above > below
  // Whole content height (no inner scroll) whenever the window can hold it; only a really long list is cut, near the window height.
  const height = Math.max(96, Math.min(needed, window.innerHeight - 2 * edge))
  anchor.toggleAttribute('data-up', up)
  tip.style.maxHeight = `${height}px`
  // Beside its row on the side with room; a table taller than both sides is slid over the row so it still stays inside the window.
  const beside = up ? own.top - offset - height : own.bottom + offset
  tip.style.top = `${Math.max(edge, Math.min(beside, window.innerHeight - edge - height))}px`
  tip.style.left = `${Math.max(edge, Math.min(own.left, window.innerWidth - tip.offsetWidth - edge))}px`
}

export function openVariantTip(anchor: HTMLElement) {
  // Another row's pinned table is not taken over by a pointer or focus passing by (toggleVariantTipPin lets go of it first).
  // Nor is this row's drawn in place by the CSS :hover rule beside it.
  if (pinned && pinned !== anchor) { anchor.setAttribute(SHUT_ATTR, ''); return }
  cancelClose()
  if (open && open !== anchor) closeVariantTip()
  const tip = tipOf(anchor)
  if (!tip) return
  anchor.removeAttribute(SHUT_ATTR)
  if (open !== anchor) listen(true)
  open = anchor
  buttonOf(anchor).ariaExpanded = 'true'
  place(anchor, tip)
}

export function closeVariantTip() {
  cancelClose()
  const anchor = open
  open = null
  pinned = null
  listen(false)
  if (!anchor) return
  const tip = tipOf(anchor)
  // unfitTip also takes a phone's table out of the top layer (fitTip lifts it there); a wider screen's is only hidden.
  if (tip) { hidePopover(tip); unfitTip(tip) }
  buttonOf(anchor).ariaExpanded = 'false'
  anchor.setAttribute(SHUT_ATTR, '')
  anchor.dispatchEvent(new Event(TIP_CLOSE_EVENT))
}

// A number marked in the open table: it stays open as after a click on its cell.
export function pinVariantTip(anchor: HTMLElement) {
  if (open !== anchor) return
  cancelClose()
  pinned = anchor
}

// After the list was drawn (ProductsPage): a refresh that moved the open table's row in the list took the table out of the top layer.
export function keepVariantTip() {
  const tip = open && tipOf(open)
  if (open && tip?.hasAttribute('popover') && !tip.matches(':popover-open')) place(open, tip)
  keepTouchTip()
}

// A click or Enter / Space on the cell: pins its table open (another row's pin moves here), or lets go when it is pinned already.
export function toggleVariantTipPin(anchor: HTMLElement) {
  const wasPinned = pinned === anchor
  closeVariantTip()
  if (wasPinned) return
  openVariantTip(anchor)
  if (open === anchor) pinned = anchor
}

export const openVariantTipAnchor = () => open

// The pointer entered "N seçenek" or the open table.
export function variantTipPointerEnter(anchor: HTMLElement) {
  if (isTouchOnly()) return
  hovered = anchor
  if (open === anchor) cancelClose()
  else openVariantTip(anchor)
}

// A click (or Enter / Space) on the cell. Phones and touch screens (touch-tips.ts toggles there) only drop the focus of a cell that
// was open when pressed; elsewhere the click pins or unpins the table.
export function variantCellActivate(button: HTMLElement) {
  const anchor = button.parentElement as HTMLElement
  if (anchor.classList.contains('rr-vhover-none')) return
  if (window.matchMedia('(max-width: 760px), (hover: none)').matches) { if (button.dataset.wasOpen) button.blur() } else toggleVariantTipPin(anchor)
}

// The same, as the row's mouse handlers on "N seçenek" and on the table (both sit inside the cell's anchor).
export const variantTipEnter = (event: { currentTarget: HTMLElement }) => variantTipPointerEnter(event.currentTarget.parentElement as HTMLElement)
export const variantTipLeave = (event: { currentTarget: HTMLElement }) => variantTipPointerLeave(event.currentTarget.parentElement as HTMLElement)

// The pointer left "N seçenek" or the open table: it closes unless the pointer reaches either again in time, or the
// keyboard focus holds it.
export function variantTipPointerLeave(anchor: HTMLElement) {
  if (hovered === anchor) hovered = null
  if (open !== anchor) return
  cancelClose()
  closeTimer = setTimeout(() => {
    closeTimer = null
    if (open === anchor && pinned !== anchor && hovered !== anchor && !hasKeyboardFocus(anchor)) closeVariantTip()
  }, CLOSE_DELAY)
}

// On the cell's button or on a number of its table.
function hasKeyboardFocus(anchor: HTMLElement) {
  const focused = document.activeElement
  return buttonOf(anchor).matches(':focus-visible') || (focused !== null && tipOf(anchor)?.contains(focused) === true && focused.matches(':focus-visible'))
}

// Keyboard focus is focus reached with Tab: a focus the browser draws as :focus-visible after a dialog closed with Esc
// or the window came back to the front is not someone reading the table, and nothing would close it under a still pointer.
let tabbedAt = 0
const TAB_WINDOW = 1000
if (typeof document !== 'undefined') document.addEventListener('keydown', event => { if (event.key === 'Tab') tabbedAt = Date.now() }, true)

export function variantTipFocus(anchor: HTMLElement) {
  if (isTouchOnly() || Date.now() - tabbedAt > TAB_WINDOW || !buttonOf(anchor).matches(':focus-visible')) return
  openVariantTip(anchor)
}

export function variantTipBlur(anchor: HTMLElement) {
  if (open === anchor && pinned !== anchor && hovered !== anchor) closeVariantTip()
}

function onKeyDown(event: KeyboardEvent) {
  if (event.key !== 'Escape') return
  // The focus goes back to the cell before its number is hidden with the table.
  if (open && tipOf(open)?.contains(document.activeElement)) buttonOf(open).focus({ preventScroll: true })
  closeVariantTip()
}

function onScroll(event: Event) {
  const tip = open && tipOf(open)
  if (tip && event.target instanceof Node && tip.contains(event.target)) return
  // A pinned table follows its row (and goes when the row has left the window, unless it holds marks); an unpinned one closes.
  const own = open?.getBoundingClientRect()
  if (open && pinned === open && tip && own && (held() || (own.bottom > 0 && own.top < window.innerHeight))) { place(open, tip); return }
  closeVariantTip()
}

function onPointerDown(event: PointerEvent) {
  if (open && event.target instanceof Node && open.contains(event.target)) return
  // Scrolling with the bar is no press on an empty place: the marks stay.
  if (held() && scrollbarAt(event.clientX, event.clientY)) return
  closeVariantTip()
}

const onWindowBlur = () => { if (!held()) closeVariantTip() }
function onResize() {
  const tip = open && tipOf(open)
  if (open && tip && held()) place(open, tip)
  else closeVariantTip()
}

let listening = false
function listen(on: boolean) {
  if (on === listening) return
  listening = on
  const method = on ? 'addEventListener' : 'removeEventListener'
  document[method]('keydown', onKeyDown as EventListener)
  document[method]('scroll', onScroll, { capture: true })
  document[method]('pointerdown', onPointerDown as EventListener, true)
  window[method]('resize', onResize)
  window[method]('blur', onWindowBlur)
}
