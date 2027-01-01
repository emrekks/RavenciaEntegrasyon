import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'

// The settings window of every marketplace has the same common sections (Genel Bakış, Pazaryerine Yazma with Automatic
// and Manual, Faturalama); only Veri Eşitleme and Mağaza ve Kimlik differ per platform.
const apiState = vi.hoisted(() => ({ platformCode: 'TRENDYOL', invoiceCreationEnabled: false, invoiceTrackingStored: true, externalWritesEnabled: true, firstSendState: null as string | null, groupConflict: false, fullRun: null as unknown, extraPolicies: [] as unknown[], overrides: {} as Record<string, Record<string, unknown>>, refused: [] as string[], calls: [] as Array<{ path: string; method: string; body?: string }> }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const connection = () => ({ id: 'c1', publicId: 'c1', platformCode: apiState.platformCode, environment: 'PRODUCTION', displayName: `${apiState.platformCode} Mağaza`, externalStoreId: '1234', status: 'ACTIVE', apiVersion: 'V1', lastTestedAt: '2026-10-28T10:00:00Z', lastSuccessAt: '2026-10-28T10:00:00Z', lastErrorCode: null, hasCredential: true, externalWritesEnabled: apiState.externalWritesEnabled, firstSendState: apiState.firstSendState, invoiceCreationEnabled: apiState.invoiceCreationEnabled, invoiceTrackingEnabled: apiState.invoiceTrackingStored || apiState.invoiceCreationEnabled, version: 3 })
  const policy = (resourceType: string, enabled: boolean, requiresExternalWrites = false) => ({ id: `p-${resourceType}`, resourceType, intervalSeconds: requiresExternalWrites ? 0 : 300, overlapSeconds: 0, jitterSeconds: 0, enabled, version: 1, lastSuccessAt: '2026-10-28T10:00:00Z', lastModifiedWatermark: null, healthStatus: requiresExternalWrites ? 'PERMISSION' : 'HEALTHY', requiresExternalWrites })
  const policies = () => [policy('ORDERS', true), policy('ORDER_RECONCILE_SHORT', true), policy('ORDER_RECONCILE_MEDIUM', true), policy('ORDER_RECONCILE_DAILY', true), policy('RETURN_RECONCILE_MEDIUM', true), policy('STOCK_RECONCILE_SHORT', true), policy('STOCK_RECONCILE_MEDIUM', true), policy('STOCK_RECONCILE_DAILY', true), policy('RETURN_RECONCILE_DAILY', true), policy('PRICE_WRITE', false, true), policy('STOCK_WRITE', false, true), policy('SHIPMENT_WRITE', true, true), policy('RETURN_WRITE', true, true), policy('MANUAL_WRITE', true, true), ...apiState.extraPolicies].map(item => ({ ...(item as Record<string, unknown>), ...apiState.overrides[(item as { resourceType: string }).resourceType] }))
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    apiState.calls.push({ path, method, body: typeof init?.body === 'string' ? init.body : undefined })
    if (path === '/connections/c1' && method === 'PATCH') {
      const body = JSON.parse(String(init?.body)) as { invoiceCreationEnabled?: boolean; invoiceTrackingEnabled?: boolean }
      if (body.invoiceCreationEnabled !== undefined) apiState.invoiceCreationEnabled = body.invoiceCreationEnabled
      if (body.invoiceTrackingEnabled !== undefined) apiState.invoiceTrackingStored = body.invoiceTrackingEnabled
      return connection()
    }
    if (path === '/connections/c1') return connection()
    if (path === '/connections/c1/external-write-group' && method === 'PUT') {
      if (apiState.groupConflict) throw new original.ApiRequestError('Kayıt başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.', 409, 'CONCURRENCY_CONFLICT')
      return []
    }
    if (path.startsWith('/connections/full-stock-reconcile?')) return [{ connectionId: 'c1', platformCode: apiState.platformCode, displayName: 'Mağaza', automaticWritesOpen: apiState.externalWritesEnabled, schedule: { frequency: 'DAILY', hour: 2, minute: 10, dayOfWeek: 1, lastStartedAt: null, version: 1, lastSkippedAt: null, lastSkipReason: null, mode: 'FULL', cycleMode: null, closedFrequency: null, closedCycleMode: null }, run: apiState.fullRun, lastCompletedAt: null }]
    if (path.endsWith('/sync-policies')) return policies()
    if (apiState.refused.some(resourceType => path.endsWith(`/sync-policies/${resourceType}`))) throw new original.ApiRequestError('Kayıt başka bir oturumda değişti.', 409, 'CONCURRENCY_CONFLICT')
    if (path.endsWith('/panel-price-offers')) return { connectionId: 'c1', platformCode: apiState.platformCode, opensOffers: true, automaticWritesOpen: false, linkedWithoutOffer: 0, openable: 0, missingPanelPrice: 0, missingVat: 0, following: 1200, followingAtOtherPrice: 0, followingWithoutPanelPrice: 4, customPrice: 30, differences: [], priceChangesOnFirstStockSend: 0 }
    if (path === '/connections/full-stock-reconcile/preview') return { connections: [{ toSend: 1500 }] }
    if (path.endsWith('/capabilities')) return ['PRICE_WRITE', 'INVENTORY_WRITE', 'SHIPMENT_WRITE', 'RETURN_READ', 'RETURN_WRITE'].map(code => ({ code, supportLevel: 'SUPPORTED', verifiedForConnection: true, verifiedAt: '2026-10-28T10:00:00Z' }))
    if (path.endsWith('/instant-notifications')) return { state: 'OFF', endpoint: null, registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: null }
    return []
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async () => ({ items: [connection()], nextCursor: null, hasMore: false })) }
})

