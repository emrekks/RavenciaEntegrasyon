import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Opening the publish window on a saved product with a colour and a size, five stores (live 22 Dec 2026, 0074EGM: 16 checks of the
// send for 5 answers, 11 of them dropped on the way). Every answer takes a moment, as the server's do.
const asked = vi.hoisted(() => [] as Array<{ body: { productIds: string[]; connectionIds: string[]; brandId: string | null }; dropped: boolean }>)
const send = vi.hoisted(() => ({ fails: false }))
const stores = vi.hoisted(() => ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM'])

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const { everyCardReady } = await import('../../../test/publication-readiness-answers')
  const values = (names: string[]) => names.map((value, index) => ({ id: value, value, sortOrder: index, isActive: true }))
  const option = (id: string, name: string, names: string[], displayOrder: number) => ({ attributeId: id, isRequired: true, allowsCustomValue: false, displayOrder, role: 'OPTION', attribute: { id, code: id, name, dataType: 'SINGLE_SELECT', isActive: true, version: 1, values: values(names) } })
  const variants = ['p1', 'p2'].flatMap(productId => ['S', 'M'].map(size => ({
    id: `${productId}-${size}`, productId, version: 1, sku: `${productId}-${size}`, barcode: `868${productId}${size}`, modelCode: '0074EGM', optionSignature: '-', status: 'ACTIVE', desi: 1, onHand: 3, available: 3, inventoryVersion: 1,
    listPrice: 100, salePrice: 90, defaultListPrice: 100, defaultSalePrice: 90, currency: 'TRY', mediaUrls: ['https://cdn.example/a.jpg'], options: { Renk: productId === 'p1' ? 'Siyah' : 'Ekru', Beden: size }, attributes: [], platformStatuses: []
  })))
  const product = { id: 'p1', version: 1, title: 'Yonca Elbise', description: 'Uzun elbise.', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-12-01T10:00:00Z', warrantyMonths: 0, deliveryDays: 2, vatRate: 10, vatInclusion: 'INCLUDED',
    variants, primaryImageUrl: 'https://cdn.example/a.jpg', totalStock: 12, startingPrice: 90, currency: 'TRY', modelCode: '0074EGM', activePlatforms: [], mediaUrls: ['https://cdn.example/a.jpg'], attributes: [], familyProductIds: ['p1', 'p2'] }
  const wait = (ms: number, signal?: AbortSignal | null) => new Promise<void>((resolve, reject) => {
    const timer = setTimeout(resolve, ms)
    signal?.addEventListener('abort', () => { clearTimeout(timer); reject(signal.reason) })
  })
  const respond = async (path: string, init?: RequestInit) => {
    if (path === '/products/publication-readiness') {
      const request = { body: JSON.parse(String(init?.body)), dropped: false }
      asked.push(request)
      init?.signal?.addEventListener('abort', () => { request.dropped = true })
      await wait(60, init?.signal)
      if (send.fails) throw new Error('Sunucu yanıt vermedi.')
      return everyCardReady(init)
    }
    await wait(path.includes('/publication-status/p2') ? 25 : 5)
    if (path === '/products/p1') return product
    if (path.startsWith('/mappings/categories/')) return { externalId: '10', snapshotId: 's', status: 'VERIFIED', version: 1 }
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's', items: [{ externalId: '10', name: 'Elbise', isActive: true, isLeaf: true }] }
    if (path === '/catalog/variant-codes/taken') return { items: [] }
    if (path.startsWith('/catalog/categories/c1/attribute-requirements')) { await wait(15); return [option('renk', 'Renk', ['Siyah', 'Ekru'], 1), option('beden', 'Beden', ['S', 'M'], 2)] }
    if (path.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null, profileId: null }
    return path.includes('/attribute-defaults') || path.includes('/capabilities') ? [] : null
  }
  const lists: Record<string, unknown[]> = {
    '/connections': stores.map(code => ({ id: code, platformCode: code, displayName: code, externalStoreId: '1', status: 'ACTIVE', externalWritesEnabled: true })),
    '/catalog/categories': [{ id: 'c1', name: 'Elbise', isLeaf: true, isActive: true, path: 'Elbise', depth: 0, version: 1 }],
    '/catalog/brands': [{ id: 'b1', name: 'Ravencia', isActive: true, version: 1 }]
  }
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(async (path: string) => { await wait(5); return { items: Object.entries(lists).find(([key]) => path.startsWith(key))?.[1] ?? [], nextCursor: null, hasMore: false } }) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { act } from 'react'
import { noteWriteEnded } from '../../../shared/api/writes'
import { cleanup, click, render, until } from '../../../test/render'
import { NewProductPage } from './ProductEditorPages'

document.execCommand = () => true
beforeEach(() => { asked.length = 0; send.fails = false })
afterEach(() => cleanup())

const openPublishWindow = async () => {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role: 'OWNER' })
  render(<QueryClientProvider client={client}><MemoryRouter><main><NewProductPage editProductId="p1" publishOnly /></main></MemoryRouter></QueryClientProvider>)
  await until(() => document.querySelectorAll('.publish-platform-card:not(.is-settling)').length === stores.length, 'every card settled')
}

describe('the check of the send when the publish window opens', () => {
  it('is asked once a store, about the whole model, and never dropped', async () => {
    await openPublishWindow()
    expect(asked.filter(request => request.dropped)).toEqual([])
    expect(asked.map(({ body }) => body.connectionIds.join()).sort()).toEqual([...stores].sort())
    expect(asked.every(({ body }) => body.productIds.join() === 'p1,p2' && !body.brandId)).toBe(true)
  })
})

// Yayınla is enabled only when the readiness on screen was computed for exactly the current saved state and selection.
describe('Yayınla after a save', () => {
  const publish = () => document.querySelector<HTMLButtonElement>('.publish-selection-footer button[type="submit"]')!
  // PttAVM: the store of this world whose own checks find nothing missing.
  const card = () => Array.from(document.querySelectorAll<HTMLElement>('.publish-platform-card')).find(item => item.textContent.startsWith('PTTAVM'))!
  const head = () => card().querySelector<HTMLButtonElement>('.publish-platform-card-head')!
  const chosen = async () => {
    await openPublishWindow()
    expect(head().disabled).toBe(false)
    click(head())
    expect(head().getAttribute('aria-pressed')).toBe('true')
    expect(publish().disabled).toBe(false)
  }

  it('waits for the answer that follows the save', async () => {
    await chosen()
    const before = asked.length
    act(() => noteWriteEnded())
    expect(publish().disabled).toBe(true)
    expect(publish().title).toBe('Seçilen platformların yayın kontrolü sürüyor.')
    // The card keeps what it showed, and says that it is being checked.
    expect(card().classList.contains('is-settling')).toBe(false)
    expect(card().textContent).toContain('Zorunlu alanlar kontrol ediliyor…')
    let early = false
    await until(() => { early ||= !publish().disabled && asked.length < before + stores.length; return !publish().disabled }, 'the new answer')
    expect(early).toBe(false)
    expect(head().getAttribute('aria-pressed')).toBe('true')
  })

  it('never goes by the old answer when the new one fails', async () => {
    await chosen()
    send.fails = true
    act(() => noteWriteEnded())
    let sendable = false
    await until(() => { sendable ||= !publish().disabled && head().getAttribute('aria-pressed') === 'true'; return card().textContent.includes('Durum Okunamadı') }, 'the failed answer')
    expect(sendable).toBe(false)
    expect(head().getAttribute('aria-pressed')).toBe('false')
    expect(head().disabled).toBe(true)
  })
})
