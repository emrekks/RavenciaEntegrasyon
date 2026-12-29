import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakePushShell, pushToken } from '../test/push-shell'
import { cleanup, render, waitFor } from '../test/render'

vi.mock('@microsoft/signalr', () => {
  class HttpError extends Error { constructor(message: string, public statusCode: number) { super(message) } }
  class HubConnectionBuilder {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() { return { state: 'Disconnected', start: async () => {}, stop: async () => {}, on() {}, onreconnecting() {}, onreconnected() {}, onclose() {} } }
  }
  return { HttpError, HubConnectionBuilder, LogLevel: { Warning: 3 } }
})
// The page is never really reloaded in jsdom: leaving for another account is counted, its clean-up still runs.
const leaving = vi.hoisted(() => ({ count: 0 }))
vi.mock('../shared/query-snapshot', async importOriginal => {
  const actual = await importOriginal<typeof import('../shared/query-snapshot')>()
  return { ...actual, leaveForAnotherAccount: vi.fn(() => { actual.clearQuerySnapshot(); leaving.count++ }) }
})
vi.mock('../features/dashboard/DashboardPage', () => ({ DashboardPage: () => <h1>Genel bakış ekranı</h1> }))

import { App } from './App'
import { hasSessionHint } from '../shared/boot'
import { confirmQuerySnapshotScope, forgetPreviousSession, querySnapshotKey, restoreQuerySnapshot, saveQuerySnapshot } from '../shared/query-snapshot'
import { setStorageScope } from '../shared/storage-scope'
import { keepDeviceToken } from '../shared/native-push-device'
import { appendNotification } from '../shared/notifications'
import { setRealtimeConnected } from '../shared/realtime-connection'

type Reply = { status: number; body?: unknown }
const server = vi.hoisted(() => ({ me: [] as Reply[], calls: [] as Array<{ url: string; method: string; body?: string }>, hub: (_url: string): Reply => ({ status: 200, body: {} }), auth: (_url: string): Reply | null => null }))
const active = { id: 'u1', email: 'ayse@ravencia.com', displayName: 'Ayşe', role: 'OWNER', state: 'ACTIVE', tenantId: 't1' }

function reply({ status, body }: Reply) {
  return new Response(status === 204 ? null : JSON.stringify(body ?? {}), { status, headers: { 'Content-Type': 'application/json' } })
}

beforeEach(() => {
  server.me = []
  server.auth = () => null
  server.calls = []
  server.hub = () => ({ status: 200, body: { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0 } })
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    server.calls.push({ url, method, body: typeof init?.body === 'string' ? init.body : undefined })
    if (url === '/api/v1/auth/csrf') return reply({ status: 200, body: { token: 'csrf' } })
    if (url === '/api/v1/auth/me') return reply(server.me.length > 1 ? server.me.shift()! : server.me[0])
    const own = server.auth(url)
    if (own) return reply(own)
    if (url.startsWith('/api/v1/auth/')) return reply({ status: 200, body: { state: 'ACTIVE' } })
    return reply(server.hub(url))
  }))
})
afterEach(async () => { cleanup(); vi.unstubAllGlobals(); sessionStorage.clear(); (await import('../shared/api')).setSessionHold(false) })

function mount(path = '/dashboard', prepare?: (client: QueryClient) => void) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  prepare?.(client)
  return { ...render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}><App /></MemoryRouter></QueryClientProvider>), client }
}

function submit(form: HTMLFormElement) {
  act(() => { form.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true })) })
}

const shell = (host: HTMLElement) => host.querySelector('aside[aria-label="Ravencia ana menüsü"]')


