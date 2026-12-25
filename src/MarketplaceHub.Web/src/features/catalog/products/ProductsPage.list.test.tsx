import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// GET /products as the server sends it since 9 Nov 2026: the slim list card, its null fields left out (no description
// text, no attributes, options or picture strip on the card, no channel offers on the variants, one variant picture).
const listPage = (after: string | null) => ({
  items: after ? [] : [{
    id: 'p1', title: 'Triko Kazak', description: '', brandId: 'b1', categoryId: 'c1', status: fixture.status, updatedAt: '2026-11-01T00:00:00Z', version: 3,
    variants: [
      {
        id: 'v1',
        sku: 'RYP-1-S',
        barcode: '869001',
        modelCode: 'RYP001',
        optionSignature: 'Renk:Bej|Beden:S',
        status: fixture.status,
        version: 1,
        onHand: 4,
        available: 4,
        salePrice: 450,
        listPrice: 500,
        currency: 'TRY',
        mediaUrls: ['/api/v1/files/product-media/a/content'],
        options: { Renk: 'Bej', Beden: 'S' },
        productId: 'p1'
      },
      { id: 'v2', sku: 'RYP-1-M', modelCode: 'RYP001', optionSignature: 'Renk:Bej|Beden:M', status: fixture.status, version: 1, onHand: 0, available: 0, options: { Renk: 'Bej', Beden: 'M' }, productId: 'p1' }
    ],
    primaryImageUrl: '/api/v1/files/product-media/a/content', totalStock: fixture.plain ? 0 : 4, startingPrice: fixture.startingPrice,
    ...(fixture.highestPrice != null ? { highestPrice: fixture.highestPrice } : {}), currency: 'TRY', modelCode: 'RYP001', activePlatforms: fixture.plain ? [] : ['Trendyol'],
    platformStatuses: fixture.plain ? [
      ] : [
      { platform: fixture.unlinked ? 'Trendyol Mağaza' : 'Trendyol', status: 'ACTIVE', matchedVariantCount: 2, variantCount: 2, isChecking: false, platformCode: 'TRENDYOL', missingVariantCount: fixture.missing ?? 0, unlinkedVariantCount: fixture.unlinked, onSaleVariantCount: 2, offSaleVariantCount: 0, offSaleStockZeroVariantCount: 0 }
    ],
    categoryPath: 'Giyim > Kazak', hasCustomMediaOrder: false
  }],
  nextCursor: after ? undefined : 'cursor-2', hasMore: !after, totalCount: fixture.totalCount
})
const requested: string[] = []
// The list's total; a test that walks to page 2 raises it so the page is not clamped back to the first.
const fixture: { totalCount: number; missing?: number; unlinked?: number; lostGate?: Promise<void>; startingPrice: number | null; highestPrice: number | null; status: string; plain: boolean; connections: unknown[] } = {
  totalCount: 2, startingPrice: 450, highestPrice: null, status: 'ACTIVE', plain: false, connections: []
}

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    requested.push(path)
    if (path.startsWith('/products/summary')) return { totalCount: 2, activeCount: 2, outOfStockCount: 0, lowStockCount: 0, platforms: ['Trendyol'] }
    if (path.startsWith('/products?')) return listPage(new URLSearchParams(path.split('?')[1]).get('after'))
    if (path.startsWith('/jobs')) return []
    if (path.includes('/lost-links?')) { await fixture.lostGate; return { items: [], page: 1, pageSize: 200, totalCount: 0, unseenCount: 0 } }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') ? fixture.connections : [], nextCursor: null, hasMore: false })) }
})

import { ProductsPage } from './ProductsPage'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  localStorage.clear() // the last picked Sıralama is remembered per browser
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  requested.length = 0
  fixture.totalCount = 2
  fixture.startingPrice = 450
  fixture.highestPrice = null
  fixture.status = 'ACTIVE'
  fixture.plain = false
  fixture.connections = []
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})

async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the products list.')
    await settleWhileBusy(busyClient, 1, 5)
  }
}

async function render(role?: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  if (role) client.setQueryData(['me'], { id: 'u1', email: 'a@example.test', displayName: 'A', role, state: 'ACTIVE', tenantId: 't1' })
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>)
  })
  await until(() => Boolean(container.textContent?.includes('Triko Kazak')))
}

const nextPageRequests = () => requested.filter(path => path.startsWith('/products?') && path.includes('after='))

