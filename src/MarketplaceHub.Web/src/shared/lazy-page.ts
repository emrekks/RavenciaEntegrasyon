import { ownBuildEntry, readServerEntry } from './new-build'
import { createElement, lazy, useEffect, useState, type ComponentProps, type ComponentType, type LazyExoticComponent, type ReactNode } from 'react'

// After a deploy the previous build's chunks are gone: the server answers their URLs with 404, so a tab that still runs
// the old build cannot load the next screen and stays stuck until F5. When a screen's code fails to load and the server runs
// another build, reload once to pick it up (at most once in 30 seconds). A dropped connection never reloads the page: what is
// typed in an open form would be lost.
const reloadKey = 'rv-reloaded-for-new-build'

export function isChunkLoadError(error: unknown) {
  const message = error instanceof Error ? `${error.name} ${error.message}` : String(error)
  return /dynamically imported module|Importing a module script failed|module script|MIME type|ChunkLoadError|Loading chunk|Unable to preload CSS/i.test(message)
}

let reloading = false
export function reloadForNewBuild() {
  if (reloading) return true
  try {
    const last = Number(sessionStorage.getItem(reloadKey) ?? 0)
    if (Date.now() - last < 30_000) return false
    sessionStorage.setItem(reloadKey, String(Date.now()))
  } catch { /* storage unavailable: still reload */ }
  reloading = true
  window.location.reload()
  return true
}

/** After a failed download: loads the new build when the server says it runs another one. True when the page is being reloaded. */
export async function reloadIfBuildReplaced(): Promise<boolean> {
  const current = await readServerEntry()
  return current !== null && ownBuildEntry !== null && current !== ownBuildEntry && reloadForNewBuild()
}

// Loads that answer for their own failure, under way now.
let ownFailures = 0

/** Runs a download whose failure the caller tells itself: listenForPreloadErrors leaves it alone until it has ended. */
export function loadWithoutReload<T>(load: () => Promise<T>): Promise<T> {
  ownFailures++
  return load().finally(() => { ownFailures-- })
}

/**
 * The code of a screen or a window could not be downloaded: load the new build when a deploy replaced this one. Vite announces every
 * failed import() with this event before the import rejects, so a catch at the import alone does not keep the page. The failure itself
 * goes on to whoever asked (never event.preventDefault(): the import would then answer with no module), so a short network drop is
 * tried again (lazyPage). Returns the stop.
 */
export function listenForPreloadErrors() {
  const failed = () => { if (!ownFailures) void reloadIfBuildReplaced() }
  window.addEventListener('vite:preloadError', failed)
  return () => window.removeEventListener('vite:preloadError', failed)
}

// A dropped connection for a moment: the download is tried again after half a second and after 1.5 seconds more.
const loadRetryDelaysMs: readonly number[] = [500, 1500]

// Screens whose code failed to load, each with the step that gives it a fresh lazy component.
const failedPages = new Set<() => void>()

/**
 * React.lazy keeps a failed load for good. The error box calls this before it draws the screen again (Tekrar Dene, or
 * another address): every screen whose load failed gets a fresh lazy component and downloads its code again. False: none did. Not done
 * inside the failed load itself, since React draws a failed tree once more at once and would loop on it.
 */
export function retryFailedLazyPages() {
  const any = failedPages.size > 0
  for (const renew of failedPages) renew()
  failedPages.clear()
  return any
}

/** A screen loaded on first use, or ahead of it (preload); the options' array form is the retry delays alone. */
export type LazyPageOptions = readonly number[] | { retryDelaysMs?: readonly number[]; waiting?: ReactNode }
export type PreloadablePage<T extends ComponentType<any>> = LazyExoticComponent<T> & { preload: () => Promise<void> } // eslint-disable-line @typescript-eslint/no-explicit-any -- same constraint as React.lazy

/**
 * A screen loaded on first use; a short network drop is tried again, a build a deploy replaced reloads once.
 *
 * Once its code is in, the screen is drawn directly: through React.lazy even a loaded screen suspends on its first render,
 * and React holds a Suspense boundary's content back until 300 ms after its fallback showed (React's FALLBACK_THROTTLE_MS),
 * so a reload of Siparişler drew the shell and then waited ~300 ms more for a page whose code was already there (20 Dec
 * 2026). `preload()` starts the download ahead (the address a reload opens, main.tsx); a screen whose preload is still
 * under way draws `waiting` (a skeleton of the page) instead of suspending, and itself as soon as its code is in.
 *
 * A mount keeps the element type it began with (state, not `loaded` read on every render): to React the lazy element and the
 * loaded component are two components, so a screen mounted through React.lazy and drawn directly on its next render was taken
 * down and mounted afresh, and its open menu and picks were gone (25 Dec 2026: the first filter pick on Ürünler).
 */
// eslint-disable-next-line @typescript-eslint/no-explicit-any -- same constraint as React.lazy
export function lazyPage<T extends ComponentType<any>>(loader: () => Promise<{ default: T }>, options: LazyPageOptions = loadRetryDelaysMs): PreloadablePage<T> {
  const { retryDelaysMs = loadRetryDelaysMs, waiting = null } = Array.isArray(options) ? { retryDelaysMs: options as readonly number[] } : options as Exclude<LazyPageOptions, readonly number[]>
  let loaded: T | null = null
  let pending: Promise<{ default: T }> | null = null
  let preloading: Promise<unknown> | null = null
  const load = async (): Promise<{ default: T }> => {
    for (let attempt = 0; ; attempt++) {
      try {
        const module = await loader()
        loaded = module.default
        return module
      } catch (error) {
        if (isChunkLoadError(error) && attempt < retryDelaysMs.length) { await new Promise(resolve => setTimeout(resolve, retryDelaysMs[attempt])); continue }
        if (isChunkLoadError(error) && await reloadIfBuildReplaced()) return new Promise(() => {})
        failedPages.add(renew)
        throw error
      }
    }
  }
  // One download however many ask: the preload and React.lazy share it; a failed one is tried afresh next time.
  const loadOnce = () => pending ??= load().catch(error => { pending = null; throw error })
  const renew = () => { current = lazy(loadOnce) }
  let current: LazyExoticComponent<T> = lazy(loadOnce)
  // What a mount draws: the screen itself, `waiting` until a preload under way has ended, or the screen through React.lazy.
  type Held = { type: T | LazyExoticComponent<T> | null; waitFor: Promise<unknown> | null }
  const choose = (): Held => loaded ? { type: loaded, waitFor: null } : preloading ? { type: null, waitFor: preloading } : { type: current, waitFor: null }
  function LazyPage(props: ComponentProps<T>) {
    const [held, hold] = useState(() => choose())
    const { waitFor } = held
    useEffect(() => {
      if (!waitFor) return undefined
      let live = true
      const done = () => { if (live) hold({ type: loaded ?? current, waitFor: null }) }
      void waitFor.then(done, done)
      return () => { live = false }
    }, [waitFor])
    return held.type ? createElement(held.type as ComponentType<ComponentProps<T>>, props) : waiting
  }
  const page = LazyPage as unknown as PreloadablePage<T>
  page.preload = () => {
    if (loaded) return Promise.resolve()
    const started = preloading ??= loadOnce().finally(() => { if (preloading === started) preloading = null })
    return started.then(() => undefined, () => undefined)
  }
  return page
}