// The cause of this file's flaky timeouts: the pages the tests wait for (the shell's dashboard and Siparişler, the
// notification panel, the invitations prompt, the invoice detail behind the phone's way back, Ürünler behind the first
// Hızlı Arama link) are lazily imported chunks, and the first import in a worker transforms
// them, which on a busy machine outlasts waitFor's 2 s. Loading them once here, outside any test's clock, leaves waitFor
// measuring the app's own behaviour.
beforeAll(async () => {
  await Promise.all([
    import('../features/dashboard/DashboardPage'),
    import('../features/marketplace/orders/OrdersPage'),
    import('./NotificationPanel'),
    import('./WorkspaceInvitationsPrompt'),
    import('../features/invoicing'),
    import('../features/catalog/products/ProductsPage'),
  ])
}, 60_000)
describe('signing in', () => {
  it('asks for the password when there is no session', async () => {
    server.me = [{ status: 401 }]
    const { host } = mount()
    await waitFor(() => host.querySelector('#login-email'))
  })

  it.each([[false, 6], [true, 0]])('shows the travelling dots only without Hareketi Azalt (on: %s)', async (reduced, dots) => {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: reduced && query === '(prefers-reduced-motion: reduce)', media: query, addEventListener: () => undefined, removeEventListener: () => undefined }))
    server.me = [{ status: 401 }]
    const { host } = mount()
    await waitFor(() => host.querySelector('#login-email'))
    expect(host.querySelectorAll('.auth-route-packet')).toHaveLength(dots)
  })

  it('does not ask for the password while the server is unreachable or restarting', async () => {
    server.me = [{ status: 502 }]
    const { host } = mount()
    await waitFor(() => host.textContent?.includes('Veriler alınamadı'))
    expect(host.querySelector('#login-email')).toBeNull()
  })

  it('opens the workspace after a successful sign-in', async () => {
    server.me = [{ status: 401 }, { status: 200, body: active }]
    const { host } = mount('/orders')
    const password = await waitFor(() => host.querySelector<HTMLInputElement>('#login-password'))
    password.value = 'gizli-parola'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-form')!)
    await waitFor(() => shell(host))
    const login = server.calls.find(call => call.url === '/api/v1/auth/login' && call.method === 'POST')
    // "Beni Hatırla" is on by default: the session is kept for 30 days instead of ending after 30 idle minutes.
    expect(JSON.parse(login!.body!)).toMatchObject({ rememberMe: true })
  })

  it.each([
    ['a browser', false, false],
    ['the iOS app, where a session cookie does not survive the app closing', true, true]
  ])('after "Beni Hatırla" was switched off on this device, starts with it as expected in %s', async (_where, native, ticked) => {
    if (native) vi.stubGlobal('Capacitor', { Plugins: {}, isNativePlatform: () => true })
    localStorage.setItem('ravencia.rememberMe', '0')
    try {
      server.me = [{ status: 401 }]
      const { host } = mount()
      const box = await waitFor(() => host.querySelector<HTMLInputElement>('.rv-auth-remember input'))
      expect(box.checked).toBe(ticked)
    } finally { localStorage.removeItem('ravencia.rememberMe') }
  })

  describe('in the iOS app, for its "save password?" question', () => {
    const savePassword = vi.fn((_options?: unknown): Promise<unknown> => Promise.resolve())
    beforeEach(() => { savePassword.mockClear(); vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: { savePassword } }, isNativePlatform: () => true }) })
    async function signIn(login: Reply, me: Reply) {
      server.me = [{ status: 401 }, me]
      const { host } = mount()
      const password = await waitFor(() => host.querySelector<HTMLInputElement>('#login-password'))
      const email = host.querySelector<HTMLInputElement>('#login-email')!
      act(() => {
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(email, 'ayse@ravencia.com')
        email.dispatchEvent(new Event('input', { bubbles: true }))
      })
      password.value = 'gizli-parola'
      const fetchMock = vi.mocked(fetch)
      const original = fetchMock.getMockImplementation()!
      fetchMock.mockImplementation(async (url, init) => url === '/api/v1/auth/login' ? reply(login) : original(url, init))
      submit(host.querySelector<HTMLFormElement>('form.rv-auth-form')!)
      return host
    }

    it.each(['ACTIVE', 'MFA_CHALLENGE'])('hands the accepted password over once (%s) and keeps it nowhere', async state => {
      // A refusal of the shell stays unseen.
      savePassword.mockRejectedValueOnce(new Error('no'))
      const host = await signIn({ status: 200, body: { state, mustChangePassword: false, passwordChangedAt: '2026-12-22T10:00:00+00:00' } }, { status: 200, body: { ...active, state } })
      await waitFor(() => state === 'ACTIVE' ? shell(host) : host.querySelector('#mfa-code'))
      expect(savePassword.mock.calls).toEqual([[{ user: 'ayse@ravencia.com', password: 'gizli-parola', changed: false, changedAt: Date.UTC(2026, 11, 22, 10) }]])
      expect(JSON.stringify([{ ...localStorage }, { ...sessionStorage }]) + document.documentElement.outerHTML).not.toContain('gizli-parola')
    })
    it('hands nothing over when the password is refused', async () => {
      const host = await signIn({ status: 401, body: {} }, { status: 401 })
      await waitFor(() => host.querySelector('.rv-auth-error'))
      expect(savePassword).not.toHaveBeenCalled()
    })
    it('leaves a one-time password out when the second factor comes first, and an answer that does not say', async () => {
      for (const body of [{ state: 'MFA_CHALLENGE', mustChangePassword: true }, { state: 'MFA_CHALLENGE' }]) {
        const host = await signIn({ status: 200, body }, { status: 200, body: { ...active, state: 'MFA_CHALLENGE' } })
        await waitFor(() => host.querySelector('#mfa-code'))
        expect(savePassword).not.toHaveBeenCalled()
        cleanup()
      }
    })
    it('leaves a one-time password out and hands over the one that replaces it', async () => {
      const host = await signIn({ status: 200, body: { state: 'PASSWORD_CHANGE_REQUIRED', mustChangePassword: true } }, { status: 200, body: { ...active, state: 'PASSWORD_CHANGE_REQUIRED' } })
      const field = await waitFor(() => host.querySelector<HTMLInputElement>('#new-password'))
      expect(savePassword).not.toHaveBeenCalled()
      for (const id of ['current-password', 'new-password', 'confirm-password']) host.querySelector<HTMLInputElement>('#' + id)!.value = 'Yeni-Parola-1234'
      submit(field.form!)
      await waitFor(() => savePassword.mock.calls.length === 1)
      expect(savePassword.mock.calls).toEqual([[{ user: 'ayse@ravencia.com', password: 'Yeni-Parola-1234', changed: true, changedAt: null }]])
    })
  })

  it('asks for the second step and opens the workspace once the code is accepted', async () => {
    server.me = [{ status: 200, body: { ...active, state: 'MFA_CHALLENGE' } }, { status: 200, body: active }]
    const { host } = mount()
    const code = await waitFor(() => host.querySelector<HTMLInputElement>('#mfa-code'))
    code.value = '123456'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-mfa-form')!)
    await waitFor(() => shell(host))
    const challenge = server.calls.find(call => call.url === '/api/v1/auth/mfa/challenge')
    expect(JSON.parse(challenge?.body ?? '{}')).toEqual({ code: '123456', recoveryCode: null })
  })

  it('keeps one frame from the password to the code, with the code field focused', async () => {
    server.me = [{ status: 401 }, { status: 200, body: { ...active, state: 'MFA_CHALLENGE' } }]
    const { host } = mount()
    const password = await waitFor(() => host.querySelector<HTMLInputElement>('#login-password'))
    const frame = ['.rv-auth-page', '.auth-signal-scene', '.auth-notification-center', '.rv-auth-card'].map(selector => host.querySelector(selector)!)
    password.value = 'gizli-parola'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-form')!)
    const code = await waitFor(() => host.querySelector<HTMLInputElement>('#mfa-code'))
    expect(frame.every(node => node.isConnected)).toBe(true)
    expect(document.activeElement).toBe(code)
    expect(host.querySelector('.rv-auth-progress-step-3')).not.toBeNull()
  })

  it('lists the workspaces only after the code and sends the chosen one without a code (G8)', async () => {
    server.me = [{ status: 200, body: { ...active, state: 'MFA_CHALLENGE', tenantId: null } }, { status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => host.querySelector('#mfa-code'))
    const fetchMock = vi.mocked(fetch)
    const original = fetchMock.getMockImplementation()!
    let challenges = 0
    fetchMock.mockImplementation(async (url, init) => {
      if (String(url) !== '/api/v1/auth/mfa/challenge') return original(url, init)
      server.calls.push({ url: String(url), method: 'POST', body: String(init?.body) })
      return ++challenges === 1
        ? reply({ status: 409, body: { code: 'TENANT_SELECTION_REQUIRED', tenants: [{ id: 't1', displayName: 'Birinci' }, { id: 't2', displayName: 'İkinci' }] } })
        : reply({ status: 200, body: { state: 'ACTIVE' } })
    })
    host.querySelector<HTMLInputElement>('#mfa-code')!.value = '123456'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-mfa-form')!)
    const select = await waitFor(() => host.querySelector<HTMLButtonElement>('button#mfa-tenant'))
    expect(host.querySelector('#mfa-code')).toBeNull()
    expect(select.textContent).toContain('Çalışma Alanı Seçin')
    act(() => { select.click() })
    act(() => { Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'İkinci')!.click() })
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-mfa-form')!)
    await waitFor(() => shell(host))
    const sent = server.calls.filter(call => call.url === '/api/v1/auth/mfa/challenge').map(call => JSON.parse(call.body ?? '{}'))
    expect(sent).toEqual([{ code: '123456', recoveryCode: null }, { code: null, recoveryCode: null, tenantId: 't2' }])
  })

  it('tells that a wrong code was refused and stays on the second step', async () => {
    server.me = [{ status: 200, body: { ...active, state: 'MFA_CHALLENGE' } }]
    const { host } = mount()
    await waitFor(() => host.querySelector('#mfa-code'))
    const fetchMock = vi.mocked(fetch)
    const original = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (url, init) => String(url) === '/api/v1/auth/mfa/challenge' ? reply({ status: 400, body: { code: 'MFA_INVALID' } }) : original(url, init))
    host.querySelector<HTMLInputElement>('#mfa-code')!.value = '000000'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-mfa-form')!)
    await waitFor(() => host.querySelector('[role="alert"]')?.textContent?.includes('Doğrulama kodu geçersiz'))
    expect(host.querySelector('#mfa-code')).not.toBeNull()
  })
})

