import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { createMemoryRouter, MemoryRouter, RouterProvider, type InitialEntry } from 'react-router'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'

const server = vi.hoisted(() => ({ refusal: null as string | null, disk: 41.3, openingEnabled: true, deletionEnabled: true, supportEnabled: true, state: 'ACTIVE', name: 'Ada Moda', version: 5, ownerMfa: true, backup: null as unknown, contact: { text: null as string | null, version: 0 }, sent: [] as { path: string; body: unknown; version?: string | null }[], problems: [] as unknown[], ownProblems: [] as unknown[], stores: [] as unknown[], day: null as unknown, read: [] as string[], answer: null as unknown }))
vi.mock('../../shared/api/client', async importOriginal => {
  const actual = await importOriginal<typeof import('../../shared/api/client')>()
  const row = { id: 't1', code: 'ada-moda', displayName: 'Ada Moda', state: 'ACTIVE', own: false, ownerName: 'Ece Kara', ownerEmail: 'ece@example.invalid', stores: 2, problems: 3, lastLoginAt: null, lastOrderReadAt: null, waitingJobs: 5, createdAt: '2026-10-01T10:00:00Z', closedAt: null, packageName: 'Küçük' as string | null, version: 5 }
  const limits = { stores: 2, products: 1000, users: 2, storageGb: 5, jobs: 2, catalogRequests: 15, panelRequests: 8, querySeconds: 30 }
  const none = Object.fromEntries(Object.keys(limits).map(key => [key, null]))
  const cadences = [{ platformCode: 'TRENDYOL', resourceType: 'ORDERS', seconds: 120 }, { platformCode: 'PTTAVM', resourceType: 'ORDERS', seconds: 120 }]
  const packages = ['Küçük', 'Orta'].map((name, index) => ({ id: `p${index + 1}`, name, tenants: 1 - index, version: 3, limits, cadences, fullStockFrequency: 'DAILY' }))
  const items = [{ ...row, id: 't0', code: 'biz', displayName: 'Biz', own: true, problems: 0, packageName: null }, { ...row, get state() { return server.state }, get displayName() { return server.name }, get version() { return server.version } }]
  const hubApi = async (path: string, init?: RequestInit) => {
    if (init?.method === 'PUT') { server.sent.push({ path, body: JSON.parse(String(init.body)), version: new Headers(init.headers).get('If-Match') }); if (server.answer instanceof Error) throw server.answer; return undefined }
    if (init?.method === 'POST') { server.sent.push({ path, body: JSON.parse(String(init.body)) }); if (server.answer instanceof Error) throw server.answer; return server.answer }
    if (path === '/settings/offsite-backup') return server.backup
    if (path === '/settings/alert-email') return { senderAddress: 'alarm@example.invalid', recipients: ['ece@example.invalid'], appPasswordSaved: true, updatedAt: null, version: 1 }
    if (server.refusal) throw new actual.ApiRequestError('Olmaz.', 403, server.refusal)
    if (path === '/platform/tenants') return { total: 2, open: 2, closed: 0, failing: 1, openingEnabled: server.openingEnabled, deletionEnabled: server.deletionEnabled, supportEnabled: server.supportEnabled, items: items.map(item => ({ ...item })),
      room: { full: server.disk > 70, measures: [{ code: 'DISK', value: server.disk, limit: 70, over: server.disk > 70 }, { code: 'BACKUP', value: null, limit: 70, over: false }, { code: 'QUEUE', value: 0.1, limit: 5, over: false }] } }
    if (path === '/platform/contact') return server.contact
    if (path.endsWith('/today')) { server.read.push(path); return server.day }
    if (path === '/platform/packages') return { items: packages, cadenceRules: cadences.map(({ seconds, ...read }) => ({ ...read, minimumSeconds: 60, maximumSeconds: 3600, defaultSeconds: seconds, requestsPerRun: read.platformCode === 'TRENDYOL' ? 4 : null, requestsPerMinute: 30 })) }
    return {
      package: path.endsWith('t0') ? null : { packageId: 'p1', packageName: 'Küçük', own: { ...none, users: 3 }, limits: { ...limits, users: 3 }, used: { stores: 2, products: 40, users: 1, storageBytes: 3 * 1024 ** 3 / 2 }, version: 7 },
      tenant: { ...items.find(item => path.endsWith(item.id)) }, owners: [{ userId: 'u1', displayName: 'Ece Kara', email: 'ece@example.invalid', lockedOut: false, passwordChangePending: false, mfaEnabled: server.ownerMfa, lastLoginAt: null }], invitedOwners: [{ displayName: 'Ali Kara', email: 'ali@example.invalid', invitedAt: '2026-12-28T09:00:00Z', expiresAt: '2027-01-11T09:00:00Z', code: 'K7MP-3XQA' }],
      ...(path.endsWith('t0') ? { problems: server.ownProblems, stores: server.stores } : { problems: server.problems, stores: server.stores }), history: []
    }
  }
  return { ...actual, hubApi, hubPoll: hubApi }
})
// Its own tests are beside it (features/operations).
vi.mock('../operations/QueueQuotaView', () => ({ QueueQuotaView: () => <p className="queue-here">Kuyruk</p> }))

