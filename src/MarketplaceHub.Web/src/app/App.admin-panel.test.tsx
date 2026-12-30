import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, flush, render, until, waitFor } from '../test/render'
import { scopedStorageKey } from '../shared/storage-scope'
import { undoOfferMs } from './hooks/useUndoOffer'
import { App } from './App'
import './AdminNotices'
import '../features/platform/PlatformPage'
import '../features/settings/SystemSettingsPage'

// The Admin Paneli (owner, 30 Dec 2026): a menu, a bell and a colour of its own under /admin; the own panel shows a red shield while
// something urgent is unread there.
vi.mock('../features/dashboard/DashboardPage', () => ({ DashboardPage: () => <h1>Genel bakış ekranı</h1> }))
vi.mock('./hooks/useOperationsRealtime', () => ({ useOperationsRealtime: () => undefined }))

const today = new Date().toISOString()
const notice = (key: string, group: string, severity: string, title: string, more = {}) => ({
  key, group, severity, title, message: `${title} metni`, firmName: group === 'FIRM' ? 'Ada Moda' : null, platformCode: null, href: null, actionLabel: null, createdAt: today, readAt: null as string | null, inBell: true, over: false, ...more })
const rows = () => [
  notice('platform:orders:t1', 'FIRM', 'ERROR', 'Siparişler Okunmuyor', { href: '/admin?firma=t1', actionLabel: 'Firmayı Aç' }),
  notice('platform:room:DISK', 'SERVER', 'WARNING', 'Sunucu Doluyor'),
  notice('platform:first-login:t1', 'FIRM', 'INFO', 'Firma Sahibi İlk Kez Girdi', { readAt: today }),
  notice('platform:offsite', 'SERVER', 'ERROR', 'Yedek Alınamadı', { readAt: today, inBell: false, over: true })
]
const me = { id: 'u1', email: 'ayse@example.invalid', displayName: 'Ayşe', role: 'OWNER', state: 'ACTIVE', tenantId: 't1', workspaceName: 'Ravencia Moda' }
const phoneKinds = () => [{ kind: 'NEW_ORDERS', label: 'Yeni Siparişler', enabled: true }, { kind: 'PLATFORM_ALERTS', label: 'Firma ve Sunucu Uyarıları', enabled: true }]
const server = { push: { configured: true, deviceCount: 1, kinds: phoneKinds() }, kindsSent: [] as unknown[], refuseKinds: false, me: {} as object, notices: rows(), refused: false, sent: [] as Array<{ path: string; keys: string[] }>, asked: 0 }
const answer = (body: unknown, status = 200) => new Response(status === 204 ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

beforeEach(() => {
  Object.assign(server, { me: { ...me, platformAdministrator: true, twoFactorEnabled: true }, notices: rows(), refused: false, sent: [], asked: 0, push: { configured: true, deviceCount: 1, kinds: phoneKinds() }, kindsSent: [], refuseKinds: false })
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const path = url.replace('/api/v1', '')
    if (path === '/auth/me') return answer(server.me)
    if (path === '/auth/csrf') return answer({ token: 'csrf' })
    if (path === '/platform/notifications') { server.asked += 1; return server.refused ? answer({ code: 'MFA_ENROLLMENT_REQUIRED', message: 'Olmaz.' }, 403) : answer(server.notices) }
    if (path.startsWith('/platform/notifications/')) {
      const what = path.split('/').at(-1)!
      const { clientKeys } = JSON.parse(String(init?.body)) as { clientKeys: string[] }
      server.sent.push({ path: what, keys: clientKeys })
      server.notices = server.notices.map(row => !clientKeys.includes(row.key) ? row : what === 'dismiss' ? { ...row, inBell: false } : { ...row, readAt: what === 'read' ? today : null })
      return answer(null, 204)
    }
    if (path === '/notifications/push') return answer(server.push)
    if (path === '/notifications/push/kinds') {
      const { kinds } = JSON.parse(String(init?.body)) as { kinds: Record<string, boolean> }
      server.kindsSent.push(kinds)
      if (server.refuseKinds) return answer({ code: 'X', message: 'Bu bildirim türü kaydedilemedi, yeniden deneyin.' }, 400)
      server.push = { ...server.push, kinds: server.push.kinds.map(item => ({ ...item, enabled: kinds[item.kind] ?? item.enabled })) }
      return answer(server.push)
    }
    if (path === '/auth/sessions') return answer([])
    if (path === '/settings/appearance') return answer({ settings: {}, version: 1 })
    if (path === '/platform/tenants') return answer({ total: 3, open: 3, closed: 0, failing: 0, openingEnabled: true, deletionEnabled: true, supportEnabled: true, items: [], room: { full: false, measures: [] } })
    return answer({ metrics: {}, items: [], totalCount: 0 })
  }))
})
afterEach(() => { cleanup(); vi.useRealTimers(); vi.unstubAllGlobals(); localStorage.clear(); sessionStorage.clear(); document.documentElement.removeAttribute('style') })

