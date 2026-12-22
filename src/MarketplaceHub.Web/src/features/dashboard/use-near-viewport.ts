import { useEffect, useState, type RefObject } from 'react'
import { scrollParent } from '../../shared/components/useStuckBottom'

// About a third of a phone's screen ahead (the overview's Entegrasyon Durumu starts ~475 px below a 375x812 screen's first view).
const aheadPx = 300

/**
 * True from the moment `ref` comes within 300 px of the screen, and from then on. It is looked at once `ready` says the page
 * above has its data: before that a page still drawn short would have it near. True at once without IntersectionObserver.
 * The margin only widens the observer's own root, so that is the element that scrolls (on a desktop the content area, not the window).
 */
export function useNearViewport(ref: RefObject<HTMLElement | null>, ready: boolean) {
  const [near, setNear] = useState(() => typeof IntersectionObserver === 'undefined')
  useEffect(() => {
    if (near || !ready || !ref.current) return undefined
    const observer = new IntersectionObserver(entries => { if (entries.some(entry => entry.isIntersecting)) setNear(true) }, { root: scrollParent(ref.current), rootMargin: `${aheadPx}px 0px` })
    observer.observe(ref.current)
    return () => observer.disconnect()
  }, [near, ready, ref])
  return near
}
