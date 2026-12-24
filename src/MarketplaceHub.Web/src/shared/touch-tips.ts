import './touch-tips.css'
import { viewportBottomEdge } from './viewport-clamp'

// Touch screens have no hover: a tip that opens under the pointer either never shows or sticks after the finger
// lifts, and its desktop placement runs off a phone's edge. On a touch screen ((hover: none)) every hover-only tip
// listed below opens on a tap instead and closes on a second tap, a tap elsewhere, Esc, a scroll or a resize; it is
// moved to stay inside the window (12 px from each side, never under the sticky top bar) and opens above its trigger
// when there is no room below (or below when there is none above). Desktop behaviour is unchanged: nothing here runs
// while the pointer can hover. One document-level listener serves every page (installTouchTips, from the app shell).
//
// Two kinds of tip:
// - an element tip (a child of the trigger's host) is shown in place by the CSS for [data-touch-tip-open] in
//   touch-tips.css and the host's own stylesheet, then nudged into the window with the `translate` property;
// - an attribute tip (the text of data-tip and the like, drawn by a ::after on desktop) is shown as one bubble on the
//   body, placed with fixed coordinates.
// A trigger inside a link is left out: its tap opens the link (the dashboard's operation cards, for one).

type TipFamily = {
  // What the finger taps.
  trigger: string
  // The element that carries [data-touch-tip-open], found from the trigger with closest(); the trigger by default.
  host?: string
  // The tip inside the host (element tip), or the attribute holding the text (attribute tip).
  tip?: string
  attr?: string
  // A media query the family applies under (beside (hover: none)).
  media?: string
}

export const touchTipFamilies: TipFamily[] = [
  // Products list: the variant stock table of a card (its tap shows the table, not the quick edit).
  { trigger: '.rr-vhover:not(.rr-vhover-none)', tip: ':scope > .rr-vtip' },
  // Orders list: the marks beside an order number (delivery point, fast delivery, micro export).
  { trigger: '.rr-omark[data-tip]', attr: 'data-tip' },
  // Orders and returns summary cards: the stores behind the figure, from the (i) mark beside the card's title.
  { trigger: '.rr-metrics article.rr-metric-tipped .rr-tip-mark', host: '.rr-metrics article.rr-metric-tipped', tip: '.rr-metric-tip' },
  // Invoice and return failure reasons.
  { trigger: '.rr-reason-tip', tip: '.rr-reason-pop' },
  // Reports: the explanation behind a row's name or its "?".
  { trigger: '.reports-tip-host .reports-tip-trigger', host: '.reports-tip-host', tip: ':scope > .reports-hover-tip' },
  // Integrations: a connection's sign-in problem.
  { trigger: '.connection-auth-badge', tip: '.connection-auth-tip' },
  // Questions: a store's sync state (a line under the name on phones, a ::after on wider screens).
  { trigger: '.qi-sync .rv-questions-sync-item', tip: ':scope > div > small:not(.qi-sync-time)', media: '(max-width: 760px)' },
  { trigger: '.qi-sync .rv-questions-sync-item[data-detail]', attr: 'data-detail', media: '(min-width: 761px)' }
]

export const OPEN_ATTR = 'data-touch-tip-open'
// On an element tip that holds something a person put in it (a variant table's marked rows or stock being edited): a scroll leaves it
// where it is and a resize does not close it (a new width places it again).
export const HELD_ATTR = 'data-tip-held'
// Sent to the host of an element tip when its tip closes.
export const TIP_CLOSE_EVENT = 'rv-tip-close'
// On an element tip with work not saved yet: a way out of it first asks its host (a cancelable TIP_GUARD_EVENT), which keeps the tip open
// to ask the person. The press that tried to leave does nothing else (swallowClick), as a press on a window's backdrop does.
export const GUARD_ATTR = 'data-tip-guard'
export const TIP_GUARD_EVENT = 'rv-tip-guard'
export const mayClose = (host: HTMLElement, tip: HTMLElement | null | undefined) =>
  !tip?.hasAttribute(GUARD_ATTR) || host.dispatchEvent(new Event(TIP_GUARD_EVENT, { cancelable: true }))
