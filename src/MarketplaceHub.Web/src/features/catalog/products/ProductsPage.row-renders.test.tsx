import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { testProduct, testVariant } from '../../../test/product'

// A full page: 20 model families, 4 colour cards of 4 sizes each.
const colors = ['Bej', 'Bordo', 'Ekru', 'Gri']
const sizes = ['S', 'M', 'L', 'XL']
const items = Array.from({ length: 20 }, (_, model) => colors.map(color => testProduct({
  id: `p-${model}-${color}`, title: `Gömlek ${model}`, modelCode: `M${model}`, brandId: 'b1', familyKey: `b1|M${model}`, totalStock: 12, activePlatforms: [],
  variants: sizes.map(size => testVariant({
    id: `${model}-${color}-${size}`,
    sku: `SKU-${model}-${color}-${size}`,
    modelCode: `M${model}`,
    productId: `p-${model}-${color}`,
    optionSignature: `Renk: ${color} | Beden: ${size}`,
    onHand: 3,
    available: 3,
    salePrice: 100,
    listPrice: 120,
    currency: 'TRY',
    options: { Renk: color, Beden: size }
  }))
}))).flat()
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/products/summary')) return { totalCount: 80, activeCount: 80, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/products?')) return { items, nextCursor: null, hasMore: false, totalCount: 80 }
    if (path.startsWith('/products/p-')) return items.find(product => product.id === path.slice('/products/'.length))
    if (path.startsWith('/jobs')) return []
    return { items: [] }
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})
// Read once per drawing of a row (and by nothing else on this page while no status window is open): counts the rows drawn.
vi.mock('./product-group-image', async importOriginal => {
  const original = await importOriginal<typeof import('./product-group-image')>()
  return { ...original, productGroupImage: vi.fn(original.productGroupImage) }
})

import { productGroupImage } from './product-group-image'
import { ProductsPage } from './ProductsPage'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  localStorage.clear()
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})
const settle = async (rounds = 5) => { await settleWhileBusy(busyClient, rounds, 5) }
const rowsDrawn = () => vi.mocked(productGroupImage).mock.calls.length
function type(input: HTMLInputElement, value: string) {
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
    input.dispatchEvent(new Event('input', { bubbles: true }))
  })
}

async function renderPage() {
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={(busyClient = new QueryClient({ defaultOptions: { queries: { retry: false } } }))}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>)
  })
  for (let index = 0; index < 60 && container.querySelectorAll('[aria-label$=": stoğu düzenle"]').length < 20; index++) await settle(1)
  await settle(10)
  expect(container.querySelectorAll('[aria-label$=": stoğu düzenle"]')).toHaveLength(20)
}

// Every row was drawn again on every render of the page: a window opening, each keystroke in a window the page holds.
it('draws no row again when a window opens or a key is typed in one, and the rows act on the page as it is now', async () => {
  await renderPage()

  vi.mocked(productGroupImage).mockClear()
  await act(async () => { container.querySelector<HTMLButtonElement>('[aria-label="Gömlek 3: stoğu düzenle"]')!.click() })
  await settle()
  expect(document.body.querySelectorAll('input[data-mr]')).toHaveLength(16)
  expect(rowsDrawn()).toBe(0)
  await act(async () => { document.body.querySelector<HTMLButtonElement>('.rr-modal .rr-m-head .rr-icon-btn')!.click() })
  await settle(20)
  expect(document.body.querySelectorAll('input[data-mr]')).toHaveLength(0)

  await act(async () => { [...container.querySelectorAll('button')].find(button => button.textContent?.includes('Platformdan Ürün Çek'))!.click() })
  await act(async () => { [...document.body.querySelectorAll<HTMLButtonElement>('[role="tab"]')].find(button => button.textContent === 'Tek Ürün Çekimi')!.click() })
  const lookup = document.body.querySelector<HTMLInputElement>('.rr-pimport-modal input.rr-in')!
  vi.mocked(productGroupImage).mockClear()
  for (const text of ['8', '86', '869']) type(lookup, text)
  expect(lookup.value).toBe('869')
  expect(rowsDrawn()).toBe(0)
  await act(async () => { document.body.querySelector<HTMLButtonElement>('.rr-pimport-modal .rr-m-head .rr-icon-btn')!.click() })
  await settle(20)

  // A row's tick works on the selection as it is now (a handler kept from an earlier render would drop the first pick).
  vi.mocked(productGroupImage).mockClear()
  await act(async () => { container.querySelector<HTMLInputElement>('[aria-label="Gömlek 1 ürün grubunu seç"]')!.click() })
  await act(async () => { container.querySelector<HTMLInputElement>('[aria-label="Gömlek 2 ürün grubunu seç"]')!.click() })
  expect(container.querySelector<HTMLInputElement>('[aria-label="Gömlek 1 ürün grubunu seç"]')!.checked).toBe(true)
  expect(container.querySelector<HTMLInputElement>('[aria-label="Gömlek 2 ürün grubunu seç"]')!.checked).toBe(true)
  expect(rowsDrawn()).toBe(2)
})