async function open(path: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}><App /></MemoryRouter></QueryClientProvider>)
  await until(() => host.querySelector('main h1') && host.querySelector('aside nav a'), 'the panel')
  return host
}
const menu = (host: HTMLElement) => [...host.querySelectorAll('aside a .nav-label')].map(item => item.textContent)
const colour = () => document.documentElement.style.getPropertyValue('--rv-color-primary')
const panel = () => document.querySelector<HTMLElement>('.rv-notification-panel')!
const titles = () => [...panel().querySelectorAll('.rv-notification-title')].map(item => item.textContent)
async function openBell(host: HTMLElement) {
  await until(() => host.querySelector('.rv-topbar-notification-count'), 'the count on the bell')
  click(host.querySelector<HTMLElement>('.rv-topbar-notification-trigger[aria-label^="Bildirim"]')!)
  await until(() => panel(), 'the bell')
}

describe('the Admin Paneli', () => {
  it('has a menu, a name and a colour of its own, and gives the own ones back on the way out', async () => {
    const host = await open('/admin')
    await until(() => host.querySelector('aside a[href="/admin"] .nav-count')?.textContent?.startsWith('3'), 'the number of firms')
    expect(menu(host)).toEqual(['Firmalar', 'Paketler', 'Sunucu', 'Kendi Panelime Dön'])
    expect(host.querySelector('.sidebar-brand-home')?.textContent).toBe('Admin Paneli')
    expect(host.querySelector('.rv-topbar-alarm')).toBeNull()
    const blue = colour()
    click(byText(host, 'aside a', 'Kendi Panelime Dön'))
    await until(() => host.querySelector('main h1')?.textContent === 'Genel bakış ekranı', 'the own panel')
    expect(menu(host)).toEqual(expect.arrayContaining(['Siparişler', 'Admin Paneli', 'Sistem Ayarları']))
    expect(colour()).not.toBe(blue)
  })

  it('keeps its colour when it is opened from Sistem Ayarları, whose Görünüm puts the own colours back as it closes', async () => {
    const blue = await open('/admin').then(colour)
    cleanup()
    const host = await open('/settings?tab=read')
    await until(() => host.querySelector('.ss-pv'), 'Görünüm')
    expect(colour()).not.toBe(blue)
    click(host.querySelector<HTMLElement>('aside a[href="/admin"]')!)
    await until(() => host.querySelector('.is-admin .pt-page'), 'the Admin Paneli')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 30)) })
    expect(colour()).toBe(blue)
  })

  it('says how to get in while the authenticator is off', async () => {
    Object.assign(server, { me: { ...me, platformAdministrator: true, twoFactorEnabled: false }, refused: true })
    const host = await open('/admin/bildirimler')
    const link = await waitFor(() => host.querySelector<HTMLAnchorElement>('main a[href="/settings?tab=auth"]'))
    expect(link.textContent).toBe('Authenticator kurun')
  })

  it('counts and shows only its own notices in the bell, and keeps the marks at the server', async () => {
    localStorage.setItem(scopedStorageKey('ravencia.notifications') ?? 'ravencia.notifications', '[]')
    const host = await open('/admin')
    await openBell(host)
    expect(host.querySelector('.rv-topbar-notification-count')?.textContent).toBe('2')
    expect(titles()).toEqual(['Siparişler Okunmuyor', 'Sunucu Doluyor', 'Firma Sahibi İlk Kez Girdi'])
    click(byText(panel(), '[role="tab"]', 'Sunucu'))
    expect(titles()).toEqual(['Sunucu Doluyor'])
    click(byText(panel(), '[role="tab"]', 'Firmalar'))
    click(panel().querySelector<HTMLElement>('.rv-notification-open')!)
    expect(byText(panel(), '.rv-notification-foot button', 'Firmayı Aç')).toBeTruthy()
    await until(() => server.sent.length === 1, 'the mark')
    expect(server.sent[0]).toEqual({ path: 'read', keys: ['platform:orders:t1'] })
    click(byText(panel(), '[role="tab"]', 'Tümü'))
    click(panel().querySelector<HTMLElement>('[aria-label="Hepsini Okundu Yap"]')!)
    await until(() => server.sent.length === 2, 'the second mark')
    expect(server.sent[1]).toEqual({ path: 'read', keys: ['platform:room:DISK'] })
    click(byText(panel(), 'button', 'Geri Al'))
    await until(() => server.sent.length === 3, 'the mark taken back')
    expect(server.sent[2]).toEqual({ path: 'unread', keys: ['platform:room:DISK'] })
  })

  it('takes a notice out of the bell once Geri Al is no longer offered', async () => {
    const host = await open('/admin')
    await openBell(host)
    const remove = () => { click(panel().querySelector<HTMLElement>('.rv-notification-open')!); click(byText(panel(), 'button', 'Kaldır')) }
    remove()
    expect(titles()).not.toContain('Siparişler Okunmuyor')
    click(byText(panel(), 'button', 'Geri Al'))
    expect(titles()).toContain('Siparişler Okunmuyor')
    await flush()
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    click(byText(panel(), 'button', 'Kaldır'))
    expect(server.sent.some(({ path }) => path === 'dismiss')).toBe(false)
    act(() => { vi.advanceTimersByTime(undoOfferMs + 10) })
    vi.useRealTimers()
    await until(() => server.sent.some(({ path }) => path === 'dismiss'), 'the notice taken out')
    expect(server.sent.at(-1)).toEqual({ path: 'dismiss', keys: ['platform:orders:t1'] })
    expect(titles()).not.toContain('Siparişler Okunmuyor')
  })

  it('lists the whole week on Bildirimler, the ones taken out of the bell and over too', async () => {
    const host = await open('/admin/bildirimler')
    const list = await waitFor(() => host.querySelector('.ad-notices .rv-notification-day'))
    expect(list.querySelectorAll('.rv-notification-open')).toHaveLength(4)
    click([...host.querySelectorAll<HTMLElement>('.rv-notification-open')].at(-1)!)
    expect(host.querySelector('.rv-notification-detail .is-success')?.textContent).toBe('Düzeldi')
    click(byText(host, 'button', 'Hepsini Okundu Yap'))
    await until(() => server.sent.length === 1, 'the mark')
    expect(server.sent[0].keys).toHaveLength(2)
    expect(byText<HTMLButtonElement>(host, 'button', 'Hepsini Okundu Yap').disabled).toBe(true)
  })

  const phone = (host: HTMLElement) => waitFor(() => host.querySelector<HTMLInputElement>('.ad-phone input[aria-label="Acil Olanlar Telefonuma da Gelsin"]'))
  it('says under the list whether the urgent ones reach the phone, and saves that kind alone', async () => {
    const host = await open('/admin/bildirimler')
    const toggle = await phone(host)
    expect(toggle.checked).toBe(true)
    expect(host.querySelectorAll('.ad-phone input')).toHaveLength(1)
    expect(host.querySelector('.ad-phone p')).toBeNull()
    click(toggle)
    await until(() => server.kindsSent.length === 1 && !server.push.kinds[1].enabled, 'the save')
    expect(server.kindsSent).toEqual([{ PLATFORM_ALERTS: false }])
    expect(toggle.checked).toBe(false)
    server.refuseKinds = true
    click(toggle)
    await until(() => host.querySelector('.ad-phone [role="alert"]'), 'the refusal')
    expect(toggle.checked).toBe(false)
  })

  it.each([
    ['no phone is registered', { deviceCount: 0 }, 'Kayıtlı telefonunuz yok. Bildirimler iPhone uygulamasından açılır.'],
    ['the server sends none yet', { configured: false, deviceCount: 0 }, 'Telefon bildirimleri bu kurulumda henüz açılmadı.']
  ])('says so while %s', async (_, push, hint) => {
    Object.assign(server.push, push)
    const host = await open('/admin/bildirimler')
    await phone(host)
    expect(host.querySelector('.ad-phone p')?.textContent).toBe(hint)
  })

  it('stands with the list only in the installation’s own workspace', async () => {
    server.me = { ...server.me, hostWorkspace: false }
    const host = await open('/admin/bildirimler')
    await waitFor(() => host.querySelector('.ss-callout')?.textContent?.includes('kurulumun kendi çalışma alanında açılır'))
    expect(host.querySelector('.ad-notices, .ad-phone')).toBeNull()
  })
})

