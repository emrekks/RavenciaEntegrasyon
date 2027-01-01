import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import type { ApiAnswer } from '../../../shared/api/api-answer'

// Lazy chunks: loaded before the tests, since settle() waits for requests and not for imports.
beforeAll(async () => { await Promise.all([import('./FirstSendPanel'), import('./InstantNotificationsPanel')]) })

const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; method: string; body?: string }>, unanswered: [] as string[], version: 4, writes: false, keysSaved: true, opening: {} as Partial<ApiAnswer<'getConnectionsById'>>, hold: null as string | null, previewFails: false, credentialFailure: null as null | { code: string; message: string; fields?: Record<string, string[]> } }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  // Every answer is typed by the API contract (generated/api-types.ts): when the contract moves, typecheck fails here.
  const connection = (): ApiAnswer<'getConnectionsById'> => (
    {
      id: 'c1',
      publicId: 'c1',
      platformCode: 'TRENDYOL',
      environment: 'STAGE',
      displayName: 'Trendyol Test',
      externalStoreId: '9999',
      status: 'ACTIVE',
      apiVersion: 'V2',
      lastTestedAt: null,
      lastSuccessAt: null,
      lastErrorCode: null,
      hasCredential: apiState.keysSaved,
      externalWritesEnabled: apiState.writes,
      version: apiState.version,
      invoiceCreationEnabled: false,
      n11ShipmentTemplate: null,
      n11PreparingDay: null,
      disabledAt: null,
      lastErrorAt: null,
      webhookNotice: null,
      webhookNoticeCode: null,
      invoiceTrackingEnabled: true,
      opensItself: false, storeIdEditable: false, firstSendState: null, firstSendAt: null, check: null,
      ...apiState.opening
    }
  )
  const at = '2026-12-01T09:00:00Z'
  const notifications: ApiAnswer<'getConnectionsByIdInstantNotifications'> = {
    state: 'OFF', endpoint: 'https://panel.example.invalid/hooks/c1', registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: null, setup: null, lastRejectedAt: null, lastRejectedReason: null,
    previousPreparedAt: null, adoptableFrom: null, routeOnly: false, previousLastReceivedAt: null, previousLastRefusedAt: null, previousClosedByHandAt: null
  }
  const priceOffers: ApiAnswer<'getConnectionsByIdPanelPriceOffers'> = {
    connectionId: 'c1', platformCode: 'TRENDYOL', opensOffers: false, automaticWritesOpen: false, linkedWithoutOffer: 0, openable: 0, missingPanelPrice: 0, missingVat: 0, following: 0, followingAtOtherPrice: 0,
    followingWithoutPanelPrice: 0, customPrice: 0, differences: [], priceChangesOnFirstStockSend: 0
  }
  const syncPolicies: ApiAnswer<'getConnectionsByIdSyncPolicies'> = []
  const firstSend: ApiAnswer<'getConnectionsByIdFirstSend'> = {
    state: 'SCHEDULED', startsAt: '2026-12-31T12:40:00Z', products: 1240, priceProducts: 38, stockProducts: 1210, soldOutProducts: 4, moreItems: 1239, hold: null,
    items: [{ productId: 'p1', variantId: 'v1', productName: 'Keten Gömlek', sku: 'KG-01-M', priceBefore: 499.9, price: 549.9, stockBefore: null, stock: 0 }]
  }
  const capabilities: ApiAnswer<'getConnectionsByIdCapabilities'> = []
  const writePermission: ApiAnswer<'getConnectionsByIdWritePermission'> = { connectionId: 'c1', platformCode: 'TRENDYOL', evaluatedAt: at, lines: [], note: '' }
  const monitor: ApiAnswer<'getPriceStockMonitor'> = { generatedAt: at, connections: [] }
  const fullStock: ApiAnswer<'getConnectionsFullStockReconcile'> = []
  const fullReset: ApiAnswer<'getConnectionsByIdFullReset'> = { items: [{ scope: 'ORDERS', count: 3 }], keptProducts: 0, job: null }
  const deletePreview: ApiAnswer<'getConnectionsByIdDeepDelete'> = { removedProducts: 4, keptProducts: 1648 }
  const security: ApiAnswer<'getAuthSecurityStatus'> = { totpState: 'DISABLED', recoveryCodesRemaining: 0, mfaRequired: false }
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    apiState.calls.push({ path, method, body: typeof init?.body === 'string' ? init.body : undefined })
    if (path === '/connections/c1/credential' && method === 'PUT') {
      if (apiState.credentialFailure) throw new original.ApiRequestError(apiState.credentialFailure.message, 422, apiState.credentialFailure.code, apiState.credentialFailure.fields)
      apiState.version += 1
      return connection()
    }
    if (path === '/connections/c1' && (method === 'GET' || method === 'PATCH')) return connection()
    if (path === '/connections/c1/first-send' && method === 'POST') return { ...firstSend, state: 'STARTING' }
    if (path === '/connections/c1/test-jobs' && method === 'POST') return { succeeded: true }
    if (path === '/connections' && method === 'POST') { apiState.keysSaved = !(JSON.parse(String(init?.body)) as { platformCode: string }).platformCode.startsWith('TRENDYOL'); return connection() }
    if (method === 'GET') {
      if (path === '/connections/c1/first-send') return { ...firstSend, hold: apiState.hold }
      if (path === '/connections/c1/sync-policies') return syncPolicies
      if (path === '/connections/c1/capabilities') return capabilities
      if (path === '/connections/c1/instant-notifications') return notifications
      if (path === '/connections/c1/panel-price-offers') return priceOffers
      if (path === '/connections/c1/write-permission') return writePermission
      if (path === '/connections/c1/full-reset') return fullReset
      if (path === '/connections/c1/deep-delete' && apiState.previewFails) throw new original.ApiRequestError('Sayılamadı', 500, 'INTERNAL_ERROR')
      if (path === '/connections/c1/deep-delete') return deletePreview
      if (path === '/price-stock-monitor') return monitor
      if (path === '/auth/security-status') return security
      if (path === '/connections/full-stock-reconcile?connectionId=c1') return fullStock
    }
    // An unanswered call fails its test (afterEach): a screen reading a new endpoint needs its contract answer here.
    apiState.unanswered.push(`${method} ${path}`)
    throw new Error(`Test API fixture does not handle ${method} ${path}`)
  }
  const api = vi.fn(respond)
  return { ...original, hubApi: api, hubPoll: api, loadAllPages: vi.fn(async (): Promise<ApiAnswer<'getConnections'>> => ({ items: [connection()], nextCursor: null, hasMore: false, totalCount: null, supportedFilters: null })) }
})

