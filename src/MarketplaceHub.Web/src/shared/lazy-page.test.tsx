import { Suspense } from 'react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, waitFor } from '../test/render'
import { ErrorBoundary } from './components/ErrorBoundary'
import { isChunkLoadError, lazyPage } from './lazy-page'

// The build the server runs now; this page runs index-OLD.js.
const build = vi.hoisted(() => ({ server: null as string | null }))
vi.mock('./new-build', () => ({ ownBuildEntry: '/assets/index-OLD.js', readServerEntry: () => Promise.resolve(build.server) }))

const reloadKey = 'rv-reloaded-for-new-build'

function Screen() { return <p className="loaded">Faturalar</p> }

beforeEach(() => {
  vi.spyOn(console, 'error').mockImplementation(() => {})
  build.server = null
  // A reload already happened a moment ago: this failure must show the box instead of reloading again.
  sessionStorage.setItem(reloadKey, String(Date.now()))
})
afterEach(() => { cleanup(); sessionStorage.clear(); vi.restoreAllMocks() })

describe('lazy pages', () => {
  it('downloads the screen again when Tekrar Dene is pressed after its code failed to load', async () => {
    let calls = 0
    const loader = vi.fn(() => ++calls === 1
      ? Promise.reject(new TypeError('Failed to fetch dynamically imported module: /assets/InvoicesPage-old.js'))
      : Promise.resolve({ default: Screen }))
    const Page = lazyPage(loader, [])
    const { host } = render(<ErrorBoundary><Suspense fallback={<p>Yükleniyor</p>}><Page /></Suspense></ErrorBoundary>)
    await waitFor(() => host.querySelector('[role="alert"]'))
    expect(host.textContent).toContain('Ekranın kodu indirilemedi')
    click(byText(host, 'button', 'Tekrar Dene'))
    await waitFor(() => host.querySelector('.loaded'))
    expect(loader).toHaveBeenCalledTimes(2)
  })

  it('tries a failed download again by itself before giving up', async () => {
    let calls = 0
    const loader = vi.fn(() => ++calls < 3 ? Promise.reject(new TypeError('Failed to fetch dynamically imported module')) : Promise.resolve({ default: Screen }))
    const Page = lazyPage(loader, [1, 1])
    const { host } = render(<ErrorBoundary><Suspense fallback={null}><Page /></Suspense></ErrorBoundary>)
    await waitFor(() => host.querySelector('.loaded'))
    expect(loader).toHaveBeenCalledTimes(3)
    expect(host.querySelector('[role="alert"]')).toBeNull()
  })

  // 39-2: the page used to reload at the first failed download, and what was typed in an open form was lost.
  it('never reloads while the server still runs this build or cannot be reached: the box offers another try', async () => {
    sessionStorage.removeItem(reloadKey)
    for (const server of [null, '/assets/index-OLD.js']) {
      build.server = server
      const Page = lazyPage(() => Promise.reject(new TypeError('Failed to fetch dynamically imported module')), [])
      const { host } = render(<ErrorBoundary><Suspense fallback={null}><Page /></Suspense></ErrorBoundary>)
      await waitFor(() => host.querySelector('[role="alert"]'))
      expect(sessionStorage.getItem(reloadKey)).toBeNull()
      cleanup()
    }
  })

  it('draws the fallback instead of the box where the panel can do without the part', async () => {
    const Page = lazyPage(() => Promise.reject(new TypeError('Failed to fetch dynamically imported module')), [])
    const { host } = render(<><p>Panel</p><ErrorBoundary fallback={<i className="quiet" />}><Suspense fallback={null}><Page /></Suspense></ErrorBoundary></>)
    await waitFor(() => host.querySelector('.quiet'))
    expect(host.querySelector('[role="alert"]')).toBeNull()
  })

  it('reloads once for a new build, never again within 30 seconds', async () => {
    // jsdom cannot reload; the guard's time stamp shows the reload was asked for.
    sessionStorage.removeItem(reloadKey)
    build.server = '/assets/index-NEW.js'
    const loader = () => Promise.reject(new TypeError('Failed to fetch dynamically imported module'))
    const First = lazyPage(loader, [])
    const first = render(<ErrorBoundary><Suspense fallback={null}><First /></Suspense></ErrorBoundary>)
    await waitFor(() => sessionStorage.getItem(reloadKey))
    const reloadedAt = sessionStorage.getItem(reloadKey)
    // The page that asked for the reload waits for it instead of showing the box.
    expect(first.host.querySelector('[role="alert"]')).toBeNull()
    // The new page: its own state, the same tab.
    vi.resetModules()
    const fresh = await import('./lazy-page')
    const Second = fresh.lazyPage(loader, [])
    const { host } = render(<ErrorBoundary><Suspense fallback={null}><Second /></Suspense></ErrorBoundary>)
    await waitFor(() => host.querySelector('[role="alert"]'))
    expect(sessionStorage.getItem(reloadKey)).toBe(reloadedAt)
  })

  it('draws the waiting blocks while a preload is under way and then the screen itself, without suspending', async () => {
    let finish: (module: { default: typeof Screen }) => void = () => undefined
    const loader = vi.fn(() => new Promise<{ default: typeof Screen }>(resolve => { finish = resolve }))
    const Page = lazyPage(loader, { retryDelaysMs: [], waiting: <p className="waiting">Bekleniyor</p> })
    void Page.preload()
    const { host } = render(<Suspense fallback={<p className="fallback">Yükleniyor</p>}><Page /></Suspense>)
    expect(host.querySelector('.waiting')).not.toBeNull()
    expect(host.querySelector('.fallback')).toBeNull()
    finish({ default: Screen })
    await waitFor(() => host.querySelector('.loaded'))
    expect(host.querySelector('.fallback')).toBeNull()
    expect(loader).toHaveBeenCalledTimes(1)
  })

  it('draws a screen whose code is already in at once, with no Suspense fallback', async () => {
    const Page = lazyPage(() => Promise.resolve({ default: Screen }), [])
    await Page.preload()
    const { host } = render(<Suspense fallback={<p className="fallback">Yükleniyor</p>}><Page /></Suspense>)
    expect(host.querySelector('.loaded')).not.toBeNull()
  })

  it('tells a chunk load failure from other errors', () => {
    expect(isChunkLoadError(new TypeError('Failed to fetch dynamically imported module: x.js'))).toBe(true)
    expect(isChunkLoadError(new Error('Unable to preload CSS for /assets/InvoicesPage-old.css'))).toBe(true)
    expect(isChunkLoadError(new Error('Cannot read properties of undefined'))).toBe(false)
  })
})
