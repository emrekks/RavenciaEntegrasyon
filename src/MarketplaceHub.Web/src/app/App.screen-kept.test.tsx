import { useState } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createMemoryRouter, RouterProvider, useLocation, useNavigate } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// A screen opened without a preload was at times mounted anew by its next render: its open menu and picks were gone, and the sign-in
// card started over at the code step (25 Dec 2026). It took the screen's code to come in between two slices of React's work, so these
// tests run the slices by hand and let the code in after the first, the second, ... slice: the screen must stay whichever it is.
const react = vi.hoisted(() => {
  const host = globalThis as unknown as { setImmediate: (slice: () => void) => unknown }
  const real = host.setImmediate
  const slices: Array<() => void> = []
  // React's scheduler takes the global once, as it loads (the imports above); beforeEach puts the real one back.
  host.setImmediate = slice => slices.push(slice)
  return { restore: () => { host.setImmediate = real }, slices }
})
// The code of every screen waits at the gate; the screens' own modules are the real ones, except Ürünler below.
const gate = vi.hoisted(() => ({ passed: Promise.resolve(), open: () => {}, waiting: 0 }))
vi.mock('../shared/lazy-page', async importOriginal => {
  const actual = await importOriginal<typeof import('../shared/lazy-page')>()
  const lazyPage: typeof actual.lazyPage = (loader, options) => actual.lazyPage(async () => {
    gate.waiting++
    try { const module = await loader(); await gate.passed; return module } finally { gate.waiting-- }
  }, options)
  return { ...actual, lazyPage }
})
vi.mock('../features/dashboard/DashboardPage', () => ({ DashboardPage: () => <h1>Genel bakış ekranı</h1> }))
vi.mock('../features/catalog/products/ProductsPage', () => ({ ProductsPage: function ProductsPage() {
  const [picked, setPicked] = useState(false)
  const navigate = useNavigate()
  return <div className="list" data-address={useLocation().search}>
    <button type="button" className="pick" aria-pressed={picked} onClick={() => setPicked(true)} />
    <button type="button" className="filter" onClick={() => void navigate('/products?status=ACTIVE', { replace: true })} />
  </div>
} }))
vi.mock('./hooks/useOperationsRealtime', () => ({ useOperationsRealtime: () => undefined }))

const active = { id: 'u1', email: 'ayse@example.invalid', displayName: 'Ayşe', role: 'OWNER', state: 'ACTIVE', tenantId: 't1' }
const server = { me: { status: 200, body: active as object } }
const pause = (ms = 0) => new Promise(resolve => setTimeout(resolve, ms))
// More slices than any of the three screens takes until it waits for its code only.
const slicesTried = [1, 2, 3, 4, 5, 6, 7]
// Code that comes in later than this after the fallback showed does not start React's render over: the render goes on from the lazy
// element it was waiting at (React's FALLBACK_THROTTLE_MS), and that element is the one mounted.
const fallbackThrottleMs = 320
// The scheduler's clock, moved by the tests only: a slice then never ends because its 5 ms are over, and every run cuts the work alike.
const clock = { now: 1000 }

/** Runs React's work slice by slice until `done`; the code comes in after slice `codeAfter`, or once React has had nothing to do for a while. */
async function work(done: () => unknown, codeAfter = 0) {
  const letCodeIn = async () => { gate.open(); while (gate.waiting) await pause(); await pause() }
  let ran = 0
  let lastSlice = Date.now()
  while (!done() && Date.now() - lastSlice < 5000) {
    await pause()
    const slice = react.slices.shift()
    if (slice) { slice(); ran++; slicesRun++; lastSlice = Date.now() }
    // The wait for the code is not idle time: a slow runner may take seconds to load a module.
    if (slice && ran === codeAfter) { clock.now += fallbackThrottleMs; await letCodeIn(); lastSlice = Date.now() }
    else if (!slice && Date.now() - lastSlice > 50) { await letCodeIn(); lastSlice = Date.now() }
  }
  expect(done()).toBeTruthy()
}

/** The code asked for from now on waits; what waited so far comes in. */
function closeGate() {
  gate.open()
  gate.passed = new Promise(resolve => { gate.open = resolve })
}