describe('ProductsPage on the slim list answer', () => {
  it('shows the card, its price, stock and platform marks from the slim card', async () => {
    await render()
    const row = Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!
    expect(row).toBeTruthy()
    expect(row.textContent).toContain('RYP001')
    expect(row.querySelector('td[data-l="Stok"]')?.textContent).toContain('4')
    expect(row.querySelector('td[data-l="Fiyat"]')?.textContent).toMatch(/450/)
    // The list price shows struck through beside the cheapest variant's sale price.
    expect(row.querySelector('td[data-l="Fiyat"] small')?.textContent).toMatch(/500/)
    const trendyol = row.querySelector('.rr-pm[aria-label^="Trendyol"]')
    expect(trendyol?.className).toContain('rr-on')
    expect(row.querySelector('img')?.getAttribute('src')).toBe('/api/v1/files/product-media/a/content')
  })

  // The summary counts colour cards, the list's totals count models: each number's tip says which.
  it('says beside each count whether it counts colour cards or models', async () => {
    await render()
    const tips = Array.from(container.querySelectorAll('.product-status-tabs [role="tab"] .rv-tab-text')).map(item => [item.textContent, item.getAttribute('title')])
    expect(tips).toEqual([['Tüm Ürünler', 'Renk kartı sayısı'], ['Satışa Açık', 'Renk kartı sayısı'], ['Taslak', 'Model sayısı'], ['Satışa Kapalı', 'Model sayısı']])
    expect(Array.from(container.querySelectorAll('.rr-metrics > *')).map(item => item.getAttribute('title'))).toEqual([
      'Katalogdaki renk kartı sayısı', 'Tüm varyantların stok toplamı', 'Satışa açık renk kartı sayısı', 'Taslak kartı olan model sayısı', 'Tüm varyantları tükenen renk kartı sayısı', 'Stoğu azalan renk kartı sayısı'
    ])
    expect(container.querySelector('.rr-panel-h p')?.textContent).toContain('Toplam 2 model')
  })

  // Only PttAVM and Pazarama take it, and only from the owner and administrators (the server refuses the others too).
  it('opens the sale menu on every marketplace mark, to the owner and administrators only', async () => {
    await render('OWNER')
    const marks = () => Array.from(container.querySelectorAll<HTMLElement>('tbody .rr-pm'))
    expect(marks().filter(mark => mark.getAttribute('aria-haspopup') === 'menu').map(mark => mark.getAttribute('aria-label')?.split(',')[0])).toEqual(['Trendyol', 'Hepsiburada', 'N11', 'Pazarama', 'PttAVM', 'Shopify'])
    act(() => marks().find(mark => mark.getAttribute('aria-label')?.startsWith('PttAVM'))!.click())
    const menu = container.querySelector('tbody .rr-sale-menu')!
    expect(menu.textContent).toContain('Bu ürün PttAVM’ye bağlı değil.')
    // No open connection there: Eşleştirmeyi Dene says so, and Satış Durumunu Güncelle has nothing it could change.
    expect(menu.textContent).toContain('PttAVM bağlantısı kapalı ya da doğrulanmamış.')
    expect(Array.from(menu.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'), item => [item.textContent, item.disabled])).toEqual([['Eşleştirmeyi Dene', true], ['Satış Durumunu Güncelle', true]])
    act(() => root.unmount())
    await render('OPERATIONS')
    expect(marks().some(mark => mark.hasAttribute('aria-haspopup'))).toBe(false)
  })

  // The row's İşlemler menu opens the window that lists every marketplace for the model (owner, 17 Dec 2026).
  it('offers Satış Durumunu Güncelle in the row menu, to the owner and administrators only', async () => {
    const item = () => {
      act(() => container.querySelector<HTMLButtonElement>('tbody .rr-actcell .rr-trigger')!.click())
      return Array.from(container.querySelectorAll<HTMLButtonElement>('tbody .rr-menu [role="menuitem"]')).find(button => button.textContent === 'Satış Durumunu Güncelle')!
    }
    await render('OWNER')
    expect(item().disabled).toBe(false)
    act(() => root.unmount())
    await render('OPERATIONS')
    expect(item().disabled).toBe(true)
  })

  // The row's İşlemler menu holds the selection bar's Ürün Bilgilerini Güncelle, right under Platformlarda Yayınla, and opens the same window with this one product.
  describe('Ürün Bilgilerini Güncelle in the row menu', () => {
    const menuItems = () => Array.from(container.querySelectorAll<HTMLButtonElement>('tbody .rr-menu [role="menuitem"]'))
    const openMenu = () => act(() => container.querySelector<HTMLButtonElement>('tbody .rr-actcell .rr-trigger')!.click())
    const connected = () => { fixture.connections = [{ id: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE' }] }

    it('sits between Platformlarda Yayınla and Stok ve Fiyatı Gönder and opens the bulk window for this product alone', async () => {
      connected()
      await render('OWNER')
      openMenu()
      await until(() => !menuItems().find(button => button.textContent === 'Ürün Bilgilerini Güncelle')?.disabled)
      const items = menuItems()
      expect(items.map(button => button.textContent).slice(2, 5)).toEqual(['Platformlarda Yayınla', 'Ürün Bilgilerini Güncelle', 'Stok ve Fiyatı Gönder'])
      act(() => items.find(button => button.textContent === 'Ürün Bilgilerini Güncelle')!.click())
      await until(() => Boolean(document.body.querySelector('#platform-update-title')))
      expect(document.body.querySelector('#platform-update-title')!.textContent).toBe('Ürün Bilgilerini Güncelle')
      // One product: no Toplu İşlem, no Seçili Ürünler; its name and model code stand on one line.
      const windowText = document.body.querySelector('.platform-update-modal')!.textContent ?? ''
      expect(windowText).not.toContain('Toplu İşlem')
      expect(windowText).not.toContain('Seçili Ürünler')
      expect(document.body.querySelector('.platform-update-modal .eyebrow')).toBeNull()
      expect(windowText).not.toContain('yalnız yayında olduğu')
      expect(windowText).not.toContain(' · ')
      expect(document.body.querySelector('.bulk-platform-update-products li')!.textContent).toContain('Triko Kazak')
      expect(document.body.querySelector('.bulk-platform-update-products li')!.textContent).toContain('RYP001')
    })

    it('is off with the bar reason while no store takes an update, whatever the role', async () => {
      await render('OPERATIONS')
      openMenu()
      const update = menuItems().find(button => button.textContent === 'Ürün Bilgilerini Güncelle')!
      expect(update.disabled).toBe(true)
      expect(update.title).toBe('Güncellenebilir pazaryeri bağlantısı yok')
    })
  })

  // The platform logos' tip is the shared body-level card (RowTip), so the list's scroll box cannot cut it.
  describe('platform logo tips', () => {
    const logo = () => Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!.querySelector<HTMLElement>('.rr-pm[aria-label^="Trendyol"]')!
    const tip = () => document.body.querySelector<HTMLElement>(':scope > [role="tooltip"]')!
    const enter = () => act(() => { logo().dispatchEvent(new PointerEvent('pointerover', { bubbles: true, pointerType: 'mouse' })); logo().dispatchEvent(new PointerEvent('pointerenter', { pointerType: 'mouse' })) })

    it('draws the card on the page body, hidden until the logo is hovered, with the former text and line break', async () => {
      await render()
      expect(tip().hidden).toBe(true)
      expect(container.contains(tip())).toBe(false)
      expect(logo().hasAttribute('data-tip')).toBe(false)
      enter()
      expect(tip().hidden).toBe(false)
      const lines = tip().textContent ?? ''
      // one line with the name and the state, then the variants (every fact once)
      expect(lines).toMatch(/^Trendyol Ürün Yayında\n\d+ varyant: /)
      // the accessible name still reads the same text on one line
      expect(logo().getAttribute('aria-label')).toMatch(/^Trendyol/)
      expect(logo().getAttribute('aria-label')).toMatch(/^Trendyol, Ürün Yayında\. \d+ varyant: /)
      expect(logo().getAttribute('aria-describedby')).toBe(tip().id)
    })
    it('opens on keyboard focus and on a tap, and Esc closes it', async () => {
      await render('OPERATIONS')
      // A mark without the sale menu (the operations role's): to the owner a tap on a marketplace mark opens that menu instead.
      const logo = () => Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!.querySelector<HTMLElement>('.rr-pm[aria-label^="Hepsiburada"]')!
      const tip = () => document.getElementById(logo().getAttribute('aria-describedby')!)!
      vi.spyOn(logo(), 'matches').mockReturnValue(true) // :focus-visible
      act(() => { logo().dispatchEvent(new FocusEvent('focusin', { bubbles: true })); logo().focus() })
      expect(tip().hidden).toBe(false)
      act(() => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
      expect(tip().hidden).toBe(true)
      act(() => { logo().click() })
      expect(tip().hidden).toBe(false)
    })
    it('flips above the logo when there is no room below it', async () => {
      await render()
      Object.defineProperty(window, 'innerHeight', { configurable: true, value: 800 })
      vi.spyOn(logo(), 'getBoundingClientRect').mockReturnValue({ left: 400, right: 424, top: 740, bottom: 764, width: 24, height: 24, x: 400, y: 740, toJSON: () => ({}) })
      enter()
      expect(tip().classList.contains('is-above')).toBe(true)
      expect(tip().style.top).toBe('732px')
    })
  })

  it('shows an unknown price as a dash, never as 0,00 TL', async () => {
    fixture.startingPrice = null
    await render()
    const row = Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!
    const price = row.querySelector('td[data-l="Fiyat"] b')?.textContent ?? ''
    expect(price).toBe('—')
  })

  it('shows the lowest to the highest sale price of the variants as a range', async () => {
    fixture.startingPrice = 699
    fixture.highestPrice = 750
    await render()
    const cell = () => Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!.querySelector('td[data-l="Fiyat"]')!
    expect(cell().querySelector('b')?.textContent).toMatch(/^₺699,00 – ₺750,00$/)
    expect(cell().querySelector('button')?.getAttribute('aria-label')).toContain('699,00 ile 750,00 lira arası')
    // The struck list price belongs to one variant: beside a range it is left out.
    expect(cell().querySelector('small')).toBeNull()
  })

  it('shows one price when every variant sells at the same price', async () => {
    fixture.startingPrice = 699
    fixture.highestPrice = 699
    await render()
    const cell = Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!.querySelector('td[data-l="Fiyat"]')!
    expect(cell.querySelector('b')?.textContent).toMatch(/^₺699,00$/)
    expect(cell.querySelector('button')?.getAttribute('aria-label')).not.toContain('lira arası')
  })

  // The selection bar's Toplu İşlemler button; its panel lists every group's actions at once.
  const openPanel = () => { if (container.querySelector('.rr-pbulk .pbulk-open')!.getAttribute('aria-expanded') !== 'true') act(() => container.querySelector<HTMLButtonElement>('.rr-pbulk .pbulk-open')!.click()) }

  // RoleAuthorizationMiddleware answers products/{id}/bulk-field with 403 to every role but the owner and administrators.
  async function bulkFieldItem(role: string) {
    await render(role)
    act(() => container.querySelector<HTMLInputElement>('input[aria-label="Triko Kazak ürün grubunu seç"]')!.click())
    await until(() => Boolean(container.querySelector('.rr-pbulk .pbulk-open')))
    openPanel()
    return Array.from(container.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Değer Ata'))!
  }

  it('offers Değer Ata to the owner and administrators only', async () => {
    const operations = await bulkFieldItem('OPERATIONS')
    expect(operations.disabled).toBe(true)
    expect(operations.textContent).toContain('yalnız hesap sahibi ve yöneticiler')
    act(() => root.unmount())
    const owner = await bulkFieldItem('OWNER')
    expect(owner.disabled).toBe(false)
  })

  // B14B-I01: deleting cards for good (products/bulk-delete, DELETE products/{id}) is the owner's and administrators'.
  async function deleteItems(role: string) {
    await render(role)
    act(() => container.querySelector<HTMLInputElement>('input[aria-label="Triko Kazak ürün grubunu seç"]')!.click())
    await until(() => Boolean(container.querySelector('.rr-pbulk .pbulk-open')))
    openPanel()
    const bulk = Array.from(container.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Seçili Ürünleri Sil'))!
    act(() => container.querySelector<HTMLButtonElement>('.rr-pbulk .pbulk-open')!.click())
    const row = Array.from(container.querySelectorAll('tbody tr')).find(item => item.textContent?.includes('Triko Kazak'))!
    act(() => row.querySelector<HTMLButtonElement>('.rr-actcell .rr-trigger')!.click())
    const single = Array.from(container.querySelectorAll<HTMLButtonElement>('.rr-actcell [role="menuitem"]')).find(item => /Ürünü Sil|Ürün Grubunu Sil/u.test(item.textContent ?? ''))!
    return { bulk, single }
  }

  it('offers deleting products to the owner and administrators only', async () => {
    for (const role of ['OPERATIONS', 'ACCOUNTING', 'READONLY']) {
      const { bulk, single } = await deleteItems(role)
      expect(bulk.disabled).toBe(true)
      expect(bulk.textContent).toContain('yalnız hesap sahibi ve yöneticiler silebilir')
      expect(single.disabled).toBe(true)
      expect(single.title).toBe('Satışa açılmış ürünü yalnız hesap sahibi ve yöneticiler silebilir; taslakları silebilirsiniz.')
      act(() => root.unmount())
    }
    for (const role of ['OWNER', 'ADMINISTRATOR']) {
      const { bulk, single } = await deleteItems(role)
      expect(bulk.disabled).toBe(false)
      expect(single.disabled).toBe(false)
      act(() => root.unmount())
    }
  })

  // The selection bar's danger items open the same confirmation windows as the old Toplu İşlemler menu; nothing is sent first.
  it('asks before Satışa Kapat and Seçili Ürünleri Sil', async () => {
    await render('OWNER')
    act(() => container.querySelector<HTMLInputElement>('input[aria-label="Triko Kazak ürün grubunu seç"]')!.click())
    await until(() => Boolean(container.querySelector('.rr-pbulk .pbulk-open')))
    const menuItem = (label: string) => Array.from(container.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.querySelector('b')?.textContent === label)!
    openPanel()
    act(() => menuItem('Satışa Kapat').click())
    const status = document.body.querySelector('[role="dialog"][aria-label="Satışa Kapat"]')
    expect(status?.textContent).toContain('1 model arşive alınacak.')
    act(() => Array.from(status!.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'Vazgeç')!.click())
    openPanel()
    act(() => menuItem('Seçili Ürünleri Sil').click())
    expect(document.body.querySelector('[role="dialog"][aria-label="Ürünü Sil"]')?.textContent).toContain('Kalıcı Olarak Sil')
    expect(requested.some(path => /bulk-status|bulk-delete/u.test(path))).toBe(false)
  })

  it('lets operations delete a plain draft but not a draft on a platform or with stock', async () => {
    fixture.status = 'DRAFT'
    const linked = await deleteItems('OPERATIONS')
    expect(linked.bulk.disabled).toBe(true)
    expect(linked.single.disabled).toBe(true)
    act(() => root.unmount())
    fixture.plain = true
    const { bulk, single } = await deleteItems('OPERATIONS')
    expect(bulk.disabled).toBe(false)
    expect(single.disabled).toBe(false)
  })

  // W6 (scan 2026-11-15) pins today's behaviour: Ürünler keeps its selection across pages on purpose (Siparişler clears
  // it on every list change, Faturalar on every change but a sort on page 1); a filter or sort change clears it.
  it('keeps the selection across pages and clears it when the sort changes', async () => {
    fixture.totalCount = 40
    await render()
    const bar = () => container.querySelector('.rr-pbulk .rr-bulk-count')?.textContent ?? ''
    act(() => container.querySelector<HTMLInputElement>('input[aria-label="Triko Kazak ürün grubunu seç"]')!.click())
    expect(bar()).toContain('1 model seçildi')
    act(() => container.querySelector<HTMLButtonElement>('.rr-pager button[aria-label="Sonraki"]')!.click())
    await until(() => nextPageRequests().length > 0 && !container.textContent?.includes('Triko Kazak'))
    expect(bar()).toContain('1 model seçildi')
    act(() => container.querySelector<HTMLButtonElement>('.rr-pager button[aria-label="Önceki"]')!.click())
    await until(() => Boolean(container.textContent?.includes('Triko Kazak')))
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Triko Kazak ürün grubunu seç"]')!.checked).toBe(true)

    const sortField = Array.from(container.querySelectorAll('.rr-fld')).find(field => field.querySelector('small')?.textContent === 'Sıralama')!
    act(() => sortField.querySelector<HTMLButtonElement>('button.rr-trigger')!.click())
    act(() => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="radio"]')).find(option => option.getAttribute('aria-checked') === 'false')!.click())
    const apply = Array.from(container.querySelectorAll<HTMLButtonElement>('.rr-fbtns button')).find(button => button.textContent === 'Filtrele')
    if (apply && !apply.disabled) act(() => apply.click())
    await until(() => requested.some(path => path.startsWith('/products?') && path.includes('sort=')))
    await until(() => Boolean(container.textContent?.includes('Triko Kazak')))
    expect(container.querySelector<HTMLInputElement>('input[aria-label="Triko Kazak ürün grubunu seç"]')!.checked).toBe(false)
  })

  // L43-1: after F5 on page 3 only that page's cursor is known; Önceki asked for page 2 without one and got page 1's rows.
  it('Önceki on a page opened from the address reads the way to the page before', async () => {
    fixture.totalCount = 60
    const { hubPoll } = await import('../../../shared/api')
    const before = vi.mocked(hubPoll).getMockImplementation()!
    const titles: Record<string, string> = { '': 'Birinci Sayfa Ürünü', 'cursor-2': 'İkinci Sayfa Ürünü', 'cursor-3': 'Üçüncü Sayfa Ürünü' }
    vi.mocked(hubPoll).mockImplementation(async (path: string, init?: RequestInit) => {
      if (!path.startsWith('/products?') || path.includes('limit=1&') || path.endsWith('limit=1')) return before(path, init) as never
      const after = new URLSearchParams(path.split('?')[1]).get('after') ?? ''
      const page = listPage(null)
      return { ...page, items: page.items.map(item => ({ ...item, title: titles[after] })), nextCursor: after === '' ? 'cursor-2' : after === 'cursor-2' ? 'cursor-3' : undefined, hasMore: after !== 'cursor-3' } as never
    })
    try {
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
      busyClient = client
      root = createRoot(container)
      await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products?page=3&after=cursor-3']}><ProductsPage /></MemoryRouter></QueryClientProvider>) })
      await until(() => Boolean(container.textContent?.includes('Üçüncü Sayfa Ürünü')))
      await act(async () => { container.querySelector<HTMLButtonElement>('button[aria-label="Önceki"]')!.click() })
      await until(() => !container.textContent?.includes('Üçüncü Sayfa Ürünü'))
      expect(container.textContent).toContain('İkinci Sayfa Ürünü')
      expect(container.textContent).not.toContain('Birinci Sayfa Ürünü')
    } finally { vi.mocked(hubPoll).mockImplementation(before) }
  })

  it('a page past the end after the list shrank goes to page 1 when the way to the last page is unknown, not to page 1\'s rows as page 2', async () => {
    fixture.totalCount = 40
    const { hubPoll } = await import('../../../shared/api')
    const before = vi.mocked(hubPoll).getMockImplementation()!
    vi.mocked(hubPoll).mockImplementation(async (path: string, init?: RequestInit) => {
      if (!path.startsWith('/products?') || path.includes('limit=1&') || path.endsWith('limit=1')) return before(path, init) as never
      const first = !new URLSearchParams(path.split('?')[1]).get('after')
      const page = listPage(null)
      return { ...page, items: first ? page.items.map(item => ({ ...item, title: 'Birinci Sayfa Ürünü' })) : [], nextCursor: first ? 'cursor-2' : undefined, hasMore: first } as never
    })
    try {
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
      busyClient = client
      root = createRoot(container)
      await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products?page=3&after=cursor-3']}><ProductsPage /></MemoryRouter></QueryClientProvider>) })
      await until(() => Boolean(container.textContent?.includes('Birinci Sayfa Ürünü')))
      expect(container.querySelector('[aria-current="page"]')?.textContent).toBe('1')
    } finally { vi.mocked(hubPoll).mockImplementation(before) }
  })

  it('reads the next page ahead only after this page, not at once', async () => {
    await render()
    // The page is on screen and its answer named a next page, but the next page is not read with it.
    expect(nextPageRequests()).toEqual([])
    // Nothing is loading on screen here, so it is read once the browser is idle.
    await until(() => nextPageRequests().length > 0)
    expect(nextPageRequests()).toEqual(['/products?limit=20&after=cursor-2'])
  })
})

describe('ProductsPage search on a touch keyboard', () => {
  afterEach(() => vi.unstubAllGlobals())
  // Without the next page's read-ahead.
  const searches = () => requested.filter(path => path.startsWith('/products?') && path.includes('search=') && !path.includes('after='))
  async function typed(touch: boolean) {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: touch && query === '(pointer: coarse)', media: query, addEventListener: () => {}, removeEventListener: () => {} }))
    await render()
    const field = container.querySelector<HTMLInputElement>('input[aria-label="Ürün ara"]')!
    act(() => field.focus())
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(field, 'saç örgü')
      field.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await act(async () => { field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
    return field
  }

  it('the search key asks for the results at once, once, and puts the keyboard away', async () => {
    const field = await typed(true)
    expect(searches()).toHaveLength(1)
    expect(document.activeElement).not.toBe(field)
    // The typing pause (250 ms) ends later with the same text: no second request.
    await settleWhileBusy(busyClient, 1, 320)
    expect(searches()).toHaveLength(1)
    expect(field.value).toBe('saç örgü')
  })

  it('on a desktop Enter waits for the typing pause as before and keeps the focus', async () => {
    const field = await typed(false)
    expect(searches()).toHaveLength(0)
    expect(document.activeElement).toBe(field)
    await settleWhileBusy(busyClient, 1, 320)
    expect(searches()).toHaveLength(1)
  })
})

describe('ProductsPage link actions on a marketplace mark', () => {
  it('offers Bağlantıyı Kopar only on the mark whose variants are lost', async () => {
    fixture.missing = 2
    try {
      await render('OWNER')
      const items = (name: string) => {
        act(() => Array.from(container.querySelectorAll<HTMLElement>('tbody .rr-pm')).find(mark => mark.getAttribute('aria-label')?.startsWith(name))!.click())
        return Array.from(container.querySelectorAll('tbody .rr-sale-menu [role="menuitem"]'), item => item.textContent)
      }
      expect(items('Trendyol')).toEqual(['Eşleştirmeyi Dene', 'Bağlantıyı Kopar', 'Satış Durumunu Güncelle'])
      act(() => { document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
      expect(items('Hepsiburada')).toEqual(['Eşleştirmeyi Dene', 'Satış Durumunu Güncelle'])
    } finally {
      fixture.missing = undefined
    }
  })

  it('offers Bağlantıyı Geri Al on the marketplace whose link the owner cut', async () => {
    fixture.unlinked = 2
    try {
      await render('OWNER')
      act(() => Array.from(container.querySelectorAll<HTMLElement>('tbody .rr-pm')).find(mark => mark.getAttribute('aria-label')?.startsWith('Trendyol'))!.click())
      expect(Array.from(container.querySelectorAll('tbody .rr-sale-menu [role="menuitem"]'), item => item.textContent)).toEqual(['Bağlantıyı Geri Al', 'Satış Durumunu Güncelle'])
      // The store is called "Trendyol Mağaza": its name does not stand beside the marketplace's.
      expect(container.querySelector('.rr-sale-menu .rr-sale-head')!.textContent).not.toContain('Mağaza')
    } finally { fixture.unlinked = undefined }
  })

  // A press while an earlier one still works is a run of its own; the earlier one's end does not close it.
  it('keeps the window of a second press open when the first press ends', async () => {
    let end = () => {}
    fixture.missing = 2
    fixture.connections = [{ id: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE' }]
    fixture.lostGate = new Promise(resolve => { end = resolve })
    // The two windows are loaded on the press; a busy machine may take longer than the 20 rounds.
    const lateWork = async (until: () => boolean = () => true) => { for (let round = 0; round < 20 || round < 600 && !until(); round++) await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) }) }
    try {
      await render('OWNER')
      act(() => Array.from(container.querySelectorAll<HTMLElement>('tbody .rr-pm')).find(mark => mark.getAttribute('aria-label')?.startsWith('Trendyol'))!.click())
      act(() => Array.from(container.querySelectorAll<HTMLButtonElement>('tbody .rr-sale-menu [role="menuitem"]')).find(item => item.textContent === 'Eşleştirmeyi Dene')!.click())
      const asked = () => requested.some(path => path.includes('/lost-links?'))
      await lateWork(asked)
      expect(asked()).toBe(true)
      act(() => container.querySelector<HTMLButtonElement>('tbody .rr-actcell .rr-trigger')!.click())
      act(() => Array.from(container.querySelectorAll<HTMLButtonElement>('tbody .rr-menu [role="menuitem"]')).find(item => item.textContent === 'Satış Durumunu Güncelle')!.click())
      await lateWork(() => document.querySelector('.rr-sale-modal') !== null)
      expect(document.querySelector('.rr-sale-modal')).not.toBeNull()
      end()
      await lateWork()
      expect(document.querySelector('.rr-sale-modal')).not.toBeNull()
    } finally {
      fixture.missing = undefined; fixture.connections = []; fixture.lostGate = undefined
    }
  })
})
