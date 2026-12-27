import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, flush, render, until } from '../test/render'

// The bell pressed before the panel's code was loaded ahead: the shell's next render (a new notification, a menu count) drew the open
// panel as another component, so it was mounted anew and lost its tab, its switch and its open row.
vi.mock('../features/dashboard/DashboardPage', () => ({ DashboardPage: () => <h1>Genel bakış ekranı</h1> }))
vi.mock('./hooks/useOperationsRealtime', () => ({ useOperationsRealtime: () => undefined }))

const active = { id: 'u1', email: 'ayse@example.invalid', displayName: 'Ayşe', role: 'OWNER', state: 'ACTIVE', tenantId: 't1' }
// What the page does once it is idle: the tests decide when, if at all.
let whenIdle: Array<() => void> = []

beforeEach(() => {
  whenIdle = []
  vi.stubGlobal('requestIdleCallback', (run: () => void) => whenIdle.push(run))
  vi.stubGlobal('cancelIdleCallback', () => undefined)
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    const body = url === '/api/v1/auth/me' ? active : url === '/api/v1/auth/csrf' ? { token: 'csrf' } : { metrics: {}, items: [], totalCount: 0 }
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
})
afterEach(() => { cleanup(); vi.unstubAllGlobals(); localStorage.clear(); sessionStorage.clear() })

const panel = () => document.querySelector<HTMLElement>('.rv-notification-panel')
const titles = () => Array.from(panel()!.querySelectorAll('.rv-notification-title'), title => title.textContent)

/** The workspace with two notifications, none of its code loaded ahead yet (fresh modules). */
async function openWorkspace() {
  vi.resetModules()
  const [{ App }, { appendNotification }] = [await import('./App'), await import('../shared/notifications')]
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/dashboard']}><App /></MemoryRouter></QueryClientProvider>)
  await until(() => host.querySelector('main h1') && host.querySelector('aside a[href="/products"]'), 'the workspace')
  const notify = (message: string, kind: 'error' | 'success') => act(() => { appendNotification({ message, kind, record: true }) })
  notify('Fatura gönderilemedi', 'error')
  notify('Stok gönderildi', 'success')
  return { bell: host.querySelector<HTMLElement>('.rv-topbar-notification-trigger[aria-label^="Bildirim"]')!, notify }
}

/** Tab, switch and open row set (the row, now read, stays under the switch); then a new notification renders the shell again. */
async function expectKept(notify: (message: string, kind: 'error' | 'success') => void) {
  const before = panel()!
  click(byText(before, '[role="tab"]', 'Sorunlar'))
  click(before.querySelector<HTMLElement>('[role="switch"]')!)
  click(before.querySelector<HTMLElement>('.rv-notification-open')!)
  expect(titles()).toHaveLength(1)
  const card = before.querySelector('.rv-notification-history-item')
  notify('İade alındı', 'success')
  await flush()
  expect(panel()).toBe(before)
  // Two unread: the problem was read as it opened, the return has just come.
  expect(byText(before, '[role="tab"]', 'Tümü').querySelector('b')?.textContent).toBe('2 okunmamış')
  expect(before.querySelector('[role="switch"]')?.getAttribute('aria-checked')).toBe('true')
  expect(byText(before, '[role="tab"]', 'Sorunlar').getAttribute('aria-selected')).toBe('true')
  expect(titles()).toHaveLength(1)
  expect(before.querySelector('.rv-notification-history-item.is-expanded')).toBe(card)
  expect(card?.className).toContain('is-read')
}

describe('the open notification panel stays as it is when the shell renders again', () => {
  it('opened by the bell before its code was loaded ahead', async () => {
    const { bell, notify } = await openWorkspace()
    click(bell)
    await until(panel, 'the notification panel')
    await expectKept(notify)
  })

  it('opened after its code was loaded ahead: on screen with the press itself', async () => {
    const { bell, notify } = await openWorkspace()
    whenIdle.forEach(run => run())
    await import('./NotificationPanel')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    click(bell)
    expect(panel()).not.toBeNull()
    await expectKept(notify)
  })
})
