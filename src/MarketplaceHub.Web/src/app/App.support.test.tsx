import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeAll, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, click, flush, render, waitFor } from '../test/render'

vi.mock('./hooks/useOperationsRealtime', () => ({ useOperationsRealtime: () => undefined }))
vi.mock('../features/dashboard/DashboardPage', () => ({ DashboardPage: () => <h1>Firmanın genel bakışı</h1> }))
vi.mock('../features/platform/PlatformPage', () => ({ PlatformPage: () => <h1>Firmalar</h1> }))
// jsdom does not load a page: only that the way back was taken is seen.
const own = vi.hoisted(() => ({ loaded: 0 }))
vi.mock('../shared/support-leave', async importOriginal => ({ ...(await importOriginal<typeof import('../shared/support-leave')>()), loadOwnPanel: () => { own.loaded++ } }))

import { App } from './App'
import { hubApi, setSessionHold } from '../shared/api'
import { setSupportView } from '../shared/support-view'

type Reply = { status: number; body?: unknown }
const his = { id: 'u1', email: 'deniz@example.invalid', displayName: 'Deniz', role: 'OWNER', state: 'ACTIVE', tenantId: 't1', platformAdministrator: true, hostWorkspace: true }
const inFirm = { ...his, role: 'ADMINISTRATOR', tenantId: 'firma', workspaceName: 'Örnek Butik', platformAdministrator: false, hostWorkspace: false, support: { tenantName: 'Örnek Butik', endsAt: new Date(Date.now() + 40 * 60_000).toISOString() } }
const over: Reply = { status: 401, body: { code: 'SUPPORT_SESSION_ENDED', title: 'Bitti.' } }
const server = { me: { status: 200, body: inFirm } as Reply, end: { status: 204 } as Reply, afterEnd: { status: 200, body: his } as Reply, orders: { status: 200, body: {} } as Reply, calls: [] as string[] }
const ends = () => server.calls.filter(call => call === 'POST /api/v1/auth/support/end').length

const reply = ({ status, body }: Reply) => new Response(status === 204 ? null : JSON.stringify(body ?? {}), { status, headers: { 'Content-Type': 'application/json' } })
beforeAll(async () => { await Promise.all([import('./SupportStrip'), import('./SessionElsewhere'), import('./AuthScreens'), import('../features/platform/PlatformPage')]) }, 60_000)
beforeEach(() => {
  own.loaded = 0
  Object.assign(server, { me: { status: 200, body: inFirm }, end: { status: 204 }, afterEnd: { status: 200, body: his }, orders: { status: 200, body: {} }, calls: [] })
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    server.calls.push(`${init?.method ?? 'GET'} ${url}`)
    if (url === '/api/v1/auth/csrf') return reply({ status: 200, body: { token: 'csrf' } })
    if (url === '/api/v1/auth/me') return reply(server.me)
    if (url === '/api/v1/auth/support/end') { if (server.end.status === 204) server.me = server.afterEnd; if (server.end.status === 401) server.me = { status: 401 }; return reply(server.end) }
    if (url === '/api/v1/orders') return reply(server.orders)
    return reply({ status: 200, body: { metrics: {}, items: [], totalCount: 0 } })
  }))
})
afterEach(() => { cleanup(); setSupportView(null); setSessionHold(false); vi.unstubAllGlobals(); sessionStorage.clear(); localStorage.clear() })

function mount(path = '/dashboard') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return { ...render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}><App /></MemoryRouter></QueryClientProvider>), client }
}
const strip = () => document.querySelector<HTMLElement>('.rv-support-strip')

it('shows the firm under the strip, asks for nothing that is his own, and goes back once', async () => {
  const { host } = mount()
  await waitFor(() => strip() && host.textContent?.includes('Firmanın genel bakışı'))
  expect(document.title).toBe('Örnek Butik | Ravencia')
  expect(document.documentElement.hasAttribute('data-rv-support')).toBe(true)
  expect(host.querySelector('.logout-link')).toBeNull()
  expect(server.calls.filter(call => call.includes('/api/v1/auth/') && !call.endsWith('/me'))).toEqual([])
  expect(server.calls.filter(call => !call.startsWith('GET'))).toEqual([])
  const back = strip()!.querySelector('button')!
  click(back); click(back)
  // The firm leaves the screen before the server has answered.
  expect(host.textContent).not.toContain('Firmanın genel bakışı')
  await waitFor(() => own.loaded === 1)
  expect(ends()).toBe(1)
})

it('closes the firm at once when any request says that the session is over', async () => {
  const { host } = mount()
  await waitFor(() => strip())
  server.orders = over
  server.me = over
  await act(async () => { await Promise.all([hubApi('/orders').catch(() => undefined), hubApi('/orders').catch(() => undefined)]) })
  expect(host.textContent).toContain('Kendi Paneline Dönülüyor')
  expect(host.textContent).not.toContain('Firmanın genel bakışı')
  await waitFor(() => own.loaded === 1)
  expect(ends()).toBe(1)
})

it('keeps the firm closed and offers another try when the way back fails', async () => {
  const { host } = mount()
  await waitFor(() => strip())
  server.end = { status: 503 }
  click(strip()!.querySelector('button')!)
  const again = await waitFor(() => [...host.querySelectorAll('button')].find(item => item.textContent === 'Yeniden Dene'))
  await flush(10)
  expect([ends(), own.loaded]).toEqual([1, 0])
  server.end = { status: 204 }
  click(again)
  await waitFor(() => own.loaded === 1)
  expect(ends()).toBe(2)
})

it('ends a session that ran out before the page loaded once, and opens his own Admin Paneli', async () => {
  server.me = over
  const { host } = mount('/orders')
  await waitFor(() => host.textContent?.includes('Firmalar'))
  expect(ends()).toBe(1)
  expect(strip()).toBeNull()
})

it('asks for a sign-in when his own session is over too', async () => {
  server.me = over
  server.end = { status: 401 }
  const { host } = mount('/orders')
  await waitFor(() => host.querySelector('#login-email'))
  expect(ends()).toBe(1)
})

it('names the firm in his other tab and takes the page back when he returns', async () => {
  server.me = { status: 200, body: his }
  const { host } = mount()
  await waitFor(() => host.textContent?.includes('Firmanın genel bakışı'))
  server.me = { status: 200, body: inFirm }
  server.orders = { status: 401, body: { code: 'SESSION_OF_ANOTHER_ACCOUNT', title: 'x' } }
  await act(async () => { await hubApi('/orders').catch(() => undefined) })
  await waitFor(() => document.body.textContent?.includes('Örnek Butik Paneli Açık'))
  server.me = { status: 200, body: his }
  act(() => { window.dispatchEvent(new Event('focus')) })
  await waitFor(() => !document.querySelector('.rv-session-expired'))
  expect(host.textContent).toContain('Firmanın genel bakışı')
  expect(ends()).toBe(0)
})
