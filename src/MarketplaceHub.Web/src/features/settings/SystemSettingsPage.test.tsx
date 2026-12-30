import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ApiAnswer } from '../../shared/api/api-answer'

const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body?: string; headers?: Record<string, string> }>, failShippingSave: null as string | null, alertVersion: 2, aiForbidden: false, resetForbidden: false, resetRunning: false, aiVersion: 1, uploadedFile: null as string | null, refuseCodeOnce: null as string | null, unreadableReset: null as string | null, unansweredStart: null as string | null }))

const offsiteView = vi.hoisted(() => ({
  enabled: true, ageRecipient: 'age1ql3z7hjy54pw3hyww5ayyfg7zqgvc7w3j2elw8zmrj2kg5sfn9aqmcac8p', folderMode: 'NAME', folderValue: 'Ravencia Yedek', keepDays: 14, keepMonths: 12,
  clientId: '123456789-abcdefghijklmnop.apps.googleusercontent.com', clientSecretSaved: true, redirectUri: 'https://panel.example.invalid/settings/google-drive-callback',
  scopes: 'openid email https://www.googleapis.com/auth/drive.file', connected: true, account: 'owner@gmail.com', connectedAt: '2026-11-13T09:00:00Z', authorizationInvalid: false,
  authorizationError: null, folderId: 'folder-1234567890', lastAttemptAt: '2026-11-13T09:30:00Z', lastSuccessAt: '2026-11-13T09:31:00Z', lastSet: '20261113T085901Z', lastSize: 157286400,
  lastError: null, lastErrorAt: null, consecutiveFailures: 0, requestedAt: null, runningSince: null, nextRunAt: '2026-11-13T21:00:00Z', remoteCopies: 3, updatedAt: '2026-11-13T08:00:00Z', version: 4
}))

vi.mock('../../shared/api', async importOriginal => {
  const actual = await importOriginal<typeof import('../../shared/api')>()
  const { testConnection } = await import('../../test/connection')
  const respond = async (requestedPath: string, init?: RequestInit) => {
    // Security calls go through hubApi under /auth; the fixture answers them by their auth path.
    const path = requestedPath.replace(/^\/auth(?=\/)/, '')
    const method = init?.method ?? 'GET'
    const body = typeof init?.body === 'string' ? init.body : undefined
    apiState.calls.push({ path, method, body, headers: Object.fromEntries(new Headers(init?.headers).entries()) })
    if (path === '/security-status') return { totpState: 'DISABLED', recoveryCodesRemaining: 0, mfaRequired: false }
    if (path === '/sessions') return [
      { id: 's1', state: 'ACTIVE', current: true, issuedAt: '2026-10-16T08:00:00Z', lastSeenAt: '2026-10-16T18:42:00Z', expiresAt: '2026-10-23T18:42:00Z' },
      { id: 's2', state: 'ACTIVE', current: false, issuedAt: '2026-10-15T08:00:00Z', lastSeenAt: '2026-10-16T17:05:00Z', expiresAt: '2026-10-23T09:12:00Z' },
      { id: 's3', state: 'REVOKED', current: false, issuedAt: '2026-10-10T08:00:00Z', lastSeenAt: '2026-10-12T09:31:00Z', expiresAt: '2026-10-19T09:31:00Z' }
    ]
    if (path === '/sessions/revoke-others') return undefined
    if (path === '/settings/shipping-label' && method === 'PUT' && apiState.failShippingSave) throw new Error(apiState.failShippingSave)
    if (path === '/mfa/setup') return { otpauthUri: 'otpauth://totp/MarketplaceHub:a?secret=JBSWY3DPEHPK3PXPJBSW&issuer=MarketplaceHub', secret: 'JBSW Y3DP EHPK 3PXP JBSW', qrSvg: '<svg xmlns="http://www.w3.org/2000/svg"/>', expiresAt: '2026-10-20T10:00:00Z' }
    if (path === '/mfa/confirm') return { recoveryCodes: ['ABCD-EFGH-JKMN', 'PQRS-TVWX-YZ01'] }
    if (path === '/settings/shipping-label') return { settings: method === 'PUT' ? JSON.parse(body ?? 'null') : null, version: method === 'PUT' ? 4 : 3 }
    if (path === '/settings/appearance') return { settings: null, version: 0 }
    if (path === '/settings/offsite-backup' && method === 'PUT') {
      const sent = JSON.parse(body ?? '{}') as Record<string, unknown>
      return { ...offsiteView, ...sent, clientSecret: undefined, password: undefined, version: offsiteView.version + 1 }
    }
    if (path === '/settings/offsite-backup') return offsiteView
    if (path === '/settings/offsite-backup/run') return { requested: true }
    if (path === '/settings/offsite-backup/google/authorize') return { url: 'https://accounts.example.invalid/consent' }
    if (path === '/settings/alert-email' && method === 'PUT') {
      const saved = JSON.parse(body ?? '{}') as { senderAddress: string; recipients: string[] }
      return { senderAddress: saved.senderAddress, recipients: saved.recipients, appPasswordSaved: true, updatedAt: '2026-11-03T20:00:00Z', version: ++apiState.alertVersion }
    }
    if (path === '/settings/alert-email') return { senderAddress: 'ornek.alarm@gmail.com', recipients: ['owner@example.com'], appPasswordSaved: true, updatedAt: '2026-11-03T19:00:00Z', version: 2 }
    if (path === '/settings/alert-email/test') return { sent: true, recipients: ['owner@example.com'] }
    if (path.startsWith('/settings/ai') && apiState.aiForbidden) throw new actual.ApiRequestError('Bu işlem için yeterli yetkiniz yok.', 403, 'PERMISSION_DENIED')
    if (path === '/settings/ai' && method === 'PUT') return { apiKeySaved: true, defaultModel: JSON.parse(body ?? '{}').defaultModel, updatedAt: '2026-11-06T20:00:00Z', version: ++apiState.aiVersion, skills: [] }
    if (path === '/settings/ai') return { apiKeySaved: true, defaultModel: 'claude-sonnet-5-5', updatedAt: '2026-11-06T19:00:00Z', version: apiState.aiVersion, skills: [{ key: 'beden-tablosu', title: 'Beden Tablosu', description: 'Ölçülerden beden tablosu görseli çizer.', bundleHash: 'h2', uploaded: { skillId: 'skill_01', version: '3', uploadedAt: '2026-11-06T18:00:00Z', bundleHash: 'h1' }, upToDate: false }] }
    if (path === '/settings/ai/usage?limit=50') return { items: [{ id: 'u1', createdAt: '2026-11-06T19:30:00Z', feature: 'size-chart', featureLabel: 'Beden Tablosu', userName: 'Emre', subjectLabel: 'RYP007', model: 'claude-sonnet-5-5', inputTokens: 1200, outputTokens: 800, costUsd: 0.0104, status: 'SUCCEEDED', error: null, durationMs: 42000 }] }
    if (path === '/settings/ai/skills/beden-tablosu/upload') {
      const file = init?.body instanceof FormData ? init.body.get('file') : null
      apiState.uploadedFile = file instanceof File ? file.name : null
      return { apiKeySaved: true, defaultModel: 'claude-sonnet-5-5', updatedAt: '2026-11-07T19:40:00Z', version: ++apiState.aiVersion, skills: [{ key: 'beden-tablosu', title: 'Beden Tablosu', description: 'x', bundleHash: 'h2', uploaded: { skillId: 'skill_02', version: 'skver_9', uploadedAt: '2026-11-07T19:40:00Z', bundleHash: 'f1', source: 'FILE', fileName: apiState.uploadedFile }, upToDate: true }] }
    }
    if (path === '/settings/ai/test') return { ok: true, model: 'claude-sonnet-5-5', message: 'Bağlantı çalışıyor.' }
    if ((path === '/settings/factory-reset' || /^\/connections\/[^/]+\/full-reset$/.test(path)) && apiState.resetForbidden) throw new actual.ApiRequestError('Bu işlem için yeterli yetkiniz yok.', 403, 'PERMISSION_DENIED')
    // A used authenticator code is refused once on this path (the server accepts a code a single time).
    if (method === 'POST' && path === apiState.refuseCodeOnce) { apiState.refuseCodeOnce = null; throw new actual.ApiRequestError('İkinci doğrulama kodu kabul edilmedi.', 401, 'SECOND_FACTOR_FAILED') }
    if (path === '/settings/factory-reset' && method === 'POST' && apiState.resetRunning) throw new actual.ApiRequestError('server text', 409, 'PANEL_RESET_ALREADY_RUNNING')
    if (path === '/settings/factory-reset') return {
      groups: [
        { key: 'INVOICES', label: 'Faturalar ve Belgeleri', description: 'Faturalar.', section: 'Satış ve Faturalar', requires: [], count: 4 },
        { key: 'ORDERS', label: 'Siparişler, Paketler ve İadeler', description: 'Siparişler.', section: 'Satış ve Faturalar', requires: ['INVOICES'], count: 6 },
        { key: 'STOCK', label: 'Stok ve Fiyatlar', description: 'Stok.', section: 'Katalog', requires: [], count: 10 },
        { key: 'PRODUCTS', label: 'Ürünler', description: 'Ürünler.', section: 'Katalog', requires: ['STOCK'], count: 944 },
        { key: 'BRANDS', label: 'Marka Listesi', description: 'Markalar.', section: 'Katalog', requires: [], count: 3 }
      ],
      total: 967, steps: ['Süren işlerin bitmesi bekleniyor', 'Tamamlandı'], kept: ['Hesap'], confirmationWord: 'PANELİ SIFIRLA', partialConfirmationWord: 'Verileri sil',
      job: method === 'POST' ? { jobId: 'pj', status: 'PENDING', full: false, categories: JSON.parse(body ?? '{}').categories ?? [], steps: ['Süren işlerin bitmesi bekleniyor', 'Tamamlandı'], step: 0, progressLabel: null, progressPercent: 0, error: null, createdAt: '2026-11-12T10:00:00Z', completedAt: null } : null
    }
    if (path === '/connections') return { items: [
      testConnection({ id: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', version: 5 }),
      testConnection({ id: 'c-n11', platformCode: 'N11', displayName: 'N11', version: 2 }),
      testConnection({ id: 'c-ef', platformCode: 'TRENDYOL_EFATURAM', displayName: 'Trendyol E-Faturam' }),
      testConnection({ id: 'c-off', platformCode: 'PAZARAMA', displayName: 'Pazarama', status: 'DISABLED' })
    ], nextCursor: null, hasMore: false, totalCount: null, supportedFilters: null } satisfies ApiAnswer<'getConnections'>
    const fullReset = path.match(/^\/connections\/([^/]+)\/full-reset$/)
    if (fullReset) {
      if (method === 'POST' && fullReset[1] === apiState.unansweredStart) throw new TypeError('Failed to fetch')
      // The reset starts and keeps running, and the read that follows it fails.
      if (fullReset[1] === apiState.unreadableReset && apiState.calls.some(call => call.method === 'POST' && call.path === path)) {
        if (method === 'GET') throw new actual.ApiRequestError('Sunucuya ulaşılamadı.', 503, 'UNAVAILABLE')
        return { items: [], keptProducts: 0, job: { jobId: 'job-' + fullReset[1], status: 'PENDING', progressLabel: null, progressPercent: null, createdAt: '2026-11-12T10:00:00Z' } }
      }
      const counts = fullReset[1] === 'c-ty' ? [{ scope: 'ORDERS', count: 100 }, { scope: 'PRODUCT_LINKS', count: 50 }, { scope: 'FINANCE', count: 20 }] : [{ scope: 'ORDERS', count: 7 }]
      return { items: counts, keptProducts: 0, job: method === 'POST' ? { jobId: 'job-' + fullReset[1], status: 'SUCCEEDED', progressLabel: null, progressPercent: 100, createdAt: '2026-11-12T10:00:00Z' } : null }
    }
    throw new Error(`Test API fixture does not handle ${method} ${path}`)
  }
  return { ...actual, api: vi.fn(respond), hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async (path: string) => respond(path)) }
})

vi.mock('./offsite-backup-crypto', async importOriginal => ({
  ...(await importOriginal<typeof import('./offsite-backup-crypto')>()),
  generateBackupKeyPair: vi.fn(async () => ({ identity: 'AGE-SECRET-KEY-TEST', recipient: 'age1newkeyfortestsnewkeyfortestsnewkeyfortestsnewkeyfortestsnewkeyabc', file: 'private-key-file' })),
  downloadText: vi.fn()
}))

import { hubApi, hubPoll } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { downloadText, generateBackupKeyPair } from './offsite-backup-crypto'
import { OffsiteBackupSection } from './sections/OffsiteBackupSection'
import { SystemSettingsPage } from './SystemSettingsPage'
import { shippingLabelTemplatesQueryKey } from '../shipping'
import { busyExcept, settleWhileBusy, waitFor } from '../../test/render'

let container: HTMLDivElement
let root: Root

function button(label: string) {
  const found = Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent?.trim().startsWith(label))
  if (!found) throw new Error(`Could not find button starting with “${label}”`)
  return found
}