describe('Sürüm Notları', () => {
  const button = (host: HTMLElement) => host.querySelector('.rv-topbar [aria-label="Sürüm Notları"]')
  // Its code comes with the Admin Paneli: loaded first, so a missing button is one the panel does not draw, never one still on its way.
  beforeAll(() => import('./AdminNotices'))

  it('stand beside the bell of the Admin Paneli, where the running work does not', async () => {
    const host = await open('/admin')
    await waitFor(() => button(host))
    const bell = host.querySelector('.rv-topbar [aria-label^="Bildirim"]')!.closest('.rv-topbar-notifications')!
    expect(bell.nextElementSibling?.contains(button(host))).toBe(true)
    expect(host.querySelector('.rv-topbar-running')).toBeNull()
  })

  it.each([
    ['in the own panel', '/dashboard', {}],
    ['while the authenticator is off', '/admin', { twoFactorEnabled: false }],
    ['in another firm’s session', '/admin', { hostWorkspace: false }]
  ])('have no button %s, and nothing asks for them', async (_, path, more) => {
    server.me = { ...server.me, ...more }
    const host = await open(path)
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 30)) })
    expect(button(host)).toBeNull()
    expect(Boolean(host.querySelector('.rv-topbar-running'))).toBe(path === '/dashboard')
    expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).includes('release-notes'))).toBe(false)
  })
})