export function swallowClick() {
  const off = () => { document.removeEventListener('click', stop, true); document.removeEventListener('pointerdown', off, true) }
  const stop = (event: Event) => { event.preventDefault(); event.stopPropagation(); off() }
  document.addEventListener('click', stop, true)
  // A press that brings no click (a drag) must not eat the next one.
  window.setTimeout(() => document.addEventListener('pointerdown', off, true), 0)
}
// A box inside a lifted tip is being typed in: taking the tip out of the top layer to place it again would drop the focus.
export const typingInside = (tip: HTMLElement) => document.activeElement instanceof HTMLInputElement && tip.contains(document.activeElement)
const isHeld = (tip: HTMLElement) => tip.hasAttribute(HELD_ATTR)
const EDGE = 12
const GAP = 6
const SCROLL_SLOP = 8
// Elements that stay on top of the page while it scrolls; a tip never opens under them.
const STICKY_TOP = '.rv-topbar, .rv-view-tabs, .ss-gtabs, [data-sticky-top]'

type Open = { host: HTMLElement; tip: HTMLElement; bubble: boolean }
let open: Open | null = null
let bubble: HTMLDivElement | null = null

const matches = (query: string) => typeof window.matchMedia === 'function' && window.matchMedia(query).matches
export const isTouchOnly = () => matches('(hover: none)')

function familyOf(target: Element) {
  for (const family of touchTipFamilies) {
    if (family.media && !matches(family.media)) continue
    const trigger = target.closest<HTMLElement>(family.trigger)
    if (!trigger || trigger.closest('a[href]')) continue
    const host = family.host ? trigger.closest<HTMLElement>(family.host) : trigger
    if (!host) continue
    if (family.attr) {
      const text = host.getAttribute(family.attr)
      if (text) return { family, host, text }
      continue
    }
    const tip = family.tip ? host.querySelector<HTMLElement>(family.tip) : null
    if (tip) return { family, host, tip }
  }
  return null
}

// The lowest edge of the bars stuck to the top of the window (0 when there are none).
export function stickyTopEdge() {
  let edge = 0
  for (const element of document.querySelectorAll<HTMLElement>(STICKY_TOP)) {
    const position = getComputedStyle(element).position
    if (position !== 'sticky' && position !== 'fixed') continue
    const rect = element.getBoundingClientRect()
    if (rect.height === 0 || rect.bottom <= 0 || rect.top > 120 || rect.height > window.innerHeight / 3) continue
    edge = Math.max(edge, rect.bottom)
  }
  return edge
}

type Box = { top: number; bottom: number; left: number; right: number; width: number; height: number }

// Where a tip of this size goes beside its anchor: the side it prefers when it fits there, else the other side. A tip that
// fits on neither side is slid over its anchor to stay whole inside the room (cut, and then scrolling, only when it is
// taller than the whole room): a cut to the roomier side used to squeeze a phone's variant table into a low box.
// view.height is the lowest point the tip may reach: on a phone the top of the bottom dock (viewportBottomEdge), so a tip
// never opens under it. Left is kept EDGE px inside the window.
export function placeBeside(anchor: Box, width: number, height: number, prefer: 'above' | 'below', view = { width: window.innerWidth, height: viewportBottomEdge(), top: stickyTopEdge() }) {
  const top = view.top ? view.top + GAP : EDGE
  const bottom = view.height - EDGE
  const roomBelow = bottom - anchor.bottom - GAP
  const roomAbove = anchor.top - GAP - top
  const fitsBelow = height <= roomBelow, fitsAbove = height <= roomAbove
  const maxWidth = view.width - 2 * EDGE
  const shownWidth = Math.min(width, maxWidth)
  const left = Math.max(EDGE, Math.min(anchor.left + anchor.width / 2 - shownWidth / 2, view.width - EDGE - shownWidth))
  if (!fitsBelow && !fitsAbove) {
    const room = bottom - top
    const maxHeight = height > room ? Math.max(96, room) : null
    const shown = maxHeight ?? height
    const wanted = prefer === 'below' ? anchor.bottom + GAP : anchor.top - GAP - shown
    const placed = Math.max(top, Math.min(wanted, bottom - shown))
    return { top: placed, left, maxHeight, maxWidth: width > maxWidth ? maxWidth : null, below: placed + shown / 2 >= anchor.top + anchor.height / 2 }
  }
  const below = prefer === 'below' ? fitsBelow : !fitsAbove
  return {
    // Kept inside the room when the anchor itself is outside it (a held tip whose card has scrolled away).
    top: Math.max(top, Math.min(below ? anchor.bottom + GAP : anchor.top - GAP - height, bottom - height)),
    left,
    maxHeight: null as number | null,
    maxWidth: width > maxWidth ? maxWidth : null,
    below
  }
}