describe('an account without an open workspace', () => {
  const invitation = { id: 'i1', workspaceName: 'X Tekstil', invitedBy: 'Emre', role: 'OWNER', invitedAt: '2026-12-28T09:00:00Z', expiresAt: '2027-01-11T09:00:00Z' }
  const button = (host: HTMLElement, label: string) => [...host.querySelectorAll('button')].find(item => item.textContent === label)

  it('sees its invitation instead of a workspace, asks the server for nothing else, and enters the workspace it accepts', async () => {
    server.me = [{ status: 200, body: { ...active, role: null, tenantId: null } }]
    server.auth = url => url.endsWith('/auth/invitations') ? { status: 200, body: [invitation] } : null
    const { host } = mount('/orders')
    await waitFor(() => host.textContent?.includes('X Tekstil'))
    expect(host.textContent).toContain('Hesap Sahibi')
    // The next load of the page asks for nothing before the sign-in check either.
    expect(hasSessionHint()).toBe(false)
    expect(shell(host)).toBeNull()
    expect(server.calls.map(call => call.url).filter(url => !url.startsWith('/api/v1/auth/'))).toEqual([])
    // Without the code its sender told, nothing is sent.
    act(() => button(host, 'Kabul Et')!.click())
    await waitFor(() => host.querySelector('[role="alert"]')?.textContent?.includes('Davet kodunu yazın'))
    server.me = [{ status: 200, body: active }]
    host.querySelector<HTMLInputElement>('#invitation-i1')!.value = 'abcd-efgh'
    act(() => button(host, 'Kabul Et')!.click())
    await waitFor(() => shell(host))
    expect(server.calls.filter(call => call.url === '/api/v1/auth/invitations/i1/accept').map(call => [call.method, call.body])).toEqual([['POST', '{"code":"abcd-efgh"}']])
  })

  it('signs in again when its session ended meanwhile: no workspace is drawn behind the form', async () => {
    server.me = [{ status: 200, body: { ...active, role: null, tenantId: null } }]
    const ended = { status: 401, body: { code: 'AUTHENTICATION_REQUIRED' } }
    server.auth = url => url.endsWith('/accept') ? ended : url.endsWith('/auth/invitations') ? { status: 200, body: [invitation] } : null
    const { host } = mount()
    await waitFor(() => host.textContent?.includes('X Tekstil'))
    server.me = [ended]
    host.querySelector<HTMLInputElement>('#invitation-i1')!.value = 'ABCD-EFGH'
    act(() => button(host, 'Kabul Et')!.click())
    await waitFor(() => host.querySelector('input[type="password"]'))
    expect(shell(host)).toBeNull()
    expect(document.body.textContent).not.toContain('Oturum Doldu')
  })

  it('is told why nothing opens when no invitation waits any more', async () => {
    server.me = [{ status: 200, body: { ...active, role: null, tenantId: null } }]
    server.auth = url => url.endsWith('/auth/invitations') ? { status: 200, body: [] } : null
    const { host } = mount()
    await waitFor(() => host.textContent?.includes('Bu hesabın açık bir çalışma alanı yok'))
    expect(button(host, 'Oturumu Kapat')).toBeTruthy()
  })
})