vi.mock('../../shared/support-leave', () => ({ openFirmPanel: vi.fn() }))

import { ApiRequestError } from '../../shared/api'
import { openFirmPanel } from '../../shared/support-leave'
import { byText, cleanup, click, render, type, waitFor } from '../../test/render'
import { queryKeys } from '../../shared/api/query-keys'
import { PlatformPage } from './PlatformPage'
import { serverParts } from './ServerView'
import { cadenceLabel, secondsText } from './platform-packages'
import { isShortName, shortNameFrom } from './platform-tenants'

function open(path = '/admin') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}><main><PlatformPage /></main></MemoryRouter></QueryClientProvider>).host
}
const manage = async (host: HTMLElement, name: string) => click(await waitFor(() => host.querySelector(`[aria-label="${name} çalışma alanını yönet"]`)))
const button = (text: string) => [...document.querySelectorAll('button')].find(item => item.textContent === text)
const field = (label: string) => [...document.querySelectorAll('label')].find(item => item.querySelector('small')?.textContent?.startsWith(label))!.querySelector('input')!
const send = (form: string) => act(() => { document.querySelector<HTMLFormElement>(form)!.requestSubmit() })

const since = (hours: number) => new Date(Date.now() - hours * 3_600_000).toISOString()
const problem = (kind: string, solver: string, extra: Record<string, unknown> = {}) => ({ kind, solver, connectionId: null, platformCode: null, storeName: null, since: null, count: 1, code: null, area: null, ownerUserId: null, ownerName: null, until: null, notice: null, ...extra })
const n11 = { connectionId: 'c1', platformCode: 'N11', storeName: 'Ada n11' }, hepsiburada = { connectionId: 'c2', platformCode: 'HEPSIBURADA', storeName: 'Ada Hepsiburada' }
const problems = [
  problem('KEY_REJECTED', 'ADMIN', { ...n11, since: since(7), notice: { title: 'n11 Anahtarı Yenilenmeli', message: 'n11 kayıtlı anahtarınızı artık kabul etmiyor.', sentAt: null } }),
  problem('OWNER_LOCKED', 'ADMIN', { ownerUserId: 'u1', ownerName: 'Ece Kara', until: since(-0.2) }),
  problem('PRICE_REJECTED', 'FIRM', { ...hepsiburada, count: 4, since: since(2), notice: { title: 'Hepsiburada: 4 Fiyat Reddedildi', message: 'Dört fiyat.', sentAt: since(1) } }),
  problem('RETRYING', 'ITSELF', { ...hepsiburada, code: 'NO_ANSWER' })
]
const cell = (state = 'OK', count = 0, at: string | null = '2026-10-16T06:28:00Z') => ({ at, state, count })
const stores = [
  { id: 'c2', platformCode: 'HEPSIBURADA', displayName: 'Ada Hepsiburada', state: 'WORKING', since: null, cells: { orders: cell(), returns: cell('STOPPED'), questions: cell('OK', 0, null), products: cell(), stock: cell('DIFFERENT', 20), price: cell('REJECTED', 4), invoices: cell() } },
  { id: 'c1', platformCode: 'N11', displayName: 'Ada n11', state: 'KEY_REJECTED', since: '2026-10-16T06:28:00Z', cells: null }
]
const day = { orders: 38, returns: 0, questions: null, products: 0, stockSent: 1214, stockRejected: 0, priceSent: 32, priceRejected: 4, invoices: 35 }

beforeEach(() => { Object.assign(server, { refusal: null, disk: 41.3, openingEnabled: true, deletionEnabled: true, supportEnabled: true, state: 'ACTIVE', name: 'Ada Moda', version: 5, ownerMfa: true, contact: { text: null, version: 0 }, sent: [], problems, ownProblems: [], stores, day, read: [], answer: null }) })
afterEach(cleanup)

const picks = () => [...document.querySelectorAll('.tw-pick')].map(item => [item.querySelector('.pt-name')!.textContent, item.querySelector('.pt-sub')!.textContent])
const detail = () => document.querySelector('.tw-detail')!

