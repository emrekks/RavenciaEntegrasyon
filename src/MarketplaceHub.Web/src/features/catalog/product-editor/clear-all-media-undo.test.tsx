import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { settleUntilQuiet } from '../../../test/render'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// "Tümünü Temizle" then "Geri Al": the variants' picture assignments and the size chart mark come back too; without them
// the next Kaydet removed every colour's assignments.
const url = (name: string) => `https://cdn.example.com/${name}.jpg`
const bordo = [url('bordo-1'), url('bordo-2')]
const siyah = [url('siyah-1'), url('siyah-2')]

const fixture = vi.hoisted(() => ({ calls: [] as Array<{ method: string; path: string; body: unknown }>, opened: 'siyah' }))

function family(opened: string) {
  const variant = (id: string, productId: string, colour: string, size: string, mediaUrls: string[], index: number) => ({
    id, productId, version: 1, sku: `MZ051BYC-${index}`, barcode: `MZ051BYC-${index}`, modelCode: 'MZ051BYC', optionSignature: `Renk: ${colour} | Beden: ${size}`, status: 'ACTIVE',
    weight: null, width: null, height: null, length: null, desi: 1, costPrice: null, onHand: 1, available: 1, inventoryVersion: 1, offerId: null, listPrice: 100, salePrice: 90, currency: 'TRY',
    offerStatus: null, priceVersion: null, offerVersion: null, vatRate: 10, vatInclusion: 'INCLUDED', roundingMode: null, safetyStock: 0, mediaUrls, options: { Renk: colour, Beden: size }, attributes: []
  })
  const galleries = [
    { productId: 'bordo', mediaUrls: bordo, variantMediaUrls: bordo, sizeChartUrl: null },
    { productId: 'siyah', mediaUrls: [...bordo, ...siyah], variantMediaUrls: siyah, sizeChartUrl: siyah[1] }
  ]
  const own = galleries.find(card => card.productId === opened)!
  return {
    id: opened, version: 3, title: 'Kışlık Triko Bluz', description: 'Açıklama', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-11T15:00:00Z',
    variants: [variant('b-l', 'bordo', 'Bordo', 'L', [], 1), variant('b-xl', 'bordo', 'Bordo', 'XL', bordo, 2), variant('s-l', 'siyah', 'Siyah', 'L', [], 31), variant('s-xl', 'siyah', 'Siyah', 'XL', siyah, 32)],
    primaryImageUrl: own.mediaUrls[0], totalStock: 4, startingPrice: 90, currency: 'TRY', modelCode: 'MZ051BYC', activePlatforms: [], vatRate: 10, vatInclusion: 'INCLUDED', deliveryDays: 1, warrantyMonths: 0,
    mediaUrls: own.mediaUrls, hasCustomMediaOrder: true, sizeChartUrl: siyah[1],
    familyMediaUrls: [...bordo, ...siyah],
    familyOrderedMediaUrls: [...bordo, ...siyah],
    familyMediaItems: [...bordo, ...siyah].map((item, index) => ({ url: item, mediaIds: [`m${index}`], sourceProductTitles: ['Kışlık Triko Bluz'] })),
    familyGalleries: galleries,
    familyProductIds: [opened, opened === 'siyah' ? 'bordo' : 'siyah'],
    options: [{ id: 'o1', label: 'Renk', values: [{ id: 'r1', label: 'Bordo' }, { id: 'r2', label: 'Siyah' }] }, { id: 'o2', label: 'Beden', values: [{ id: 's1', label: 'L' }, { id: 's2', label: 'XL' }] }],
    attributes: []
  }
}

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    fixture.calls.push({ method, path, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null })
    await new Promise(resolve => setTimeout(resolve, 2))
    if (path === `/products/${fixture.opened}`) return family(fixture.opened)
    if (path === '/files/product-media-family-reorder') return { changedProductCount: 1 }
    if (path.includes('/capabilities') || path.includes('/attribute-requirements')) return []
    return null
  }
  const pages = async () => ({ items: [], nextCursor: null, hasMore: false })
  return { ...original, hubApi: vi.fn(respond), hubPoll: vi.fn(respond), loadAllPages: vi.fn(pages) }
})

import { ProductDetailPage } from './ProductEditorPages'

;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  fixture.calls.length = 0
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

// W3: until the page and its requests are quiet, not a fixed number of 10 ms rounds of the heavy editor.
async function settle() {
  await settleUntilQuiet(() => fixture.calls.length)
}

async function open() {
  fixture.opened = 'bordo'
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products/bordo']}><main><Routes>
      <Route path="/products/:id" element={<ProductDetailPage />} />
    </Routes></main></MemoryRouter></QueryClientProvider>)
  })
  await settle()
}

const press = async (label: string, within: ParentNode = document) => {
  const found = [...within.querySelectorAll<HTMLButtonElement>('button')].find(button => (button.getAttribute('aria-label') ?? button.textContent?.trim()) === label)
  if (!found) throw new Error(`No button “${label}”`)
  await act(async () => { found.click() })
  await settle()
}
const clearAll = async () => {
  await press('Tümünü Temizle')
  await press('Tümünü Temizle', document.querySelector('.rr-modal')!)
}
const undo = async () => {
  await act(async () => { container.querySelector<HTMLButtonElement>('.product-submit-undo-button')!.click() })
  await settle()
}
const tiles = () => container.querySelectorAll('.media-preview-strip figcaption').length

async function save() {
  fixture.calls.length = 0
  const button = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
  await act(async () => { button.form!.requestSubmit(button) })
  await settle()
  return fixture.calls.filter(call => call.path.startsWith('/files/') || call.path.endsWith('/size-chart')).map(call => ({ method: call.method, path: call.path, body: call.body }))
}

describe('Geri Al after Tümünü Temizle', () => {
  it('saves what Kaydet would have saved without the clear', async () => {
    await open()
    const untouched = await save()
    act(() => root.unmount())
    root = createRoot(container)

    await open()
    await clearAll()
    await undo()
    expect(await save()).toEqual(untouched)
  })

  it('keeps a picture added after the clear', async () => {
    await open()
    const before = tiles()
    await clearAll()
    const input = container.querySelector<HTMLInputElement>('input[type="file"]')!
    Object.defineProperty(input, 'files', { configurable: true, value: [new File(['x'], 'yeni.jpg', { type: 'image/jpeg' })] })
    await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
    await settle()
    await undo()
    expect(tiles()).toBe(before + 1)
  })
})