describe('the forced password change (W30)', () => {
  it('asks for the new password twice and does not send a mismatch', async () => {
    server.me = [{ status: 200, body: { ...active, state: 'PASSWORD_CHANGE_REQUIRED' } }]
    const { host } = mount()
    await waitFor(() => host.querySelector('#confirm-password'))
    host.querySelector<HTMLInputElement>('#current-password')!.value = 'eski-parola'
    host.querySelector<HTMLInputElement>('#new-password')!.value = 'Mavi-Bulut 47 Kalem Defter!'
    host.querySelector<HTMLInputElement>('#confirm-password')!.value = 'Mavi-Bulut 47 Kalem Defte!'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-form')!)
    await waitFor(() => host.querySelector('[role="alert"]')?.textContent?.includes('aynı değil'))
    expect(server.calls.some(call => call.url === '/api/v1/auth/change-password')).toBe(false)
  })

  it('shows why the server refused the new password', async () => {
    server.me = [{ status: 200, body: { ...active, state: 'PASSWORD_CHANGE_REQUIRED' } }]
    const { host } = mount()
    await waitFor(() => host.querySelector('#confirm-password'))
    const fetchMock = vi.mocked(fetch)
    const original = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (url, init) => String(url) === '/api/v1/auth/change-password' ? reply({ status: 400, body: { code: 'PASSWORD_POLICY_FAILED', title: 'Yeni parola yaygın bir parola olmamalıdır.' } }) : original(url, init))
    host.querySelector<HTMLInputElement>('#current-password')!.value = 'eski-parola'
    host.querySelector<HTMLInputElement>('#new-password')!.value = 'MarketplaceHub1!'
    host.querySelector<HTMLInputElement>('#confirm-password')!.value = 'MarketplaceHub1!'
    submit(host.querySelector<HTMLFormElement>('form.rv-auth-form')!)
    await waitFor(() => host.querySelector('[role="alert"]')?.textContent?.includes('yaygın bir parola olmamalıdır'))
  })
})

describe('irreversible work needs no re-authentication', () => {
  it('sends the request once and never opens a password window', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => shell(host))
    let resets = 0
    server.hub = url => {
      if (url !== '/api/v1/settings/factory-reset') return { status: 200, body: { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0 } }
      resets++
      return { status: 200, body: { products: 0 } }
    }
    const { hubApi } = await import('../shared/api')
    let result: unknown
    await act(async () => { result = await hubApi('/settings/factory-reset', { method: 'POST', body: '{}' }) })
    expect(result).toEqual({ products: 0 })
    expect(resets).toBe(1)
    expect(document.querySelector('input[type="password"]')).toBeNull()
    expect(server.calls.some(call => call.url === '/api/v1/auth/reauthenticate')).toBe(false)
  })
})