it('lists the problems with who solves each, and shows the chosen one', async () => {
  const host = open()
  expect((await waitFor(() => host.querySelector('.ss-tag.is-bad'))).textContent).toBe('3 Sorun')
  await manage(host, 'Ada Moda')
  await waitFor(() => document.querySelector('.tw-focus'))
  expect(document.querySelector('.tw-head')!.textContent).toContain('3 Sorun2’sini sen, 1’ini firma çözer.')
  expect(picks()).toEqual([['Anahtar Reddedildi', 'Sen Çözersin'], ['Sahibin Girişi Engelli', 'Sen Çözersin'], ['4 Fiyat Reddedildi', 'Firma Çözer']])
  expect(detail().textContent).toContain('N11 kayıtlı anahtarı artık kabul etmiyor.')
  expect([button('Firmaya Bildir') !== undefined, button('Kilidi Aç')]).toEqual([true, undefined])
  // Told an hour ago: it says so and offers no second telling.
  click(document.querySelectorAll<HTMLElement>('.tw-pick')[2])
  expect(detail().textContent).toContain('Firmaya Bildirildi')
  expect(button('Firmaya Bildir')).toBeUndefined()
  // What the panel tries again by itself is a quiet line, not a problem.
  expect(document.querySelector('.tw-quiet')!.textContent).toBe('Hepsiburada şu an yanıt vermiyor, panel kendiliğinden yeniden deniyor.')
})

it('says in one line that nothing is wrong, and has no list then', async () => {
  server.problems = []; server.stores = [stores[0]]
  await manage(open(), 'Ada Moda')
  await waitFor(() => document.querySelector('.tw-stores'))
  expect(document.querySelector('.tw-head')!.textContent).toContain('Sorun YokBütün mağazalar çalışıyor.')
  expect([...document.querySelectorAll('.pt-part h3')].map(item => item.firstChild!.textContent)).toEqual(['Mağazalar', 'Sahip', 'Paket', 'İşlem Geçmişi'])
})

it('writes the last transfer of each kind, what is wrong instead, and reads a store\'s day only when its row opens', async () => {
  await manage(open(), 'Ada Moda')
  const rows = (await waitFor(() => document.querySelector('.tw-stores')))!.querySelectorAll('.tw-store-row')
  // The panel's day is Istanbul's: a runner in UTC is still in the old year for the first three hours of the new one.
  const year = new Date().toLocaleDateString('en-CA', { timeZone: 'Europe/Istanbul' }).startsWith('2026') ? '' : '.2026'
  expect([...rows[0].querySelectorAll('td[data-l]')].map(item => item.textContent)).toEqual([`16.10${year}`, 'Durdu', '—', `16.10${year}`, '20 Fark', '4 Ret', `16.10${year}`])
  expect(rows[1].querySelector('.tw-whole')!.textContent).toMatch(/^Anahtar reddedildi, 16 Ekim.* beri aktarım yok$/)
  expect(server.read).toEqual([])
  click(rows[0].querySelector('button')!)
  await waitFor(() => document.querySelector('.tw-more dl'))
  expect(server.read).toEqual(['/platform/tenants/t1/stores/c2/today'])
  // Its questions are not read by the panel: no line for them.
  expect([...document.querySelectorAll('.tw-more dd')].map(item => [item.textContent, item.className])).toEqual([['38 yeni sipariş', ''], ['Yeni iade yok', ''], ['Gönderilen yok', ''],
    ['1.214 beden gönderildi, 20 bedende fark var', 'is-bad'], ['32 fiyat gönderildi, 4’ü reddedildi', 'is-bad'], ['35 fatura iletildi', '']])
})

it('tells the firm only after its words were shown, without a password', async () => {
  await manage(open(), 'Ada Moda')
  click(await waitFor(() => button('Firmaya Bildir')))
  expect(document.querySelector('.tw-preview')!.textContent).toBe('n11 Anahtarı Yenilenmelin11 kayıtlı anahtarınızı artık kabul etmiyor.')
  expect(document.querySelectorAll('#pt-step input')).toHaveLength(0)
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent).toEqual([{ path: '/platform/tenants/t1/notices', body: { kind: 'KEY_REJECTED', connectionId: 'c1' } }])
})

it('lets a locked owner in again with a reason, the password and a code', async () => {
  await manage(open(), 'Ada Moda')
  click((await waitFor(() => document.querySelectorAll<HTMLElement>('.tw-pick')[1])))
  click(button('Kilidi Aç')!)
  type(field('Neden'), 'Telefonla aradı'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent).toEqual([{ path: '/platform/tenants/t1/owners/u1/unlock', body: expect.objectContaining({ reason: 'Telefonla aradı', password: 'gizli', code: '123456' }) }])
})

it('shows how full the server is and stops new workspaces past a limit', async () => {
  let host = open('/admin/sunucu')
  await waitFor(() => host.querySelector('.pt-room'))
  expect([...host.querySelectorAll('.pt-room dd')].map(item => item.textContent)).toEqual(['%41,3en çok %70', 'Okunamadıen çok %70', '0,1 snen çok 5 sn'])
  expect(button('Yeni Firma')).toBeUndefined()
  cleanup()
  host = open()
  await waitFor(() => host.querySelector('.pt-cards'))
  expect(button('Yeni Firma')?.disabled).toBe(false)
  cleanup()
  server.disk = 71.5
  host = open()
  await waitFor(() => host.querySelector('.pt-full'))
  expect(host.querySelector('.pt-full')?.textContent).toContain('Sınırı aşan: Sunucu Diski %71,5.')
  expect(button('Yeni Firma')?.disabled).toBe(true)
})

