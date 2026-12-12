// A new page opens at its top (owner, 12 Nov); filters and tabs on the same page keep the scroll position.
// - A page lock (the phone's full-screen menu, the notification sheet) holds the viewport while it is open: a scrollTo
//   made then is lost and the old offset comes back when the lock goes, so the reset waits until no lock is held.
// - Back and forward (POP) leave the position to the browser, which restores the one the page had.
export function shouldResetScroll({ pathname, lastPathname, locked, navigationType }: { pathname: string; lastPathname: string | null; locked: boolean; navigationType: string }) {
  if (locked) return false
  if (pathname === lastPathname) return false
  return navigationType !== 'POP' || lastPathname === null
}

// The phone's dock: a tap on the page that is already open takes it back to its top (owner, 12 Dec 2026), smoothly, or at once
// under reduced motion. Every place that can be scrolled is brought up: the window (the phone's page scroller), the shell's
// main and content areas and any list inside the page that scrolls on its own (its own scroll position, not a new fetch).
export function scrollOpenPageToTop() {
  if (typeof window === 'undefined') return
  const behavior: ScrollBehavior = window.matchMedia?.('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth'
  const main = document.querySelector<HTMLElement>('.app-shell > main')
  const inner = main ? [main, ...main.querySelectorAll<HTMLElement>('*')] : []
  for (const element of inner) {
    if (element.scrollTop <= 0) continue
    const overflow = getComputedStyle(element).overflowY
    if (overflow === 'auto' || overflow === 'scroll' || element === main) element.scrollTo?.({ top: 0, left: element.scrollLeft, behavior })
  }
  window.scrollTo({ top: 0, left: window.scrollX, behavior })
}