// Moves an element tip, shown in place, into the window: sideways to keep EDGE px from each side, and to the other side
// of its anchor (or cut in height) when it runs past the bottom of the window or under the sticky top bar.
export function fitTip(anchor: HTMLElement, tip: HTMLElement) {
  if (typingInside(tip)) return
  keepScroll(tip, () => fit(anchor, tip))
}

// Runs a placing of the tip without losing how far its scrolling list (.rr-vt-scroll) was scrolled.
export function keepScroll(tip: HTMLElement, run: () => void) {
  const list = tip.querySelector<HTMLElement>('.rr-vt-scroll')
  const top = list?.scrollTop ?? 0, left = list?.scrollLeft ?? 0
  run()
  if (list) { list.scrollTop = top; list.scrollLeft = left }
}

function fit(anchor: HTMLElement, tip: HTMLElement) {
  unfitTip(tip)
  // Measured without transitions: with reduced motion every property has a .01ms one, so a place just written (or just taken back) read as
  // the old one and the tip was put there.
  tip.style.setProperty('transition-property', 'none')
  let rect = tip.getBoundingClientRect()
  if (rect.width === 0 && rect.height === 0) { tip.style.removeProperty('transition-property'); return }
  const styled = ['transition-property']
  const set = (property: string, value: string) => { tip.style.setProperty(property, value); styled.push(property) }
  const width = window.innerWidth, height = viewportBottomEdge()
  if (rect.width > width - 2 * EDGE) { set('max-width', `${width - 2 * EDGE}px`); rect = tip.getBoundingClientRect() }
  const dx = rect.left < EDGE ? EDGE - rect.left : rect.right > width - EDGE ? Math.max(EDGE - rect.left, width - EDGE - rect.right) : 0
  const sticky = stickyTopEdge()
  const top = sticky ? sticky + GAP : EDGE
  let dy = 0
  if (rect.top < top || rect.bottom > height - EDGE) {
    const own = anchor.getBoundingClientRect()
    const below = rect.top + rect.height / 2 >= own.top + own.height / 2
    const place = placeBeside(own, rect.width, rect.height, below ? 'below' : 'above', { width, height, top: sticky })
    if (place.maxHeight !== null) { set('max-height', `${place.maxHeight}px`); set('overflow-y', 'auto') }
    dy = place.top - rect.top
  }
  if (dx || dy) set('translate', `${Math.round(dx)}px ${Math.round(dy)}px`)
  liftTip(tip, set)
  tip.dataset.touchTipStyled = styled.join(' ')
}

// What the browser's popover styles (Canvas background, a medium border, padding, centred in the window) would change
// on a lifted tip; their values as the page's stylesheets drew the tip in place are written back inline.
const SIDES = ['top', 'right', 'bottom', 'left']
const KEPT = [...SIDES.flatMap(side => [`border-${side}-width`, `border-${side}-style`, `border-${side}-color`, `padding-${side}`]), 'color', 'background-color', 'overflow-x', 'overflow-y']

