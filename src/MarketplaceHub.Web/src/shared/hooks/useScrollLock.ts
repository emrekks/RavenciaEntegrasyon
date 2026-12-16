import { useEffect, useSyncExternalStore } from 'react'
import { isHomeScreenApp } from '../phone-shell'

type MainLockState = { count: number; previousOverflow: string }
type ScrollLock = { main: HTMLElement | null; root: boolean; layer: boolean; hold: boolean }
// layer: false for a lock that is not a layer over the page (the phone's full-screen menu, which keeps the bottom bar).
// hold: false counts the lock (the page is "locked" for the menu's own bookkeeping) but leaves the document's overflow alone: a Home Screen app (standalone,
// black-translucent, viewport-fit=cover) shortens the height that position: fixed bottoms rest on while body has overflow: hidden (WebKit bugs 236445, 237961, 254868),
// which lifted the dock about the safe area's height. The phone menu covers the page itself, so it needs no overflow lock.
type LockOptions = { root?: boolean; layer?: boolean; hold?: boolean }

const activeLocks = new Set<ScrollLock>()
// The phone's bottom bar (dock and task bar) hides while any layer holds a lock: one mark for every window, sheet and panel
// (see bottom-nav.css, html[data-rv-layer]). Every overlay already takes this one counted lock to hold the page still.
const layerListeners = new Set<() => void>()
const layerOpen = () => [...activeLocks].some(lock => lock.layer)
function syncLayerMark() {
  if (layerOpen()) document.documentElement.setAttribute('data-rv-layer', ''); else document.documentElement.removeAttribute('data-rv-layer')
  layerListeners.forEach(listener => listener())
}
/** True while a window, sheet or panel (any page lock except the full-screen menu's) is open. */
export function useLayerOpen() {
  return useSyncExternalStore(listener => { layerListeners.add(listener); return () => { layerListeners.delete(listener) } }, layerOpen, () => false)
}
const mainLockStates = new Map<HTMLElement, MainLockState>()
let previousBodyOverflow = ''
let rootLocks = 0
let previousRootStyles: { html: [string, string, string]; body: [string, string] } | null = null

// The value put back when the last lock goes. A lock never remembers 'hidden' as the page's own value: when two overlays
// locked the page at once, the second one used to remember the first one's 'hidden' and put it back after both closed,
// which left the page unable to scroll (the phone menu did this).
const unlocked = (value: string) => value === 'hidden' ? '' : value

// A root lock also holds the document itself still: html clipped to the screen, no rubber-band scrolling (the phone
// sign-in screen, which must fit one screen; iOS Safari otherwise still drags the page).
function lockRoot() {
  rootLocks += 1
  if (rootLocks > 1) return
  const html = document.documentElement.style
  const body = document.body.style
  previousRootStyles = { html: [unlocked(html.overflow), html.height, html.overscrollBehavior], body: [body.height, body.overscrollBehavior] }
  html.height = '100%'; html.overflow = 'hidden'; html.overscrollBehavior = 'none'
  body.height = '100%'; body.overscrollBehavior = 'none'
}

function unlockRoot() {
  rootLocks = Math.max(0, rootLocks - 1)
  if (rootLocks || !previousRootStyles) return
  const html = document.documentElement.style
  const body = document.body.style
  ;[html.overflow, html.height, html.overscrollBehavior] = previousRootStyles.html
  ;[body.height, body.overscrollBehavior] = previousRootStyles.body
  previousRootStyles = null
}

// A box that scrolls or clips its content on the block axis, which is what makes it the scroll container sticky children are computed against (overflow-x: clip with a visible
// overflow-y, which main has on a phone, does not). jsdom does not fill overflow-y from the `overflow` shorthand, so the shorthand's last value is read too.
function isScrollBox(element: HTMLElement) {
  const style = getComputedStyle(element)
  const scrolls = (value: string | undefined) => /hidden|auto|scroll/.test(value ?? '')
  return scrolls(style.overflowY) || scrolls(style.overflow.split(' ').pop())
}

function acquire(lockMain: boolean, { root = false, layer = true, hold = true }: LockOptions = {}) {
  if (!activeLocks.size) previousBodyOverflow = unlocked(document.body.style.overflow)

  // main is locked only when it is a box of its own (overflow hidden, auto, scroll). On a phone the DOCUMENT scrolls and main is overflow: visible: giving it overflow: hidden there turns it into the
  // scroll container the sticky top bar is computed against, and the bar jumps to the page's start (owner, 16 Dec 2026: no dim and no bar over a scrolled page).
  const mainCandidate = lockMain ? document.querySelector<HTMLElement>('.app-shell.stitch-shell > main') : null
  const main = mainCandidate && isScrollBox(mainCandidate) ? mainCandidate : null
  if (main) {
    const state = mainLockStates.get(main)
    if (state) {
      state.count += 1
    } else {
      mainLockStates.set(main, { count: 1, previousOverflow: unlocked(main.style.overflow) })
    }
    main.style.overflow = 'hidden'
  }
  if (root) lockRoot()

  const lock = { main, root, layer, hold }
  activeLocks.add(lock)
  // A Home Screen app takes no body overflow lock (phone-shell.ts isHomeScreenApp); the overlay lock holds its touches instead.
  if (hold && !isHomeScreenApp()) document.body.style.overflow = 'hidden'
  syncLayerMark()
  return () => release(lock)
}

function release(lock: ScrollLock) {
  if (!activeLocks.delete(lock)) return

  if (lock.main) {
    const state = mainLockStates.get(lock.main)
    if (state) {
      state.count -= 1
      if (state.count <= 0) {
        lock.main.style.overflow = state.previousOverflow
        mainLockStates.delete(lock.main)
      }
    }
  }
  if (lock.root) unlockRoot()

  if (![...activeLocks].some(other => other.hold)) document.body.style.overflow = previousBodyOverflow
  syncLayerMark()
}

/**
 * The page is unlocked while no overlay holds the lock, even if a style was left behind (a browser that restored a
 * page from its cache, a component that went away without its cleanup). Safe to call at any time.
 */
export function releaseOrphanedScrollLock() {
  if (activeLocks.size) return
  if (document.body.style.overflow === 'hidden') document.body.style.overflow = ''
  const main = document.querySelector<HTMLElement>('.app-shell.stitch-shell > main')
  if (main && main.style.overflow === 'hidden' && !mainLockStates.has(main)) main.style.overflow = ''
  const html = document.documentElement.style
  if (html.overflow === 'hidden') {
    html.overflow = ''; html.height = ''; html.overscrollBehavior = ''
    document.body.style.height = ''; document.body.style.overscrollBehavior = ''
  }
  rootLocks = 0
  previousRootStyles = null
  syncLayerMark()
}

/** Locks the page for an overlay that is not a hook user; call the returned function when it closes. */
export function lockPageScroll(lockMain = false, options?: LockOptions) {
  return acquire(lockMain, options)
}

/**
 * Keeps body and the application scroll owner locked until every overlay closes. `root` also holds the document
 * (html) still with no rubber-band scrolling, for a screen that must fit the viewport.
 */
export function useScrollLock(enabled: boolean, lockMain = false, { root = false, layer = true, hold = true }: LockOptions = {}) {
  useEffect(() => {
    if (!enabled) return
    return acquire(lockMain, { root, layer, hold })
  }, [enabled, lockMain, root, layer, hold])
}
