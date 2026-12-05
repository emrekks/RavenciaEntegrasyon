// A small menu or card that hangs off its trigger (position: absolute inside a card, a table cell or an image tile, or
// position: fixed) keeps the side its stylesheet gives it, but never runs past the window's edge: on a phone the
// right-hand card's menu would otherwise open half off the screen. clampIntoViewport moves it sideways by rewriting its
// left/right offsets, so EDGE px stay free on each side, and narrows it when the window is narrower than the menu.
// Nothing changes while it fits, so a desktop menu stays where its stylesheet puts it.
//
// The box is measured from its layout (offsetLeft/offsetWidth), not getBoundingClientRect: the menus' opening
// animation (rv-motion-pop, styles/motion.css) scales and translates them, which would skew a measured rect. The
// offsets, not `translate`, are moved for the same reason: that animation runs on `translate`.
export const VIEWPORT_EDGE = 12
const MOVED = 'viewportClamp'

function layoutLeft(element: HTMLElement) {
  const parent = element.offsetParent
  if (!(parent instanceof HTMLElement)) return element.offsetLeft
  return parent.getBoundingClientRect().left + parent.clientLeft - parent.scrollLeft + element.offsetLeft
}

// What stays on top of a phone's page at the bottom of the screen: the dock's capsule, its task panel and the warning pill
// above it, and any bar a page marks [data-sticky-bottom]. A layer that opens beside its trigger never runs under them.
const STICKY_BOTTOM = '.rv-dock-layer .rv-dock, .rv-dock-layer .rv-dock-panel, .rv-dock-layer .rv-dock-top, [data-sticky-bottom]'

/**
 * The lowest point a layer that opens beside its trigger may reach: the bottom of the visible window (the visual viewport,
 * so the on-screen keyboard counts) or the top edge of the phone's dock and bottom bars when they are shown. A wider
 * screen has no dock (display: none), so this is the window's height there.
 */
export function viewportBottomEdge() {
  const viewport = typeof window !== 'undefined' ? window.visualViewport : null
  let edge = window.innerHeight
  if (viewport && viewport.height > 0) edge = Math.min(edge, viewport.offsetTop + viewport.height)
  for (const element of document.querySelectorAll<HTMLElement>(STICKY_BOTTOM)) {
    const rect = element.getBoundingClientRect()
    if (rect.height === 0 || rect.width === 0 || rect.top < window.innerHeight / 2 || rect.top >= edge) continue
    const style = getComputedStyle(element)
    if (style.visibility === 'hidden' || style.display === 'none' || Number(style.opacity) === 0) continue
    // A hidden dock layer (a window or sheet is open) hides its parts through the layer.
    const layer = element.closest<HTMLElement>('.rv-dock-layer')
    if (layer && (layer.hasAttribute('inert') || getComputedStyle(layer).visibility === 'hidden')) continue
    edge = rect.top
  }
  return edge
}

/** Takes back what clampIntoViewport set. */
export function unclampViewport(element: HTMLElement) {
  for (const property of element.dataset[MOVED]?.split(' ') ?? []) element.style.removeProperty(property)
  delete element.dataset[MOVED]
}

export function clampIntoViewport(element: HTMLElement | null, edge = VIEWPORT_EDGE) {
  if (!element) return
  unclampViewport(element)
  const width = element.offsetWidth
  if (width === 0 && element.offsetHeight === 0) return
  const view = document.documentElement.clientWidth || window.innerWidth
  const set: string[] = []
  let shown = width
  if (width > view - 2 * edge) { element.style.setProperty('max-width', `${view - 2 * edge}px`); set.push('max-width'); shown = element.offsetWidth }
  const left = layoutLeft(element)
  const right = left + shown
  const dx = left < edge ? edge - left : right > view - edge ? Math.max(edge - left, view - edge - right) : 0
  if (Math.round(dx) !== 0) {
    const style = getComputedStyle(element)
    const cssLeft = parseFloat(style.left)
    const cssRight = parseFloat(style.right)
    if (Number.isFinite(cssLeft)) { element.style.setProperty('left', `${Math.round(cssLeft + dx)}px`); set.push('left') }
    if (Number.isFinite(cssRight)) { element.style.setProperty('right', `${Math.round(cssRight - dx)}px`); set.push('right') }
  }
  if (set.length) element.dataset[MOVED] = set.join(' ')
}