function click(element: HTMLElement) {
  act(() => { element.click() })
}

function input(element: HTMLInputElement, value: string) {
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(element, value)
    element.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

let client: QueryClient
// The fixture leaves the account's label templates unanswered, so that read retries on its own back-off (seconds):
// the settle waits for every other request instead.
async function settle() {
  await settleWhileBusy(busyExcept(client, { queries: [{ queryKey: shippingLabelTemplatesQueryKey }] }), 1, 15)
}

async function renderPage(path = '/settings', role?: string, hostWorkspace?: boolean, page = <SystemSettingsPage />) {
  client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  if (role) client.setQueryData(['me'], { id: 'u1', email: 'a@example.test', displayName: 'A', role, state: 'ACTIVE', tenantId: 't1', hostWorkspace })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[path]}>{page}</MemoryRouter></QueryClientProvider>) })
  await settle()
}

// The backup stands on Admin Paneli › Sunucu › Yedek, whose own test is PlatformPage.test.tsx; a change there asks for the password and the code.
const renderBackup = () => renderPage('/admin/sunucu?bolum=yedek', 'OWNER', true, <OffsiteBackupSection />)
function confirmBackup(form: HTMLFormElement) {
  input(form.querySelector<HTMLInputElement>('input[type="password"]')!, 'my-password')
  input(form.querySelector<HTMLInputElement>('input[autocomplete="one-time-code"]')!, '123456')
}

const paneTitle = () => container.querySelector('.ss-head h2')?.textContent