it('says when the last copies went to Drive, and what is wrong with them', async () => {
  const copy = { enabled: true, connected: true, authorizationInvalid: false, lastSuccessAt: '2026-12-30T00:12:00+03:00', lastDeltaAt: '2026-12-30T09:25:00+03:00', nextRunAt: '2026-12-31T00:05:00+03:00', consecutiveFailures: 0, lastError: null }
  server.backup = copy
  const host = open('/admin/sunucu')
  await waitFor(() => host.querySelector('.pt-backups')?.textContent?.includes('30.12.2026 00:12'))
  expect(host.querySelector('.pt-backups')!.textContent).toContain('30.12.2026 09:25')
  expect(host.querySelector('.pt-backups .is-bad')).toBeNull()
  expect(host.querySelector('.pt-server a')).toBeNull()
})

describe('the tabs of Sunucu', () => {
  beforeEach(() => {
    server.backup = {
      enabled: true, ageRecipient: 'age1ql3z7hjy54pw3hyww5ayyfg7zqgvc7w3j2elw8zmrj2kg5sfn9aqmcac8p', folderMode: 'NAME', folderValue: 'Ravencia Yedek', keepDays: 14, keepMonths: 12, clientId: '1234-ornek.apps.googleusercontent.com', clientSecretSaved: true,
      redirectUri: 'https://panel.example.invalid/settings/google-drive-callback', scopes: '', connected: true, account: 'yedek@example.invalid', connectedAt: null, authorizationInvalid: false, authorizationError: null, folderId: 'f1', lastAttemptAt: null,
      lastSuccessAt: '2026-12-30T00:12:00+03:00', lastSet: null, lastSize: null, lastError: null, lastErrorAt: null, consecutiveFailures: 0, requestedAt: null, runningSince: null, nextRunAt: null, remoteCopies: 3, updatedAt: null, version: 4
    }
  })
  beforeAll(() => Promise.all(Object.values(serverParts).map(part => part.preload())))
  const openAt = async (path: InitialEntry, me: object = { hostWorkspace: true }) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    client.setQueryData(queryKeys.me(), me)
    const router = createMemoryRouter([{ path: '/admin/sunucu', element: <main><PlatformPage /></main> }], { initialEntries: [path] })
    const { host } = render(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>)
    await waitFor(() => host.querySelector('[role="tab"]'))
    return { host, address: () => router.state.location.search, back: () => act(() => router.navigate(-1)), tab: (label: string) => click([...host.querySelectorAll<HTMLElement>('[aria-label="Sunucu bölümleri"] [role="tab"]')].find(item => item.querySelector('.rv-tab-text')?.textContent === label)!) }
  }
  const selected = (host: HTMLElement) => host.querySelector('[aria-label="Sunucu bölümleri"] [aria-selected="true"] .rv-tab-text')?.textContent
  const title = (host: HTMLElement) => host.querySelector('.ss-pane .ss-head h2')?.textContent

  it.each([['', 'Durum', '.pt-room'], ['?bolum=bilinmeyen', 'Durum', '.pt-room'], ['?bolum=kuyruk', 'Kuyruk ve Kota', '.queue-here'], ['?bolum=yedek', 'Yedek', '.ss-pane .ss-head'], ['?bolum=alarm', 'Alarm E-postası', '.ss-pane input[type="email"]']])(
    'the address %s opens %s', async (search, label, part) => {
      const { host } = await openAt(`/admin/sunucu${search}`)
      await waitFor(() => host.querySelector(part))
      expect(selected(host)).toBe(label)
      expect([...host.querySelectorAll('[aria-label="Sunucu bölümleri"] .rv-tab-text')].map(item => item.textContent)).toEqual(['Durum', 'Kuyruk ve Kota', 'Yedek', 'Alarm E-postası'])
    })

  it('keeps the page’s other parameters and goes back with the browser', async () => {
    const { host, address, back, tab } = await openAt('/admin/sunucu?x=1')
    tab('Yedek')
    await waitFor(() => title(host)?.includes('Google Drive Yedeği'))
    expect(address()).toBe('?x=1&bolum=yedek')
    tab('Durum')
    await waitFor(() => address() === '?x=1')
    await back()
    expect(selected(host)).toBe('Yedek')
  })

  it('asks before another tab drops an unsaved edit', async () => {
    const { host, address, tab } = await openAt('/admin/sunucu?bolum=alarm')
    type(await waitFor(() => host.querySelector<HTMLInputElement>('input[type="email"]')), 'yeni@example.invalid')
    tab('Yedek')
    const leave = await waitFor(() => button('Değişiklikleri Bırak'))
    expect(address()).toBe('?bolum=alarm')
    click(leave)
    await waitFor(() => address() === '?bolum=yedek')
  })

  it('shows another firm’s session where these open, never that firm’s own settings', async () => {
    const { host, tab } = await openAt('/admin/sunucu?bolum=alarm', { hostWorkspace: false })
    for (const label of ['Alarm E-postası', 'Yedek', 'Kuyruk ve Kota']) {
      tab(label)
      expect(host.querySelector('.ss-callout[role="alert"]')?.textContent).toContain('kurulumun kendi çalışma alanında açılır')
      expect(host.querySelector('.ss-pane, .queue-here')).toBeNull()
    }
    // Durum says how full the server is, and asks nothing the server refuses there.
    tab('Durum')
    expect(host.querySelector('.pt-room')).not.toBeNull()
    expect(host.textContent).not.toContain('Yedekler')
  })

  it('says Google’s answer once, not again with the browser’s back', async () => {
    const { host, back, tab } = await openAt({ pathname: '/admin/sunucu', search: '?bolum=yedek', state: { offsiteNotice: { kind: 'success', message: 'Google Drive bağlandı.' } } })
    const told = () => document.body.textContent?.includes('Google Drive Bağlandı')
    await waitFor(() => title(host)?.includes('Google Drive Yedeği'))
    await waitFor(told)
    tab('Durum')
    await waitFor(() => selected(host) === 'Durum')
    await back()
    await waitFor(() => title(host)?.includes('Google Drive Yedeği'))
    expect(told()).toBe(false)
  })

  it('leads an administrator without an authenticator to set it up, whatever the tab', async () => {
    server.refusal = 'MFA_ENROLLMENT_REQUIRED'
    const host = open('/admin/sunucu?bolum=yedek')
    const link = await waitFor(() => host.querySelector('.ss-callout a'))
    expect(link.getAttribute('href')).toBe('/settings?tab=auth')
    expect(host.querySelector('[role="tab"]')).toBeNull()
  })
})