import { IntegrationDetailPage, IntegrationDetailRedirect, IntegrationsPage } from './IntegrationPages'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

const settle = () => settleWhileBusy(client, 1, 20)

function setValue(element: HTMLInputElement, value: string) {
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(element, value)
  element.dispatchEvent(new Event('input', { bubbles: true }))
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.calls = []
  apiState.unanswered = []
  apiState.version = 4
  apiState.writes = false
  apiState.keysSaved = true
  apiState.opening = {}
  apiState.hold = null
  apiState.credentialFailure = null
  apiState.previewFails = false
  Element.prototype.scrollIntoView = vi.fn()
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  client?.clear()
  container.remove()
  expect(apiState.unanswered).toEqual([])
})

async function renderPage() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/integrations/c1']}><Routes><Route path="/integrations/:id" element={<IntegrationDetailPage />} /></Routes></MemoryRouter></QueryClientProvider>)
  })
  await settle()
  await settle()
}

function openSection(label: string) {
  const tab = Array.from(container.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent?.includes(label))!
  act(() => { tab.click() })
}

function credentialForm() {
  openSection('Mağaza ve Kimlik')
  return container.querySelector<HTMLInputElement>('input[name="apiKey"]')!.form!
}

describe('IntegrationDetailPage of a store that opens by itself (31 Dec 2026)', () => {
  it('says the store is connected once its first keys passed, with no Test Et or Aktifleştir step', async () => {
    apiState.opening = { opensItself: true, status: 'DRAFT' }
    await renderPage()
    apiState.opening = { opensItself: false, status: 'ACTIVE' }
    const form = credentialForm()
    act(() => {
      setValue(form.querySelector<HTMLInputElement>('input[name="apiKey"]')!, 'key')
      setValue(form.querySelector<HTMLInputElement>('input[name="apiSecret"]')!, 'secret')
    })
    await act(async () => { form.requestSubmit() })
    await settle()
    expect(container.textContent).toContain('Mağaza Bağlandı')
    expect(container.textContent).toContain('Siparişler okunmaya başladı')
    expect(container.textContent).not.toContain('Aktifleştir')
  })

  it('marks the boxes a refused save names', async () => {
    apiState.credentialFailure = { code: 'CREDENTIAL_CHECK_REFUSED', message: 'Kabul edilmedi.', fields: { credential: ['x'] } }
    await renderPage()
    const form = credentialForm()
    expect(form.querySelector('[aria-invalid]')).toBeNull()
    act(() => {
      setValue(form.querySelector<HTMLInputElement>('input[name="apiKey"]')!, 'key')
      setValue(form.querySelector<HTMLInputElement>('input[name="apiSecret"]')!, 'secret')
    })
    await act(async () => { form.requestSubmit() })
    await settle()
    expect(form.querySelectorAll('[aria-invalid="true"]')).toHaveLength(2)
  })

  it('lists what the first send changes and starts it when its owner says so', async () => {
    apiState.opening = { firstSendState: 'SCHEDULED', firstSendAt: '2026-12-31T12:40:00Z' }
    await renderPage()
    expect(container.querySelector('.cs-pane')!.textContent).toContain('Saat 15:40 başlar')
    openSection('Pazaryerine Yazma')
    await settle()
    const panel = container.querySelector('[aria-label="İlk fiyat ve stok gönderimi"]')!
    expect(panel.textContent).toContain('Gönderim saat 15:40 kendiliğinden başlar.')
    expect(Array.from(panel.querySelectorAll('dl > div')).map(fact => fact.textContent)).toEqual(['Değişecek Ürün1.240', 'Fiyatı Değişecek38', 'Stoğu Değişecek1.210', 'Bedeni Tükenecek4'])
    expect(panel.querySelector('tbody tr')!.textContent).toBe('Keten GömlekKG-01-M₺499,90₺549,900')
    expect(panel.textContent).toContain('1.239 beden daha değişecek')
    await act(async () => { Array.from(panel.querySelectorAll('button')).find(button => button.textContent === 'Hemen Başlat')!.click() })
    await settle()
    expect(apiState.calls.some(call => call.path === '/connections/c1/first-send' && call.method === 'POST')).toBe(true)
  })

  it('says which prices keep the first send from starting by itself', async () => {
    apiState.opening = { firstSendState: 'SCHEDULED', firstSendAt: null }
    apiState.hold = '2 ürünün fiyatı yarıdan aza düşüyor ya da iki katını aşıyor.'
    await renderPage()
    expect(container.querySelector('.cs-pane')!.textContent).toContain('Onayınızı bekliyor')
    openSection('Pazaryerine Yazma')
    await settle()
    const panel = container.querySelector('[aria-label="İlk fiyat ve stok gönderimi"]')!
    expect(panel.textContent).toContain('Gönderim siz başlatınca başlar.')
    expect(panel.textContent).toContain('2 ürünün fiyatı yarıdan aza düşüyor ya da iki katını aşıyor')
  })

  it('says what the first send waits for while the store is being read, without asking for numbers', async () => {
    apiState.opening = { firstSendState: 'ORDERS' }
    await renderPage()
    openSection('Pazaryerine Yazma')
    await settle()
    const panel = container.querySelector('[aria-label="İlk fiyat ve stok gönderimi"]')!
    expect(panel.textContent).toContain('siparişleri ilk kez okunuyor')
    expect(Array.from(panel.querySelectorAll('button')).map(button => button.textContent)).toEqual(['Otomatik Gönderimi Kapat'])
    expect(apiState.calls.some(call => call.path === '/connections/c1/first-send')).toBe(false)
  })

  it('shows a sending switched off before the first send as off, with nothing waiting', async () => {
    apiState.opening = { firstSendState: 'OFF' }
    await renderPage()
    expect(container.querySelector('.cs-pane')!.textContent).not.toContain('İlk Fiyat ve Stok Gönderimi')
    openSection('Pazaryerine Yazma')
    await settle()
    expect(container.querySelector('[aria-label="İlk fiyat ve stok gönderimi"]')).toBeNull()
    expect(container.textContent).not.toContain('İlk okuma bitince başlar')
  })
})

