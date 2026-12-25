import { scrollbarAt } from '../../../shared/scrollbar-visibility'
import { HELD_ATTR, TIP_CLOSE_EVENT, fitTip, isTouchOnly, keepScroll, keepTouchTip, mayClose, stickyTopEdge, swallowClick, typingInside, unfitTip } from '../../../shared/touch-tips'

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
// Open and close, one table at a time (owner, 18 Dec 2026: on a click, never on hover):
// - a click (or Enter / Space) on "N seçenek" opens it (toggleVariantTip); the pointer entering or leaving and the keyboard focus
//   arriving or going change nothing;
// - it stays open until a second click on the cell, a press outside it, Esc, a resize, the window losing focus or another row's
//   table opening; a scroll outside the table moves it with its row.
// A manual popover never closes by itself and its fixed place does not follow a scroll, so each of these is handled here.
// A marked row or a stock being edited (ProductVariantCell) holds the table ([data-tip-held]): while it does the window losing focus,
// a resize or its row scrolling out of the window does not close it, since they would be lost; it is placed again instead, kept inside
// the window. With a stock not saved yet ([data-tip-guard]) every way out asks first. A press inside the table never reaches the
// cell's own button, which stands beside it. Closing sends TIP_CLOSE_EVENT to the cell, which drops its marks and drafts.
// The table is at most MAX_HEIGHT high and scrolls inside, its head (model code, Kaydet, close) and size headings in place.
// Touch screens ((hover: none)) are left to touch-tips.ts: a tap toggles it, a tap elsewhere closes it.

const MAX_HEIGHT = 360
let open: HTMLElement | null = null
const tipOf = (anchor: HTMLElement) => anchor.querySelector<HTMLElement>(':scope > .rr-vtip')
// "N seçenek", the cell's button: it has the focus and says whether the table is open.
const buttonOf = (anchor: HTMLElement) => anchor.querySelector<HTMLElement>(':scope > .rr-varcell') ?? anchor
// The window's width when the table was last placed for it.
let width = 0
const held = () => open !== null && tipOf(open)?.hasAttribute(HELD_ATTR) === true

function hidePopover(tip: HTMLElement) {
  if (typeof tip.hidePopover === 'function' && tip.matches(':popover-open')) tip.hidePopover()
}

// The rows scrolled into view stay so: measuring a table opens it to its full height, which puts its scroll back to the top.
function place(anchor: HTMLElement, tip: HTMLElement) {
  keepScroll(tip, () => put(anchor, tip))
}

function put(anchor: HTMLElement, tip: HTMLElement) {
  if (window.matchMedia('(max-width: 1024px)').matches) {
    if (typingInside(tip)) return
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
  // Never over the bars pinned to the top of the window.
  const bar = stickyTopEdge()
  const ceiling = bar ? bar + offset : edge
  const below = window.innerHeight - own.bottom - offset - edge
  const above = own.top - offset - ceiling
  const up = below < needed && above > below
  // Whole content height (no inner scroll) up to MAX_HEIGHT and what the window can hold; a longer list scrolls.
  const height = Math.max(96, Math.min(needed, MAX_HEIGHT, window.innerHeight - edge - ceiling))
  anchor.toggleAttribute('data-up', up)
  tip.style.maxHeight = `${height}px`
  // Beside its row on the side with room; a table taller than both sides is slid over the row so it still stays inside the window.
  const beside = up ? own.top - offset - height : own.bottom + offset
  tip.style.top = `${Math.max(ceiling, Math.min(beside, window.innerHeight - edge - height))}px`
  tip.style.left = `${Math.max(edge, Math.min(own.left, window.innerWidth - tip.offsetWidth - edge))}px`
}

function openVariantTip(anchor: HTMLElement) {
  if (open && open !== anchor && !closeVariantTip()) return
  const tip = tipOf(anchor)
  if (!tip) return
  if (open !== anchor) listen(true)
  open = anchor
  buttonOf(anchor).ariaExpanded = 'true'
  width = window.innerWidth
  place(anchor, tip)
}

// The open table placed again after its own content changed height.
export function placeVariantTip() {
  const tip = open && tipOf(open)
  if (open && tip) place(open, tip)
}

// false: the table holds an unsaved stock and stays (force: the row left the list, or the person already answered).
export function closeVariantTip(force = false) {
  const anchor = open
  if (anchor && !force && !mayClose(anchor, tipOf(anchor))) return false
  open = null
  listen(false)
  if (!anchor) return true
  const tip = tipOf(anchor)
  // unfitTip also takes a phone's table out of the top layer (fitTip lifts it there); a wider screen's is only hidden.
  if (tip) { hidePopover(tip); unfitTip(tip) }
  buttonOf(anchor).ariaExpanded = 'false'
  anchor.dispatchEvent(new Event(TIP_CLOSE_EVENT))
  return true
}

// After the list was drawn (ProductsPage): a refresh that moved the open table's row in the list took the table out of the top layer.
export function keepVariantTip() {
  const tip = open && tipOf(open)
  if (open && tip?.hasAttribute('popover') && !tip.matches(':popover-open')) place(open, tip)
  keepTouchTip()
}

// A click or Enter / Space on the cell: opens its table (another row's closes), or closes it when it is open already.
export function toggleVariantTip(anchor: HTMLElement) {
  const wasOpen = open === anchor
  if (closeVariantTip() && !wasOpen) openVariantTip(anchor)
}

export const openVariantTipAnchor = () => open

// A click (or Enter / Space) on the cell. On touch screens touch-tips.ts toggles the table; elsewhere the click does.
export function variantCellActivate(button: HTMLElement) {
  const anchor = button.parentElement as HTMLElement
  if (anchor.classList.contains('rr-vhover-none')) return
  if (!isTouchOnly()) toggleVariantTip(anchor)
}

function onKeyDown(event: KeyboardEvent) {
  if (event.key !== 'Escape') return
  // The focus goes back to the cell before its number is hidden with the table.
  const inside = open && tipOf(open)?.contains(document.activeElement) ? buttonOf(open) : null
  if (open && !mayClose(open, tipOf(open))) return
  inside?.focus({ preventScroll: true })
  closeVariantTip(true)
}

function onScroll(event: Event) {
  const tip = open && tipOf(open)
  if (tip && event.target instanceof Node && tip.contains(event.target)) return
  // The table follows its row, and goes when the row has left the window unless it holds marks.
  const own = open?.getBoundingClientRect()
  if (open && tip && own && (held() || (own.bottom > 0 && own.top < window.innerHeight))) { place(open, tip); return }
  closeVariantTip()
}

function onPointerDown(event: PointerEvent) {
  if (open && event.target instanceof Node && open.contains(event.target)) return
  // Scrolling with the bar is no press on an empty place: the marks stay.
  if (held() && scrollbarAt(event.clientX, event.clientY)) return
  if (!closeVariantTip()) swallowClick()
}

const onWindowBlur = () => { if (!held()) closeVariantTip() }
// A held table keeps its place when only the height changes (a phone's address bar): moving it puts another row under the finger.
function onResize() {
  if (!held()) { closeVariantTip(); return }
  if (window.innerWidth === width) return
  width = window.innerWidth
  placeVariantTip()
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
