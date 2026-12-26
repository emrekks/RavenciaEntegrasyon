import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router'
import { settleUntilQuiet } from '../../../test/render'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The order the rows are dragged into (L41-3, L100-T; owner, 24 Dec 2026): Kaydet stores it, the page opens in it again, and a
// Kaydet that changes nothing writes the same order. A model the editor never saved opens alphabetically.
const fixture = vi.hoisted(() => ({
  calls: [] as Array<{ method: string; path: string; body: unknown }>,
  version: 3,
  savedOrder: null as string[] | null
}))

function family() {
  const variant = (id: string, productId: string, colour: string, index: number) => ({
    id, productId, version: 1, sku: `MZ060-${index}`, barcode: `MZ060-${index}`, modelCode: 'MZ060', optionSignature: `Renk: ${colour} | Beden: L`, status: 'ACTIVE',
    weight: null, width: null, height: null, length: null, desi: 1, costPrice: null, onHand: 1, available: 1, inventoryVersion: 1, offerId: null, listPrice: 100, salePrice: 90, currency: 'TRY',
    offerStatus: null, priceVersion: null, offerVersion: null, vatRate: 10, vatInclusion: 'INCLUDED', roundingMode: null, safetyStock: 0, mediaUrls: [], options: { Renk: colour, Beden: 'L' }, attributes: []
  })
  return {
    id: 'siyah', version: fixture.version, title: 'Triko Bluz', description: 'Açıklama', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-15T10:00:00Z',
    variants: [variant('s-l', 'siyah', 'Siyah', 2), variant('e-l', 'ekru', 'Ekru', 3), variant('b-l', 'bordo', 'Bordo', 1)],
    savedVariantOrder: fixture.savedOrder,
    primaryImageUrl: null, totalStock: 2, startingPrice: 90, currency: 'TRY', modelCode: 'MZ060', activePlatforms: [], vatRate: 10, vatInclusion: 'INCLUDED', deliveryDays: 1, warrantyMonths: 0,
    mediaUrls: [], hasCustomMediaOrder: false, familyMediaUrls: [], familyMediaItems: [],
    familyGalleries: ['bordo', 'ekru', 'siyah'].map(productId => ({ productId, mediaUrls: [], variantMediaUrls: [], sizeChartUrl: null })),
    familyProductIds: ['siyah', 'bordo', 'ekru'],
    familyVersions: { siyah: fixture.version, bordo: fixture.version, ekru: fixture.version },
    options: [{ id: 'o1', label: 'Renk', values: [{ id: 'r1', label: 'Bordo' }, { id: 'r2', label: 'Siyah' }, { id: 'r3', label: 'Ekru' }] }, { id: 'o2', label: 'Beden', values: [{ id: 's1', label: 'L' }] }],
    attributes: []
  }
}

const savedRows = (body: unknown) => (body as { variantUpdates: Array<{ id: string; sortOrder: number }> }).variantUpdates

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    fixture.calls.push({ method, path, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null })
    await new Promise(resolve => setTimeout(resolve, 2))
    if (path === '/products/siyah' && method === 'PATCH') {
      fixture.version++
      fixture.savedOrder = [...savedRows(fixture.calls.at(-1)!.body)].sort((left, right) => left.sortOrder - right.sortOrder).map(row => row.id)
      return family()
    }
    if (path === '/products/siyah') return family()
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
  Object.assign(fixture, { calls: [], version: 3, savedOrder: null })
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
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  await act(async () => {
    root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products/siyah']}><main><Routes>
      <Route path="/products/:id" element={<ProductDetailPage />} />
    </Routes></main></MemoryRouter></QueryClientProvider>)
  })
  await settle()
}

async function save() {
  const button = container.querySelector<HTMLButtonElement>('button[data-submit-intent="save"]')!
  await act(async () => { button.form!.requestSubmit(button) })
  await settle()
}

async function moveUp(key: string) {
  const handle = container.querySelector<HTMLElement>(`[data-variant-row-key="${key}"] .variant-row-lead`)!
  await act(async () => { handle.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', altKey: true, bubbles: true })) })
}

const shownRows = () => [...container.querySelectorAll<HTMLElement>('[data-variant-row-key]')].map(row => row.dataset.variantRowKey)
const sentOrders = () => fixture.calls.filter(call => call.method === 'PATCH').map(call => savedRows(call.body).map(row => `${row.id}:${row.sortOrder}`))

async function reopen() {
  act(() => root.unmount())
  root = createRoot(container)
  await open()
}

describe('the variant rows keep the order they were dragged into', () => {
  it('opens alphabetically while the editor never saved the model', async () => {
    await open()
    expect(shownRows()).toEqual(['b-l', 'e-l', 's-l'])
  })

  it('opens in the saved order again after Kaydet, and a Kaydet without a change writes that order again', async () => {
    await open()
    await moveUp('s-l')
    expect(shownRows()).toEqual(['b-l', 's-l', 'e-l'])
    await save()
    expect(shownRows()).toEqual(['b-l', 's-l', 'e-l'])

    await reopen()
    expect(shownRows()).toEqual(['b-l', 's-l', 'e-l'])
    await save()
    expect(shownRows()).toEqual(['b-l', 's-l', 'e-l'])
    expect(sentOrders()).toEqual([['b-l:0', 's-l:1', 'e-l:2'], ['b-l:0', 's-l:1', 'e-l:2']])
  })
})