beforeEach(() => {
  apiState.calls = []
  apiState.failShippingSave = null
  apiState.alertVersion = 2
  apiState.aiForbidden = false
  apiState.resetForbidden = false
  apiState.resetRunning = false
  apiState.refuseCodeOnce = null
  Object.assign(apiState, { unreadableReset: null, unansweredStart: null })
  apiState.aiVersion = 1
  localStorage.clear()
  container = document.createElement('div')
  document.body.appendChild(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

describe('SystemSettingsPage', () => {
  it('keeps the picked dark theme highlighted when the theme event arrives late from a View Transition', async () => {
    const pending: Array<() => Promise<void> | void> = []
    const doc = document as unknown as { startViewTransition?: (callback: () => Promise<void> | void) => unknown }
    const original = doc.startViewTransition
    doc.startViewTransition = callback => { pending.push(callback); return {} }
    // The test setup asks for reduced motion, which switches at once; the transition path needs motion allowed.
    const motion = vi.spyOn(window, 'matchMedia').mockImplementation(query => ({ matches: false, media: query, onchange: null, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false }))
    try {
      await renderPage('/settings?tab=themes')
      const highlighted = () => container.querySelector('.ss-th.is-on b')?.textContent
      click(button('Ravencia — Grafit'))
      expect(highlighted()).toBe('Ravencia — Grafit')
      await act(async () => { for (const run of pending.splice(0)) await run() })
      expect(highlighted()).toBe('Ravencia — Grafit')
    } finally {
      doc.startViewTransition = original
      motion.mockRestore()
    }
  })

  it('opens without crashing when the browser blocks local storage', async () => {
    const getItem = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new DOMException('blocked', 'SecurityError') })
    const setItem = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('blocked', 'SecurityError') })
    try {
      await renderPage('/settings?tab=themes')
      click(button('Ravencia — Grafit'))
      expect(container.querySelector('.ss-th.is-on b')?.textContent).toBe('Ravencia — Grafit')
    } finally {
      getItem.mockRestore()
      setItem.mockRestore()
    }
  })

  it('opens on the Authenticator section with the group tabs on top and the sections of the group below', async () => {
    await renderPage()
    expect(paneTitle()).toBe('Authenticator')
    const groups = Array.from(container.querySelectorAll('.ss-gtabs > button')).map(item => item.textContent)
    expect(groups).toEqual(['Güvenlik ve Oturumlar', 'Kullanıcılar', 'Veri', 'Yapay Zekâ', 'Kargo Ayarları', 'Görünüm'])
    expect(container.querySelector('.ss-gtabs > button.is-on')?.textContent).toBe('Güvenlik ve Oturumlar')
    expect(Array.from(container.querySelectorAll('.ss-seg > button')).map(item => item.textContent)).toEqual(['Authenticator', 'Parola', 'Oturumlar3', 'Telefon BildirimleriTelefon'])
    expect(button('Authenticator’ı Etkinleştir')).toBeTruthy()
  })

  it('offers every role, also a read-only one, to change the own password', async () => {
    await renderPage('/settings?tab=password', 'READONLY')
    expect(paneTitle()).toBe('Parola')
    click(button('Parolayı Değiştir'))
    expect(document.querySelector('.ss-modal h2')?.textContent).toBe('Parolayı Değiştir')
    expect(document.querySelector<HTMLInputElement>('.ss-modal input[name="username"]')?.value).toBe('a@example.test')
  })

  it('sets up the authenticator with the password in the setup call, shows the base32 key and keeps the codes open on Escape (W31)', async () => {
    await renderPage()
    click(button('Authenticator’ı Etkinleştir'))
    input(await waitFor(() => document.querySelector<HTMLInputElement>('#ss-mfa-form input[name="password"]')), 'gizli-parola')
    act(() => { document.querySelector<HTMLFormElement>('#ss-mfa-form')!.requestSubmit() })
    await settle()
    const setup = apiState.calls.find(call => call.path === '/mfa/setup')
    expect(JSON.parse(setup?.body ?? '{}')).toEqual({ password: 'gizli-parola' })
    expect(apiState.calls.some(call => call.path === '/reauthenticate')).toBe(false)
    expect(document.querySelector('.ss-man code')?.textContent).toBe('JBSW Y3DP EHPK 3PXP JBSW')

    const digits = Array.from(document.querySelectorAll<HTMLInputElement>('.ss-otp input'))
    digits.forEach((digit, index) => input(digit, String(index + 1)))
    act(() => { document.querySelector<HTMLFormElement>('#ss-mfa-form')!.requestSubmit() })
    await settle()
    expect(document.querySelector('.ss-codes')?.textContent).toContain('ABCD-EFGH-JKMN')

    act(() => { document.querySelector('.ss-mfa')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    await settle()
    expect(document.querySelector('.ss-codes')).not.toBeNull()
    click(button('Kodları Sakladım'))
    expect(document.querySelector('.ss-codes')).toBeNull()
  })

  it('opens the first section of a former tab from an old link', async () => {
    await renderPage('/settings?tab=shipping')
    expect(paneTitle()).toBe('Gönderici ve Yazdırma')
  })

  it('closes the other sessions after confirming in the popup', async () => {
    await renderPage('/settings?tab=sessions')
    expect(container.textContent).toContain('Bu Cihaz')
    click(button('Diğer Tüm Oturumları Kapat'))
    expect([document.querySelector('.ss-modal h2')?.textContent, document.querySelector('.ss-modal')?.textContent?.includes('Bu oturumlardan kayıtlı telefonlara bildirim de gitmez.')]).toEqual(['Diğer Oturumları Kapat', true])
    click(button('Oturumları Kapat'))
    await settle()
    expect(apiState.calls.some(call => call.path === '/sessions/revoke-others' && call.method === 'POST')).toBe(true)
  })

  it('deletes the chosen lists only after the confirmation text is typed', async () => {
    await renderPage('/settings?tab=database')
    await settle()
    const products = Array.from(container.querySelectorAll<HTMLLabelElement>('.ss-dr-opt')).find(item => item.querySelector('b')?.textContent === 'Ürünler')!
    expect(products.textContent).toContain('944')
    click(products.querySelector('input')!)
    // Products bring their stock and prices.
    const summary = container.querySelector('.ss-dr-sum')?.textContent
    expect(summary).toContain('Toplam 954 kayıt')
    expect(summary).toContain('Ürünler944')
    expect(summary).toContain('Stok ve Fiyatlar10')
    const confirm = container.querySelector<HTMLButtonElement>('.ss-dr-go')!
    expect(confirm.disabled).toBe(true)
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Verileri sil')
    // The word alone is not enough: the password is asked again.
    expect(confirm.disabled).toBe(true)
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    expect(confirm.disabled).toBe(false)
    click(confirm)
    await settle()
    const request = apiState.calls.find(call => call.path === '/settings/factory-reset' && call.method === 'POST')
    expect(JSON.parse(request?.body ?? '{}')).toEqual({ categories: ['STOCK', 'PRODUCTS'], confirmation: 'Verileri sil', password: 'Owner-Password#1' })
  })

  // Scan 25 Nov 2026 (D-5): a reset asked for while another one runs is refused (409); the page says so, keeps the
  // choice and reads the running reset's progress again instead of saying the new one started.
  it('says a reset is already running, keeps the choice and reads the progress again', async () => {
    apiState.resetRunning = true
    await renderPage('/settings?tab=database')
    await settle()
    const products = Array.from(container.querySelectorAll<HTMLLabelElement>('.ss-dr-opt')).find(item => item.querySelector('b')?.textContent === 'Ürünler')!
    click(products.querySelector('input')!)
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Verileri sil')
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    const reads = () => apiState.calls.filter(call => call.path === '/settings/factory-reset' && call.method === 'GET').length
    const before = reads()
    click(container.querySelector<HTMLButtonElement>('.ss-dr-go')!)
    await settle()
    expect(container.textContent).toContain('Zaten süren bir sıfırlama var')
    expect(container.textContent).not.toContain('silinmeye başladı')
    expect(products.querySelector('input')!.checked).toBe(true)
    expect(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!.value).toBe('Verileri sil')
    expect(reads()).toBeGreaterThan(before)
  })

  it('lists the active marketplace connections as a group with counts and totals', async () => {
    await renderPage('/settings?tab=database')
    // Each connection's count is a request of its own made only after the connection list has arrived and rendered:
    // on a loaded machine that chain outlasts a fixed delay (the row still says "Sayılıyor…"), so wait for the counts.
    const counts = () => Array.from(container.querySelectorAll('section[aria-label="Pazaryerleri"] .ss-dr-count')).map(item => item.textContent)
    await vi.waitFor(() => expect(counts()).toEqual(['120 kayıt', '7 kayıt', '7 kayıt']))
    const group = container.querySelector('section[aria-label="Pazaryerleri"]')!
    const rows = Array.from(group.querySelectorAll<HTMLLabelElement>('.ss-dr-opt'))
    // the e-invoice provider is not offered; a passive connection still is
    expect(rows.map(row => row.querySelector('b')?.textContent)).toEqual(['Trendyol', 'N11', 'Pazarama'])
    // product links are not added to the count
    expect(rows[0].textContent).toContain('120 kayıt')
    expect(group.textContent).toContain('0/3 Seçili')
    click(group.querySelector<HTMLButtonElement>('header button')!)
    expect(group.textContent).toContain('3/3 Seçili')
    expect(container.querySelector('.ss-dr-sum')?.textContent).toContain('Toplam 134 kayıt')
    click(group.querySelector<HTMLButtonElement>('header button')!)
    expect(group.textContent).toContain('0/3 Seçili')
  })

  it('resets the chosen marketplaces one after the other, then the catalog, only after the confirmation text', async () => {
    await renderPage('/settings?tab=database')
    await settle()
    const group = container.querySelector('section[aria-label="Pazaryerleri"]')!
    click(group.querySelector<HTMLInputElement>('.ss-dr-opt input')!)
    click(Array.from(container.querySelectorAll<HTMLLabelElement>('.ss-dr-opt')).find(item => item.textContent?.includes('Marka Listesi'))!.querySelector('input')!)
    const confirm = container.querySelector<HTMLButtonElement>('.ss-dr-go')!
    expect(confirm.disabled).toBe(true)
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Trendyol')
    expect(confirm.disabled).toBe(true)
    expect(apiState.calls.some(call => call.method === 'POST')).toBe(false)
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Verileri sil')
    expect(confirm.disabled).toBe(false)
    click(confirm)
    // The resets run one after the other, each after the previous answer: wait for the run to end, not a fixed delay.
    await vi.waitFor(() => expect(apiState.calls.some(call => call.method === 'POST' && call.path === '/settings/factory-reset')).toBe(true))
    await vi.waitFor(() => expect(group.querySelector('.ss-dr-prog')?.textContent).toBe('Tamamlandı'))
    const posts =apiState.calls.filter(call => call.method === 'POST' && (call.path.endsWith('/full-reset') || call.path === '/settings/factory-reset'))
    expect(posts.map(call => call.path)).toEqual(['/connections/c-ty/full-reset', '/settings/factory-reset'])
    expect(posts[0].headers?.['if-match']).toBe('"v5"')
    // Every reset of the run carries the password; the server checks it once for the run.
    expect(JSON.parse(posts[0].body ?? '{}')).toEqual({ confirmation: 'Trendyol', password: 'Owner-Password#1' })
    expect(JSON.parse(posts[1].body ?? '{}').password).toBe('Owner-Password#1')
    expect(group.querySelector('.ss-dr-prog')?.textContent).toBe('Tamamlandı')
  })

  it('says what was and was not reset when a later step is refused for its code, and a second press runs only the rest', async () => {
    apiState.refuseCodeOnce = '/connections/c-n11/full-reset'
    await renderPage('/settings?tab=database')
    await settle()
    const group = container.querySelector('section[aria-label="Pazaryerleri"]')!
    const pick = (name: string) => Array.from(group.querySelectorAll<HTMLLabelElement>('.ss-dr-opt')).find(item => item.textContent?.includes(name))!.querySelector('input')!
    click(pick('Trendyol'))
    click(pick('N11'))
    click(Array.from(container.querySelectorAll<HTMLLabelElement>('.ss-dr-opt')).find(item => item.textContent?.includes('Marka Listesi'))!.querySelector('input')!)
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Verileri sil')
    click(container.querySelector<HTMLButtonElement>('.ss-dr-go')!)
    // The notice titles its first sentence ("Trendyol Sıfırlandı") and lists the rest below it.
    await vi.waitFor(() => expect(container.textContent).toMatch(/Trendyol [Ss]ıfırlandı/u))
    expect(container.textContent).toContain('N11 pazaryeri bağlantısı ve seçilen panel verileri sıfırlanmadı')
    expect(container.textContent).toContain('yeni kodu girip')
    const posts = () => apiState.calls.filter(call => call.method === 'POST' && (call.path.endsWith('/full-reset') || call.path === '/settings/factory-reset')).map(call => call.path)
    expect(posts()).toEqual(['/connections/c-ty/full-reset', '/connections/c-n11/full-reset'])
    // Trendyol left the choice; N11 and the catalog cleanup wait for the second press.
    expect(pick('Trendyol').checked).toBe(false)
    expect(pick('N11').checked).toBe(true)
    click(container.querySelector<HTMLButtonElement>('.ss-dr-go')!)
    await vi.waitFor(() => expect(posts()).toContain('/settings/factory-reset'))
    expect(posts()).toEqual(['/connections/c-ty/full-reset', '/connections/c-n11/full-reset', '/connections/c-n11/full-reset', '/settings/factory-reset'])
  })

  it('keeps the confirmation word visible above the field and accepts it in any case', async () => {
    await renderPage('/settings?tab=database')
    await settle()
    click(Array.from(container.querySelectorAll<HTMLLabelElement>('.ss-dr-opt')).find(item => item.querySelector('b')?.textContent === 'Ürünler')!.querySelector('input')!)
    const ask = container.querySelector('label.ss-dr-ask')!
    expect(ask.textContent).toContain('Onaylamak için Verileri sil yazın')
    expect(ask.querySelector('b')?.textContent).toBe('Verileri sil')
    const confirm = container.querySelector<HTMLButtonElement>('.ss-dr-go')!
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, ' VERİLERİ SİL ')
    expect(confirm.disabled).toBe(false)
    expect(container.querySelector('label.ss-dr-ask')?.textContent).toContain('Onaylamak için Verileri sil yazın')
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'verileri')
    expect(confirm.disabled).toBe(true)
  })

  it('says that every data type chosen is the full reset and asks for its word before it is sent', async () => {
    await renderPage('/settings?tab=database')
    await settle()
    expect(container.querySelector('.ss-dr-note')?.textContent).not.toContain('Paneli Tamamen Sıfırla')
    for (const group of Array.from(container.querySelectorAll<HTMLElement>('.ss-dr-group')).filter(item => item.getAttribute('aria-label') !== 'Pazaryerleri')) {
      const all = Array.from(group.querySelectorAll<HTMLButtonElement>('header button')).find(item => item.textContent === 'Tümünü Seç')
      if (all) click(all)
    }
    const warning = container.querySelector('.ss-dr-note [role="alert"]')
    expect(warning?.textContent).toContain('Paneli Tamamen Sıfırla')
    expect(warning?.textContent).toContain('oturumlar kapanır')
    expect(container.querySelector('label.ss-dr-ask b')?.textContent).toBe('PANELİ SIFIRLA')
    const confirm = container.querySelector<HTMLButtonElement>('.ss-dr-go')!
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Verileri sil')
    expect(confirm.disabled).toBe(true)
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'PANELİ SIFIRLA')
    expect(confirm.disabled).toBe(false)
    click(confirm)
    await settle()
    const request = apiState.calls.find(call => call.path === '/settings/factory-reset' && call.method === 'POST')
    expect(JSON.parse(request?.body ?? '{}').confirmation).toBe('PANELİ SIFIRLA')
  })

  it('shows the lock callout to roles that may not clean the database and asks nothing about the marketplaces', async () => {
    apiState.resetForbidden = true
    await renderPage('/settings?tab=database')
    await settle()
    expect(container.querySelector('.ss-callout[role="alert"]')?.textContent).toContain('yalnız hesap sahibi ve yöneticiler')
    expect(container.querySelector('section[aria-label="Pazaryerleri"]')).toBeNull()
    expect(apiState.calls.some(call => call.path === '/connections' || call.path.endsWith('/full-reset'))).toBe(false)
  })

  // PUT settings/shipping-label and settings/appearance answer 403 to every role but the owner and administrators.
  it('offers no label or appearance save to a role the server refuses, and says why', async () => {
    await renderPage('/settings?tab=sender', 'OPERATIONS')
    expect(container.querySelector('.ss-callout[role="alert"]')?.textContent).toContain('yalnız hesap sahibi ve yöneticiler')
    expect(Array.from(container.querySelectorAll('button')).some(item => item.textContent?.includes('Ayarları Kaydet'))).toBe(false)
    act(() => root.unmount())
    container.replaceChildren()
    await renderPage('/settings?tab=palette', 'OPERATIONS')
    expect(container.querySelector('.ss-callout[role="alert"]')?.textContent).toContain('yalnız hesap sahibi ve yöneticiler')
    expect(container.querySelector('.ss-bar')).toBeNull()
    act(() => root.unmount())
    container.replaceChildren()
    await renderPage('/settings?tab=sender', 'ADMINISTRATOR')
    expect(button('Ayarları Kaydet')).toBeTruthy()
  })

  it('enables saving the label settings once a switch changes', async () => {
    await renderPage('/settings?tab=sender')
    const save = button('Ayarları Kaydet')
    expect(save.disabled).toBe(true)
    const sticker = container.querySelector<HTMLInputElement>('input[aria-label="Sticker Yazdırma Butonunu Göster"]')!
    click(sticker)
    expect(container.querySelector('.ss-bar-copy .is-dirty')?.textContent).toBe('Kaydedilmemiş değişiklikler var')
    click(button('Ayarları Kaydet'))
    await settle()
    const saved = apiState.calls.find(call => call.path === '/settings/shipping-label' && call.method === 'PUT')
    // the save names the version it was made on, so a change made meanwhile elsewhere is refused (412)
    expect(saved?.headers?.['if-match']).toBe('"v3"')
  })

  it('shows a failed save as an error even when the server text does not sound like one (W9)', async () => {
    // Wording the old guesser read as success ("kaydedildi") or did not recognise at all.
    apiState.failShippingSave = 'Ayarlar başka bir oturumda kaydedildi; sayfayı yenileyin.'
    await renderPage('/settings?tab=sender')
    click(container.querySelector<HTMLInputElement>('input[aria-label="Sticker Yazdırma Butonunu Göster"]')!)
    click(button('Ayarları Kaydet'))
    await settle()
    const toast = container.querySelector('.app-toast')!
    expect(toast.classList.contains('app-toast-error')).toBe(true)
    expect(toast.getAttribute('role')).toBe('alert')
    expect(toast.textContent).toContain('başka bir oturumda')
  })

  it('shows a successful save as a success', async () => {
    await renderPage('/settings?tab=sender')
    click(container.querySelector<HTMLInputElement>('input[aria-label="Sticker Yazdırma Butonunu Göster"]')!)
    click(button('Ayarları Kaydet'))
    await settle()
    expect(container.querySelector('.app-toast')!.classList.contains('app-toast-success')).toBe(true)
  })

  it('names the default output field Varsayılan Kargo Çıktısı with plain A4 / Sticker options', async () => {
    await renderPage('/settings?tab=sender')
    const field = Array.from(container.querySelectorAll('.ss-fld')).find(label => label.querySelector('small')?.textContent === 'Varsayılan Kargo Çıktısı')!
    const trigger = field.querySelector<HTMLButtonElement>('button.rr-trigger')!
    expect(trigger.getAttribute('aria-label')).toBe('Varsayılan Kargo Çıktısı: A4')
    act(() => { trigger.click() })
    const options = Array.from(document.querySelectorAll('[role="option"]')).map(option => option.textContent)
    expect(options).toEqual(['A4', 'Sticker'])
  })

  it('label designer has no visible help line under the canvas; the paper still describes its keyboard use', async () => {
    await renderPage('/settings?tab=designer')
    expect(container.querySelector('.ss-dz-help')).toBeNull()
    const paper = container.querySelector('.shipping-designer-paper')!
    const description = document.getElementById(paper.getAttribute('aria-describedby')!)!
    expect(description.classList.contains('sr-only')).toBe(true)
    expect(description.textContent).toContain('ok tuşlarıyla')
  })

  it('label designer draws the address block with the print component: title, recipient caption over the name, then the address lines', async () => {
    await renderPage('/settings?tab=designer')
    const address = container.querySelector('.shipping-designer-paper .lbl-body[data-block-id="address"]')!
    const parts = Array.from(address.children).map(child => child.classList.contains('lbl-field') ? Array.from(child.children).map(part => `${part.className}:${part.textContent}`) : `${child.className}:${child.textContent}`)
    expect(parts).toEqual(['lbl-title:Teslimat Adresi', ['lbl-caption:Alıcı Adı', 'lbl-value:Örnek Müşteri'], 'lbl-value lbl-lines:Örnek Mah. Uzun Deneme Cad. Test Sok. No:1 D:2Örnek Semt / Örnek İlçe / İstanbul'])
  })

  it('label designer: Tab selects a block, the arrow keys move it 1% (Shift 5%), the drag handles stay out of the Tab order', async () => {
    await renderPage('/settings?tab=designer')
    const blocks = () => Array.from(container.querySelectorAll<HTMLElement>('.shipping-designer-block'))
    expect(blocks().length).toBeGreaterThan(1)
    expect(blocks().every(block => block.tabIndex === 0 && block.getAttribute('aria-roledescription') === 'etiket bloğu')).toBe(true)

    act(() => blocks()[1].focus())
    expect(blocks()[1].classList.contains('is-selected')).toBe(true)
    expect(blocks()[0].classList.contains('is-selected')).toBe(false)
    expect(Array.from(blocks()[1].querySelectorAll<HTMLButtonElement>('.shipping-designer-resize-handle')).every(handle => handle.tabIndex === -1)).toBe(true)

    const at = () => ({ left: parseFloat(blocks()[1].style.left), top: parseFloat(blocks()[1].style.top) })
    const start = at()
    const press = (key: string, shiftKey = false) => act(() => { blocks()[1].dispatchEvent(new KeyboardEvent('keydown', { key, shiftKey, bubbles: true, cancelable: true })) })
    press('ArrowRight')
    expect(at().left).toBeCloseTo(start.left + 1)
    press('ArrowDown', true)
    expect(at().top).toBeCloseTo(start.top + 5)
    press('ArrowLeft')
    press('ArrowUp', true)
    expect(at()).toEqual(start)
    // the block's name tells where it is now; focus stayed on it
    expect(blocks()[1].getAttribute('aria-label')).toContain(`solda %${start.left}`)
    expect(document.activeElement).toBe(blocks()[1])

    // never off the paper
    for (let step = 0; step < 30; step += 1) press('ArrowLeft', true)
    expect(at().left).toBe(0)
  })

  it('label designer: a click selects a block without moving it; a drag past the threshold moves it with the pointer', async () => {
    await renderPage('/settings?tab=designer')
    const paper = container.querySelector<HTMLElement>('.shipping-designer-paper')!
    // the paper drawn 400 px square: 4 px a percent; the third block (Paket / Sipariş) has room to move right
    paper.getBoundingClientRect = () => ({ left: 0, top: 0, right: 400, bottom: 400, width: 400, height: 400, x: 0, y: 0, toJSON: () => ({}) })
    const blocks = () => Array.from(container.querySelectorAll<HTMLElement>('.shipping-designer-block'))
    const at = () => ({ left: parseFloat(blocks()[2].style.left), top: parseFloat(blocks()[2].style.top) })
    const pointer = (type: string, x: number, y: number) => act(() => { blocks()[2].dispatchEvent(new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX: x, clientY: y })) })
    const start = at()

    pointer('pointerdown', 100, 100)
    pointer('pointermove', 102, 101)
    pointer('pointerup', 102, 101)
    act(() => { blocks()[2].click() })
    expect(blocks()[2].classList.contains('is-selected')).toBe(true)
    expect(at()).toEqual(start)

    pointer('pointerdown', 100, 100)
    pointer('pointermove', 140, 120)
    pointer('pointerup', 140, 120)
    expect(at().left).toBeCloseTo(start.left + 10)
    expect(at().top).toBeCloseTo(start.top + 5)
  })

  it('keeps the saved alert app password write-only and sends it only when it is changed', async () => {
    await renderPage('/settings?tab=alerts', 'OWNER', false)
    expect(paneTitle()).toBe('Alarm Bildirimleri')
    expect(container.textContent).toContain('Kayıtlı')
    expect(container.querySelector('input[type="password"]')).toBeNull()

    // A new recipient without touching the password: the save keeps the saved one (appPassword null).
    click(button('Alıcı Ekle'))
    input(container.querySelector<HTMLInputElement>('input[aria-label="2. Alıcı"]')!, 'Second@Example.com ')
    input(container.querySelector<HTMLInputElement>('#ss-alert-password')!, 'my-password'); click(button('Ayarları Kaydet'))
    await settle()
    const save = apiState.calls.find(call => call.path === '/settings/alert-email' && call.method === 'PUT')!
    expect(JSON.parse(save.body!)).toEqual({ senderAddress: 'ornek.alarm@gmail.com', recipients: ['owner@example.com', 'second@example.com'], appPassword: null, password: 'my-password' })
    expect(save.headers?.['if-match']).toBe('"v2"')

    // "Değiştir" opens the field; the typed password is sent once.
    apiState.calls = []
    click(button('Değiştir'))
    input(container.querySelector<HTMLInputElement>('input[type="password"]')!, 'abcd efgh ijkl mnop')
    input(container.querySelector<HTMLInputElement>('#ss-alert-password')!, 'my-password'); click(button('Ayarları Kaydet'))
    await settle()
    const change = apiState.calls.find(call => call.path === '/settings/alert-email' && call.method === 'PUT')!
    expect(JSON.parse(change.body!).appPassword).toBe('abcd efgh ijkl mnop')
    expect(container.querySelector('input[type="password"]')).toBeNull()
  })

  it('shows the Google Drive backup state, keeps the client secret write-only and saves only after the password', async () => {
    await renderBackup()
    expect(paneTitle()).toContain('Google Drive Yedeği')
    expect(container.textContent).toContain('Çalışıyor')
    expect(container.textContent).toContain('owner@gmail.com')
    expect(container.textContent).toContain('150 MB (20261113T085901Z)')
    // Set up and connected: the compact view with one summary line per part; "Değiştir" opens a part in place.
    expect(container.querySelector('.ss-ob-wizard')).toBeNull()
    expect(container.querySelector('input[aria-label="age Açık Anahtarı"]')).toBeNull()
    expect(container.querySelector('.ss-ob-rows')?.textContent).toContain('Klasör ve Saklama')
    expect(container.querySelector('.ss-ob-rows')?.textContent).toContain('Ravencia Yedek, 14 gün / 12 ay')
    expect(container.querySelector('.ss-bar, [class*="settings-bar"]')).toBeNull()
    click(container.querySelector<HTMLButtonElement>('button[aria-label="Google İstemcisi Değiştir"]')!)
    expect(container.querySelector('input[aria-label="İstemci Gizli Anahtarı"]')).toBeNull()
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Yönlendirme Adresi"]')?.value).toBe('https://panel.example.invalid/settings/google-drive-callback')
    click(container.querySelector<HTMLButtonElement>('button[aria-label="Şifreleme Anahtarı Değiştir"]')!)
    click(container.querySelector<HTMLButtonElement>('button[aria-label="Klasör ve Saklama Değiştir"]')!)

    // A private key pasted by mistake is refused before anything is sent.
    input(container.querySelector<HTMLInputElement>('input[aria-label="age Açık Anahtarı"]')!, 'AGE-SECRET-KEY-1QQQ')
    expect(container.textContent).toContain('age ÖZEL anahtarı')
    expect(button('Ayarları Kaydet').disabled).toBe(true)

    input(container.querySelector<HTMLInputElement>('input[aria-label="age Açık Anahtarı"]')!, offsiteView.ageRecipient)
    const days = Array.from(container.querySelectorAll<HTMLInputElement>('input[type="number"]'))[0]
    input(days, '21')
    click(button('Ayarları Kaydet'))
    expect(apiState.calls.some(call => call.path === '/settings/offsite-backup' && call.method === 'PUT')).toBe(false)
    confirmBackup(document.querySelector<HTMLFormElement>('#ss-offsite-confirm')!)
    act(() => { document.querySelector<HTMLFormElement>('#ss-offsite-confirm')!.requestSubmit() })
    await settle()
    const save = apiState.calls.find(call => call.path === '/settings/offsite-backup' && call.method === 'PUT')!
    const sent = JSON.parse(save.body!)
    expect(sent).toMatchObject({ enabled: true, keepDays: 21, keepMonths: 12, folderMode: 'NAME', folderValue: 'Ravencia Yedek', clientSecret: null, password: 'my-password', code: '123456' })
    expect(save.headers?.['if-match']).toBe('"v4"')
  })

  it('shows the one-button setup while the client, the key or the connection is missing', async () => {
    const saved = { ...offsiteView }
    Object.assign(offsiteView, { connected: false, ageRecipient: null as string | null, clientId: null as string | null, clientSecretSaved: false })
    try {
      await renderBackup()
      expect(container.querySelector('.ss-ob-wizard')).not.toBeNull()
      expect(container.querySelector('.ss-ob-rows')).toBeNull()
      // No client yet: the short client fields come first, "Nasıl Alınır?" stays closed.
      expect(container.querySelector('details.ss-ob-how')?.hasAttribute('open')).toBe(false)
      expect(container.querySelector('input[aria-label="İstemci Gizli Anahtarı"]')).not.toBeNull()
      click(button('Google Drive’a Bağlan'))
      await settle()
      expect(container.textContent).toContain('Önce Google OAuth istemci kimliğini')
      expect(document.querySelector('#ss-offsite-confirm')).toBeNull()
    } finally { Object.assign(offsiteView, saved) }
  })

  // Scan 25 Nov 2026 (D-6): the save and the consent address go in one request, verified once, so an owner with MFA
  // needs one authenticator code (it works once; a second request with it was refused).
  it('makes the key, downloads it, asks for the stored-file tick and the password once, saves with the defaults in the request that goes to Google', async () => {
    const saved = { ...offsiteView }
    Object.assign(offsiteView, { connected: false, ageRecipient: null as string | null, enabled: false })
    vi.mocked(generateBackupKeyPair).mockClear()
    try {
      await renderBackup()
      expect(container.querySelector('input[aria-label="İstemci Gizli Anahtarı"]')).toBeNull()
      click(button('Google Drive’a Bağlan'))
      await settle()
      expect(generateBackupKeyPair).toHaveBeenCalledTimes(1)
      const form = document.querySelector<HTMLFormElement>('#ss-offsite-confirm')!
      confirmBackup(form)
      // No way on without the tick.
      expect(button('Kaydet ve Google’a Git').disabled).toBe(true)
      expect(apiState.calls.some(call => call.method === 'PUT' && call.path === '/settings/offsite-backup')).toBe(false)
      click(form.querySelector<HTMLInputElement>('input[type="checkbox"]')!)
      expect(button('Kaydet ve Google’a Git').disabled).toBe(false)
      act(() => { form.requestSubmit() })
      await settle()
      const sequence = apiState.calls.filter(call => call.path === '/settings/offsite-backup' && call.method === 'PUT' || call.path === '/settings/offsite-backup/google/authorize')
      expect(sequence.map(call => call.path)).toEqual(['/settings/offsite-backup/google/authorize'])
      const sent = JSON.parse(sequence[0].body!)
      expect(sent.password).toBe('my-password')
      expect(sent.settings).toMatchObject({ enabled: true, folderMode: 'NAME', folderValue: 'Ravencia Yedek', keepDays: 14, keepMonths: 12 })
      expect(sent.settings.ageRecipient).toMatch(/^age1newkey/u)
      expect(sent.settings.password).toBeUndefined()
      expect(sequence[0].headers?.['if-match']).toBe(`"v${offsiteView.version}"`)
    } finally { Object.assign(offsiteView, saved) }
  })

  it('skips the key step when a key is already saved', async () => {
    const saved = { ...offsiteView }
    Object.assign(offsiteView, { connected: false })
    vi.mocked(generateBackupKeyPair).mockClear()
    try {
      await renderBackup()
      click(button('Google Drive’a Bağlan'))
      await settle()
      expect(generateBackupKeyPair).not.toHaveBeenCalled()
      const form = document.querySelector<HTMLFormElement>('#ss-offsite-confirm')!
      expect(form.querySelector('input[type="checkbox"]')).toBeNull()
      confirmBackup(form)
      act(() => { form.requestSubmit() })
      await settle()
      expect(apiState.calls.some(call => call.path === '/settings/offsite-backup/google/authorize')).toBe(true)
    } finally { Object.assign(offsiteView, saved) }
  })

  it('asks the worker for a copy now', async () => {
    await renderBackup()
    click(button('Şimdi Gönder'))
    await settle()
    expect(apiState.calls.some(call => call.path === '/settings/offsite-backup/run' && call.method === 'POST')).toBe(true)
    expect(container.textContent).toContain('Gönderim sıraya alındı')
  })

  it('sends the alert test e-mail and shows where it went', async () => {
    await renderPage('/settings?tab=alerts', 'OWNER', false)
    click(button('Test E-postası Gönder'))
    await settle()
    expect(apiState.calls.some(call => call.path === '/settings/alert-email/test' && call.method === 'POST')).toBe(true)
    expect(container.querySelector('[role="status"]')?.textContent).toContain('Test e-postası gönderildi: owner@example.com')
  })

  it('never shows the saved Claude API key and sends a new one only when it is changed', async () => {
    await renderPage('/settings?tab=ai')
    expect(paneTitle()).toContain('Yapay Zekâ')
    expect(container.querySelector('input[type="password"]')).toBeNull()
    expect(container.textContent).toContain('Kayıtlı')
    expect(container.textContent).toContain('Güncel Değil, Sürüm 3')
    expect(button('Beceriyi Güncelle')).toBeTruthy()
    expect(container.querySelector('.ss-ai-usage')?.textContent).toContain('$0.0104')

    click(button('Değiştir'))
    input(container.querySelector<HTMLInputElement>('input[type="password"]')!, 'sk-ant-test-value')
    click(button('Ayarları Kaydet'))
    await settle()
    const save = apiState.calls.find(call => call.path === '/settings/ai' && call.method === 'PUT')!
    expect(JSON.parse(save.body!)).toEqual({ apiKey: 'sk-ant-test-value', defaultModel: 'claude-sonnet-5-5' })
    expect(save.headers?.['if-match']).toBe('"v1"')
    // After the save the field closes and nothing of the key is left on the page.
    expect(container.querySelector('input[type="password"]')).toBeNull()
    expect(container.innerHTML).not.toContain('sk-ant-test-value')
  })

  it('Beceriyi Güncelle uploads the chosen .skill file and says which copy is active', async () => {
    await renderPage('/settings?tab=ai')
    expect(container.textContent).toContain('Güncel Değil, Sürüm 3, Panelle gelen eski sürüm')
    const picker = container.querySelector<HTMLInputElement>('input[type="file"]')!
    expect(picker.accept).toBe('.skill,.zip')
    const pick = (file: File) => act(() => {
      Object.defineProperty(picker, 'files', { value: [file], configurable: true })
      picker.dispatchEvent(new Event('change', { bubbles: true }))
    })

    apiState.calls = []
    await pick(new File(['x'], 'notlar.txt'))
    expect(apiState.calls.some(call => call.path.includes('/skills/'))).toBe(false)
    expect(container.textContent).toContain('notlar.txt: yalnız .skill ya da .zip dosyası yüklenebilir.')

    await pick(new File(['zip'], 'ravencia-beden-tablosu.skill'))
    await settle()
    const upload = apiState.calls.find(call => call.path === '/settings/ai/skills/beden-tablosu/upload')!
    expect(upload.method).toBe('POST')
    expect(apiState.uploadedFile).toBe('ravencia-beden-tablosu.skill')
    expect(container.textContent).toContain('Yüklendi, Sürüm skver_9, ravencia-beden-tablosu.skill')
  })

  it('shows the lock callout to roles that may not see the AI settings', async () => {
    apiState.aiForbidden = true
    await renderPage('/settings?tab=ai')
    expect(container.querySelector('.ss-callout[role="alert"]')?.textContent).toContain('yalnız hesap sahibi ve yöneticiler')
    expect(container.textContent).not.toContain('Ayarları Kaydet')
  })
})