// The tip, placed in its card, is moved to the browser's top layer (popover="manual") at the same place, fixed to the
// window: a tip that opens upward out of its card was painted under the list's tab bar and filter row (later in the page
// or in a higher stacking context), cut through by them. It stays in its host's DOM, so the CSS for an open host, a tap
// inside it and a tap outside it work as before. Placement keeps it under the sticky top bars (fitTip).
function liftTip(tip: HTMLElement, set: (property: string, value: string) => void) {
  if (typeof tip.showPopover !== 'function') return
  const rect = tip.getBoundingClientRect()
  if (rect.width === 0 && rect.height === 0) return
  const style = getComputedStyle(tip)
  const kept = KEPT.map(property => [property, style.getPropertyValue(property)] as const)
  const width = tip.offsetWidth || rect.width
  for (const [property, value] of kept) if (value) set(property, value)
  // Longhands only: taking a shorthand off again does not clear every longhand in every engine.
  set('position', 'fixed'); set('right', 'auto'); set('bottom', 'auto')
  for (const side of SIDES) set(`margin-${side}`, '0')
  set('transform', 'none'); set('translate', 'none')
  set('left', `${Math.round(rect.left)}px`); set('top', `${Math.round(rect.top)}px`); set('width', `${width}px`); set('box-sizing', 'border-box')
  set('max-height', style.maxHeight)
  tip.setAttribute('popover', 'manual')
  if (!tip.matches(':popover-open')) tip.showPopover()
  tip.dataset.touchTipLifted = ''
}

function showBubble(host: HTMLElement, text: string) {
  if (!bubble) {
    bubble = document.createElement('div')
    bubble.className = 'touch-tip-bubble'
    bubble.id = 'touch-tip-bubble'
    bubble.setAttribute('role', 'tooltip')
  }
  if (!bubble.isConnected) document.body.append(bubble)
  bubble.textContent = text
  bubble.style.cssText = `left:${EDGE}px;top:0;max-width:${Math.min(280, window.innerWidth - 2 * EDGE)}px;visibility:hidden`
  const place = placeBeside(host.getBoundingClientRect(), bubble.offsetWidth, bubble.offsetHeight, 'above')
  bubble.style.cssText = `left:${place.left}px;top:${place.top}px;max-width:${Math.min(280, window.innerWidth - 2 * EDGE)}px${place.maxHeight !== null ? `;max-height:${place.maxHeight}px;overflow-y:auto` : ''}`
  host.setAttribute('aria-describedby', bubble.id)
  return bubble
}

// false: the tip holds unsaved work and stays (force skips that question: the page is left, or the person already answered it).
export function closeTouchTip(force = false) {
  if (!open) return true
  const { host, tip } = open
  if (!force && !mayClose(host, tip)) return false
  host.removeAttribute(OPEN_ATTR)
  if (open.bubble) { tip.remove(); if (host.getAttribute('aria-describedby') === tip.id) host.removeAttribute('aria-describedby') }
  else unfitTip(tip)
  open = null
  host.dispatchEvent(new Event(TIP_CLOSE_EVENT))
  return true
}

// Takes back what fitTip set on a tip.
export function unfitTip(tip: HTMLElement) {
  if (tip.dataset.touchTipLifted !== undefined) {
    try { tip.hidePopover() } catch { /* already hidden */ }
    tip.removeAttribute('popover')
    delete tip.dataset.touchTipLifted
  }
  for (const property of tip.dataset.touchTipStyled?.split(' ') ?? []) tip.style.removeProperty(property)
  delete tip.dataset.touchTipStyled
}

/** The open tip, shown again when its row was moved in the list (a refresh in another order): a moved element leaves the top layer by itself. */
export function keepTouchTip() {
  if (open && !open.bubble && open.tip.dataset.touchTipLifted !== undefined && !open.tip.matches(':popover-open')) fitTip(open.host, open.tip)
}

/** The host's open tip placed again after its own content changed height. */
export function placeTouchTip(host: Element) {
  if (open && !open.bubble && open.host === host) fitTip(open.host, open.tip)
}

function openTouchTip(found: NonNullable<ReturnType<typeof familyOf>>) {
  if (!closeTouchTip()) return
  found.host.setAttribute(OPEN_ATTR, '')
  if ('text' in found) open = { host: found.host, tip: showBubble(found.host, found.text!), bubble: true }
  else { open = { host: found.host, tip: found.tip!, bubble: false }; width = window.innerWidth; fitTip(found.host, found.tip!) }
}