describe('IntegrationDetailPage credentials (W10)', () => {
  it('saves with its own pending state, re-reads the card list and the connection and clears the secret fields', async () => {
    await renderPage()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    const form = credentialForm()
    act(() => {
      setValue(form.querySelector<HTMLInputElement>('input[name="apiKey"]')!, 'new-key')
      setValue(form.querySelector<HTMLInputElement>('input[name="apiSecret"]')!, 'new-secret')
    })
    await act(async () => { form.requestSubmit() })
    await settle()

    const save = apiState.calls.find(call => call.path === '/connections/c1/credential')!
    expect(save.method).toBe('PUT')
    expect(JSON.parse(save.body!)).toEqual({ apiKey: 'new-key', apiSecret: 'new-secret' })
    const keys = invalidate.mock.calls.map(([filters]) => JSON.stringify(filters?.queryKey))
    expect(keys).toContain(JSON.stringify(['connection', 'c1']))
    expect(keys).toContain(JSON.stringify(['connections']))
    expect(form.querySelector<HTMLInputElement>('input[name="apiSecret"]')!.value).toBe('')
    // One step (owner, 5 Dec 2026): the server checked the keys and the store stayed active; no Aktifleştir is asked.
    expect(container.textContent).toContain('Kaydedildi, Bağlantı Aktif')
    expect(container.textContent).toContain('Trendyol yeni kimlik bilgilerini doğruladı; bilgiler şifreli kaydedildi ve bağlantı aktif.')
    expect(container.textContent).not.toMatch(/Aktifleştir/)
  })

  it('shows the marketplace refusal and keeps the typed values when the new keys were not saved', async () => {
    apiState.credentialFailure = { code: 'CREDENTIAL_CHECK_REFUSED', message: 'Trendyol yeni kimlik bilgilerini kabul etmedi; bilgiler kaydedilmedi, bağlantı mevcut bilgilerle çalışmaya devam ediyor. Pazaryerinin yanıtı: 401 Unauthorized.' }
    await renderPage()
    const form = credentialForm()
    act(() => {
      setValue(form.querySelector<HTMLInputElement>('input[name="apiKey"]')!, 'wrong-key')
      setValue(form.querySelector<HTMLInputElement>('input[name="apiSecret"]')!, 'wrong-secret')
    })
    await act(async () => { form.requestSubmit() })
    await settle()

    expect(container.textContent).toContain('Kimlik Bilgisi Kabul Edilmedi')
    expect(container.textContent).toContain('Pazaryerinin yanıtı: 401 Unauthorized')
    expect(form.querySelector<HTMLInputElement>('input[name="apiKey"]')!.value).toBe('wrong-key')
  })

  // P-5 (30 Oct 2026): the store and environment cannot change; the form saves the name and points to a new connection.
  it('shows the store without editing it, saves only the name and points to a new connection', async () => {
    await renderPage()
    openSection('Mağaza ve Kimlik')
    const store = Array.from(container.querySelectorAll<HTMLInputElement>('.cs-form-grid input')).find(input => input.value === '9999')!
    expect(store.readOnly).toBe(true)
    // The lock is explained behind the store field's help mark, which the field names.
    const lock = document.getElementById(store.getAttribute('aria-describedby')!)!
    expect(lock.textContent).toContain('Ortam ve mağaza bağlantı eklenirken belirlenir, sonradan değiştirilemez')
    expect(lock.querySelector('a')!.getAttribute('href')).toBe('/integrations?yeni=1')

    const name = container.querySelector<HTMLInputElement>('.cs-form-grid input:not([readonly])')!
    act(() => setValue(name, 'Trendyol Yeni Ad'))
    await act(async () => { name.form!.requestSubmit() })
    await settle()
    const save = apiState.calls.find(call => call.path === '/connections/c1' && call.method === 'PATCH')!
    expect(JSON.parse(save.body!)).toEqual({ displayName: 'Trendyol Yeni Ad' })
  })

  it('reads API Sağlık again when the master switch changes', async () => {
    apiState.writes = true
    await renderPage()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    openSection('Pazaryerine Yazma')
    const master = container.querySelector<HTMLInputElement>('.integration-write-toggle input[type="checkbox"]')!
    expect(master.checked).toBe(true)
    await act(async () => { master.click() })
    await settle()
    expect(apiState.calls.some(call => call.path === '/connections/c1' && call.method === 'PATCH')).toBe(true)
    const keys = invalidate.mock.calls.map(([filters]) => JSON.stringify(filters?.queryKey))
    expect(keys).toContain(JSON.stringify(['price-stock-monitor']))
    // The write diagnosis (ARC-012) is read again too: its warning never outlives what it warns about.
    expect(keys).toContain(JSON.stringify(queryKeys.writePermission('c1')))
  })

  it('names the environment in Turkish and offers the test order without a fixed store number (W32)', async () => {
    await renderPage()
    expect(container.textContent).toContain('Test Ortamı, Mağaza 9999')
    expect(container.textContent).not.toContain('Stage ·')
    openSection('Araçlar')
    expect(container.textContent).toContain('Test Siparişi Oluştur')
  })
})

