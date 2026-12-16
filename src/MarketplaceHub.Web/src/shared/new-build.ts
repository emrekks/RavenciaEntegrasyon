import { fetchPanelShell } from './api/client'
import { isRealtimeConnected, subscribeRealtimeConnection } from './realtime-connection'

// An open tab keeps running the build it was loaded with; a released change then looks as if it never came (owner, 16 Dec 2026).
// The name of the build's entry file tells one build from another: a change in any script or stylesheet of the panel renames it, a
// release of the API or the worker alone does not. The shell ("/", a static page sent with no-store) names the entry of the build the
// server runs now; it is compared with the one this page was loaded with. Nothing here reloads the page (NewBuildNotice offers it).

/** The least time between two looks, however often the tab is focused. */
export const newBuildMinGapMs = 60_000
/** A look by itself while the tab is shown. */
export const newBuildCheckEveryMs = 300_000

/** The entry script a page names ("/assets/index-….js"); null in a page that is not the built shell. */
export function buildEntry(page: Document) {
  return page.querySelector('script[type="module"][src^="/assets/index-"]')?.getAttribute('src') ?? null
}

/** The build this page runs; null under the development server, where nothing is watched. */
export const ownBuildEntry = buildEntry(document)

/** The entry of the build the server runs now; null whenever it was not read for certain (offline, an error, another page). */
export async function readServerEntry(): Promise<string | null> {
  if (!navigator.onLine) return null
  try {
    const response = await fetchPanelShell()
    if (!response.ok || !response.headers.get('content-type')?.includes('text/html')) return null
    return buildEntry(new DOMParser().parseFromString(await response.text(), 'text/html'))
  } catch {
    return null
  }
}

/**
 * Looks when the tab is shown or focused, when the live channel comes back (a deploy drops it) and every five minutes; never in a
 * hidden tab. A wish inside the minute after a look waits for its end. `found` gets the waiting build's entry, or null when the
 * server runs this page's own build; an answer that says nothing certain is not passed on. Returns the stop.
 */
export function watchForNewBuild(own: string, found: (entry: string | null) => void) {
  let last = Date.now()
  let timer = 0
  let stopped = false
  const look = () => {
    if (stopped || timer || document.visibilityState !== 'visible') return
    const wait = last + newBuildMinGapMs - Date.now()
    if (wait > 0) { timer = window.setTimeout(() => { timer = 0; look() }, wait); return }
    last = Date.now()
    void readServerEntry().then(entry => { if (entry && !stopped) found(entry === own ? null : entry) })
  }
  const interval = window.setInterval(look, newBuildCheckEveryMs)
  const unsubscribe = subscribeRealtimeConnection(() => { if (isRealtimeConnected()) look() })
  document.addEventListener('visibilitychange', look)
  window.addEventListener('focus', look)
  return () => {
    stopped = true
    window.clearInterval(interval)
    window.clearTimeout(timer)
    unsubscribe()
    document.removeEventListener('visibilitychange', look)
    window.removeEventListener('focus', look)
  }
}