it('opens the firm a notice leads to', async () => {
  open('/admin?firma=t1')
  expect((await waitFor(() => document.querySelector('.pt-parts'))).textContent).toContain('N11')
})

it('closes a workspace only with a reason, the password and a code, and asks for a fresh code after a refusal', async () => {
  const host = open()
  await manage(host, 'Ada Moda')
  click(await waitFor(() => button('Çalışma Alanını Kapat')))
  type(field('Neden'), 'Ödeme yok'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  server.answer = new ApiRequestError('Kod kabul edilmedi.', 401, 'SECOND_FACTOR_FAILED')
  send('#pt-step')
  await waitFor(() => document.querySelector('[role="alert"]')?.textContent?.includes('Kod kabul edilmedi.'))
  expect(field('Doğrulama Kodu').value).toBe('')
  server.answer = null
  type(field('Doğrulama Kodu'), '654321')
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent.map(item => item.path)).toEqual(['/platform/tenants/t1/close', '/platform/tenants/t1/close'])
  expect(server.sent[1].body).toMatchObject({ reason: 'Ödeme yok', password: 'gizli', code: '654321' })
})

it('deletes a closed workspace for good only with its name typed, and lets it be taken back while it waits', async () => {
  server.state = 'CLOSED'; server.deletionEnabled = false
  await manage(open(), 'Ada Moda')
  await waitFor(() => button('Aktif Et'))
  // Off: the archive is there, the deletion is not.
  expect(button('Kalıcı Olarak Sil')).toBeUndefined()
  expect((await waitFor(() => document.querySelector('a[download]'))).getAttribute('href')).toBe('/api/v1/platform/tenants/t1/export')
  cleanup()
  server.deletionEnabled = true
  await manage(open(), 'Ada Moda')
  click(await waitFor(() => button('Kalıcı Olarak Sil')))
  type(field('Neden'), 'Ayrıldı'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456'); type(field('Onay için'), 'Ada')
  expect(button('Kalıcı Olarak Sil')?.disabled).toBe(true)
  type(field('Onay için'), 'Ada Moda ')
  expect(button('Kalıcı Olarak Sil')?.disabled).toBe(false)
  server.state = 'DELETION_WAITS'
  send('#pt-step')
  click(await waitFor(() => button('Silmekten Vazgeç')))
  type(field('Neden'), 'Kalıyor'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '654321')
  send('#pt-step')
  await waitFor(() => server.sent.length === 2)
  expect(server.sent).toMatchObject([{ path: '/platform/tenants/t1/deletion', body: { name: 'Ada Moda', reason: 'Ayrıldı', code: '123456' } }, { path: '/platform/tenants/t1/deletion/cancel', body: { reason: 'Kalıyor' } }])
  cleanup()
  server.state = 'DELETED'
  await manage(open(), 'Ada Moda')
  expect((await waitFor(() => document.querySelector('.pt-parts'))).querySelectorAll('.pt-part')).toHaveLength(1)
  expect([button('Aktif Et'), button('Kalıcı Olarak Sil'), button('Çalışma Alanını Kapat')]).toEqual([undefined, undefined, undefined])
})

it('offers neither closing nor a password reset for the workspace of the administrator', async () => {
  const host = open()
  await manage(host, 'Biz')
  await waitFor(() => document.querySelector('.pt-parts'))
  expect([button('Çalışma Alanını Kapat'), button('Parolasını Sıfırla'), button('İki Adımlı Doğrulamayı Sıfırla')]).toEqual([undefined, undefined, undefined])
})

it('says of his own workspace that he solves it and opens the page of his own panel', async () => {
  server.ownProblems = [problem('PRICE_REJECTED', 'FIRM', { ...hepsiburada, count: 4, href: '/jobs?sekme=loglar&kayit=gonderimler&ret=PRICE_REJECTED&magaza=c2' }), problem('INVOICE_PROBLEM', 'FIRM', { ...n11, count: 2, code: 'INVOICES_TO_CORRECT', href: '/invoices?tab=REVIEW&platforms=N11' })]
  await manage(open(), 'Biz')
  const detail = await waitFor(() => document.querySelector('.tw-detail'))
  expect(document.querySelector('.tw-head')?.textContent).toContain('Sen çözersin.')
  expect([...document.querySelectorAll('.tw-pick .pt-sub')].map(item => item.textContent)).toEqual(['Sen Çözersin', 'Sen Çözersin'])
  expect(detail.textContent).toContain('Loglar sekmesi, Pazaryeri Gönderimleri')
  expect(detail.querySelector('a')?.getAttribute('href')).toBe('/jobs?sekme=loglar&kayit=gonderimler&ret=PRICE_REJECTED&magaza=c2')
  click(document.querySelectorAll<HTMLElement>('.tw-pick')[1])
  expect(document.querySelector('.tw-detail a')?.getAttribute('href')).toBe('/invoices?tab=REVIEW&platforms=N11')
  expect(document.querySelector('.tw-detail')?.textContent).toContain('2 Fatura Düzeltme Bekliyor')
})

it('corrects the name of a workspace with a reason, the password and a code, and only to another name', async () => {
  await manage(open(), 'Ada Moda')
  click(await waitFor(() => button('Adını Değiştir')))
  expect([field('Yeni Ad').value, button('Adı Kaydet')?.disabled]).toEqual(['Ada Moda', true])
  type(field('Yeni Ad'), ' '); expect(button('Adı Kaydet')?.disabled).toBe(true)
  type(field('Yeni Ad'), ' Ada Tekstil '); type(field('Neden'), 'Yazım hatası'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent).toMatchObject([{ path: '/platform/tenants/t1/name', version: '"v5"', body: { displayName: 'Ada Tekstil', reason: 'Yazım hatası', password: 'gizli', code: '123456' } }])
  cleanup()
  server.state = 'DELETION_WAITS'
  await manage(open(), 'Ada Moda')
  await waitFor(() => button('Silmekten Vazgeç'))
  expect(button('Adını Değiştir')).toBeUndefined()
})

it('reads the workspace again when somebody changed it meanwhile, and writes the next try over what it reads', async () => {
  await manage(open(), 'Ada Moda')
  click(await waitFor(() => button('Adını Değiştir')))
  type(field('Yeni Ad'), 'Ada Tekstil'); type(field('Neden'), 'Yazım hatası'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  Object.assign(server, { answer: new ApiRequestError('Çalışma alanı bu sırada değişti.', 412, 'PLATFORM_TENANT_STALE'), name: 'Ada Giyim', version: 6 })
  send('#pt-step')
  await waitFor(() => document.querySelector('#pt-step')?.textContent?.includes('bu sırada değişti') && document.querySelector('[role="dialog"]')?.textContent?.includes('Ada Giyim'))
  // What was typed stays; the code was used up.
  expect([field('Yeni Ad').value, field('Doğrulama Kodu').value]).toEqual(['Ada Tekstil', ''])
  server.answer = null
  type(field('Doğrulama Kodu'), '654321')
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent.map(item => item.version)).toEqual(['"v5"', '"v6"'])
})

it('takes a lost authenticator off its owner with a reason, the password and a code, and only where one is on', async () => {
  const host = open()
  await manage(host, 'Ada Moda')
  click(await waitFor(() => button('İki Adımlı Doğrulamayı Sıfırla')))
  expect(document.querySelector('#pt-step')?.textContent).toContain('yalnız parolayla girilir')
  type(field('Neden'), 'Telefonu kayboldu'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  send('#pt-step')
  await waitFor(() => !document.querySelector('#pt-step'))
  expect(server.sent).toEqual([{ path: '/platform/tenants/t1/owners/u1/mfa-reset', body: expect.objectContaining({ reason: 'Telefonu kayboldu', password: 'gizli', code: '123456' }) }])
  cleanup()
  server.ownerMfa = false
  await manage(open(), 'Ada Moda')
  await waitFor(() => button('Parolasını Sıfırla'))
  expect(button('İki Adımlı Doğrulamayı Sıfırla')).toBeUndefined()
})

it('opens a workspace with a short name made from the company, and shows the owner password once', async () => {
  const host = open()
  click(await waitFor(() => byText(host, 'button', 'Yeni Firma')))
  type(field('Firma Adı'), 'Çınar Örme')
  expect(field('Kısa Ad').value).toBe('cinar-orme')
  type(field('Sahibinin Adı'), 'Ali Çınar'); type(field('Sahibinin E-postası'), 'ali@example.invalid'); type(field('Neden'), 'Anlaşma'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  server.answer = { tenantId: 't9', temporaryPassword: 'Tek-Seferlik#1', invited: false }
  send('#pt-new')
  await waitFor(() => document.body.textContent?.includes('Tek-Seferlik#1'))
  expect(server.sent).toEqual([{ path: '/platform/tenants', body: expect.objectContaining({ displayName: 'Çınar Örme', shortName: 'cinar-orme', ownerEmail: 'ali@example.invalid' }) }])
})

it('tells the code of an owner invitation once it is sent and in the workspace\'s window', async () => {
  const host = open()
  await manage(host, 'Ada Moda')
  await waitFor(() => document.querySelector('.pt-parts')?.textContent?.includes('Davet Kodu: K7MP-3XQA'))
  cleanup()
  const again = open()
  click(await waitFor(() => byText(again, 'button', 'Yeni Firma')))
  type(field('Firma Adı'), 'Çınar Örme'); type(field('Sahibinin Adı'), 'Ali Çınar'); type(field('Sahibinin E-postası'), 'ali@example.invalid'); type(field('Neden'), 'Anlaşma'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  server.answer = { tenantId: 't9', temporaryPassword: null, invited: true, invitationCode: 'QRST-2345' }
  send('#pt-new')
  await waitFor(() => document.body.textContent?.includes('Davet kodu QRST-2345: kodu kişiye siz iletin.'))
})

it('keeps Yeni Firma off until the installation opens it, and asks for the authenticator when it is off', async () => {
  server.openingEnabled = false
  const off = open()
  expect(await waitFor(() => byText<HTMLButtonElement>(off, 'button', 'Yeni Firma'))).toHaveProperty('disabled', true)
  cleanup()
  server.refusal = 'MFA_ENROLLMENT_REQUIRED'
  const host = open()
  await waitFor(() => host.textContent?.includes('Admin Paneli iki adımlı doğrulama ister.'))
  expect(host.querySelector('a')?.getAttribute('href')).toBe('/settings?tab=auth')
})

it('makes short names the server takes', () => {
  expect(shortNameFrom('  İpek & Işık Tekstil A.Ş. ')).toBe('ipek-isik-tekstil-a-s')
  expect(isShortName(shortNameFrom(`${'a'.repeat(39)} b`))).toBe(true)
  expect(['ab', '-abc', 'a--b', 'Abc'].map(isShortName)).toEqual([false, false, false, false])
})

it('saves a package over the version it read, and says what a changed read pace costs', async () => {
  const host = open('/admin/paketler')
  click(await waitFor(() => host.querySelector('[aria-label="Küçük paketini düzenle"]')))
  type(field('Ürün'), '1500')
  click(document.querySelector<HTMLElement>('[aria-label="Trendyol, Yeni Siparişler: 2 dk"]')!)
  click(await waitFor(() => [...document.querySelectorAll<HTMLElement>('[role="option"]')].find(item => item.textContent === '1 dk')))
  expect(document.querySelector('.pt-cost')!.textContent).toContain('2 dk yerine 1 dk. Mağaza başına dakikada yaklaşık 4 istek; pazaryerinin sınırı 30.')
  send('#pt-package')
  await waitFor(() => server.sent.length > 0)
  expect(server.sent[0]).toMatchObject({ path: '/platform/packages/p1', version: '"v3"', body: { name: 'Küçük', limits: { products: 1500, stores: 2 }, fullStockFrequency: 'DAILY', cadences: [{ platformCode: 'TRENDYOL', seconds: 60 }, { platformCode: 'PTTAVM', seconds: 120 }] } })
})

it('sets the slower reads in the package window only, and writes days and half hours', async () => {
  const host = open('/admin/paketler')
  await waitFor(() => host.querySelector('[aria-label="Küçük paketini düzenle"]'))
  expect(host.textContent).not.toContain('Hakediş ve Masraf')
  click(host.querySelector<HTMLElement>('[aria-label="Küçük paketini düzenle"]')!)
  expect((await waitFor(() => document.querySelector('.pt-cadences'))).textContent).toContain('Yedek Kontroller ve Listeler')
  expect([60, 1500, 2700, 3600, 5400, 43_200, 86_400, 259_200].map(secondsText)).toEqual(['1 dk', '25 dk', '45 dk', '1 saat', '1,5 saat', '12 saat', '1 gün', '3 gün'])
  expect(cadenceLabel('FINANCE')).toBe('Hakediş ve Masraf')
})

it('gives a workspace another package and keeps an emptied limit the package’s; the installation’s own has none', async () => {
  const host = open()
  await manage(host, 'Biz')
  expect((await waitFor(() => document.querySelector('.pt-parts'))).textContent).not.toContain('Paketi Değiştir')
  click(button('Tamam')!)
  await manage(host, 'Ada Moda')
  const uses = await waitFor(() => document.querySelector('.pt-uses'))
  expect(uses.textContent).toBe('Mağaza2/ 2Ürün40/ 1.000Kullanıcı1/ 3Dosya Alanı1,5/ 5 GB')
  // Two of two stores: the limit is reached.
  expect(uses.querySelectorAll('.is-full')).toHaveLength(1)
  click(button('Paketi Değiştir')!)
  await waitFor(() => document.querySelector('#pt-tenant-package .pt-limits'))
  type(field('Kullanıcı'), ''); type(field('Ürün'), '2500'); type(field('Parolanız'), 'gizli'); type(field('Doğrulama Kodu'), '123456')
  send('#pt-tenant-package')
  await waitFor(() => server.sent.length > 0)
  expect(server.sent[0]).toMatchObject({ path: '/platform/tenants/t1/package', version: '"v7"', body: { packageId: 'p1', own: { products: 2500, users: null }, password: 'gizli' } })
})

it('writes the contact everybody sees, the first time without a version and later over the one it read', async () => {
  let host = open()
  await waitFor(() => host.querySelector('.ss-auth-copy')?.textContent?.startsWith('Yazılmadı.'))
  click(await waitFor(() => host.querySelector('[aria-label="İletişim bilgisini düzenle"]:not(:disabled)')))
  expect((await waitFor(() => document.querySelector('#pt-contact'))).textContent).toContain('Giriş ekranında herkese görünür.')
  type(field('Telefon ya da E-posta'), ' destek@example.invalid ')
  send('#pt-contact')
  await waitFor(() => server.sent.length > 0)
  expect(server.sent[0]).toEqual({ path: '/platform/contact', version: null, body: { text: 'destek@example.invalid' } })
  cleanup()
  Object.assign(server, { contact: { text: 'destek@example.invalid', version: 4 }, sent: [] })
  host = open()
  await waitFor(() => host.querySelector('.ss-auth-copy')?.textContent === 'destek@example.invalid')
  click(await waitFor(() => host.querySelector('[aria-label="İletişim bilgisini düzenle"]:not(:disabled)')))
  await waitFor(() => document.querySelector('#pt-contact'))
  type(field('Telefon ya da E-posta'), '')
  send('#pt-contact')
  await waitFor(() => server.sent.length > 0)
  expect(server.sent[0]).toEqual({ path: '/platform/contact', version: '"v4"', body: { text: '' } })
})

it('opens a firm\'s panel with the code alone, never his own or a closed one', async () => {
  let host = open()
  await manage(host, 'Biz')
  await waitFor(() => button('Adını Değiştir'))
  expect(button('Paneline Gir')).toBeUndefined()
  cleanup()
  server.state = 'CLOSED'
  host = open()
  await manage(host, 'Ada Moda')
  await waitFor(() => button('Aktif Et'))
  expect(button('Paneline Gir')).toBeUndefined()
  cleanup()
  // The installation's own switch: while it is off the way in is not there at all.
  Object.assign(server, { state: 'ACTIVE', supportEnabled: false })
  host = open()
  await manage(host, 'Ada Moda')
  await waitFor(() => button('Adını Değiştir'))
  expect(button('Paneline Gir')).toBeUndefined()
  cleanup()
  server.supportEnabled = true
  host = open()
  await manage(host, 'Ada Moda')
  await waitFor(() => document.querySelector('.tw-pick'))
  // Beside the problems, his way in first and the name last.
  expect([...document.querySelectorAll('.tw-head button')].map(item => item.textContent)).toEqual(['Paneline Gir', 'Adını Değiştir'])
  click(await waitFor(() => button('Paneline Gir')))
  expect(document.querySelector('#pt-step')?.textContent).toContain('hiçbir şeyi değiştiremezsiniz')
  expect(document.querySelector('#pt-step')?.textContent).not.toMatch(/Neden|bildirim|Parola/)
  // The code alone: no password is asked or sent.
  expect(document.querySelectorAll('#pt-step input')).toHaveLength(1)
  expect(document.activeElement).toBe(field('Doğrulama Kodu'))
  type(field('Doğrulama Kodu'), '123456')
  server.answer = new ApiRequestError('Doğrulama kodu kabul edilmedi.', 401, 'SECOND_FACTOR_FAILED')
  send('#pt-step')
  await waitFor(() => document.querySelector('#pt-step')?.textContent?.includes('Doğrulama kodu kabul edilmedi.'))
  expect(openFirmPanel).not.toHaveBeenCalled()
  server.answer = null
  type(field('Doğrulama Kodu'), '654321')
  send('#pt-step')
  await waitFor(() => vi.mocked(openFirmPanel).mock.calls.length > 0)
  expect(server.sent.at(-1)?.path).toBe('/platform/tenants/t1/support-session')
  expect(server.sent.at(-1)?.body).toEqual({ code: '654321' })
})