describe('the own panel of the installation\'s administrator', () => {
  it('shows a red shield with the unread problems, and none of them in its own bell', async () => {
    const host = await open('/dashboard')
    const shield = await waitFor(() => host.querySelector<HTMLAnchorElement>('.rv-topbar-alarm'))
    expect([shield.getAttribute('href'), shield.textContent]).toEqual(['/admin/bildirimler', '1'])
    expect(host.querySelector('aside a[href="/admin"] .nav-count')?.textContent).toMatch(/^1/)
    expect(host.querySelector('[aria-label^="Bildirim"] .rv-topbar-notification-count')).toBeNull()
  })

  it.each([
    ['nothing urgent is unread', () => { server.notices = rows().map(row => ({ ...row, readAt: today })) }, 1],
    ['the person is no administrator of the installation', () => { server.me = me }, 0],
    ['the authenticator is off', () => { server.me = { ...me, platformAdministrator: true, twoFactorEnabled: false } }, 0],
    ['the server refuses the list', () => { server.refused = true }, 1]
  ])('has no shield while %s', async (_, set, asked) => {
    set()
    const host = await open('/dashboard')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 30)) })
    expect(host.querySelector('.rv-topbar-alarm')).toBeNull()
    expect(server.asked).toBe(asked)
  })
})