describe('the key file of the Google Drive setup', () => {
  it('stops the setup and says so when the key file could not be saved', async () => {
    const saved = { ...offsiteView }
    Object.assign(offsiteView, { connected: false, ageRecipient: null as string | null, enabled: false })
    vi.mocked(downloadText).mockRejectedValueOnce(new Error('Dosya kaydedilemedi.'))
    try {
      await renderBackup()
      click(button('Google Drive’a Bağlan'))
      await settle()
      expect(container.querySelector('[role="alert"]')?.textContent).toContain('Dosya kaydedilemedi.')
      expect(document.querySelector('#ss-offsite-confirm')).toBeNull()
    } finally { Object.assign(offsiteView, saved) }
  })

  it('a new key cannot be used until its file is saved (F3-6)', async () => {
    vi.mocked(downloadText).mockRejectedValueOnce(new Error('Dosya kaydedilemedi.'))
    await renderBackup()
    click(container.querySelector<HTMLElement>('[aria-label="Şifreleme Anahtarı Değiştir"]')!)
    click(button('Şifreleme Anahtarı Oluştur'))
    await settle()
    const stored = () => document.querySelector<HTMLInputElement>('.ss-modal input[type="checkbox"]')!
    click(button('Özel Anahtarı İndir'))
    await settle()
    expect(document.querySelector('.ss-modal .ss-ferr')?.textContent).toContain('Dosya kaydedilemedi.')
    expect([stored().disabled, button('Açık Anahtarı Kullan').disabled]).toEqual([true, true])
    click(button('Özel Anahtarı İndir'))
    await settle()
    expect(document.querySelector('.ss-modal .ss-ferr')).toBeNull()
    click(stored())
    expect(button('Açık Anahtarı Kullan').disabled).toBe(false)
  })
})