let start: { x: number; y: number; id: number } | null = null

function onPointerDown(event: PointerEvent) {
  start = event.pointerType === 'mouse' || !isTouchOnly() ? null : { x: event.clientX, y: event.clientY, id: event.pointerId }
}

function onPointerUp(event: PointerEvent) {
  if (!start || start.id !== event.pointerId) return
  const moved = Math.hypot(event.clientX - start.x, event.clientY - start.y) > SCROLL_SLOP
  start = null
  if (moved || !(event.target instanceof Element)) return
  const target = event.target
  // A tap inside the open tip (scrolling its table, reading it) leaves it open.
  if (open && open.tip.contains(target)) return
  if (open && !open.bubble && !mayClose(open.host, open.tip)) { swallowClick(); return }
  const found = familyOf(target)
  if (found && open && open.host === found.host) { closeTouchTip(); return }
  if (found) { openTouchTip(found); return }
  closeTouchTip()
}

// Reports: an explanation that opens from its "i" mark under the pointer or the focus (CSS only) is closed by Esc: its host carries
// [data-tip-dismissed] until the pointer leaves the mark or the focus does, so the same mark can open it again afterwards.
const MARK = '.reports-tip-mark'
const DISMISSED = 'data-tip-dismissed'
function dismissMarkTip() {
  const active = document.activeElement
  const marks = [document.querySelector<HTMLElement>(`${MARK}:hover`), active instanceof HTMLElement && active.matches(MARK) ? active : null]
  for (const mark of marks) mark?.closest('.reports-tip-host, .rr-metric-tipped')?.setAttribute(DISMISSED, '')
}
function releaseMarkTip(event: Event) {
  const mark = event.target instanceof Element ? event.target.closest(MARK) : null
  if (!mark) return
  const host = mark.closest('.reports-tip-host, .rr-metric-tipped')
  if (!host?.hasAttribute(DISMISSED)) return
  // The focus or the pointer may still be on the mark when the other one leaves: only a mark neither has gives the tip back.
  if (mark.matches(':hover') || mark === document.activeElement) return
  host.removeAttribute(DISMISSED)
}

function onKeyDown(event: KeyboardEvent) {
  if (event.key !== 'Escape') return
  if (open) closeTouchTip()
  dismissMarkTip()
}

function onScroll(event: Event) {
  if (!open) return
  // Scrolling the open tip's own list keeps it open.
  if (isHeld(open.tip) || (event.target instanceof Node && open.tip.contains(event.target))) return
  closeTouchTip()
}

// The window's width when the open tip was last placed: a held one keeps its place when only the height changes (the address bar).
let width = 0
function onResize() {
  if (!open || !isHeld(open.tip)) { closeTouchTip(); return }
  if (window.innerWidth === width) return
  width = window.innerWidth
  fitTip(open.host, open.tip)
}
const onPointerCancel = () => { start = null }

let installed = 0

// Registers the listeners once for the whole app; the returned function removes them (the last caller's call does).
export function installTouchTips() {
  if (installed++ === 0) {
    document.addEventListener('pointerdown', onPointerDown, true)
    document.addEventListener('pointerup', onPointerUp, true)
    document.addEventListener('pointercancel', onPointerCancel, true)
    document.addEventListener('keydown', onKeyDown)
    document.addEventListener('pointerout', releaseMarkTip, true)
    document.addEventListener('focusout', releaseMarkTip, true)
    document.addEventListener('scroll', onScroll, { capture: true, passive: true })
    window.addEventListener('resize', onResize)
  }
  return () => {
    if (--installed > 0) return
    closeTouchTip(true)
    document.removeEventListener('pointerdown', onPointerDown, true)
    document.removeEventListener('pointerup', onPointerUp, true)
    document.removeEventListener('pointercancel', onPointerCancel, true)
    document.removeEventListener('keydown', onKeyDown)
    document.removeEventListener('pointerout', releaseMarkTip, true)
    document.removeEventListener('focusout', releaseMarkTip, true)
    document.removeEventListener('scroll', onScroll, true)
    window.removeEventListener('resize', onResize)
  }
}
