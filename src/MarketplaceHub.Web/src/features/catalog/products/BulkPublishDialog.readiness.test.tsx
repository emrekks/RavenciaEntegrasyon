import { testConnection } from '../../../test/connection'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Two selected records: RYP006 has no description (a required gap everywhere), RYP007 is complete. The category has a
// Renk option (its Web Color) and maps on the store with no marketplace attributes, so only the product checks decide.
const api = vi.hoisted(() => {
  const requirements = [
    {
      attributeId: 'a-renk',
      isRequired: false,
      allowsCustomValue: false,
      displayOrder: 1,
      role: 'OPTION',
      isWebColor: true,
      attribute: { id: 'a-renk', version: 1, code: 'option-renk', name: 'Renk', dataType: 'TEXT', values: [{ id: 'red', value: 'Kırmızı' }], roles: ['OPTION'] }
    }
  ]
  const variant = (
    id: string,
    sku: string
  ) => (
    {
      id,
      version: 1,
      sku,
      barcode: `${sku}-B`,
      modelCode: sku,
      optionSignature: 'Renk:Kırmızı',
      status: 'ACTIVE',
      weight: null,
      width: null,
      height: null,
      length: null,
      desi: 1,
      costPrice: null,
      onHand: 3,
      available: 3,
      inventoryVersion: 1,
      offerId: null,
      listPrice: 100,
      salePrice: 90,
      currency: 'TRY',
      offerStatus: null,
      priceVersion: null,
      offerVersion: null,
      vatRate: 20,
      vatInclusion: 'INCLUDED',
      roundingMode: null,
      safetyStock: 0,
      mediaUrls: ['https://cdn.example/a.jpg'],
      options: { Renk: 'Kırmızı' },
      attributes: []
    }
  )
  const product = (
    id: string,
    sku: string,
    description: string
  ) => (
    {
      id,
      version: 1,
      title: `Elbise ${sku}`,
      description,
      brandId: 'b1',
      categoryId: 'c1',
      status: 'ACTIVE',
      warrantyMonths: 0,
      updatedAt: '2026-11-01T10:00:00Z',
      variants: [variant(`${id}-v`, sku)],
      primaryImageUrl: null,
      totalStock: 3,
      startingPrice: 90,
      currency: 'TRY',
      modelCode: sku,
      activePlatforms: [],
      mediaUrls: [],
      attributes: [],
      vatRate: 20
    }
  )
  const products: Record<string, unknown> = { p6: product('p6', 'RYP006', ''), p7: product('p7', 'RYP007', 'Açıklama'), p8: product('p8', 'RYP008', 'Açıklama') }
  return {
    requirements,
    products,
    gate: null as null | Promise<void>,
    posts: [] as Array<{ productIds: string[]; connectionIds: string[] }>,
    // The next bulk publication requests that fail with no answer (write-flow review: a send that throws).
    failPublish: 0,
    inFlight: 0,
    maxInFlight: 0,
    // Hepsiburada has no mapping of the panel category until the card's "Kategori Eşle" saves one.
    hbMapped: false,
    // The attribute list the mapping save queued is not stored yet for this many reads (422 REFERENCE_SNAPSHOT_UNAVAILABLE).
    listUnavailableReads: 0,
    attributeListReads: 0,
    // The store's category has an optional Renk field (20) nothing is mapped to: the value goes without it, a yellow warning.
    withWarnings: false,
    // The store's optional Renk Tonu (20) is mapped to the panel Renk, but "Kırmızı" has no value mapping: Hepsiburada's
    // publication refuses it, so it blocks the record (owner, 18 Dec 2026: "kırmızı hata yoktu ama gönderemedi"); Trendyol's
    // leaves the value out, so it is a yellow warning there (owner, 19 Dec 2026).
    withUnmappedValue: false,
    categoryPuts: [] as Array<{ path: string; body: Record<string, unknown> }>,
    // The Shopify store's verified permissions.
    capabilities: [] as string[],
    capabilityReads: 0,
    // The cards the send's check says nothing about.
    unanswered: [] as string[],
    // The cards the send's check answers ALREADY_THERE for.
    there: [] as string[],
    // The variants the send goes without, by card; the send's own answer says the same.
    leftOut: {} as Record<string, Array<Record<string, unknown>>>,
    // POST /products/views: the whole selection's products, many in one request.
    viewReads: 0
  }
})

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') {
      const { everyCardReady } = await import('../../../test/publication-readiness-answers')
      return { items: everyCardReady(init).items.filter(item => !api.unanswered.includes(String(item.productId)))
        .map(item => ({ ...item, gaps: api.leftOut[String(item.productId)] ?? [], ...(api.there.includes(String(item.productId)) ? { state: 'ALREADY_THERE' } : {}) })) }
    }
    if (path === '/products/bulk-publication-jobs') {
      const body = JSON.parse(String(init?.body))
      api.posts.push(body)
      if (api.failPublish > 0) { api.failPublish--; throw new TypeError('Failed to fetch') }
      const leftOut = (body.productIds as string[]).filter(id => api.leftOut[id]).map(id => ({
        productId: id, productTitle: 'Elbise', connectionId: 'ty', variants: api.leftOut[id].map(gap => ({ sku: gap.variantSku, code: gap.code, message: gap.message }))
      }))
      return { queued: body.productIds.length * body.connectionIds.length, skipped: 0, failed: [], leftOut }
    }
    if (path === '/products/views') {
      const { productViews } = await import('../../../test/publication-readiness-answers')
      api.inFlight++; api.maxInFlight = Math.max(api.maxInFlight, api.inFlight); api.viewReads++
      try { if (api.gate) await api.gate; return await productViews(init, id => api.products[id]) } finally { api.inFlight-- }
    }
    const product = /^\/products\/(p\d+)$/.exec(path)?.[1]
    if (product) {
      api.inFlight++; api.maxInFlight = Math.max(api.maxInFlight, api.inFlight)
      try { if (api.gate) await api.gate; return api.products[product] } finally { api.inFlight-- }
    }
    if (path.includes('/attribute-requirements')) return api.requirements
    if (path.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
    if (path === '/mappings/categories/c1' && init?.method === 'PUT') {
      api.categoryPuts.push({ path, body: JSON.parse(String(init.body)) })
      api.hbMapped = true
      return { externalId: '411', snapshotId: 's1', status: 'VERIFIED', version: 1 }
    }
    if (path.startsWith('/mappings/categories/') && path.includes('connectionId=hb')) return api.hbMapped ? { externalId: '411', snapshotId: 's1', status: 'VERIFIED', version: 1 } : null
    if (path.startsWith('/mappings/categories/')) return { externalId: '411', snapshotId: 's1', status: 'VERIFIED', version: 1 }
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's1', items: [{ externalId: '411', name: 'Elbise', path: 'Giyim > Elbise', isActive: true, isLeaf: true }] }
    if (api.withUnmappedValue && path.startsWith('/reference-data/categories/411/attribute-values?')) return { 20: { snapshotId: 'v1', items: [{ externalId: '301', isActive: true }] } }
    if (api.withUnmappedValue && path.startsWith('/mappings/attribute-values/batch?')) return { 20: [] }
    if (path.startsWith('/reference-data/categories/') && path.includes('/attributes?')) {
      api.attributeListReads++
      if (api.listUnavailableReads > 0) { api.listUnavailableReads--; throw new original.ApiRequestError('Liste yok', 422, 'REFERENCE_SNAPSHOT_UNAVAILABLE') }
    }
    if (path.includes('/attributes?')) return path.startsWith('/reference-data')
      ? { snapshotId: 'a1', items: api.withWarnings || api.withUnmappedValue ? [{ externalId: '20', name: api.withWarnings ? 'Renk' : 'Renk Tonu', isActive: true, isRequired: false }] : [] }
      : api.withUnmappedValue ? [{ localId: 'a-renk', externalId: '20', snapshotId: 'a1', status: 'VERIFIED' }] : []
    if (path.includes('/attribute-defaults')) return []
    if (path.endsWith('/capabilities')) {
      api.capabilityReads++
      return api.capabilities.map(code => ({ code, supportLevel: 'SUPPORTED', verifiedForConnection: true }))
    }
    return null
  }
  const pages = async (path: string) => ({ items: path.startsWith('/catalog/categories') ? [{ id: 'c1', name: 'Kazak', isLeaf: true, isActive: true, path: 'Kazak' }] : [], nextCursor: null, hasMore: false })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