describe('phone shell (no top bar)', () => {
  const phoneQuery = (query: string) => query.includes('max-width: 760px') || query.includes('prefers-reduced-motion: reduce')
  const stubPhone = () => vi.stubGlobal(
    'matchMedia',
    (query: string) => ({ matches: phoneQuery(query), media: query, onchange: null, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false })
  )
  afterEach(() => { try { localStorage.clear() } catch { /* nothing */ } })

  it('keeps the page top bar on a phone (breadcrumb, bell, theme, search) and the dock, with no notification pill or bell in the dock', async () => {
    stubPhone()
    server.me = [{ status: 200, body: active }]
    const { host } = mount('/orders')
    await waitFor(() => host.querySelector('.rv-dock'))
    const bar = host.querySelector('header.rv-topbar')!
    expect(bar.querySelector('.rv-breadcrumb strong')?.textContent).toBe('Siparişler')
    expect(bar.querySelector('.rv-topbar-notification-trigger')).not.toBeNull()
    expect(bar.querySelector('.rv-topbar-theme')).not.toBeNull()
    expect(bar.querySelector('.rv-topbar-search')).not.toBeNull()
    expect(host.querySelector('.rv-phonebar')).toBeNull()
    expect(host.querySelector('.rv-dock-pill-bell, .rv-dock-bell')).toBeNull()
  })

  it('offers the way back from a page reached from a list: "‹ Faturalar" in the top bar of an invoice, the breadcrumb elsewhere', async () => {
    stubPhone()
    server.me = [{ status: 200, body: active }]
    const { host } = mount('/invoices/123')
    const back = await waitFor(() => host.querySelector<HTMLButtonElement>('.rv-topbar-back'))
    expect(back.getAttribute('aria-label')).toBe("Faturalar'a Dön")
    expect(back.textContent).toBe('Faturalar')
    expect(host.querySelector('.rv-breadcrumb')).toBeNull()
  })

  it('opens the notification panel from the bell of the top bar; a press on the dimmed page only closes it', async () => {
    stubPhone()
    server.me = [{ status: 200, body: active }]
    const { host } = mount('/orders')
    await waitFor(() => host.querySelector('.rv-dock'))
    act(() => { appendNotification('Fatura gönderilemedi', 'error') })
    const bell = await waitFor(() => host.querySelector<HTMLButtonElement>('.rv-topbar-notification-trigger'))
    await waitFor(() => host.querySelector('.rv-topbar-notification-count'))
    act(() => { bell.click() })
    const sheet = await waitFor(() => document.querySelector<HTMLElement>('#rv-notification-history'))
    expect(sheet.getAttribute('aria-modal')).toBe('true')
    act(() => { document.querySelector<HTMLElement>('.rv-notification-dim')!.click() })
    await waitFor(() => document.querySelector('#rv-notification-history') === null || undefined)
    expect(host.querySelector('.rv-dock [aria-current="page"]')?.getAttribute('aria-label')).toBe('Siparişler')
  })

  it('hides the top bar while the page is scrolled down and brings it back when scrolled up', async () => {
    stubPhone()
    server.me = [{ status: 200, body: active }]
    const { host } = mount('/orders')
    await waitFor(() => host.querySelector('.rv-topbar'))
    // a page long enough to scroll (the bar ignores the very top and bottom, where a rubber band reports positions outside the page)
    Object.defineProperty(document.documentElement, 'scrollHeight', { value: 5000, configurable: true })
    const scrollTo = (y: number) => { Object.defineProperty(window, 'scrollY', { value: y, configurable: true }); act(() => { window.dispatchEvent(new Event('scroll')) }) }
    scrollTo(300)
    await waitFor(() => host.querySelector('.rv-topbar.is-hidden'))
    // the phone sheets read the bar's state from a mark on <html> (no :has() on the root)
    expect(document.documentElement.getAttribute('data-rv-topbar')).toBe('hidden')
    scrollTo(240)
    await waitFor(() => host.querySelector('.rv-topbar:not(.is-hidden)'))
    expect(document.documentElement.hasAttribute('data-rv-topbar')).toBe(false)
  })
})

describe('the top bar path of a detail page', () => {
  it.each([['/invoices/123', 'Faturalar', 'Fatura Detayı'], ['/returns/123', 'İadeler', 'İade Detayları']])('places the detail page %s under its list in the top bar', async (path, parent, page) => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount(path)
    const crumb = await waitFor(() => host.querySelector('.rv-breadcrumb'))
    expect([...crumb.querySelectorAll(':scope > span, :scope > strong')].map(part => part.textContent).filter(Boolean)).toEqual(['Operasyon Merkezi', parent, page])
  })
  it('opens with the name of the workspace the person is in', async () => {
    server.me = [{ status: 200, body: { ...active, workspaceName: 'Deneme Giyim' } }]
    const { host } = mount('/invoices/123')
    const crumb = await waitFor(() => host.querySelector('.rv-breadcrumb'))
    expect(crumb.querySelector(':scope > span')?.textContent).toBe('Deneme Giyim')
  })
})

describe('Hızlı Arama', () => {
  it('lists every page of the menu', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => shell(host))
    const menu = Array.from(host.querySelectorAll('nav[aria-label="Ana menü"] a')).map(link => link.getAttribute('href'))
    act(() => { host.querySelector<HTMLButtonElement>('button[aria-label="Hızlı aramayı aç"]')!.click() })
    await waitFor(() => document.querySelector('.rv-command-item'))
    const found = Array.from(document.querySelectorAll('.rv-command-item')).map(link => link.getAttribute('href'))
    expect(menu.length).toBeGreaterThan(8)
    expect(found).toEqual(expect.arrayContaining([...menu, '/settings']))
  })

  it('opens with Ctrl+K and offers its pages as links of a navigation, not as an empty choice list (WEB-ALTYAPI-16)', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => shell(host))
    act(() => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true })) })
    const results = await waitFor(() => document.querySelector<HTMLElement>('[aria-label="Hızlı arama sonuçları"]'))
    expect(results.tagName).toBe('NAV')
    expect(results.getAttribute('role')).toBeNull()
    expect(document.querySelector('[role="listbox"] .rv-command-item')).toBeNull()
    const links = Array.from(results.querySelectorAll<HTMLAnchorElement>('a.rv-command-item'))
    expect(links.length).toBeGreaterThan(8)
    expect(links.every(link => link.tabIndex >= 0 && link.getAttribute('href'))).toBe(true)
  })

  it('stays shut on Ctrl+K while a window is open (39-6)', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => shell(host))
    const form = document.body.appendChild(document.createElement('div'))
    form.setAttribute('aria-modal', 'true')
    act(() => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true })) })
    form.remove()
    expect(document.querySelector('[aria-label="Hızlı arama sonuçları"]')).toBeNull()
  })

  it('W3: Ctrl+K moves focus into the window, Ctrl+K again keeps it open, and Escape closes it and gives focus back', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => shell(host))
    const behind = host.querySelector<HTMLButtonElement>('button[aria-label="Hızlı aramayı aç"]')!
    behind.focus()
    const press = (init: KeyboardEventInit) => act(() => { (document.activeElement ?? document.body).dispatchEvent(new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init })) })
    press({ key: 'k', ctrlKey: true })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('[role="dialog"][aria-modal="true"]'))
    await waitFor(() => dialog.contains(document.activeElement))
    expect(behind).not.toBe(document.activeElement)
    press({ key: 'k', ctrlKey: true })
    expect(document.querySelector('[aria-label="Hızlı arama sonuçları"]')).not.toBeNull()
    press({ key: 'Escape' })
    expect(document.querySelector('[aria-label="Hızlı arama sonuçları"]')).toBeNull()
    await waitFor(() => document.activeElement === behind)
  })

  // WEB-ALTYAPI-16: Ctrl+K opens the window, the first result link is reached by Tab, and following it (what Enter does
  // on a focused link) opens that page and closes the window.
  it('opens with Ctrl+K, reaches the first link and takes its page', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount('/dashboard')
    await waitFor(() => shell(host))
    act(() => { window.dispatchEvent(new KeyboardEvent('keydown', { key: 'k', ctrlKey: true, bubbles: true, cancelable: true })) })
    const results = await waitFor(() => document.querySelector<HTMLElement>('[aria-label="Hızlı arama sonuçları"]'))
    const target = Array.from(results.querySelectorAll<HTMLAnchorElement>('a.rv-command-item')).find(link => link.getAttribute('href') !== '/dashboard')!
    act(() => target.focus())
    expect(document.activeElement).toBe(target)
    const href = target.getAttribute('href')!
    act(() => { target.click() })
    await waitFor(() => document.querySelector('[aria-label="Hızlı arama sonuçları"]') === null)
    await waitFor(() => host.querySelector(`a[href="${href}"][aria-current="page"]`))
  })
})