import { IntegrationDetailPage } from './IntegrationPages'
import { settleWhileBusy, until } from '../../../test/render'
import { setSupportView } from '../../../shared/support-view'

let container: HTMLDivElement
let root: Root
let client: QueryClient

const settle = () => settleWhileBusy(client, 1, 20)

// The full stock row and window are lazy chunks. Under a loaded full-suite run their first import outlasted the settle
// (which waits for requests, not for imports), and the first test that opened them found nothing. Loading both before
// the tests makes every test see them at once, so a "stays closed" check is not passing only because the chunk is late.
beforeAll(async () => {
  await Promise.all([import('./FullStockFlowRow'), import('./FullStockReconcilePanel'), import('./InstantNotificationsPanel')])
})
const fullStockWindow = () => document.querySelector('.rr-modal.fsr-window')

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.calls = []
  apiState.invoiceCreationEnabled = false
  apiState.invoiceTrackingStored = true
  apiState.externalWritesEnabled = true
  apiState.firstSendState = null
  apiState.groupConflict = false
  apiState.fullRun = null
  apiState.extraPolicies = []
  apiState.overrides = {}
  apiState.refused = []
  Element.prototype.scrollIntoView = vi.fn()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  client?.clear()
  container.remove()
})

async function renderFor(platformCode: string, query = '') {
  apiState.platformCode = platformCode
  client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[`/integrations/c1${query}`]}><Routes><Route path="/integrations/:id" element={<IntegrationDetailPage />} /></Routes></MemoryRouter></QueryClientProvider>) })
  await settle()
  await settle()
}

function navLabels() {
  return Array.from(container.querySelectorAll<HTMLButtonElement>('.cs-tabs [role="tab"]')).map(button => button.textContent ?? '')
}

function openSection(label: string) {
  const tab = Array.from(container.querySelectorAll<HTMLButtonElement>('.cs-tabs [role="tab"]')).find(button => button.textContent?.includes(label))!
  act(() => { tab.click() })
}

const marketplaces = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']

const openVeriEsitleme = async (withFullStockRow = false) => {
  openSection('Veri Eşitleme')
  await until(() => container.textContent?.includes('Bekleyen Stok ve Fiyat Gönderimi'), 'the Veri Eşitleme flows')
  if (withFullStockRow) await until(() => container.querySelector('[data-flow="full-stock-reconcile"]'), 'the full stock flow row')
  await settle()
}
const lifecycle = (resourceType: string, healthStatus: string, consecutiveFailureCount = 0) => ({ id: `p-${resourceType}`, resourceType, intervalSeconds: 1800, overlapSeconds: 0, jitterSeconds: 0, enabled: true, version: 1, lastSuccessAt: '2026-12-04T16:15:09Z', lastModifiedWatermark: null, healthStatus, consecutiveFailureCount, requiresExternalWrites: false })