// The product's own form has its tests (ProductEditorWindow.test.tsx); here only which product and field it opens on, and its closing after a save.
vi.mock('../product-editor/ProductEditorWindow', () => ({
  default: ({ productId, field, onClose }: { productId: string; field: string; onClose: (saved: boolean) => void }) =>
    <div role="dialog" aria-modal="true" className="editor-window" data-place={`${productId}:${field}`}><button type="button" onClick={() => onClose(true)}>Kaydedip Kapat</button></div>
}))

import { leftOutGap, vatGap } from '../../../test/left-out-variants'
import { BulkPublishDialog } from './BulkPublishDialog'
import { runLimited } from './bulk-publish-readiness'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLElement
let root: Root
const connection = testConnection({ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', externalStoreId: '930112', status: 'ACTIVE', externalWritesEnabled: true })

beforeEach(() => {
  container = document.createElement('main')
  document.body.append(container)
  root = createRoot(container)
  api.gate = null; api.posts = []; api.failPublish = 0; api.inFlight = 0; api.maxInFlight = 0; api.hbMapped = false; api.categoryPuts = []; api.withWarnings = false; api.capabilities = [];
  api.unanswered = []; api.there = []; api.leftOut = {}; done.mockReset(); api.withUnmappedValue = false; api.capabilityReads = 0; api.listUnavailableReads = 0; api.attributeListReads = 0
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function settle(rounds = 8) {
  await settleWhileBusy(busyClient, rounds, 5)
}

const done = vi.fn()
async function render(productIds: string[], connections = [connection], listRecords: unknown[] = [], window: { cardCount?: number; scope?: 'filter' } = {}) {
  // The cards, "Eksikleri Gider" and a store's second check are chunks of their own; here they are there at once: settle() waits for
  // the client's requests, not for a chunk, so on a busy machine a test read the card before its check had even begun.
  await Promise.all([import('./BulkPublishPlatformCard'), import('./publish-gaps/PublishGapsTab'), import('./bulk-publish-recheck')])
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  await act(async () => {
    root.render(<QueryClientProvider client={client}><BulkPublishDialog productIds={productIds} cardCount={window.cardCount ?? productIds.length} scope={window.scope} connections={connections} products={listRecords as never} onClose={vi.fn()} onDone={done} /></QueryClientProvider>)
  })
}

const card = () => document.querySelector('article.publish-platform-card')!
const cardButton = () => card().querySelector<HTMLButtonElement>('.publish-platform-card-head')!
// "Eksikleri Gider": a store's red pill opens it on that store.
const pill = () => card().querySelector<HTMLButtonElement>('.publish-gap-pill')
const tab = (name: string) => document.querySelector<HTMLButtonElement>(`[role="tab"][data-tab="${name}"]`)!
const panel = () => document.querySelector('.publish-gaps')!
async function pickCategory(path: string) {
  await act(async () => { panel().querySelector<HTMLButtonElement>('.vp-trigger')!.click() })
  await settle(2)
  await act(async () => { [...document.querySelectorAll<HTMLButtonElement>('.vp-list [role="option"]')].find(option => option.textContent === path)!.click() })
}
const button = (label: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === label)!

describe('BulkPublishDialog readiness', () => {
  it('masks the cards and counts the checked records until every record is checked', async () => {
    let open = () => {}
    api.gate = new Promise(resolve => { open = resolve })
    await render(['p6', 'p7'])
    expect(card().classList.contains('is-settling')).toBe(true)
    expect(cardButton().disabled).toBe(true)
    expect(document.body.textContent).toContain('0 / 2 ürün kontrol edildi')
    expect(button('Yayınla').disabled).toBe(true)
    await act(async () => { open() })
    await settle()
    expect(card().classList.contains('is-settling')).toBe(false)
  })

  it('says how many records have gaps, lists them with a link and sends only the ready ones', async () => {
    await render(['p6', 'p7'])
    await settle()
    expect(card().textContent).toContain('1/2 Üründe Zorunlu Eksik')
    expect(card().textContent).toContain('1 hazır, 1 eksik')
    expect(card().textContent).toContain('Yalnız hazır olanlar gönderilir')
    // The red pill opens "Eksikleri Gider": the gap once, with the model it is about and its button, which opens the
    // product's form over this window, on the field.
    expect(pill()!.textContent).toBe('1/2 Üründe Zorunlu Eksik')
    expect(tab('gaps').textContent).toBe('Eksikleri Gider1')
    act(() => pill()!.click())
    expect(panel().textContent).toContain('Açıklama')
    expect(panel().textContent).toContain('1 ürünün Açıklama bilgisi boş')
    expect(panel().querySelector('a.pg-button')).toBeNull()
    const open = panel().querySelector<HTMLButtonElement>('button[aria-label="RYP006: ürünü aç"]')!
    await act(async () => { open.click() })
    await settle()
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('p6:description')
    act(() => document.querySelector<HTMLButtonElement>('.editor-window button')!.click())
    await settle()
    expect(document.querySelector('.editor-window')).toBeNull()
    act(() => tab('stores').click())
    act(() => cardButton().click())
    expect(document.body.textContent).toContain('yalnız hazır olanlar gönderilir')
    await act(async () => { button('Yayınla').click() })
    await settle(3)
    expect(api.posts).toEqual([{ productIds: ['p7'], connectionIds: ['ty'] }])
  })

  // Write-flow review (20 Dec 2026): a double click on Yayınla queues the publication jobs once.
  it('a record the send says nothing about is unknown, not a gap: Durum Okunamadı, and the store cannot be chosen until it is read', async () => {
    api.unanswered = ['p7']
    await render(['p7'])
    await settle()
    expect(cardButton().disabled).toBe(true)
    // Never counted as a missing field, never as ready.
    expect(pill()).toBeNull()
    expect(card().textContent).toContain('Durum Okunamadı')
    expect(card().textContent).toContain('0 hazır, 1 okunamadı')
    expect(card().textContent).not.toContain('Zorunlu')
    expect(card().classList.contains('publish-readiness-error')).toBe(false)
    api.unanswered = []
    await act(async () => { button('Yeniden Dene').click() })
    await settle()
    expect(card().textContent).not.toContain('Okunamadı')
    expect(cardButton().disabled).toBe(false)
  })

  it('counts gaps and unread records apart and sends neither', async () => {
    api.unanswered = ['p7']
    await render(['p6', 'p7', 'p8'])
    await settle()
    expect(pill()!.textContent).toBe('1/3 Üründe Zorunlu Eksik')
    expect(card().textContent).toContain('1 hazır, 1 eksik, 1 okunamadı')
    act(() => cardButton().click())
    await act(async () => { button('Yayınla').click() })
    await settle(3)
    expect(api.posts).toEqual([{ productIds: ['p8'], connectionIds: ['ty'] }])
  })

  it('says which variants the send goes without: on the card, in Eksikleri Gider and in the result', async () => {
    api.leftOut = { p7: [vatGap('RYP007-3XL'), leftOutGap('RYP007-4XL')] }
    await render(['p7', 'p8'])
    await settle()
    expect(cardButton().disabled).toBe(false)
    expect(pill()).toBeNull()
    expect(card().textContent).toContain('Yayın için seçilmedi, 2 varyant gönderilmeyecek')
    // Not a step left to do.
    expect(tab('gaps').textContent).toBe('Eksikleri Gider')
    await act(async () => { tab('gaps').click() })
    await settle(2)
    expect(panel().querySelector('.pg-side-item')!.getAttribute('aria-label')).toBe('Trendyol: 2 varyant gönderilmeyecek')
    expect(panel().textContent).not.toContain('Hepsi hazır')
    const section = panel().querySelector('.pg-left-out')!
    expect([...section.querySelectorAll('.pg-prow')].map(row => row.querySelector('.pg-left-out-reason')!.textContent)).toEqual([
      "KDV Oranı'RYP007-3XL' için KDV oranı 8,5; Trendyol için 0, 1, 10 veya 20 olmalıdır.", 'StokRYP007-4XL: MAIN stok kaydı yok.'
    ])
    await act(async () => { section.querySelector<HTMLButtonElement>('button[aria-label="RYP007: ürünü aç"]')!.click() })
    await settle()
    expect(document.querySelector<HTMLElement>('.editor-window')!.dataset.place).toBe('p7:vatRate')
    act(() => document.querySelector<HTMLButtonElement>('.editor-window button')!.click())
    await settle()
    act(() => tab('stores').click())
    act(() => cardButton().click())
    expect(card().textContent).toContain('Yayın için seçildi, 2 varyant gönderilmeyecek')
    await act(async () => { button('Yayınla').click() })
    await settle(3)
    expect(api.posts).toEqual([{ productIds: ['p7', 'p8'], connectionIds: ['ty'] }])
    expect(done).toHaveBeenCalledWith(expect.objectContaining({ title: 'Toplu Aktarım Kısmen Başladı', kind: 'warning', message: expect.stringContaining('2 varyant gönderilmedi') as string,
      details: [expect.objectContaining({ value: expect.stringContaining('KDV oranı 8,5') as string }), expect.objectContaining({ value: '1 varyant gönderilmedi — RYP007-4XL: MAIN stok kaydı yok.' })] }))
  })

  it('offers the retry in Eksikleri Gider too', async () => {
    api.unanswered = ['p7']
    await render(['p7'])
    await settle()
    api.unanswered = []
    await act(async () => { tab('gaps').click() })
    await settle(2)
    expect(panel().textContent).toContain('yayın kontrolü yapılamadı')
    await act(async () => { button('Yeniden Dene').click() })
    await settle()
    await act(async () => { tab('stores').click() })
    expect(cardButton().disabled).toBe(false)
  })

  it('a double click on Yayınla sends the run once', async () => {
    await render(['p6', 'p7'])
    await settle()
    act(() => cardButton().click())
    const publish = button('Yayınla')
    await act(async () => { publish.click(); publish.click() })
    await settle(3)
    expect(api.posts).toEqual([{ productIds: ['p7'], connectionIds: ['ty'] }])
  })

  // The lock goes with a send that failed: the next press of Yayınla runs again.
  it('a press after a send that failed sends the run again', async () => {
    api.failPublish = 1
    await render(['p6', 'p7'])
    await settle()
    act(() => cardButton().click())
    await act(async () => { button('Yayınla').click() })
    await settle(3)
    expect(api.posts).toHaveLength(1)
    expect(button('Yayınla').disabled).toBe(false)
    await act(async () => { button('Yayınla').click() })
    await settle(3)
    expect(api.posts).toEqual([{ productIds: ['p7'], connectionIds: ['ty'] }, { productIds: ['p7'], connectionIds: ['ty'] }])
  })

  it('locks a store where every record has gaps', async () => {
    await render(['p6'])
    await settle()
    expect(card().textContent).toContain('1/1 Üründe Zorunlu Eksik')
    expect(card().textContent).toContain('Zorunlu eksikler giderilmeden seçilemez')
    expect(cardButton().disabled).toBe(true)
  })

  it('checks at most six records at once', async () => {
    let running = 0
    let most = 0
    await runLimited(Array.from({ length: 40 }, (_, index) => index), 6, async () => {
      running++; most = Math.max(most, running)
      await new Promise(resolve => setTimeout(resolve, 1))
      running--
    }, () => false)
    expect(most).toBe(6)
  })

  it('right after a category mapping save, a list still being fetched is waited for (a calm line, not selectable, rechecked by itself) and then the real result shows', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const hepsiburada = testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', externalStoreId: 'hb-1', status: 'ACTIVE', externalWritesEnabled: true })
      await render(['p7'], [hepsiburada])
      await settle()
      api.listUnavailableReads = 2
      act(() => pill()!.click())
      await pickCategory('Giyim > Elbise')
      await act(async () => { button('Kaydet').click() })
      await settle()
      expect(panel().textContent).toContain('Hepsiburada Kazak kategorisinin özellikleri alınıyor…')
      expect(panel().textContent).not.toContain('alınamadı')
      act(() => tab('stores').click())
      expect(cardButton().disabled).toBe(true)
      expect(api.attributeListReads).toBe(1)
      await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
      await settle()
      expect(api.attributeListReads).toBe(2)
      expect(cardButton().disabled).toBe(true)
      await act(async () => { await vi.advanceTimersByTimeAsync(3000) })
      await settle()
      expect(api.attributeListReads).toBe(3)
      expect(pill()).toBeNull()
      expect(cardButton().disabled).toBe(false)
      await act(async () => { await vi.advanceTimersByTimeAsync(30_000) })
      expect(api.attributeListReads).toBe(3)
    } finally { vi.useRealTimers() }
  })

  it('lists the category that is not mapped on Hepsiburada and maps it in the window', async () => {
    const hepsiburada = testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', externalStoreId: 'hb-1', status: 'ACTIVE', externalWritesEnabled: true })
    await render(['p7'], [hepsiburada])
    await settle()
    expect(card().textContent).not.toContain('alınamadı')
    act(() => pill()!.click())
    expect(panel().querySelector('.pg-crow')?.textContent).toContain('Kazak')
    // Nothing is chosen for the user.
    expect(panel().querySelector('.vp-trigger')?.textContent).toBe('Hepsiburada Kategorisi Seçin')
    await pickCategory('Giyim > Elbise')
    await act(async () => { button('Kaydet').click() })
    await settle()
    expect(api.categoryPuts).toEqual([{ path: '/mappings/categories/c1', body: { connectionId: 'hb', snapshotId: 's1', externalId: '411', status: 'VERIFIED' } }])
    // The check runs again: nothing is left, and the record is ready on Hepsiburada now.
    expect(panel().textContent).toContain('Hepsi hazır')
    await act(async () => { button('Platformlara Dön').click() })
    expect(pill()).toBeNull()
    expect(cardButton().disabled).toBe(false)
  })

  it('blocks a Shopify store whose write permissions are not verified, as the editor card does', async () => {
    const shopify = testConnection({ id: 'sh', platformCode: 'SHOPIFY', displayName: 'Shopify Mağaza', externalStoreId: 'sh-1', status: 'ACTIVE', externalWritesEnabled: true })
    api.capabilities = ['PRODUCT_WRITE', 'INVENTORY_WRITE', 'PUBLICATION_READ']
    await render(['p7'], [shopify])
    await settle()
    expect(card().textContent).toContain('1/1 Üründe Zorunlu Eksik')
    expect(cardButton().disabled).toBe(true)
    act(() => pill()!.click())
    expect(panel().textContent).toContain('Shopify API izinleri')
    expect(panel().textContent).toContain('PUBLICATION_WRITE')
    expect(panel().querySelector<HTMLAnchorElement>('a[href="/integrations"]')!.target).toBe('_blank')
  })

  it('lets a Shopify store with every write permission verified through, reading them once', async () => {
    const shopify = testConnection({ id: 'sh', platformCode: 'SHOPIFY', displayName: 'Shopify Mağaza', externalStoreId: 'sh-1', status: 'ACTIVE', externalWritesEnabled: true })
    api.capabilities = ['PRODUCT_WRITE', 'INVENTORY_WRITE', 'PUBLICATION_READ', 'PUBLICATION_WRITE']
    await render(['p7', 'p8'], [shopify])
    await settle()
    expect(pill()).toBeNull()
    expect(cardButton().disabled).toBe(false)
    expect(api.capabilityReads).toBe(1)
  })

  it('shows optional warnings in a yellow badge beside the status, not as a box under the card', async () => {
    api.withWarnings = true
    await render(['p7'])
    await settle()
    expect(card().querySelector('.publish-platform-warning')).toBeNull()
    const badge = card().querySelector<HTMLButtonElement>('.publish-issue-trigger.status-warning')!
    expect(badge.textContent).toContain('1 uyarı')
    expect(card().textContent).toContain('Yayın için seçilmedi')
    act(() => badge.click())
    expect(card().querySelector('.publish-issue-optional li')?.textContent).toContain('Renk')
    // The warning row itself opens the mappings; there is no row of fix buttons.
    expect(card().querySelector('.publish-issue-actions')).toBeNull()
    expect(card().querySelector('.publish-issue-optional .publish-issue-chip')?.textContent).toContain('Renk')
    expect(cardButton().disabled).toBe(false)
  })

  it('warns on Trendyol, never blocks, when an optional field has an unmapped value: the publication leaves the value out', async () => {
    api.withUnmappedValue = true
    await render(['p7'])
    await settle()
    expect(pill()).toBeNull()
    expect(cardButton().disabled).toBe(false)
    const badge = card().querySelector<HTMLButtonElement>('.publish-issue-trigger.status-warning')!
    expect(badge.textContent).toContain('1 uyarı')
    act(() => badge.click())
    const chip = card().querySelector('.publish-issue-optional .publish-issue-chip')!
    expect(chip.getAttribute('aria-label')).toContain('Kırmızı')
    expect(chip.getAttribute('aria-label')).toContain('gönderilmez')
  })

  // Some of its variants are on Trendyol already: the send adds to the live card, where the left-out value may not hold, so the
  // server refuses it (CatalogPublicationService, review of 19 Dec 2026) and the check blocks it in red.
  it('blocks on Trendyol when the send adds variants to a card already there, as the publication refuses it', async () => {
    api.withUnmappedValue = true
    const listed = { id: 'p7', title: 'RYP007', variants: [], platformStatuses: [{ platform: 'Trendyol Mağaza', platformCode: 'TRENDYOL', status: 'REJECTED', matchedVariantCount: 1, variantCount: 2 }] }
    await render(['p7'], [connection], [listed])
    await settle()
    expect(card().querySelector('.publish-issue-trigger.status-warning')).toBeNull()
    expect(card().textContent).toContain('1/1 Üründe Zorunlu Eksik')
    expect(cardButton().disabled).toBe(true)
    act(() => pill()!.click())
    expect(panel().textContent).toContain('Kırmızı')
  })

  it('blocks a record on Hepsiburada whose optional field has an unmapped value, naming the field and the value, as the publication refuses it', async () => {
    const hepsiburada = testConnection({ id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', externalStoreId: 'hb-1', status: 'ACTIVE', externalWritesEnabled: true })
    api.withUnmappedValue = true
    api.hbMapped = true
    await render(['p7'], [hepsiburada])
    await settle()
    expect(card().querySelector('.publish-issue-trigger.status-warning')).toBeNull()
    expect(card().textContent).toContain('1/1 Üründe Zorunlu Eksik')
    expect(cardButton().disabled).toBe(true)
    act(() => pill()!.click())
    expect(panel().textContent).toContain('Kırmızı')
  })
})

describe('BulkPublishDialog head and VAT texts', () => {
  const headLine = () => document.querySelector('.bulk-publish-window header > small')?.textContent

  it('counts models and colour cards apart, and says Filtredeki over a filter', async () => {
    await render(['p6', 'p7'], [connection], [], { cardCount: 1 })
    expect(headLine()).toBe('Seçili 1 model (2 renk kartı)')
    act(() => root.unmount())
    root = createRoot(container)
    await render(['p6', 'p7'], [connection], [], { cardCount: 1, scope: 'filter' })
    expect(headLine()).toBe('Filtredeki 1 model (2 renk kartı)')
  })

  it('says in the title hint that the picked models go to the picked marketplaces', async () => {
    await render(['p7'])
    const mark = document.querySelector<HTMLButtonElement>('button[aria-label="Platformlarda Yayınla hakkında"]')!
    await act(async () => { mark.click() })
    expect(document.querySelector('.title-hint-tip')?.textContent).toBe('Seçili modellerin renk kartları seçtiğiniz pazaryerlerine gönderilir. Zaten yayında ya da işlemde olan renk kartları atlanır.')
  })

  const cut = (id: string) => ({ ...(api.products[id] as object), platformStatuses: [{ platform: 'Trendyol Mağaza', platformCode: 'TRENDYOL', status: 'UNLINKED', matchedVariantCount: 0, variantCount: 1, unlinkedVariantCount: 1 }] })
  it('names a store the owner cut every selected card from, and does not let it be picked', async () => {
    await render(['p7'], [connection], [cut('p7')])
    await settle()
    expect(card().textContent).toContain('Bağlantısı Koparıldı')
    expect(cardButton().disabled).toBe(true)
    expect(cardButton().title).toContain('Platform menüsünden Bağlantıyı Geri Al')
    expect(button('Tümünü Seç')).toBeUndefined()
  })

  it('sends the other cards of a store without the cut one', async () => {
    await render(['p7', 'p8'], [connection], [cut('p7'), api.products.p8])
    await settle()
    expect(cardButton().disabled).toBe(false)
    await act(async () => { cardButton().click() })
    await act(async () => { button('Yayınla').click() })
    await settle()
    expect(api.posts).toEqual([{ productIds: ['p8'], connectionIds: ['ty'] }])
  })

  it('does not call a card ready that the send would pass over', async () => {
    api.there = ['p7']
    await render(['p7'], [connection], [api.products.p7])
    await settle()
    expect(cardButton().disabled).toBe(true)
    expect(card().textContent).toContain('Gönderilecek yeni varyant yok')
  })

  it('counts the colour cards with no VAT rate', async () => {
    const noVat = (id: string) => ({ ...(api.products[id] as object), vatRate: null })
    await render(['p7', 'p8'], [connection], [noVat('p7'), noVat('p8')])
    expect(document.querySelector('.bulk-publish-vat small')?.textContent).toBe('2 kaydın ürün modelinde KDV oranı yok; gönderilmez. Ürünü açıp KDV Oranı seçip kaydedin.')
  })
})
