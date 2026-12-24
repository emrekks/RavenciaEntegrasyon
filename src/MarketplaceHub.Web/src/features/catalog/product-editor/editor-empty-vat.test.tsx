import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter, Route, Routes, type InitialEntry } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'

// Owner, 24 Dec 2026: a card without a KDV opens with the box empty and marked (it used to open at 10 %, saved unnoticed). What
// does not need the KDV is saved; publishing waits for it.
const fixture = vi.hoisted(() => {
  const state = { calls: [] as Array<{ method: string; path: string; body?: Record<string, unknown> }>, brandId: 'b1' as string | null }
  const variant = (
    id: string,
    sku: string,
    colour: string
  ) => (
    {
      id,
      productId: 'p1',
      version: 1,
      sku,
      barcode: `${sku}-B`,
      modelCode: 'M-1',
      optionSignature: `Renk: ${colour}`,
      status: 'ACTIVE',
      weight: null,
      width: null,
      height: null,
      length: null,
      desi: 1,
      costPrice: null,
      onHand: 0,
      available: 0,
      inventoryVersion: 1,
      offerId: null,
      listPrice: 100,
      salePrice: 90,
      defaultListPrice: 100,
      defaultSalePrice: 90,
      currency: 'TRY',
      offerStatus: null,
      priceVersion: null,
      offerVersion: null,
      vatRate: 20,
      vatInclusion: 'INCLUDED',
      roundingMode: null,
      safetyStock: 0,
      mediaUrls: [],
      options: { Renk: colour },
      attributes: []
    }
  )
  const product = () => ({
    id: 'p1', version: 3, title: 'Ürün', description: 'Açıklama', brandId: state.brandId, categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-10T15:00:00Z',
    variants: [variant('v1', 'SKU-1', 'Bej'), variant('v2', 'SKU-2', 'Mor')], primaryImageUrl: null, totalStock: 0, startingPrice: 90, currency: 'TRY', modelCode: 'M-1', activePlatforms: [],
    defaultListPrice: 120, defaultSalePrice: 99.9, warrantyMonths: 0, deliveryDays: 1, vatRate: null, vatInclusion: null,
    mediaUrls: [], familyMediaUrls: [], familyMediaItems: [], attributes: [], familyProductIds: ['p1']
  })
  return { state, product }
})

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    fixture.state.calls.push({ method: init?.method ?? 'GET', path, ...(typeof init?.body === 'string' ? { body: JSON.parse(init.body) } : {}) })
    if (path === '/products/p1' && init?.method === 'PATCH') return fixture.product()
    if (path === '/products/p1') return fixture.product()
    if (path.includes('/capabilities') || path.includes('/attribute-requirements')) return []
    if (path === '/products' && init?.method === 'POST') return fixture.product()
    return null
  }
  const pages = async () => ({ items: [], nextCursor: null, hasMore: false })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { NewProductPage, ProductDetailPage } from './ProductEditorPages'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  fixture.state.calls.length = 0
  fixture.state.brandId = 'b1'
  // jsdom has no layout: the jump to a red variant code scrolls it into view.
  Element.prototype.scrollIntoView ??= () => undefined
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function settle(rounds = 10) {
  await settleWhileBusy(busyClient, rounds, 10)
}

function setValue(input: HTMLInputElement, value: string) {
  const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!
  act(() => { setter.call(input, value); input.dispatchEvent(new Event('input', { bubbles: true })) })
}

async function renderAt(entry: InitialEntry) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  busyClient = client
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[entry]}><main><Routes>
      <Route path="/products/new" element={<NewProductPage />} />
      <Route path="/products/:id" element={<ProductDetailPage />} />
    </Routes></main></MemoryRouter></QueryClientProvider>)
  })
  await settle()
}



const vatBox = () => document.querySelector<HTMLElement>('#product-editor-vat-rate')!
const press = async (label: string) => {
  const button = Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent?.trim() === label)!
  await act(async () => { button.click() })
  await settle()
}
const patches = () => fixture.state.calls.filter(call => call.method === 'PATCH' && call.path === '/products/p1')

it('opens with the box empty and marked, saves another field without a rate, and does not guess one', async () => {
  await renderAt('/products/p1')
  expect(vatBox().textContent).toContain('Seçin')
  expect(vatBox().closest('label')!.textContent).toContain('KDV Oranı zorunlu ve boş.')
  setValue(document.querySelector<HTMLInputElement>('.product-title-field input')!, 'Yeni Ad')
  await press('Kaydet')
  expect(patches().map(call => [call.body!.title, call.body!.vatRate, call.body!.vatInclusion])).toEqual([['Yeni Ad', null, null]])
})

it('waits for the rate before it publishes', async () => {
  await renderAt('/products/p1')
  act(() => { document.querySelector<HTMLButtonElement>('[role="tab"][data-step="4"]')!.click() })
  await settle(3)
  await press('Yayınla')
  expect(patches()).toEqual([])
  expect(vatBox().closest('label')!.textContent).toContain('KDV oranı zorunludur.')
})
