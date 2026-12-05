import { useLayoutEffect, type RefObject } from 'react'
import { phoneShellQuery } from '../phone-shell'
import { stickyTopEdge } from '../touch-tips'
import { clampIntoViewport, viewportBottomEdge } from '../viewport-clamp'

const EDGE = 16

// The box of the nearest ancestor that cuts off what runs past it (overflow other than visible), if any.
function clippingBox(element: HTMLElement) {
  for (let parent = element.parentElement; parent && parent !== document.body && parent !== document.documentElement; parent = parent.parentElement) {
    const style = getComputedStyle(parent)
    if (style.overflowX !== 'visible' || style.overflowY !== 'visible') return parent.getBoundingClientRect()
  }
  return null
}

/**
 * Where a menu of this height goes beside its anchor, given the room's top and bottom: under it when it fits, above it
 * when it fits there or has more room, else on the roomier side with its height cut (it scrolls).
 * On a phone (`phone`) a menu that fits on neither side but would fit under its anchor once the page scrolls up by
 * `scrollBy` px opens there whole instead: a 34 px row list squeezed into a sliver over the bottom dock was unusable.
 */
export function placeMenu(anchor: { top: number; bottom: number }, height: number, room: { top: number; bottom: number; under: number; spare: number; sticky: number }, phone: boolean) {
  const below = room.bottom - anchor.bottom - EDGE
  const above = anchor.top - room.top
  if (phone && height > below && height > above && anchor.bottom + EDGE + height <= room.under) {
    // room.under: how low the menu may reach inside the box that clips it; room.spare: how far the page can still scroll;
    // room.sticky: the bottom of the bars stuck to the top, which the trigger stays below.
    const scrollBy = Math.ceil(height - below)
    if (scrollBy <= room.spare && anchor.top - scrollBy >= room.sticky + EDGE) return { up: false, maxHeight: null, scrollBy }
  }
  const up = height > below && above > below
  const space = up ? above : below
  return { up, maxHeight: height > space ? Math.max(160, Math.floor(space)) : null, scrollBy: 0 }
}

/**
 * A dropdown that hangs under its trigger (position: absolute; top: 100%) opens above it instead when the room under the
 * trigger is too small and there is more above (data-placement="up", styles/menus.css), and its height is held to the
 * room it gets, scrolling inside. Sideways it is kept inside the window (clampIntoViewport). `menu` finds the menu inside `root`;
 * the trigger is the root's first button, or the root itself with anchorOn "root" (a list that hangs off a whole card).
 * On a phone the room ends at the top of the bottom dock (viewportBottomEdge) and at the edges of a box that clips the menu
 * (a rounded inbox with overflow: hidden cut a menu flipped above its trigger); one that fits nowhere scrolls the page.
 */
export function useMenuFlip(open: boolean, root: RefObject<HTMLElement | null>, menu: string, anchorOn: 'button' | 'root' = 'button') {
  useLayoutEffect(() => {
    if (!open) return
    const place = () => {
      const host = root.current
      const list = host?.querySelector<HTMLElement>(menu)
      if (!host || !list) return
      list.removeAttribute('data-placement')
      list.style.removeProperty('max-height')
      list.style.removeProperty('overflow-y')
      const anchor = (anchorOn === 'root' ? host : host.querySelector('button') ?? host).getBoundingClientRect()
      const height = list.offsetHeight
      const phone = window.matchMedia?.(phoneShellQuery).matches ?? false
      const clip = phone ? clippingBox(host) : null
      const scroller = document.scrollingElement
      const room = {
        top: Math.max(EDGE, clip ? clip.top : 0),
        bottom: Math.min(viewportBottomEdge(), clip ? clip.bottom + EDGE : Infinity),
        under: clip ? clip.bottom : Infinity,
        spare: scroller ? scroller.scrollHeight - scroller.clientHeight - scroller.scrollTop : 0,
        sticky: phone ? stickyTopEdge() : 0
      }
      const placed = placeMenu(anchor, height, room, phone)
      if (placed.scrollBy && scroller) scroller.scrollTop += placed.scrollBy
      if (placed.up) list.setAttribute('data-placement', 'up')
      if (placed.maxHeight !== null) { list.style.setProperty('max-height', `${placed.maxHeight}px`); list.style.setProperty('overflow-y', 'auto') }
      clampIntoViewport(list)
    }
    place()
    window.addEventListener('resize', place)
    return () => window.removeEventListener('resize', place)
  }, [open, root, menu, anchorOn])
}