describe('SystemSettingsPage › label settings that cannot be read', () => {
  it('offers no label save while the account settings could not be read, but keeps it when only a refresh failed (L54-04)', async () => {
    const answer = vi.mocked(hubApi).getMockImplementation()!
    const failing: typeof answer = (path, init) => path === '/settings/shipping-label' ? Promise.reject(new Error('Sunucuya ulaşılamadı.')) : answer(path, init)
    try {
      await renderPage('/settings?tab=sender')
      vi.mocked(hubApi).mockImplementation(failing)
      const refresh = client.invalidateQueries({ queryKey: queryKeys.shippingLabelSettings() })
      await act(async () => { await vi.waitFor(() => { if (client.getQueryState(queryKeys.shippingLabelSettings())?.status !== 'error') throw new Error('pending') }, { timeout: 8000 }); await refresh })
      expect(button('Ayarları Kaydet').disabled).toBe(true)
      expect(container.textContent).not.toContain('Hesap kargo ayarları alınamadı')
      act(() => root.unmount())
      container.replaceChildren()
      await renderPage('/settings?tab=sender')
      await act(async () => { await vi.waitFor(() => { if (!container.textContent?.includes('Hesap kargo ayarları alınamadı')) throw new Error('pending') }, { timeout: 8000 }) })
      expect(container.querySelector('.ss-callout[role="alert"]')?.textContent).toContain('kaydedilemez')
      expect(Array.from(container.querySelectorAll('button')).some(item => item.textContent?.includes('Ayarları Kaydet'))).toBe(false)
    } finally { vi.mocked(hubApi).mockImplementation(answer) }
  }, 25_000)
})

