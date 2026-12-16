import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { buildEntry, newBuildCheckEveryMs, newBuildMinGapMs, readServerEntry, watchForNewBuild } from './new-build'
import { setRealtimeConnected } from './realtime-connection'

const shell = (entry: string) => `<!doctype html><html><head><script type="module" crossorigin src="/assets/${entry}"></script><link rel="stylesheet" href="/assets/index-aaaa.css"></head><body><div id="root"></div></body></html>`
const own = '/assets/index-OLD11111.js'
let answer: () => Promise<Response>
const html = (body: string, status = 200, type = 'text/html; charset=utf-8') => () => Promise.resolve(new Response(body, { status, headers: { 'content-type': type } }))
const requests = () => vi.mocked(fetch).mock.calls.length
let visibility: DocumentVisibilityState = 'visible'
const show = (state: DocumentVisibilityState) => { visibility = state; document.dispatchEvent(new Event('visibilitychange')) }
const pass = (ms: number) => vi.advanceTimersByTimeAsync(ms)

beforeEach(() => {
  vi.useFakeTimers()
  visibility = 'visible'
  Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => visibility })
  answer = html(shell('index-OLD11111.js'))
  vi.stubGlobal('fetch', vi.fn(() => answer()))
})
afterEach(() => {
  setRealtimeConnected(false)
  vi.unstubAllGlobals()
  vi.useRealTimers()
  delete (document as unknown as Record<string, unknown>).visibilityState
})

describe('reading the running build from the server', () => {
  it('reads the entry file named in the shell, past every cache and without the session', async () => {
    answer = html(shell('index-NEW22222.js'))
    expect(await readServerEntry()).toBe('/assets/index-NEW22222.js')
    const [url, init] = vi.mocked(fetch).mock.calls[0]
    expect(url).toBe('/')
    expect(init).toMatchObject({ cache: 'no-store', credentials: 'omit', redirect: 'error' })
  })

  it('knows nothing from a failed, foreign or broken answer', async () => {
    for (const bad of [
      html(shell('index-NEW22222.js'), 503), html(shell('index-NEW22222.js'), 404), html('{"title":"Bakım"}', 200, 'application/json'),
      html('<!doctype html><title>Bakım</title><h1>Birazdan döneceğiz</h1>'), html('<script type="module" src="/assets/login-1.js"></script>'), html('<script type="module" src="/src/main.tsx"></script>'), html(''),
      () => Promise.reject(new TypeError('Failed to fetch'))
    ]) { answer = bad; expect(await readServerEntry()).toBeNull() }
  })

  it('does not ask while the browser is offline', async () => {
    const online = vi.spyOn(navigator, 'onLine', 'get').mockReturnValue(false)
    expect(await readServerEntry()).toBeNull()
    expect(requests()).toBe(0)
    online.mockRestore()
  })

  it('finds no entry in the development server\'s own page', () => {
    expect(buildEntry(new DOMParser().parseFromString('<script type="module" src="/src/main.tsx"></script>', 'text/html'))).toBeNull()
  })
})

describe('watching for a new build', () => {
  const watch = () => { const found = vi.fn(); const stop = watchForNewBuild(own, found); return { found, stop } }

  it('asks every five minutes while the tab is shown and says which build is waiting; the same build is no news', async () => {
    const { found, stop } = watch()
    await pass(newBuildCheckEveryMs)
    expect(requests()).toBe(1)
    expect(found).toHaveBeenLastCalledWith(null)
    answer = html(shell('index-NEW22222.js'))
    await pass(newBuildCheckEveryMs)
    expect(requests()).toBe(2)
    expect(found).toHaveBeenLastCalledWith('/assets/index-NEW22222.js')
    // Taken back (the old build runs again): nothing is waiting.
    answer = html(shell('index-OLD11111.js'))
    await pass(newBuildCheckEveryMs)
    expect(found).toHaveBeenLastCalledWith(null)
    stop()
    await pass(newBuildCheckEveryMs * 3)
    expect(requests()).toBe(3)
  })

  it('a server that is down or restarting changes nothing that was known', async () => {
    const { found, stop } = watch()
    answer = html('<h1>502</h1>', 502)
    await pass(newBuildCheckEveryMs)
    answer = () => Promise.reject(new TypeError('Failed to fetch'))
    await pass(newBuildCheckEveryMs)
    expect(requests()).toBe(2)
    expect(found).not.toHaveBeenCalled()
    stop()
  })

  it('asks nothing in a hidden tab and looks once when it is shown again', async () => {
    const { stop } = watch()
    show('hidden')
    await pass(newBuildCheckEveryMs * 4)
    window.dispatchEvent(new Event('focus'))
    expect(requests()).toBe(0)
    show('visible')
    window.dispatchEvent(new Event('focus'))
    await pass(0)
    expect(requests()).toBe(1)
    stop()
  })

  it('asks at most once a minute however often the tab is focused; the last wish is kept until the minute is over', async () => {
    const { stop } = watch()
    await pass(newBuildMinGapMs)
    for (let i = 0; i < 20; i++) { window.dispatchEvent(new Event('focus')); await pass(1000) }
    expect(requests()).toBe(1)
    await pass(newBuildMinGapMs)
    expect(requests()).toBe(2)
    await pass(newBuildMinGapMs)
    expect(requests()).toBe(2)
    stop()
  })

  it('looks when the live channel comes back (a deploy drops it), not when it goes', async () => {
    setRealtimeConnected(true)
    const { stop } = watch()
    await pass(newBuildMinGapMs)
    setRealtimeConnected(false)
    await pass(0)
    expect(requests()).toBe(0)
    setRealtimeConnected(true)
    await pass(0)
    expect(requests()).toBe(1)
    stop()
  })
})