describe('the Bekleyen count on the Siparişler page (W2)', () => {
  it('is read once when the page opens', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount('/orders')
    await waitFor(() => shell(host))
    await waitFor(() => server.calls.some(call => call.url.startsWith('/api/v1/orders?') || call.url.startsWith('/api/v1/orders/summary?') && call.url !== '/api/v1/orders/summary?tabs=PENDING'))
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 300)) })
    expect(server.calls.filter(call => call.url === '/api/v1/orders/summary?tabs=PENDING')).toHaveLength(1)
  })
})

describe('the menu badges (4 Dec 2026: the menu lagged behind the page)', () => {
  it('poll while the tab is on screen and read again when the person returns to it', async () => {
    server.me = [{ status: 200, body: active }]
    const { host, client } = mount('/dashboard')
    await waitFor(() => shell(host))
    await waitFor(() => client.getQueryCache().find({ queryKey: ['dashboard-bootstrap'] })?.observers.length)
    const interval = (root: string) => {
      const query = client.getQueryCache().find({ queryKey: [root], exact: false })!
      const value = query.observers[0].options.refetchInterval
      return typeof value === 'function' ? value(query) : value
    }
    for (const root of ['dashboard-bootstrap', 'invoice-workspace-summary']) {
      const options = client.getQueryCache().find({ queryKey: [root] })!.observers[0].options
      // Every 30 s without the realtime channel; every 2 minutes as a backup while it is up (PRF-002).
      setRealtimeConnected(false)
      expect(interval(root)).toBe(30_000)
      setRealtimeConnected(true)
      expect(interval(root)).toBe(120_000)
      setRealtimeConnected(false)
      expect(options.refetchIntervalInBackground).toBe(false)
      expect(options.refetchOnWindowFocus).toBe(true)
    }
    // The bell: every minute without the channel, every 5 minutes with it (its unchanged list comes back 304).
    expect(interval('new-order-notices')).toBe(60_000)
    setRealtimeConnected(true)
    expect(interval('new-order-notices')).toBe(300_000)
    // The problem counts have no realtime announcement: they keep their minute either way.
    expect(interval('operational-issues')).toBe(60_000)
    setRealtimeConnected(false)
  })
})

