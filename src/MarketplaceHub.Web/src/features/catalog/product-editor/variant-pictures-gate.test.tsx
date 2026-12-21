import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Owner, 19 Dec 2026 ("Gönderim yapılmadan ürün görsellerini eşlemesini istesin"), live MZ048: one card holding several colours, its
// gallery every colour's, nothing assigned, every row icon at 0. A send that takes the pictures waits until each colour has its own;
// Kaydet and a price or stock update do not.
const fixture = vi.hoisted(() => {
  const gallery = ['https://cdn.example.com/bej.jpg', 'https://cdn.example.com/mor.jpg']
  const state = { calls: [] as Array<{ method: string; path: string }>, fields: ['IMAGES'] as string[], assigned: false, trendyol: null as null | 'LIVE' | 'APPROVAL_PENDING' }
  const variant = (id: string, colour: string, size: string, index: number) => ({
    id, productId: 'p1', version: 1, sku: `MZ-${index}`, barcode: `MZ-${index}`, modelCode: 'MZ', optionSignature: `Renk: ${colour} | Beden: ${size}`,
    status: 'ACTIVE', weight: null, width: null, height: null, length: null, desi: 1, costPrice: null, onHand: 0, available: 0, inventoryVersion: 1,
    offerId: null, listPrice: 100, salePrice: 90, defaultListPrice: 100, defaultSalePrice: 90, currency: 'TRY', offerStatus: null, priceVersion: null,
    offerVersion: null, vatRate: 20, vatInclusion: 'INCLUDED', roundingMode: null, safetyStock: 0,
    mediaUrls: state.assigned ? [colour === 'Bej' ? gallery[0] : gallery[1]] : [], options: { Renk: colour, Beden: size }, attributes: [],
    platformStatuses: state.trendyol ? [{
      platform: 'Trendyol Mağaza', platformCode: 'TRENDYOL', connectionId: 't1', isLinked: true, isMatched: state.trendyol === 'LIVE', isMissing: false,
      status: state.trendyol, listingStatus: state.trendyol
    }] : null
  })
  const product = () => ({
    id: 'p1', version: 3, title: 'Ürün', description: 'Açıklama', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-12-19T09:00:00Z',
    variants: [variant('v1', 'Bej', 'S', 1), variant('v2', 'Bej', 'M', 2), variant('v3', 'Mor', 'S', 3), variant('v4', 'Mor', 'M', 4)],
    primaryImageUrl: gallery[0], totalStock: 0, startingPrice: 90, currency: 'TRY', modelCode: 'MZ', activePlatforms: [], defaultListPrice: 100, defaultSalePrice: 90,
    warrantyMonths: 0, deliveryDays: 1, vatRate: 20, vatInclusion: 'INCLUDED', mediaUrls: gallery, familyMediaUrls: gallery, familyMediaItems: [], attributes: [],
    familyProductIds: ['p1'], familyGalleries: [{ productId: 'p1', mediaUrls: gallery, variantMediaUrls: state.assigned ? gallery : [], sizeChartUrl: null }]
  })
  const connection = { id: 't1', platformCode: 'TRENDYOL', displayName: 'Trendyol Mağaza', externalStoreId: '1', status: 'ACTIVE', externalWritesEnabled: true }
  return { state, product, connection }
})

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') return (await import('../../../test/publication-readiness-answers')).everyCardReady(init)
    const method = init?.method ?? 'GET'
    fixture.state.calls.push({ method, path })
    if (path === '/products/p1') return fixture.product()
    if (path === '/settings/platform-update') return { version: 1, settings: { fields: fixture.state.fields, openGroups: ['product', 'sales'], connectionIds: ['t1'] } }
    if (path.startsWith('/products/p1/publication-status/')) return { actualStatus: 'NOT_PUBLISHED', lastJobStatus: null, profileId: null }
    if (path.includes('/capabilities') || path.includes('/attribute-requirements')) return []
    return null
  }
  const pages = async (path: string) => ({
    items: path.startsWith('/connections') ? [fixture.connection] : path.startsWith('/catalog/categories') ? [{ id: 'c1', name: 'Bluz', isLeaf: true, isActive: true, path: 'Bluz', depth: 0, version: 1 }] : [],
    nextCursor: null,
    hasMore: false
  })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { ToastStackProvider } from '../../../shared/components/ToastStack'