describe('SystemSettingsPage › data types before their counts', () => {
  it('offers no box until the counts are read (L54-13)', async () => {
    const answer = vi.mocked(hubPoll).getMockImplementation()!
    vi.mocked(hubPoll).mockImplementation((path, init) => path === '/settings/factory-reset' ? new Promise(() => undefined) : answer(path, init))
    try {
      client = new QueryClient()
      root = createRoot(container)
      await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/settings?tab=database']}><SystemSettingsPage /></MemoryRouter></QueryClientProvider>) })
      const boxes = Array.from(container.querySelectorAll<HTMLInputElement>('.ss-dr-opt input'))
      expect(boxes.length).toBeGreaterThan(3)
      expect(boxes.filter(box => !box.disabled)).toEqual([])
      expect(Array.from(container.querySelectorAll<HTMLButtonElement>('.ss-dr-gh button')).filter(item => !item.disabled)).toEqual([])
    } finally { vi.mocked(hubPoll).mockImplementation(answer) }
  })
})

describe('SystemSettingsPage › a marketplace whose count cannot be read', () => {
  it('says so, keeps its box closed and leaves it out of Tümünü Seç (L54-13)', async () => {
    const answer = vi.mocked(hubPoll).getMockImplementation()!
    vi.mocked(hubPoll).mockImplementation((path, init) => path === '/connections/c-ty/full-reset' ? Promise.reject(new Error('Sunucuya ulaşılamadı.')) : answer(path, init))
    try {
      await renderPage('/settings?tab=database')
      await settle()
      const group = container.querySelector('section[aria-label="Pazaryerleri"]')!
      const row = (name: string) => Array.from(group.querySelectorAll<HTMLElement>('.ss-dr-opt')).find(item => item.textContent?.includes(name))!
      expect(row('Trendyol').querySelector('.ss-dr-count')?.textContent).toBe('Sayı alınamadı')
      expect(row('Trendyol').querySelector('input')!.disabled).toBe(true)
      expect(row('N11').querySelector('input')!.disabled).toBe(false)
      click(group.querySelector<HTMLButtonElement>('header button')!)
      expect(row('Trendyol').querySelector('input')!.checked).toBe(false)
      expect(row('N11').querySelector('input')!.checked).toBe(true)
      expect(group.querySelector('header button')?.textContent).toBe('Seçimi Kaldır')
      click(group.querySelector<HTMLButtonElement>('header button')!)
      expect(row('N11').querySelector('input')!.checked).toBe(false)
    } finally { vi.mocked(hubPoll).mockImplementation(answer) }
  })
})