describe('a session that ends while the panel is open', () => {
  // Scan 25 Nov 2026 (D-7): the workspace used to give way to the sign-in screen, and every unsaved edit went with it.
  // It now stays where it is (not mounted afresh) behind a window that signs in again and continues the work.
  it('keeps the workspace behind an Oturum Doldu window and continues it after signing in again', async () => {
    server.me = [{ status: 200, body: active }]
    const savePassword = vi.fn(() => Promise.resolve())
    vi.stubGlobal('Capacitor', { Plugins: { RavenciaShell: { savePassword } }, isNativePlatform: () => true })
    const fetchMock = vi.mocked(fetch)
    const original = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (url, init) => {
      const answer = await original(url, init)
      return url === '/api/v1/auth/login' ? reply({ status: 200, body: { state: 'ACTIVE', mustChangePassword: false, passwordChangedAt: null } }) : answer
    })
    const { host } = mount()
    const workspace = await waitFor(() => shell(host))
    // Something typed into the open page, not saved: it is only in the page's memory.
    const draft = document.createElement('input')
    workspace.append(draft)
    draft.value = 'kaydedilmemiş not'
    server.hub = () => ({ status: 401, body: { code: 'AUTHENTICATION_REQUIRED', title: 'Oturumunuz sona erdi; yeniden giriş yapın.' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    expect(dialog.textContent).toContain('Oturum doldu, yeniden giriş yapın')
    expect(host.querySelector('#login-email')).toBeNull()
    expect(shell(host)).toBe(workspace)

    server.hub = () => ({ status: 200, body: { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0 } })
    dialog.querySelector<HTMLInputElement>('input[name="password"]')!.value = 'test-only-value'
    submit(document.querySelector<HTMLFormElement>('#session-expired-form')!)
    await waitFor(() => document.querySelector('.rv-session-expired') === null)
    const login = server.calls.find(call => call.url === '/api/v1/auth/login' && call.method === 'POST')
    expect(JSON.parse(login!.body!)).toMatchObject({ email: active.email, tenantId: active.tenantId })
    // In the iOS app the password goes to iOS's "save password?" question here too: a password changed elsewhere ended this session.
    expect(savePassword.mock.calls).toEqual([[{ user: active.email, password: 'test-only-value', changed: false, changedAt: null }]])
    // the same workspace, with what was typed into it
    expect(shell(host)).toBe(workspace)
    expect(draft.value).toBe('kaydedilmemiş not')
  })

  // Independent review (25 Nov 2026): with the window open the workspace's polls kept asking the API, and an account
  // another tab signed in meanwhile could have filled it. Nothing goes out until the same person is back.
  it('sends nothing to the API while the window is open and asks again after signing in', async () => {
    server.me = [{ status: 200, body: active }]
    const { host, client } = mount('/dashboard', forgetPreviousSession)
    await waitFor(() => shell(host))
    server.hub = () => ({ status: 401, body: { code: 'AUTHENTICATION_REQUIRED' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    server.hub = () => ({ status: 200, body: { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0 } })
    const apiCalls = () => server.calls.filter(call => !call.url.startsWith('/api/v1/auth/')).length
    const before = apiCalls()
    await act(async () => { await expect(hubApi('/orders/summary')).rejects.toMatchObject({ status: 401, code: 'AUTHENTICATION_REQUIRED' }) })
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 300)) })
    expect(apiCalls()).toBe(before)

    dialog.querySelector<HTMLInputElement>('input[name="password"]')!.value = 'test-only-value'
    submit(document.querySelector<HTMLFormElement>('#session-expired-form')!)
    await waitFor(() => document.querySelector('.rv-session-expired') === null)
    await act(async () => { await hubApi('/orders/summary') })
    expect(apiCalls()).toBeGreaterThan(before)
    // the reload snapshot is written again for the resumed session
    client.setQueryData(['orders', 'summary'], { new: 6 })
    saveQuerySnapshot(client)
    expect(sessionStorage.getItem(querySnapshotKey)).not.toBeNull()
  })

  // Any read of the session while the window is open (back online, a write that got no answer in time) used to reload the page over the unsaved form.
  it('keeps the held page and says so when another account answers under it', async () => {
    leaving.count = 0
    server.me = [{ status: 200, body: active }]
    const { host, client } = mount()
    const workspace = await waitFor(() => shell(host))
    server.hub = () => ({ status: 401, body: { code: 'AUTHENTICATION_REQUIRED' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    // The same person's session at its next sign-in step is nobody else's.
    server.me = [{ status: 200, body: { ...active, state: 'MFA_CHALLENGE', tenantId: null } }]
    await act(async () => { await client.refetchQueries({ queryKey: ['me'] }) })
    expect(dialog.textContent).toContain('Oturum Doldu')
    // another tab signed this browser into another workspace
    server.me = [{ status: 200, body: { ...active, tenantId: 't2', displayName: 'Başka Mağaza' } }]
    await act(async () => { await client.refetchQueries({ queryKey: ['me'] }) })
    expect(dialog.textContent).toContain('Başka Hesap Açıldı')
    expect(shell(host)).toBe(workspace)
    expect(host.textContent).not.toContain('Başka Mağaza')
    expect(leaving.count).toBe(0)
  })

  // The independent trial (29 Dec 2026): the tab went on working in the other account's workspace.
  it('says that another account is open in the browser, holds the page, and gives way to that account on request', async () => {
    leaving.count = 0
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    const workspace = await waitFor(() => shell(host))
    server.hub = () => ({ status: 401, body: { code: 'SESSION_OF_ANOTHER_ACCOUNT' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    expect(dialog.textContent).toContain('Başka Hesap Açıldı')
    expect(dialog.textContent).not.toContain('Oturum doldu')
    expect(shell(host)).toBe(workspace)
    const leave = [...dialog.querySelectorAll('button')].find(item => item.textContent === 'Açık Hesaba Geç')!
    act(() => leave.click())
    expect(leaving.count).toBe(1)
    // "Sayfada Kal" to the browser's question about the unsaved form: the page is still there, and so are its buttons.
    expect(leave.disabled).toBe(true)
    await waitFor(() => !leave.disabled, 3_000)
    expect(shell(host)).toBe(workspace)
    // The other person's session is not ended by this tab.
    expect(server.calls.some(call => call.url === '/api/v1/auth/logout')).toBe(false)
  })

  it('does not end the other account’s session from the menu: the window opens instead', async () => {
    leaving.count = 0
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    const workspace = await waitFor(() => shell(host))
    localStorage.setItem('ravencia.notification-history@t2:u2', '[]')
    const fetchMock = vi.mocked(fetch)
    const original = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (url, init) => url === '/api/v1/auth/logout' ? reply({ status: 401, body: { code: 'SESSION_OF_ANOTHER_ACCOUNT' } }) : original(url, init))
    await act(async () => { host.querySelector<HTMLButtonElement>('.logout-link')!.click(); await Promise.resolve() })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    expect(dialog.textContent).toContain('Başka Hesap Açıldı')
    expect(shell(host)).toBe(workspace)
    expect(localStorage.getItem('ravencia.notification-history@t2:u2')).toBe('[]')
    localStorage.clear()
  })

  it('gives a sign-in step’s page to the account the browser is signed in as', async () => {
    leaving.count = 0
    server.me = [{ status: 200, body: { ...active, state: 'MFA_CHALLENGE', tenantId: null } }]
    const { host } = mount()
    const back = await waitFor(() => host.querySelector<HTMLButtonElement>('.rv-auth-back'))
    const fetchMock = vi.mocked(fetch)
    const original = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (url, init) => url === '/api/v1/auth/logout' ? reply({ status: 401, body: { code: 'SESSION_OF_ANOTHER_ACCOUNT' } }) : original(url, init))
    await act(async () => { back.click(); await Promise.resolve() })
    await waitFor(() => leaving.count === 1)
  })

  it.each([['another person', { id: 'u2', displayName: 'Başka Kişi' }], ['another workspace', { tenantId: 't2', displayName: 'Başka Mağaza' }]])('never hands the open page to %s the session read names', async (_who, other) => {
    server.me = [{ status: 200, body: active }]
    const { host, client } = mount()
    const workspace = await waitFor(() => shell(host))
    server.me = [{ status: 200, body: { ...active, ...other } }]
    await act(async () => { await client.refetchQueries({ queryKey: ['me'] }) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    expect(dialog.textContent).toContain('Başka Hesap Açıldı')
    expect(shell(host)).toBe(workspace)
    expect(host.textContent).not.toContain(other.displayName)
  })

  it('asks for the authenticator code in the same window when the account has one', async () => {
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    const workspace = await waitFor(() => shell(host))
    server.hub = () => ({ status: 401, body: { code: 'AUTHENTICATION_REQUIRED' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    server.hub = () => ({ status: 200, body: { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0 } })
    server.me = [{ status: 200, body: { ...active, state: 'MFA_CHALLENGE' } }, { status: 200, body: active }]
    dialog.querySelector<HTMLInputElement>('input[name="password"]')!.value = 'test-only-value'
    submit(document.querySelector<HTMLFormElement>('#session-expired-form')!)
    const code = await waitFor(() => document.querySelector<HTMLInputElement>('.rv-session-expired input[name="code"]'))
    expect(shell(host)).toBe(workspace)
    code.value = '123456'
    submit(document.querySelector<HTMLFormElement>('#session-expired-form')!)
    await waitFor(() => document.querySelector('.rv-session-expired') === null)
    expect(server.calls.some(call => call.url === '/api/v1/auth/mfa/challenge')).toBe(true)
    expect(shell(host)).toBe(workspace)
  })

  // The server takes a phone off its list with the session it was registered in: the new session registers it at once.
  it('registers the phone of the iOS app again after signing in, without waiting for a return to the app', async () => {
    fakePushShell({ permission: 'granted' })
    setStorageScope('t1', 'u1')
    keepDeviceToken(pushToken)
    server.me = [{ status: 200, body: active }]
    const { host } = mount()
    await waitFor(() => shell(host))
    const registrations = () => server.calls.filter(call => call.url === '/api/v1/notifications/push/device').length
    await waitFor(() => registrations() === 1)
    server.hub = () => ({ status: 401, body: { code: 'AUTHENTICATION_REQUIRED' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    const dialog = await waitFor(() => document.querySelector<HTMLElement>('.rv-session-expired'))
    server.hub = () => ({ status: 200, body: { metrics: {}, items: [], totalCount: 0, dueSoonCount: 0 } })
    expect(registrations()).toBe(1)
    dialog.querySelector<HTMLInputElement>('input[name="password"]')!.value = 'test-only-value'
    submit(document.querySelector<HTMLFormElement>('#session-expired-form')!)
    await waitFor(() => registrations() === 2)
    localStorage.clear()
  })

  it('removes the reload snapshot and writes it no more until the next sign-in', async () => {
    server.me = [{ status: 200, body: active }]
    // A fresh page load: the module-wide stop left by the test before is lifted as a sign-in would.
    const { host, client } = mount('/dashboard', forgetPreviousSession)
    await waitFor(() => shell(host))
    client.setQueryData(['orders', 'summary'], { new: 4 })
    saveQuerySnapshot(client)
    expect(sessionStorage.getItem(querySnapshotKey)).not.toBeNull()
    server.hub = () => ({ status: 401, body: { title: 'Oturum gerekli.' } })
    const { hubApi } = await import('../shared/api')
    await act(async () => { await hubApi('/orders/summary').catch(() => undefined) })
    await waitFor(() => document.querySelector('.rv-session-expired'))
    expect(sessionStorage.getItem(querySnapshotKey)).toBeNull()
    client.setQueryData(['orders', 'summary'], { new: 5 })
    saveQuerySnapshot(client)
    expect(sessionStorage.getItem(querySnapshotKey)).toBeNull()
  })
})

describe('a reload after another tab signed into another tenant', () => {
  it('waits for /me and drops what the snapshot kept for the other tenant', async () => {
    const before = new QueryClient()
    forgetPreviousSession(before)
    confirmQuerySnapshotScope(before, 'tenant-x', 'u1')
    setStorageScope('tenant-x', 'u1')
    before.setQueryData(['me'], { ...active, tenantId: 'tenant-x', displayName: 'X kişisi' })
    before.setQueryData(['buyers', 'b1'], { name: 'X alıcısı' })
    saveQuerySnapshot(before)

    server.me = [{ status: 200, body: active }]
    const { host, client } = mount('/dashboard', restoreQuerySnapshot)
    expect(client.getQueryData(['me'])).toBeUndefined()
    expect(shell(host)).toBeNull()
    await waitFor(() => shell(host))
    expect(host.textContent).toContain('Ayşe')
    expect(host.textContent).not.toContain('X kişisi')
    expect(client.getQueryData(['buyers', 'b1'])).toBeUndefined()
    expect(sessionStorage.getItem(querySnapshotKey)).toBeNull()
  })
})