import { NewProductPage } from './ProductEditorPages'
import { settleWhileBusy } from '../../../test/render'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root
let client: QueryClient

beforeEach(() => {
  fixture.state.calls.length = 0
  fixture.state.fields = ['IMAGES']
  fixture.state.assigned = false
  fixture.state.trendyol = null
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function renderEditor() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter><ToastStackProvider><main><NewProductPage editProductId="p1" /></main></ToastStackProvider></MemoryRouter></QueryClientProvider>)
  })
  await settleWhileBusy(client, 20, 10)
}

const writes = () => fixture.state.calls.filter(call => call.method !== 'GET' && call.path !== '/catalog/variant-codes/taken')
const toast = () => document.querySelector('.app-toast-error')
const step = () => container.querySelector('[data-wizard-step]')!.getAttribute('data-wizard-step')
const press = async (selector: string) => {
  await act(async () => { container.querySelector<HTMLButtonElement>(selector)!.click() })
  await settleWhileBusy(client, 10, 10)
}

describe('a send while a colour of a shared card has no picture of its own', () => {
  it('Hızlı Güncelle carrying Görseller sends nothing and offers Seçeneklere Görsel Ata; Kaydet still saves', async () => {
    await renderEditor()
    await press('button[aria-label="Hızlı Güncelle"]')
    expect(writes()).toEqual([])
    expect(toast()?.textContent).toContain('4 seçeneğin görseli yok. Göndermeden önce görselleri eşleyin.')
    const assign = toast()!.querySelector<HTMLButtonElement>('.app-toast-action')!
    expect(assign.textContent).toBe('Seçeneklere Görsel Ata')
    await act(async () => { assign.click() })
    expect([...document.querySelectorAll('h2, h3')].some(heading => heading.textContent?.trim() === 'Seçeneklere Görsel Ata')).toBe(true)

    // Kaydet is a save to the panel, not a send: it never waits for the pictures.
    await act(async () => { document.querySelector<HTMLButtonElement>('.variant-media-modal button.secondary, [aria-label="Kapat"]')?.click() })
    const save = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
    await act(async () => { save.form!.requestSubmit(save) })
    await settleWhileBusy(client, 20, 10)
    expect(writes().some(call => call.method === 'PATCH' && call.path === '/products/p1')).toBe(true)
  })

  it('Hızlı Güncelle of price and stock alone goes on: the store keeps the pictures it has', async () => {
    fixture.state.fields = ['PRICE', 'STOCK']
    await renderEditor()
    await press('button[aria-label="Hızlı Güncelle"]')
    expect(toast()?.textContent ?? '').not.toContain('görseli yok')
    expect(writes().some(call => call.method === 'PATCH' && call.path === '/products/p1')).toBe(true)
  })

  it('a product field to a Trendyol card not approved yet waits too (the whole card goes), once approved it goes', async () => {
    fixture.state.fields = ['TITLE']
    fixture.state.trendyol = 'APPROVAL_PENDING'
    await renderEditor()
    await press('button[aria-label="Hızlı Güncelle"]')
    expect(writes()).toEqual([])
    expect(toast()?.textContent).toContain('4 seçeneğin görseli yok.')

    act(() => root.unmount())
    root = createRoot(container)
    fixture.state.trendyol = 'LIVE'
    await renderEditor()
    await press('button[aria-label="Hızlı Güncelle"]')
    expect(toast()?.textContent ?? '').not.toContain('görseli yok')
    expect(writes().some(call => call.method === 'PATCH' && call.path === '/products/p1')).toBe(true)
  })

  it('Yayınlamaya Devam Et waits too, and opens Yayınlama once each colour has its pictures', async () => {
    await renderEditor()
    await press('[role="tab"][data-step="3"]')
    await press('button[aria-label="Yayınlamaya Devam Et"]')
    expect(step()).toBe('3')
    expect(toast()?.textContent).toContain('4 seçeneğin görseli yok.')

    act(() => root.unmount())
    root = createRoot(container)
    fixture.state.assigned = true
    await renderEditor()
    await press('[role="tab"][data-step="3"]')
    await press('button[aria-label="Yayınlamaya Devam Et"]')
    expect(step()).toBe('4')
    expect(toast()).toBeNull()
  })
})