let stop = () => {}
// Had React's work not gone through the slices run by hand, a test would pass without trying anything.
let slicesRun = 0
async function start(path: string) {
  vi.resetModules()
  closeGate()
  const { App } = await import('./App')
  const host = document.body.appendChild(document.createElement('div'))
  const root = createRoot(host)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const router = createMemoryRouter([{ path: '*', element: <App /> }], { initialEntries: [path] })
  stop = () => {
    stop = () => {}
    root.unmount(); client.clear(); host.remove(); gate.open()
    // The scheduler asks for a slice only when none is due: what is left runs now.
    for (let slice = react.slices.shift(); slice; slice = react.slices.shift()) slice()
  }
  root.render(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>)
  return host
}

beforeEach(() => {
  react.restore()
  vi.spyOn(performance, 'now').mockImplementation(() => clock.now)
  ;(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = false
  server.me = { status: 200, body: active }
  // The shell's own reads stay unanswered: an answer between two slices would start React's render over.
  vi.stubGlobal('fetch', vi.fn((url: string) => {
    if (!url.startsWith('/api/v1/auth/') || url.endsWith('/invitations')) return new Promise<Response>(() => {})
    const { status, body } = url === '/api/v1/auth/me' ? server.me : { status: 200, body: { token: 'csrf' } }
    return Promise.resolve(new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }))
  }))
})
afterEach(() => {
  stop(); vi.unstubAllGlobals(); vi.restoreAllMocks(); localStorage.clear(); sessionStorage.clear()
  const ran = slicesRun
  slicesRun = 0
  expect(ran).toBeGreaterThan(0)
})

/** Picks a card, then the first filter (the address changes, the route renders again): the same node, the pick kept. */
async function pickThenFilter(host: HTMLElement) {
  const list = host.querySelector<HTMLElement>('.list')!
  list.querySelector<HTMLButtonElement>('.pick')!.click()
  await work(() => host.querySelector('.pick[aria-pressed="true"]'))
  list.querySelector<HTMLButtonElement>('.filter')!.click()
  await work(() => host.querySelector('.list[data-address="?status=ACTIVE"]'))
  return host.querySelector('.list') === list && list.querySelector('.pick')?.getAttribute('aria-pressed') === 'true'
}

describe('a screen opened without a preload is not mounted again, whenever its code comes in', () => {
  it('the sign-in card, from the password to the code, when a kept session hint was refused', async () => {
    const lost: number[] = []
    for (const slice of slicesTried) {
      localStorage.setItem('rv-boot-session', String(Date.now()))
      server.me = { status: 401, body: {} }
      const host = await start('/products')
      await work(() => host.querySelector('#login-password'), slice)
      const frame = ['.rv-auth-page', '.auth-signal-scene', '.rv-auth-card'].map(selector => host.querySelector(selector))
      server.me = { status: 200, body: { ...active, state: 'MFA_CHALLENGE' } }
      host.querySelector('form.rv-auth-form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }))
      await work(() => host.querySelector('#mfa-code'))
      if (!frame.every(part => part?.isConnected) || document.activeElement !== host.querySelector('#mfa-code')) lost.push(slice)
      stop()
    }
    expect(lost).toEqual([])
  }, 60_000)

  it('a page opened from the menu, at its first filter pick', async () => {
    const lost: number[] = []
    for (const slice of slicesTried) {
      const host = await start('/dashboard')
      await work(() => host.querySelector('aside a[href="/products"]') && host.querySelector('main h1'))
      closeGate()
      host.querySelector<HTMLAnchorElement>('aside a[href="/products"]')!.click()
      await work(() => host.querySelector('.list'), slice)
      if (!await pickThenFilter(host)) lost.push(slice)
      stop()
    }
    expect(lost).toEqual([])
  }, 60_000)

  it('a signed-in page opened with no session hint, at its first filter pick', async () => {
    const lost: number[] = []
    for (const slice of slicesTried) {
      localStorage.removeItem('rv-boot-session')
      const host = await start('/products')
      await work(() => host.querySelector('.list'), slice)
      if (!await pickThenFilter(host)) lost.push(slice)
      stop()
    }
    expect(lost).toEqual([])
  }, 60_000)
})