describe('SystemSettingsPage › marketplace reset texts', () => {
  it('says what a marketplace reset removes, and warns of a second invoice once one is chosen', async () => {
    await renderPage('/settings?tab=database')
    await settle()
    const group = container.querySelector('section[aria-label="Pazaryerleri"]')!
    expect(group.querySelector('header p')?.textContent).toBe('Tam Sıfırlama bağlantının şu kayıtlarını siler: siparişler, iadeler, faturalar, müşteri soruları, yalnız bu bağlantıdan çekilen ve başka mağazada kullanılmayan ürünler (stok kayıtları ve görselleriyle), ürün bağları, finans kayıtları, kategori ve marka listeleri, eşleştirmeler (eşleme şablonları ve varsayılan özellik değerleri dahil), komisyon tarifeleri, promosyon ve reklam dosyaları, İşlem Takibi’ndeki iş geçmişi, bu bağlantının sorun kayıtları, fiyat-stok gönderim kayıtları, Stok ve Fiyat Kontrolü turları, pazaryeri karşılaştırmaları. Kimlik bilgileri ve bağlantı ayarları korunur.')
    expect(group.querySelector('.ss-dr-opt small')?.textContent).toBe('Yukarıda sayılan bütün kayıtları silinir; kimlik bilgileri ve bağlantı ayarları korunur.')
    expect(container.textContent).not.toContain('ikinci fatura kesmeyin')
    click(group.querySelector<HTMLInputElement>('.ss-dr-opt input')!)
    expect(container.querySelector('.ss-dr-note [role="alert"]')?.textContent).toContain('Siparişler yeniden çekilince faturasız görünür; aynı siparişe ikinci fatura kesmeyin.')
  })

  it.each(['unreadableReset', 'unansweredStart'] as const)('says a reset of unknown outcome (%s) may still be running, not that it was not reset', async fault => {
    apiState[fault] = 'c-ty'
    await renderPage('/settings?tab=database')
    await settle()
    const group = container.querySelector('section[aria-label="Pazaryerleri"]')!
    click(group.querySelector<HTMLInputElement>('.ss-dr-opt input')!)
    input(container.querySelector<HTMLInputElement>('#settings-reset-password')!, 'Owner-Password#1')
    input(container.querySelector<HTMLInputElement>('#settings-reset-confirm')!, 'Verileri sil')
    vi.useFakeTimers()
    try {
      click(container.querySelector<HTMLButtonElement>('.ss-dr-go')!)
      await act(async () => { await vi.advanceTimersByTimeAsync(2500) })
    } finally { vi.useRealTimers() }
    expect(group.querySelector('.ss-dr-prog')?.textContent).toContain('silme arka planda sürüyor olabilir')
    await settle()
    expect(container.textContent).toMatch(/Trendyol [Ss]ıfırlamasının [Dd]urumu [Oo]kunamadı/u)
    expect(container.textContent).not.toMatch(/[Ss]ıfırlanmadı/u)
  })
})