describe('IntegrationsPage filters (W16)', () => {
  let currentSearch = ''
  function LocationProbe() {
    currentSearch = useLocation().search
    return null
  }

  async function renderList(url: string) {
    client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[url]}><IntegrationsPage /><LocationProbe /></MemoryRouter></QueryClientProvider>) })
    await settle()
  }

  it('opens with the platform filter from the address and writes a new choice back', async () => {
    await renderList('/integrations?platform=n11')
    expect(container.querySelector('.integration-filter-summary')!.textContent).toContain('N11')
    expect(container.querySelector('.integration-filter-summary')!.textContent).toContain('0 bağlantı')

    act(() => { container.querySelector<HTMLButtonElement>('.integration-filter-button')!.click() })
    const trendyol = Array.from(container.querySelectorAll<HTMLButtonElement>('.integration-filter-menu button')).find(button => button.textContent === 'Trendyol')!
    await act(async () => { trendyol.click() })
    await settle()
    expect(currentSearch).toBe('?platform=trendyol')
    expect(container.querySelector('.integration-filter-summary')!.textContent).toContain('1 bağlantı')
  })

  it('opens a connection as the window over the list from ?baglanti=, on the tab ?sekme= names, and closing leaves the list', async () => {
    await renderList('/integrations?baglanti=c1&sekme=yaz')
    const dialog = document.querySelector('.integration-settings-modal')!
    expect(dialog).not.toBeNull()
    expect(dialog.querySelector('.integration-inline-workspace')).not.toBeNull()
    expect(dialog.querySelector('[role="tab"][aria-selected="true"]')!.textContent).toContain('Pazaryerine Yazma')
    expect(container.querySelector('.integrations-reference-page')).not.toBeNull()
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    expect(document.querySelector('.integration-settings-modal')).toBeNull()
    expect(currentSearch).toBe('')
  })

  it('sends the old /integrations/<id> path to the same window, keeping the tab', async () => {
    client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={
        client
      }>
        <MemoryRouter initialEntries={
          ['/integrations/c1?sekme=yaz']
        }>
          <Routes><Route path="/integrations" element={<IntegrationsPage />} /><Route path="/integrations/:id" element={<IntegrationDetailRedirect />} /></Routes>
          <LocationProbe />
        </MemoryRouter>
      </QueryClientProvider>)
    })
    await settle()
    expect(currentSearch).toBe('?baglanti=c1&sekme=yaz')
    expect(document.querySelector('.integration-settings-modal .integration-inline-workspace')).not.toBeNull()
  })

  it('opens the new connection form from ?yeni=1 and drops it from the address', async () => {
    await renderList('/integrations?yeni=1')
    expect(container.querySelector('.integration-modal')).not.toBeNull()
    expect(currentSearch).toBe('')
  })

  it('opens Verileri Sıfırla straight on the Tam Sıfırlama, without tabs or a selective choice', async () => {
    await renderList('/integrations')
    act(() => { container.querySelector<HTMLButtonElement>('.reference-menu-trigger')!.click() })
    const reset = Array.from(container.querySelectorAll<HTMLButtonElement>('.reference-menu-popover button')).find(button => button.textContent === 'Verileri Sıfırla')!
    await act(async () => { reset.click() })
    await settle()
    expect(container.querySelector('.data-reset-modes')).toBeNull()
    expect(container.querySelector('.drl-list input[type="checkbox"]:not([disabled])')).toBeNull()
    expect(container.querySelector('.connection-full-reset')).not.toBeNull()
    expect(apiState.calls.some(call => call.path === '/connections/c1/full-reset' && call.method === 'GET')).toBe(true)
    expect(apiState.calls.some(call => call.path === '/connections/c1/data-reset')).toBe(false)
  })

  it('names in Bağlantıyı Sil what goes with the connection, the uploaded files and the send records included', async () => {
    await renderList('/integrations')
    act(() => { container.querySelector<HTMLButtonElement>('.reference-menu-trigger')!.click() })
    const remove = Array.from(container.querySelectorAll<HTMLButtonElement>('.reference-menu-popover button')).find(button => button.textContent === 'Bağlantıyı Sil')!
    await act(async () => { remove.click() })
    await settle()
    expect(document.body.textContent).toContain('Bağlantı; sipariş, iade, fatura, ürün sorusu, eşleştirme, komisyon tarifesi, promosyon dosyası, reklam raporu, fiyat-stok gönderim kaydı ve ayarlarıyla kalıcı olarak silinir.')
    expect(document.body.textContent).toContain('Finans ve hakediş hareketleri silinmez.')
    expect(document.body.textContent).toContain('Bağlı 1.652 üründen 4 tanesi silinecek, 1.648 tanesi kalacak.')
  })

  it('keeps Bağlantıyı Sil closed while the products it removes could not be counted', async () => {
    const fillAndRead = async () => {
      await renderList('/integrations')
      act(() => { container.querySelector<HTMLButtonElement>('.reference-menu-trigger')!.click() })
      await act(async () => { Array.from(container.querySelectorAll<HTMLButtonElement>('.reference-menu-popover button')).find(button => button.textContent === 'Bağlantıyı Sil')!.click() })
      await settle()
      const dialog = document.body.querySelector<HTMLElement>('[role="alertdialog"]')!
      act(() => setValue(dialog.querySelector<HTMLInputElement>('input.rr-in')!, 'Trendyol Test'))
      act(() => setValue(dialog.querySelector<HTMLInputElement>('#delete-c1-password')!, 'Owner-Password#1'))
      return { dialog, confirm: () => Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Kalıcı Olarak Sil')! }
    }
    apiState.previewFails = true
    const { dialog, confirm } = await fillAndRead()
    expect(dialog.textContent).toContain('Silinecek ürünler sayılamadı; sayılmadan silinemez.')
    expect(confirm().disabled).toBe(true)
    apiState.previewFails = false
    await act(async () => { Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Yeniden Say')!.click() })
    await settle()
    expect(dialog.textContent).toContain('1.648 tanesi kalacak.')
    expect(confirm().disabled).toBe(false)
  })

  it('asks for the connection name above the field and starts the reset when it is typed in any case', async () => {
    await renderList('/integrations')
    act(() => { container.querySelector<HTMLButtonElement>('.reference-menu-trigger')!.click() })
    const reset = Array.from(container.querySelectorAll<HTMLButtonElement>('.reference-menu-popover button')).find(button => button.textContent === 'Verileri Sıfırla')!
    await act(async () => { reset.click() })
    await settle()
    expect(container.querySelector('.drl-confirm > label')?.textContent).toBe('Onaylamak için Trendyol Test yazın')
    const go = container.querySelector<HTMLButtonElement>('.drl-go')!
    expect(go.disabled).toBe(true)
    act(() => setValue(container.querySelector<HTMLInputElement>('#full-reset-c1-confirm')!, ' trendyol test '))
    // The name alone is not enough: the password is asked again.
    expect(go.disabled).toBe(true)
    act(() => setValue(container.querySelector<HTMLInputElement>('#full-reset-c1-password')!, 'Owner-Password#1'))
    expect(go.disabled).toBe(false)
  })

  const openCreateForm = async (platform: string) => {
    await renderList('/integrations')
    act(() => { container.querySelector<HTMLButtonElement>('.integration-add-button')!.click() })
    act(() => { Array.from(container.querySelectorAll<HTMLButtonElement>('.im-platforms button')).find(button => button.textContent === platform)!.click() })
    const readOnlyValues = () => Array.from(container.querySelectorAll<HTMLInputElement>('.im-fields input[readonly]')).map(input => input.value)
    const fill = (fields: Record<string, string>) => {
      for (const [name, value] of Object.entries(fields)) act(() => setValue(container.querySelector<HTMLInputElement>(`.im-fields :is(input[name="${name}"], input[data-field="${name}"])`)!, value))
    }
    const submit = async () => {
      await act(async () => { container.querySelector<HTMLFormElement>('form.integration-modal')!.requestSubmit() })
      await settle()
      const call = apiState.calls.find(request => request.path === '/connections' && request.method === 'POST')!
      return JSON.parse(call.body!) as Record<string, unknown>
    }
    return { readOnlyValues, fill, submit }
  }

  it('writes a new Trendyol connection\'s User-Agent from the store number and does not send one', async () => {
    const form = await openCreateForm('Trendyol')
    expect(form.readOnlyValues()).toEqual([''])
    form.fill({ displayName: 'Trendyol Canlı', externalStoreId: '123456' })
    expect(form.readOnlyValues()).toEqual(['123456 - Ravencia'])
    const body = await form.submit()
    expect(body).toMatchObject({ platformCode: 'TRENDYOL', externalStoreId: '123456' })
    expect(body).not.toHaveProperty('userAgentIdentity')
  })

  it('opens the new connection on its next step: the keys the form took none of, else its overview', async () => {
    const trendyol = await openCreateForm('Trendyol')
    trendyol.fill({ displayName: 'Trendyol Canlı', externalStoreId: '123456' })
    await trendyol.submit()
    await settle()
    expect(container.querySelector('form.integration-modal')).toBeNull()
    expect(container.querySelector('.integration-settings-modal input[name="apiKey"]')).not.toBeNull()
    expect(container.querySelector('.integration-settings-modal')!.textContent).toContain('Hesap Bilgilerim → Entegrasyon Bilgileri')
    act(() => root.unmount())
    const n11 = await openCreateForm('N11')
    n11.fill({ displayName: 'N11', externalStoreId: 'magaza', n11AppKey: 'a', n11AppSecret: 'b' })
    await n11.submit()
    await settle()
    expect(container.querySelector('.integration-settings-modal')).not.toBeNull()
    expect(container.querySelector('.integration-settings-modal input[name="apiKey"]')).toBeNull()
  })

  it('keeps the store a marketplace refused in front of its owner: the reason, the boxes to correct and an editable store number', async () => {
    apiState.opening = {
      status: 'DRAFT', opensItself: true, storeIdEditable: true, lastErrorCode: 'HEPSIBURADA_CREDENTIALS_REJECTED',
      check: { passed: false, code: 'HEPSIBURADA_CREDENTIALS_REJECTED', message: 'Hepsiburada bilgileri kabul etmedi.', fields: ['externalStoreId', 'credential'], retriesItself: true }
    }
    const form = await openCreateForm('Hepsiburada')
    form.fill({ displayName: 'Hepsiburada', externalStoreId: 'magaza-1', hepsiburadaServiceKey: 'anahtar' })
    await form.submit()
    await settle()
    expect(container.textContent).toContain('Kaydedildi, Mağaza Açılmadı')
    expect(container.textContent).toContain('Hepsiburada bilgileri kabul etmedi. İşaretli kutuları kontrol edin; yanlışsa düzeltip kaydedin. Panel ilk 24 saat kendisi de yeniden dener.')
    const wrong = Array.from(container.querySelectorAll<HTMLInputElement>('.integration-settings-modal input[aria-invalid="true"]'))
    expect(wrong.map(input => input.value || input.name)).toEqual(['9999', 'apiKey', 'apiSecret'])
    act(() => setValue(wrong[0], '8888'))
    await act(async () => { wrong[0].form!.requestSubmit() })
    await settle()
    const patch = apiState.calls.find(call => call.path === '/connections/c1' && call.method === 'PATCH')!
    expect(JSON.parse(patch.body!)).toEqual({ displayName: 'Trendyol Test', externalStoreId: '8888' })
  })

  it('shows the Hepsiburada integrator user with the steps that authorise it, and sends only the service key', async () => {
    const form = await openCreateForm('Hepsiburada')
    expect(form.readOnlyValues()).toEqual(['ravencia_dev'])
    expect(container.querySelector('.connection-steps')!.textContent).toContain('Entegratör Ekle')
    expect(container.querySelector('.connection-steps')!.textContent).toContain('panel kendisi yeniden dener')
    form.fill({ displayName: 'Hepsiburada', externalStoreId: 'magaza-1', hepsiburadaServiceKey: 'anahtar' })
    const body = await form.submit()
    expect(body).toMatchObject({ hepsiburadaServiceKey: 'anahtar' })
    expect(body).not.toHaveProperty('hepsiburadaIntegratorUsername')
  })

  it('asks a new Shopify connection for Client ID and Client Secret, or the token of an older app', async () => {
    const form = await openCreateForm('Shopify')
    expect(container.querySelector('input[name="shopifyAccessToken"]')).toBeNull()
    expect(container.querySelector('.connection-steps')!.textContent).toContain('aynı Shopify organizasyonunda')
    act(() => { container.querySelector<HTMLButtonElement>('button[aria-label^="Bağlantı Yolu"]')!.click() })
    act(() => { document.querySelectorAll<HTMLButtonElement>('[role="option"]')[1]!.click() })
    expect(container.querySelector('input[name="shopifyClientId"]')).toBeNull()
    expect(container.querySelector('input[name="shopifyAccessToken"]')).not.toBeNull()
    act(() => { container.querySelector<HTMLButtonElement>('button[aria-label^="Bağlantı Yolu"]')!.click() })
    act(() => { document.querySelectorAll<HTMLButtonElement>('[role="option"]')[0]!.click() })
    form.fill({ displayName: 'Shopify', externalStoreId: 'magaza', shopifyClientId: 'kimlik', shopifyClientSecret: 'gizli' })
    const body = await form.submit()
    expect(body).toMatchObject({ shopifyClientId: 'kimlik', shopifyClientSecret: 'gizli', shopifyAccessToken: null })
  })

  it('opens a new connection on the live environment, listed first, for every platform that has a test one', async () => {
    await renderList('/integrations')
    act(() => { container.querySelector<HTMLButtonElement>('.integration-add-button')!.click() })
    for (const name of ['Trendyol', 'Hepsiburada', 'Trendyol E-Faturam']) {
      act(() => { Array.from(container.querySelectorAll<HTMLButtonElement>('.im-platforms button')).find(button => button.textContent === name)!.click() })
      const environment = container.querySelector<HTMLInputElement>('input[name="environment"]')!
      expect(environment.value).toBe('PRODUCTION')
      act(() => { container.querySelector<HTMLButtonElement>('button[aria-label^="Ortam"]')!.click() })
      expect(document.querySelector('[role="option"]')!.textContent).toBe('Canlı')
      act(() => { document.querySelector<HTMLButtonElement>('[role="option"]')!.click() })
    }
  })

  it('asks a new PttAVM connection for its store id, API user name and API password on the live store only', async () => {
    await renderList('/integrations')
    act(() => { container.querySelector<HTMLButtonElement>('.integration-add-button')!.click() })
    const pttAvm = Array.from(container.querySelectorAll<HTMLButtonElement>('.im-platforms button')).find(button => button.textContent === 'PttAVM')!
    act(() => { pttAvm.click() })

    expect(pttAvm.getAttribute('aria-checked')).toBe('true')
    expect(container.querySelector('input[name="pttAvmUsername"]')).not.toBeNull()
    expect(container.querySelector<HTMLInputElement>('input[name="pttAvmPassword"]')!.type).toBe('password')
    expect(container.querySelector<HTMLInputElement>('input[data-field="externalStoreId"]')!.inputMode).toBe('numeric')
    expect(container.querySelector('input[name="pttAvmApiKey"]')).toBeNull()
    expect(container.querySelector('input[name="environment"]')).toBeNull()
    // The store id's explanation sits behind the help mark, named by the field.
    const storeHelpId = container.querySelector<HTMLInputElement>('input[data-field="externalStoreId"]')!.getAttribute('aria-describedby')!
    expect(document.getElementById(storeHelpId)!.textContent).toContain('PttAVM satıcı paneli › Hesap Yönetimi › Entegrasyon Bilgileri')

    act(() => setValue(container.querySelector<HTMLInputElement>('input[data-field="displayName"]')!, 'PTT AVM Canlı'))
    act(() => setValue(container.querySelector<HTMLInputElement>('input[data-field="externalStoreId"]')!, '123456'))
    act(() => setValue(container.querySelector<HTMLInputElement>('input[name="pttAvmUsername"]')!, 'user-1'))
    act(() => setValue(container.querySelector<HTMLInputElement>('input[name="pttAvmPassword"]')!, 'pass-1'))
    await act(async () => { container.querySelector<HTMLButtonElement>('.im-foot button[type="submit"]')!.click() })
    await settle()

    const created = apiState.calls.find(call => call.path === '/connections' && call.method === 'POST')!
    expect(JSON.parse(created.body!)).toMatchObject({ displayName: 'PTT AVM Canlı', platformCode: 'PTTAVM', environment: 'PRODUCTION', apiVersion: 'V1', externalStoreId: '123456', pttAvmUsername: 'user-1', pttAvmPassword: 'pass-1' })
  })
})