describe('integration settings parity', () => {
  it.each(marketplaces)('%s has the common sections in the same order', async platformCode => {
    await renderFor(platformCode)
    const labels = navLabels()
    for (const label of ['Genel Bakış', 'Veri Eşitleme', 'Pazaryerine Yazma', 'Faturalama', 'Mağaza ve Kimlik'])
      expect(labels.some(text => text.includes(label))).toBe(true)
    const common = ['Genel Bakış', 'Veri Eşitleme', 'Pazaryerine Yazma', 'Faturalama', 'Mağaza ve Kimlik'].map(label => labels.findIndex(text => text.includes(label)))
    expect(common).toEqual([...common].sort((left, right) => left - right))
  })

  it.each(marketplaces)('%s overview has its two cards and the summary column names both write modes', async platformCode => {
    await renderFor(platformCode)
    const pane = container.querySelector('.cs-pane')!.textContent ?? ''
    for (const part of ['Akış Sağlığı', 'Dikkat İsteyenler']) expect(pane).toContain(part)
    const summary = container.querySelector('.cs-summary')!.textContent ?? ''
    for (const part of ['Durum', 'Ortam', 'Kimlik Bilgisi', 'Son Doğrulama', 'Pazaryerine Yazma', 'Bağlantıyı Test Et']) expect(summary).toContain(part)
    expect(summary).toContain('Otomatik: ')
    expect(summary).toContain('Manuel: ')
  })

  it('keeps the summary column beside every tab and its Webhook shortcut opens Veri Eşitleme', async () => {
    await renderFor('TRENDYOL')
    openSection('Mağaza ve Kimlik')
    expect(container.querySelector('.cs-summary')).not.toBeNull()
    const shortcut = Array.from(container.querySelectorAll<HTMLButtonElement>('.cs-quick button')).find(button => button.textContent === 'Webhook Ayarları')!
    act(() => { shortcut.click() })
    expect(container.querySelector('.cs-tabs [role="tab"][aria-selected="true"]')!.textContent).toContain('Veri Eşitleme')
  })

  it.each(marketplaces)('%s splits Pazaryerine Yazma into Automatic and Manual', async platformCode => {
    await renderFor(platformCode)
    openSection('Pazaryerine Yazma')
    expect(container.querySelector('[data-external-write-group="automatic-external-writes"]')).not.toBeNull()
    expect(container.querySelector('[data-external-write-group="manual-external-writes"]')).not.toBeNull()
    expect(container.textContent).toContain('Dış Yazma Ana Anahtarı')
  })

  const marketplacesWithFull = marketplaces.filter(code => code !== 'SHOPIFY')

  it.each(marketplacesWithFull)('%s keeps the full stock panel closed under its flow row, opens it on a click and not on the switch', async platformCode => {
    await renderFor(platformCode)
    await openVeriEsitleme(true)
    const row =container.querySelector<HTMLElement>('[data-flow="full-stock-reconcile"]')!
    const name = row.querySelector<HTMLButtonElement>('.cs-fname')!
    expect(name.getAttribute('aria-expanded')).toBe('false')
    expect(row.textContent).toContain('Her gün 02:10')
    expect(document.querySelector('.rr-modal.fsr-window')).toBeNull()
    await act(async () => { row.querySelector<HTMLInputElement>('input[role=switch]')!.click() })
    await settle()
    expect(document.querySelector('.rr-modal.fsr-window')).toBeNull()
    await act(async () => { name.click() })
    await until(fullStockWindow, 'the full stock window')
    await settle()
    const panel = fullStockWindow()!
    expect(panel).not.toBeNull()
    expect(name.getAttribute('aria-expanded')).toBe('true')
    expect(panel.closest('.rr-modal')).not.toBeNull()
    expect(Array.from(panel.querySelectorAll('button')).map(button => button.textContent)).toContain('Şimdi Çalıştır')
    await act(async () => { document.querySelector<HTMLButtonElement>('.rr-modal .rr-icon-btn')!.click() })
    expect(document.querySelector('.rr-modal.fsr-window')).toBeNull()
    openSection('Pazaryerine Yazma')
    expect(document.querySelector('.rr-modal.fsr-window')).toBeNull()
  })

  it.each(['RUNNING', 'PAUSED', 'INCOMPLETE'])('keeps the full stock window closed for a %s run (the row shows the state) and opens it on a click', async status => {
    apiState.fullRun = { id: 'r1', connectionId: 'c1', status, trigger: 'MANUAL', planned: 100, zero: 10, neverSent: 0, units: 100, processed: 40, sent: 40, applied: 40, rejected: 0, unknown: 0, skipped: 0, remainingMinutes: 5, missing: 7, recoveryRunId: null, pauseReason: null, priceMode: 'STOCK_PRICE', priceHeld: 0, createdAt: '2026-12-02T01:00:00Z' }
    await renderFor('TRENDYOL')
    await openVeriEsitleme(true)
    expect(document.querySelector('.rr-modal.fsr-window')).toBeNull()
    const name = container.querySelector<HTMLElement>('[data-flow="full-stock-reconcile"]')!.querySelector<HTMLButtonElement>('.cs-fname')!
    if (status === 'RUNNING') expect(container.textContent).toContain('Sürüyor %40')
    if (status === 'INCOMPLETE') expect(container.textContent).toContain('Eksik Bitti (7 eksik)')
    await act(async () => { name.click() })
    await until(fullStockWindow, 'the full stock window')
    expect(fullStockWindow()).not.toBeNull()
  })

  it('opens the full stock panel from a deep link (?ac=tam-uzlastirma)', async () => {
    await renderFor('TRENDYOL', '?ac=tam-uzlastirma')
    await openVeriEsitleme()
    await until(fullStockWindow, 'the full stock window')
    expect(fullStockWindow()).not.toBeNull()
  })

  // Plan of 2 Dec 2026 (§9): one stock retry row, "Bekleyen Stok ve Fiyat Gönderimi"; the retired medium and daily rows the
  // server still lists are not shown.
  it.each(marketplaces)('%s shows one stock retry row and hides the retired medium and daily rows', async platformCode => {
    await renderFor(platformCode)
    await openVeriEsitleme()
    const text = container.textContent ?? ''
    expect(text.split('Bekleyen Stok ve Fiyat Gönderimi').length - 1).toBe(1)
    for (const retired of ['Kısa Stok Uzlaştırması', 'Orta Stok Uzlaştırması', 'Günlük Stok Uzlaştırması', 'STOCK_RECONCILE_MEDIUM', 'STOCK_RECONCILE_DAILY']) expect(text).not.toContain(retired)
  })

  // 3 Dec 2026: the medium order and return reconciliation is retired; the short and daily rows stay (Shopify's daily row
  // is named by its window like the others: it reads the last 90 days, only every three days), and the medium rows the server still lists are not shown.
  it.each(['TRENDYOL', 'N11', 'SHOPIFY'])('%s shows the short and daily order reconciliation and hides the retired medium rows', async platformCode => {
    await renderFor(platformCode)
    await openVeriEsitleme()
    const text = container.textContent ?? ''
    expect(text).toContain('Güncel Sipariş Kontrolü')
    expect(text).toContain('Geniş Sipariş Kontrolü')
    for (const retired of ['Orta Sipariş Uzlaştırması', 'Orta İade Uzlaştırması', 'ORDER_RECONCILE_MEDIUM', 'RETURN_RECONCILE_MEDIUM']) expect(text).not.toContain(retired)
  })

  it('PTT AVM manual writes have their own switch, saved on the MANUAL_WRITE policy', async () => {
    await renderFor('PTTAVM')
    openSection('Pazaryerine Yazma')
    const manual = container.querySelector('[data-external-write-group="manual-external-writes"]')!
    const toggle = manual.querySelector<HTMLInputElement>('input[type="checkbox"]')!
    expect(toggle).not.toBeNull()
    expect(toggle.checked).toBe(true)
    expect(toggle.disabled).toBe(false)
    const manualHint = manual.querySelector<HTMLButtonElement>('button.title-hint')!
    expect(document.getElementById(manualHint.getAttribute('aria-describedby')!)?.textContent).toContain('satıcı panelinden')
    const automatic = container.querySelector('[data-external-write-group="automatic-external-writes"]')!
    expect(automatic.querySelector('input[type="checkbox"]')).not.toBeNull()
    await act(async () => { toggle.click() })
    await settle()
    const saves = apiState.calls.filter(call => call.method === 'PUT')
    expect(saves.map(call => call.path)).toEqual(['/connections/c1/external-write-group'])
    expect(JSON.parse(saves[0].body!)).toEqual({ enabled: false, policies: [{ resourceType: 'MANUAL_WRITE', version: 1 }] })
  })

  it.each(['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA'])('%s manual group stays on SHIPMENT_WRITE and RETURN_WRITE', async platformCode => {
    await renderFor(platformCode)
    openSection('Pazaryerine Yazma')
    const toggle = container.querySelector<HTMLInputElement>('[data-external-write-group="manual-external-writes"] input[type="checkbox"]')!
    await act(async () => { toggle.click() })
    await settle()
    const saves = apiState.calls.filter(call => call.method === 'PUT')
    expect(saves.map(call => call.path)).toEqual(['/connections/c1/external-write-group'])
    expect((JSON.parse(saves[0].body!) as { policies: Array<{ resourceType: string }> }).policies.map(policy => policy.resourceType).sort()).toEqual(['RETURN_WRITE', 'SHIPMENT_WRITE'])
  })

  // 18 Nov: the price/stock pair went as two parallel PUTs; one failed with 409 and PttAVM stayed half open.
  async function confirmAutomaticWrites() {
    const accept = Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Aç ve Sonrakileri Gönder')!
    expect(accept).toBeDefined()
    await act(async () => { accept.click() })
    await settle()
  }

  it('switches the automatic price/stock pair in one request with both versions', async () => {
    await renderFor('PTTAVM')
    openSection('Pazaryerine Yazma')
    const toggle = container.querySelector<HTMLInputElement>('[data-external-write-group="automatic-external-writes"] input[type="checkbox"]')!
    await act(async () => { toggle.click() })
    await settle()
    await confirmAutomaticWrites()
    const saves = apiState.calls.filter(call => call.method === 'PUT')
    expect(saves.map(call => call.path)).toEqual(['/connections/c1/external-write-group'])
    expect(JSON.parse(saves[0].body!)).toEqual({ enabled: true, policies: [{ resourceType: 'PRICE_WRITE', version: 1 }, { resourceType: 'STOCK_WRITE', version: 1 }] })
  })

  // The sends of a new store switched off before its first one: on again nothing goes at once, and the question says what happens instead.
  it('says that a first send still waits for the reads when it is switched on again', async () => {
    apiState.firstSendState = 'OFF'
    await renderFor('TRENDYOL')
    openSection('Pazaryerine Yazma')
    const toggle = container.querySelector<HTMLInputElement>('[data-external-write-group="automatic-external-writes"] input[type="checkbox"]')!
    await act(async () => { toggle.click() })
    await settle()
    expect(document.body.textContent).toContain('Bu mağazada ilk gönderim henüz yapılmadı')
    await act(async () => { Array.from(document.body.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Aç')!.click() })
    await settle()
    expect(apiState.calls.filter(call => call.method === 'PUT').map(call => call.path)).toEqual(['/connections/c1/external-write-group'])
  })

  it('a double click on a write switch sends one request', async () => {
    await renderFor('TRENDYOL')
    openSection('Pazaryerine Yazma')
    const toggle = container.querySelector<HTMLInputElement>('[data-external-write-group="manual-external-writes"] input[type="checkbox"]')!
    await act(async () => { toggle.click(); toggle.click() })
    await settle()
    expect(apiState.calls.filter(call => call.method === 'PUT')).toHaveLength(1)
  })

  it('a conflict reloads the policies so the page shows what the server holds', async () => {
    apiState.groupConflict = true
    await renderFor('N11')
    openSection('Pazaryerine Yazma')
    const reads = () => apiState.calls.filter(call => call.method === 'GET' && call.path.endsWith('/sync-policies')).length
    const before = reads()
    const toggle = container.querySelector<HTMLInputElement>('[data-external-write-group="automatic-external-writes"] input[type="checkbox"]')!
    await act(async () => { toggle.click() })
    await settle()
    await confirmAutomaticWrites()
    await settle()
    expect(apiState.calls.filter(call => call.method === 'PUT')).toHaveLength(1)
    expect(reads()).toBeGreaterThan(before)
    expect(toggle.disabled).toBe(false)
  })

  it('Hepsiburada invoicing turns on from its own Faturalama section', async () => {
    await renderFor('HEPSIBURADA')
    openSection('Faturalama')
    const toggle = container.querySelector<HTMLInputElement>('.invoice-creation-setting-panel input[role="switch"]')!
    expect(toggle.disabled).toBe(false)
    expect(toggle.checked).toBe(false)
    await act(async () => { toggle.click() })
    await settle()
    const save = apiState.calls.find(call => call.path === '/connections/c1' && call.method === 'PATCH')!
    expect(JSON.parse(save.body!)).toMatchObject({ invoiceCreationEnabled: true })
  })

  it('Trendyol has the one switch too, with a warning about a second invoice', async () => {
    await renderFor('TRENDYOL')
    openSection('Faturalama')
    expect(container.querySelectorAll('.invoice-creation-setting-panel input[role="switch"]')).toHaveLength(1)
    expect(container.textContent).toContain('yoksa aynı siparişe iki fatura çıkabilir')
  })

  it('Shopify shows a Faturalama switch the seller can turn on', async () => {
    await renderFor('SHOPIFY')
    openSection('Faturalama')
    const toggle = container.querySelector<HTMLInputElement>('.invoice-creation-setting-panel input[role="switch"]')!
    expect(toggle.disabled).toBe(false)
    expect(container.textContent).not.toContain('sözleşmesi henüz doğrulanmadı')
  })

  const tracking = () => container.querySelector<HTMLInputElement>('.invoice-tracking-setting-panel input[role="switch"]')!

  it.each(marketplaces)('%s has Fatura Takibi under Faturalama, on until the seller turns it off, and saves it alone', async platformCode => {
    await renderFor(platformCode)
    openSection('Faturalama')
    expect(tracking().checked).toBe(true)
    expect(tracking().disabled).toBe(false)
    await act(async () => { tracking().click() })
    await settle()
    const saves = apiState.calls.filter(call => call.method !== 'GET')
    expect(saves.map(call => [call.method, call.path])).toEqual([['PATCH', '/connections/c1']])
    expect(JSON.parse(saves[0].body!)).toEqual({ displayName: `${platformCode} Mağaza`, invoiceTrackingEnabled: false })
    expect(tracking().checked).toBe(false)
    expect(container.querySelector('.invoice-tracking-setting-panel')!.textContent).toContain('sayılarına girmez')
  })

  it('locks Fatura Takibi on, with the reason, while Fatura Oluşturma is on', async () => {
    apiState.invoiceTrackingStored = false
    apiState.invoiceCreationEnabled = true
    await renderFor('N11')
    openSection('Faturalama')
    expect(tracking().checked).toBe(true)
    expect(tracking().disabled).toBe(true)
    expect(container.querySelector('.invoice-tracking-setting-panel')!.textContent).toContain('Fatura oluşturma açıkken fatura takibi kapatılamaz.')
  })

  it('shows the seller\'s own choice again once Fatura Oluşturma is turned off', async () => {
    apiState.invoiceTrackingStored = false
    apiState.invoiceCreationEnabled = true
    await renderFor('N11')
    openSection('Faturalama')
    await act(async () => { container.querySelector<HTMLInputElement>('.invoice-creation-setting-panel input[role="switch"]')!.click() })
    await settle()
    expect(tracking().checked).toBe(false)
    expect(tracking().disabled).toBe(false)
  })

  // Live 6 Dec 2026: "Açık İade Takibi · Beklemede · Açık iade yok" stood under Dikkat İsteyenler with no open return.
  const attentionCard = () => Array.from(container.querySelectorAll('.cs-card')).find(card => card.querySelector('.cs-label')?.textContent === 'Dikkat İsteyenler')!
  const statusCard = () => Array.from(container.querySelectorAll('.cs-card')).find(card => card.querySelector('.cs-label')?.textContent === 'Akış Durumları')!
  const tabBadges = () => Array.from(container.querySelectorAll('.cs-tabs [role="tab"] .rv-tab-count')).map(badge => badge.textContent)

  it.each(['HEPSIBURADA', 'TRENDYOL', 'PAZARAMA'])('%s lists an idle open-return or open-order scan as waiting, not under Dikkat İsteyenler, and counts nothing', async platformCode => {
    apiState.extraPolicies = [lifecycle('RETURN_LIFECYCLE', 'PAUSED_NO_OPEN_RETURNS'), lifecycle('ORDER_LIFECYCLE', 'PAUSED_NO_OPEN_PACKAGES')]
    await renderFor(platformCode)
    expect(attentionCard().textContent).toContain('Akış Sorunsuz')
    expect(attentionCard().querySelector('.cs-issue')).toBeNull()
    const waiting = Array.from(statusCard().querySelectorAll('.cs-issue')).filter(row => row.textContent?.includes('Beklemede (açık'))
    expect(waiting.length).toBeGreaterThan(0)
    for (const row of waiting) expect(row.querySelector('svg')!.getAttribute('aria-label')).toBe('Beklemede')
    expect(container.querySelector('[aria-label="Eşlenmedi"]')).toBeNull()
    expect(tabBadges()).toEqual([])
    openSection('Veri Eşitleme')
    const chip = (label: string) => Array.from(container.querySelectorAll('.cs-chip')).find(button => button.textContent?.startsWith(label))!.querySelector('b')!.textContent
    expect(chip('Dikkat')).toBe('0')
  })

  // Coordinator, 6 Dec 2026: a control that waits for the owner's approval or decision needs him, so it is attention.
  const ownerRun = (extra: Record<string, unknown>) => ({ id: 'r', connectionId: 'c1', status: 'COMPLETED', trigger: 'SCHEDULED', planned: 10, zero: 0, neverSent: 0, units: 10, processed: 10, sent: 10, applied: 10, rejected: 0, unknown: 0, skipped: 0, remainingMinutes: 0, pauseReason: null, createdAt: '2026-12-06T01:10:00Z', completedAt: '2026-12-06T01:40:00Z', priceMode: 'STOCK_PRICE', priceHeld: 0, priceHeldReason: null, paceHalved: false, missing: 0, recoveryRunId: null, mode: 'FULL', nightly: null, ...extra })
  it.each([
    ['prices held by the guard', { priceHeld: 10, priceHeldReason: 'PRICE_GUARD' }, 'Fiyat Onayı Bekliyor'],
    ['a paused run', { status: 'PAUSED', completedAt: null, pauseReason: 'Son partide reddedilen çok.' }, 'Duraklatıldı'],
  ])('lists %s under Dikkat İsteyenler and counts it in the badges and the Dikkat chip', async (_name, extra, label) => {
    apiState.fullRun = ownerRun(extra)
    await renderFor('HEPSIBURADA')
    const rows = Array.from(attentionCard().querySelectorAll('.cs-issue'))
    expect(rows).toHaveLength(1)
    expect(rows[0].textContent).toContain(label)
    expect(rows[0].querySelector('svg')!.getAttribute('aria-label')).toBe('Kararınızı bekliyor')
    expect(tabBadges()).toEqual(['1', '1'])
    openSection('Veri Eşitleme')
    const chip = Array.from(container.querySelectorAll('.cs-chip')).find(button => button.textContent?.startsWith('Dikkat'))!
    expect(chip.querySelector('b')!.textContent).toBe('1')
  })

  it('lists an hourly round over the difference cap as a stopped round that needs attention, not as a decision to give', async () => {
    apiState.fullRun = ownerRun({ nightly: { breaker: 'DIFF_CAP', breakerLabel: 'Fark sayısı tavanın üstünde', awaitingApproval: true } })
    await renderFor('HEPSIBURADA')
    const rows = Array.from(attentionCard().querySelectorAll('.cs-issue'))
    expect(rows).toHaveLength(1)
    expect(rows[0].textContent).toContain('Tur Durduruldu')
    expect(rows[0].textContent).not.toContain('Onay Bekliyor')
    expect(rows[0].querySelector('svg')!.getAttribute('aria-label')).toBe('Dikkat gerekiyor')
    expect(tabBadges()).toEqual(['1', '1'])
  })

  it('does not ask for attention while the stock and price control waits for its first run', async () => {
    await renderFor('HEPSIBURADA')
    expect(attentionCard().textContent).toContain('Akış Sorunsuz')
    expect(tabBadges()).toEqual([])
  })

  it('still lists the open-return scan under Dikkat İsteyenler when it is late, and every counter agrees', async () => {
    apiState.extraPolicies = [lifecycle('RETURN_LIFECYCLE', 'OFFLINE', 2)]
    await renderFor('HEPSIBURADA')
    const rows = Array.from(attentionCard().querySelectorAll('.cs-issue'))
    expect(rows.map(row => row.querySelector('b')?.textContent)).toEqual(['Açık İade Takibi'])
    expect(rows[0].querySelector('svg')!.getAttribute('aria-label')).toBe('Dikkat gerekiyor')
    expect(tabBadges()).toEqual(['1', '1'])
    openSection('Veri Eşitleme')
    const chip = Array.from(container.querySelectorAll('.cs-chip')).find(button => button.textContent?.startsWith('Dikkat'))!
    expect(chip.querySelector('b')!.textContent).toBe('1')
  })
})

describe('switching the flows of a connection', () => {
  const groupButton = (group: string) => Array.from(container.querySelectorAll('.cs-fgroup')).find(row => row.querySelector('b')?.textContent === group)!.querySelector('button')!
  const flowSaves = () => apiState.calls.filter(call => call.method === 'PUT').map(call => call.path.split('/').at(-1)).sort()

  // L47-4, L48-04: one refused flow used to leave the others switched and the notice without a name.
  it('names the flow Tümünü Kapat could not close and closes the others', async () => {
    apiState.refused = ['ORDER_RECONCILE_DAILY']
    await renderFor('TRENDYOL')
    await openVeriEsitleme(true)
    expect(groupButton('Kontrol Akışları').textContent).toBe('Tümünü Kapat')
    await act(async () => { groupButton('Kontrol Akışları').click() })
    await settle()
    expect(flowSaves()).toEqual(['ORDER_RECONCILE_DAILY', 'ORDER_RECONCILE_SHORT', 'RETURN_RECONCILE_DAILY', 'STOCK_RECONCILE_SHORT', 'schedule'])
    expect(document.body.textContent).toContain('Bazı Akışlar Kapatılamadı')
    expect(document.body.textContent).toContain('Kapatılamayan akışlar: Geniş Sipariş Kontrolü: Kayıt başka bir oturumda değişti.')
    expect(document.body.textContent).not.toContain('Güncel Sipariş Kontrolü:')
  })

  it('leaves out of Tümünü Aç what cannot open while external writes are off, and saves only what changes', async () => {
    apiState.externalWritesEnabled = false
    apiState.overrides = { STOCK_RECONCILE_SHORT: { enabled: false, requiresExternalWrites: true }, ORDER_RECONCILE_SHORT: { enabled: false } }
    await renderFor('TRENDYOL')
    await openVeriEsitleme(true)
    expect(groupButton('Kontrol Akışları').textContent).toBe('Tümünü Aç')
    await act(async () => { groupButton('Kontrol Akışları').click() })
    await settle()
    expect(flowSaves()).toEqual(['ORDER_RECONCILE_SHORT'])
    expect(document.body.textContent).toContain('Kontrol Akışları Açıldı')
  })

  // L48-04: a group with nothing to switch offered Tümünü Kapat and said it was closed.
  it('offers no Tümünü Aç / Kapat for a group none of whose flows can open', async () => {
    apiState.externalWritesEnabled = false
    apiState.overrides = Object.fromEntries(['ORDER_RECONCILE_DAILY', 'ORDER_RECONCILE_SHORT', 'RETURN_RECONCILE_DAILY', 'STOCK_RECONCILE_SHORT'].map(type => [type, { enabled: false, requiresExternalWrites: true }]))
    await renderFor('TRENDYOL')
    await openVeriEsitleme()
    const group = Array.from(container.querySelectorAll('.cs-fgroup')).find(row => row.querySelector('b')?.textContent === 'Kontrol Akışları')!
    expect(group.querySelector('button')).toBeNull()
  })

  // L47-11: the switch of a half open group asked for opening, which is refused here, so it was disabled.
  it('closes a half open write group while external writes are off', async () => {
    apiState.externalWritesEnabled = false
    apiState.overrides = { PRICE_WRITE: { enabled: true } }
    await renderFor('SHOPIFY')
    openSection('Pazaryerine Yazma')
    const toggle = container.querySelector<HTMLInputElement>('[data-external-write-group="automatic-external-writes"] input[type="checkbox"]')!
    expect(toggle.disabled).toBe(false)
    await act(async () => { toggle.click() })
    await settle()
    const saves = apiState.calls.filter(call => call.method === 'PUT')
    expect(saves).toHaveLength(1)
    expect(JSON.parse(saves[0].body!)).toMatchObject({ enabled: false, policies: [{ resourceType: 'PRICE_WRITE' }, { resourceType: 'STOCK_WRITE' }] })
  })

  // L48-10, L48-19: the nightly link check keeps its own window whatever its stored interval is.
  it('offers no cadence for Yayın Kontrolü, and still offers one for the other flows', async () => {
    apiState.extraPolicies = [lifecycle('LISTING_VERIFY', 'HEALTHY')]
    await renderFor('TRENDYOL')
    await openVeriEsitleme()
    const open = async (name: string) => act(async () => { Array.from(container.querySelectorAll<HTMLButtonElement>('.cs-fname')).find(button => button.textContent?.includes(name))!.click() })
    await open('Yayın Kontrolü')
    expect(document.querySelector('.sync-policy-modal')!.textContent).toContain('Otomatik Çalışma')
    expect(document.querySelector('.sync-policy-modal')!.textContent).not.toMatch(/Kontrol Sıklığı|Tekrar Payı/)
    await act(async () => { document.querySelector<HTMLButtonElement>('.sync-policy-modal .rr-icon-btn')!.click() })
    await open('Sipariş Çekimi')
    expect(document.querySelector('.sync-policy-modal')!.textContent).toContain('Kontrol Sıklığı')
  })

  it('shows no Diğer Akışlar row for the package and return writes PttAVM does not have', async () => {
    await renderFor('PTTAVM')
    await openVeriEsitleme()
    expect(container.textContent).not.toMatch(/Kargo ve Etiket İşlemleri|İade Kararları/)
  })
})

// Admin Paneli › Yönet › Paneline Gir (owner, 1 Jan 2027): the administrator changes the settings of a firm's store; its invoice switches stay locked.
describe('the settings of a firm\'s store in the support view', () => {
  beforeEach(() => setSupportView({ tenantName: 'Örnek Butik', endsAt: '2027-01-01T13:00:00Z' }))
  afterEach(() => setSupportView(null))
  const writes = () => apiState.calls.filter(call => ['PUT', 'PATCH'].includes(call.method)).map(call => call.path)
  const dialog = () => document.querySelector('.rv-confirm-dialog')
  const answer = async (label: string) => { await act(async () => { Array.from(document.querySelectorAll<HTMLButtonElement>('.rv-confirm-dialog button')).find(button => button.textContent === label)!.click() }); await settle() }
  const masterSwitch = () => container.querySelector<HTMLInputElement>('.integration-write-toggle input')!

  it('marks the settings as open and the invoice switches as closed', async () => {
    apiState.extraPolicies = [lifecycle('ORDER_INVOICE_RECONCILIATION', 'HEALTHY')]
    await renderFor('TRENDYOL')
    openSection('Pazaryerine Yazma')
    expect(masterSwitch().dataset.write).toBe('setting')
    openSection('Faturalama')
    expect(container.querySelector<HTMLInputElement>('.invoice-creation-setting-panel input')!.dataset.write).toBe('true')
    openSection('Mağaza ve Kimlik')
    expect(Array.from(container.querySelectorAll<HTMLElement>('.cs-pane form [data-write]')).map(button => button.dataset.write)).toEqual(['setting', 'setting', 'setting'])
    await openVeriEsitleme()
    const marks = Array.from(container.querySelectorAll<HTMLInputElement>('.cs-frow input[data-write]'))
    expect(marks.filter(input => input.dataset.write === 'true').map(input => input.getAttribute('aria-label'))).toEqual(['Fatura Durumu Takibi akışını kapat'])
  })

  it('keeps every setting of the invoice provider closed', async () => {
    await renderFor('TRENDYOL_EFATURAM')
    for (const tab of Array.from(container.querySelectorAll<HTMLButtonElement>('.cs-tabs [role="tab"]'))) {
      act(() => tab.click())
      await settle()
      expect(container.querySelector('[data-write="setting"]')).toBeNull()
    }
  })

  it('says how many sizes the switch is about before it opens, and what closing it also closes', async () => {
    apiState.externalWritesEnabled = false
    apiState.overrides = { PRICE_WRITE: { enabled: true }, STOCK_WRITE: { enabled: true } }
    await renderFor('TRENDYOL')
    openSection('Pazaryerine Yazma')
    await act(async () => { masterSwitch().click() })
    await until(dialog, 'the question')
    expect(dialog()!.textContent).toContain('Açıldığı anda hiçbir şey gönderilmez.')
    expect(dialog()!.textContent).toContain('Bu mağazadaki 1.234 bedenin')
    await answer('Vazgeç')
    expect(writes()).toEqual([])
    act(() => root.unmount())
    apiState.externalWritesEnabled = true
    await renderFor('TRENDYOL')
    openSection('Pazaryerine Yazma')
    await act(async () => { masterSwitch().click() })
    await until(dialog, 'the question')
    expect(dialog()!.textContent).toContain('Otomatik fiyat ve stok gönderimi de kapanır.')
    await answer('Kapat')
    expect(writes()).toEqual(['/connections/c1'])
  })

  it('asks before the automatic sends and before a flow that sends, not before one that reads', async () => {
    apiState.overrides = { STOCK_RECONCILE_SHORT: { enabled: false }, ORDER_RECONCILE_SHORT: { enabled: false } }
    await renderFor('TRENDYOL')
    openSection('Pazaryerine Yazma')
    await act(async () => { container.querySelector<HTMLInputElement>('[data-external-write-group="automatic-external-writes"] input[type="checkbox"]')!.click() })
    await until(dialog, 'the question')
    expect(dialog()!.textContent).toContain('1.234 bedenin')
    await answer('Vazgeç')
    await openVeriEsitleme()
    const flow = (label: string) => container.querySelector<HTMLInputElement>(`input[aria-label="${label} akışını aç"]`)!
    await act(async () => { flow('Güncel Sipariş Kontrolü').click() })
    await settle()
    expect(dialog()).toBeNull()
    expect(writes()).toEqual(['/connections/c1/sync-policies/ORDER_RECONCILE_SHORT'])
    await act(async () => { flow('Bekleyen Stok ve Fiyat Gönderimi').click() })
    await until(dialog, 'the question')
    await answer('Aç')
    expect(writes()).toEqual(['/connections/c1/sync-policies/ORDER_RECONCILE_SHORT', '/connections/c1/sync-policies/STOCK_RECONCILE_SHORT'])
  })
})
