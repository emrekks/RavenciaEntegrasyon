import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'

// The owner's family of 30 Nov 2026: 11 colours × 4 sizes, one card per colour. The list shows the slim cards; each card
// read by id (GET /products/{id}) lists the whole family with its offers and the stock as stored now.
const colors = ['Bej', 'Bordo', 'Ekru', 'Gri', 'Haki', 'Lacivert', 'Mavi', 'Mürdüm', 'Siyah', 'Tarçın', 'Zümrüt']
const sizes = ['S', 'M', 'L', 'XL']
const variantOf = (color: string, size: string, read: boolean) => testVariant({
  id: `${color}-${size}`, sku: `SKU-${color}-${size}`, modelCode: 'M1', productId: `p-${color}`, optionSignature: `Renk: ${color} | Beden: ${size}`,
  onHand: read ? 5 : 3, available: read ? 5 : 3, inventoryVersion: 1, currency: 'TRY', salePrice: 100, listPrice: 120, options: { Renk: color, Beden: size },
  platformStatuses: read ? [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL' })] : null
})
const card = (color: string, read: boolean) => testProduct({
  id: `p-${color}`, title: 'Gömlek', modelCode: 'M1', brandId: 'b1', familyKey: 'b1|M1', totalStock: 12, activePlatforms: [],
  variants: read ? colors.flatMap(each => sizes.map(size => variantOf(each, size, true))) : sizes.map(size => variantOf(color, size, false))
})
const requested: string[] = []
const heldAnswers: Array<() => void> = []
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    requested.push(path)
    if (path.startsWith('/products/summary')) return { totalCount: 11, activeCount: 11, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/products?')) return { items: colors.map(color => card(color, false)), nextCursor: null, hasMore: false, totalCount: 11 }
    if (path.startsWith('/products/p-')) { await new Promise<void>(resolve => heldAnswers.push(resolve)); return card(path.slice('/products/p-'.length), true) }
    if (path.startsWith('/jobs')) return []
    if (path.startsWith('/connections')) return { items: [] }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})
vi.mock('./quick-edit-products', async importOriginal => {
  const original = await importOriginal<typeof import('./quick-edit-products')>()
  return { ...original, quickEditVariantItems: vi.fn(original.quickEditVariantItems) }
})

import { quickEditVariantItems } from './quick-edit-products'
import { ProductsPage } from './ProductsPage'

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  localStorage.clear()
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  requested.length = 0
  heldAnswers.length = 0
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => {
  act(() => root?.unmount())
  container.remove()
})
const settle = async (rounds = 5) => { for (let index = 0; index < rounds; index++) await act(async () => { await new Promise(resolve => setTimeout(resolve, 5)) }) }
const cardReads = () => requested.filter(path => path.startsWith('/products/p-')).length

// The window is drawn from the list's cards and its matrix laid out once; the 11 reads land together and lay it out once
// more. Laying it out again in between (a new products array on a page render that changed nothing in the window) is
// the whole page and the 44-cell matrix drawn again while the person is already clicking.
it('opens a family from its row with one layout before the reads and one after, keeping what was typed meanwhile', async () => {
  root = createRoot(container)
  await act(async () => {
    root.render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>)
  })
  for (let index = 0; index < 40 && !container.querySelector('[aria-label="Gömlek: stoğu düzenle"]'); index++) await settle(1)
  await settle(10)
  vi.mocked(quickEditVariantItems).mockClear()

  await act(async () => { container.querySelector<HTMLButtonElement>('[aria-label="Gömlek: stoğu düzenle"]')!.click() })
  await settle()
  expect(document.body.querySelectorAll('input[data-mr]')).toHaveLength(44)
  expect(quickEditVariantItems).toHaveBeenCalledTimes(1)

  // Typed before the reads answer: the answer brings a new stored stock (5) and must not replace the typed 7.
  const typed = document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-Gri-M stok"]')!
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(typed, '7')
    typed.dispatchEvent(new Event('input', { bubbles: true }))
  })
  vi.mocked(quickEditVariantItems).mockClear()

  while (cardReads() < 11 || heldAnswers.length) { heldAnswers.splice(0).forEach(release => release()); await settle(1) }
  await settle(10)
  expect(cardReads()).toBe(11)
  expect(quickEditVariantItems).toHaveBeenCalledTimes(1)
  expect(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-Gri-M stok"]')!.value).toBe('7')
  expect(document.body.querySelector<HTMLInputElement>('input[aria-label="SKU-Gri-S stok"]')!.value).toBe('5')
})
