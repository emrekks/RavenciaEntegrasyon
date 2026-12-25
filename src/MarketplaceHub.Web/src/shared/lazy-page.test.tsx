import { startTransition, Suspense, useState } from 'react'
import { createRoot } from 'react-dom/client'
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

  // The first filter pick on Ürünler writes the address, the route renders again, and the page was mounted anew (25 Dec 2026).
  describe('a mounted screen stays mounted', () => {
    // Draws for real, outside act(): act() renders a transition at once, and the lazy element is only mounted when React waits for
    // the code in a transition and goes on from there.
    const pause = (ms: number) => new Promise(resolve => setTimeout(resolve, ms))
    const until = async (seen: () => unknown) => {
      for (let tries = 0; tries < 200 && !seen(); tries++) await pause(5)
      expect(seen()).toBeTruthy()
    }
    const acting = globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }
    let actBefore: boolean | undefined
    let root: ReturnType<typeof createRoot> | null = null
    beforeEach(() => { actBefore = acting.IS_REACT_ACT_ENVIRONMENT; acting.IS_REACT_ACT_ENVIRONMENT = false })
    afterEach(async () => { root?.unmount(); root = null; await pause(0); acting.IS_REACT_ACT_ENVIRONMENT = actBefore })

    function Counter({ name, address }: { name: string; address: string }) {
      const [picks, setPicks] = useState(0)
      return <button type="button" className={name} data-address={address} onClick={() => setPicks(count => count + 1)}>{picks}</button>
    }
    const List = ({ address }: { address: string }) => <Counter name="list" address={address} />
    const Detail = ({ address }: { address: string }) => <Counter name="detail" address={address} />

    // A shell with two routes; go() changes the address the way the router does, in a transition.
    async function shell(First: ReturnType<typeof lazyPage<typeof List>>, Second: ReturnType<typeof lazyPage<typeof Detail>>) {
      const host = document.body.appendChild(document.createElement('div'))
      let go: (address: string) => void = () => undefined
      function Shell() {
        const [address, setAddress] = useState('/start')
        go = next => startTransition(() => setAddress(next))
        const [path, key] = address.split('?')[0].split('#')
        return <Suspense fallback={<p>Yükleniyor</p>}>
          {path === '/list' ? <First key={key} address={address} /> : path === '/detail' ? <Second address={address} /> : <p className="start" />}
        </Suspense>
      }
      root = createRoot(host)
      root.render(<Shell />)
      await until(() => host.querySelector('.start'))
      const at = (address: string) => host.querySelector<HTMLButtonElement>(`[data-address="${address}"]`)
      return { host, open: async (address: string) => { go(address); await until(() => at(address)); return at(address)! } }
    }
    const pick = async (button: HTMLButtonElement) => { button.click(); await until(() => button.textContent === '1') }
    const pages = () => [lazyPage(() => Promise.resolve({ default: List }), []), lazyPage(() => Promise.resolve({ default: Detail }), [])] as const

    it('keeps its DOM node and its state when the address changes after its code came in at once, without a preload', async () => {
      const { open } = await shell(...pages())
      const before = await open('/list')
      await pick(before)
      const after = await open('/list?status=ACTIVE')
      expect(after).toBe(before)
      expect(after.textContent).toBe('1')
    })

    it('keeps them when it was preloaded, and when it opened while the preload was under way', async () => {
      const [Ready, Other] = pages()
      await Ready.preload()
      const ready = await shell(Ready, Other)
      const before = await ready.open('/list')
      await pick(before)
      expect(await ready.open('/list?status=ACTIVE')).toBe(before)
      expect(before.textContent).toBe('1')
      root?.unmount()

      let finish: (module: { default: typeof List }) => void = () => undefined
      const Slow = lazyPage(() => new Promise<{ default: typeof List }>(resolve => { finish = resolve }), [])
      void Slow.preload()
      const slow = await shell(Slow, Other)
      setTimeout(() => finish({ default: List }), 20)
      const opened = await slow.open('/list')
      await pick(opened)
      expect(await slow.open('/list?status=ACTIVE')).toBe(opened)
      expect(opened.textContent).toBe('1')
    })

    it('keeps them after its preload failed and React.lazy downloaded the code', async () => {
      let fail: (error: Error) => void = () => undefined
      let calls = 0
      const Page = lazyPage(() => ++calls === 1 ? new Promise<{ default: typeof List }>((_, reject) => { fail = reject }) : Promise.resolve({ default: List }), [])
      void Page.preload()
      const { open } = await shell(Page, pages()[1])
      setTimeout(() => fail(new TypeError('Failed to fetch dynamically imported module')), 20)
      const before = await open('/list')
      await pick(before)
      expect(await open('/list?status=ACTIVE')).toBe(before)
      expect(before.textContent).toBe('1')
      expect(calls).toBe(2)
    })

    it('mounts the other screen on another route, and a new one for another key', async () => {
      const { host, open } = await shell(...pages())
      const list = await open('/list')
      await pick(list)
      expect((await open('/detail')).className).toBe('detail')
      expect(host.querySelector('.list')).toBeNull()
      const back = await open('/list')
      expect(back).not.toBe(list)
      expect(back.textContent).toBe('0')
      await pick(back)
      const keyed = await open('/list#2')
      expect(keyed).not.toBe(back)
      expect(keyed.textContent).toBe('0')
    })
  })

  it('tells a chunk load failure from other errors', () => {
    expect(isChunkLoadError(new TypeError('Failed to fetch dynamically imported module: x.js'))).toBe(true)
    expect(isChunkLoadError(new Error('Unable to preload CSS for /assets/InvoicesPage-old.css'))).toBe(true)
    expect(isChunkLoadError(new Error('Cannot read properties of undefined'))).toBe(false)
  })
})
