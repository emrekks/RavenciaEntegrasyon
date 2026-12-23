import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The list head's Toplu İşlemler (owner, 19 Dec 2026): the selection bar's panel over every product of the filter, read from the
// server when it is pressed, not the page on screen. Its top line is the page's filter: a pick there filters the list too.
const card = (index: number) => {
  const id = `p${index}`
  const modelCode = `RYP${String(index).padStart(3, '0')}`
  return {
    id, title: `Ürün ${index}`, description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T00:00:00Z', version: 3,
    variants: [{ id: `${id}-v1`, sku: `${modelCode}-S`, modelCode, optionSignature: 'Beden:S', status: 'ACTIVE', version: 1, onHand: 4, available: 4, salePrice: 450, listPrice: 500, currency: 'TRY', options: { Beden: 'S' }, productId: id }],
    primaryImageUrl: null, totalStock: 4, startingPrice: 450, currency: 'TRY', modelCode, activePlatforms: [], platformStatuses: [], categoryPath: 'Giyim', hasCustomMediaOrder: false
  }
}
const everything = Array.from({ length: 25 }, (_, index) => card(index + 1))
const sent = vi.hoisted(() => [] as Array<{ path: string; body: unknown }>)
const loadAll = vi.hoisted(() => vi.fn<(path: string) => Promise<{ items: unknown[]; nextCursor: null; hasMore: false }>>())

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    if (init?.method === 'POST') { sent.push({ path, body: JSON.parse(String(init.body)) }); return { skipped: [] } }
    if (path.startsWith('/products/summary')) return { totalCount: 25, activeCount: 25, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/products?')) {
      const params = new URLSearchParams(path.split('?')[1])
      if (params.get('limit') === '1' || params.get('status') === 'DRAFT') return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
      const limit = Number(params.get('limit'))
      return { items: everything.slice(0, limit), nextCursor: 'cursor-2', hasMore: true, totalCount: everything.length }
    }
    if (path.startsWith('/jobs')) return []
    if (path.startsWith('/connections')) return { items: [], nextCursor: null, hasMore: false }
    if (path === '/catalog/product-tags') return { items: [], untaggedModelCount: 0 }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  loadAll.mockImplementation(async (path: string) => ({ items: path.startsWith('/products?') && !path.includes('status=DRAFT') ? everything : [], nextCursor: null, hasMore: false }))
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: loadAll }
})

import { ProductsPage } from './ProductsPage'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  sent.length = 0
  loadAll.mockClear()
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
})
afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function until(test: () => boolean, timeoutMs = 3000) {
  const started = Date.now()
  while (!test()) {
    if (Date.now() - started > timeoutMs) throw new Error('Timed out waiting for the products list.')
    await settleWhileBusy(client, 1, 5)
  }
}
async function mount(address: string, ready: () => boolean) {
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}><ProductsPage /></MemoryRouter></QueryClientProvider>) })
  await until(ready)
}
const head = () => container.querySelector<HTMLElement>('.rr-panel > .rr-panel-h')!
const button = () => head().querySelector<HTMLButtonElement>('.pbulk-open')!
const items = () => Array.from(head().querySelectorAll<HTMLButtonElement>('.pbulk-mega [role="menuitem"]'))
const item = (action: string) => items().find(entry => entry.dataset.action === action)!
const listed = () => Boolean(container.textContent?.includes('Ürün 20'))
const foot = () => head().querySelector('.pbulk-foot [role="status"]')?.textContent

describe('ProductsPage › the list head’s Toplu İşlemler', () => {
  it('opens without a filter with the filter line on top; a pick there filters the list too and turns the actions on', async () => {
    await mount('/products', listed)
    expect(button().textContent).toBe('Toplu İşlemler (25)')
    expect(button().disabled).toBe(false)
    await act(async () => { button().click() })
    await until(() => foot() === 'Önce Filtre Seçin')
    expect(items().every(entry => entry.disabled)).toBe(true)
    expect(loadAll.mock.calls.filter(([path]) => path.startsWith('/products?'))).toEqual([])
    // Durum › Satışa Açık in the panel: the page's tab follows, the panel reads the filter and stays open.
    act(() => head().querySelector<HTMLButtonElement>('.pbulk-filters .rr-trigger')!.click())
    act(() => Array.from(head().querySelectorAll<HTMLButtonElement>('.pbulk-filters [role="radio"]')).find(entry => entry.textContent === 'Satışa Açık')!.click())
    await until(() => foot() === 'Filtredeki 25 model için 12 işlem')
    expect(loadAll.mock.calls.map(([path]) => path).filter(path => path.startsWith('/products?'))).toEqual(['/products?status=ACTIVE'])
    expect(container.querySelector('.product-status-tabs [aria-selected="true"], .product-status-tabs .rr-on, .product-status-tabs [aria-current="true"]')?.textContent).toContain('Satışa Açık')
    expect(item('status.archive').disabled).toBe(false)
  })

  it('says the filter holds nothing, its actions off', async () => {
    await mount('/products?status=DRAFT', () => Boolean(container.textContent?.includes('Toplam 0 model')))
    await act(async () => { button().click() })
    await until(() => foot() === 'Filtrede ürün yok')
    expect(items().every(entry => entry.disabled)).toBe(true)
  })

  it('reads every product of the filter and opens the panel over all of them, not the page', async () => {
    await mount('/products?status=ACTIVE', listed)
    // The page shows 20 of the filter's 25.
    expect(container.textContent).not.toContain('Ürün 21')
    expect(button().textContent).toBe('Toplu İşlemler (25)')
    expect(button().disabled).toBe(false)
    await act(async () => { button().click() })
    await until(() => foot() === 'Filtredeki 25 model için 12 işlem')
    expect(loadAll.mock.calls.map(([path]) => path).filter(path => path.startsWith('/products?'))).toEqual(['/products?status=ACTIVE'])
    expect(head().querySelector('.pbulk-foot')!.textContent).toBe('Filtredeki 25 model için 12 işlem' + 'Esc Kapat')
    expect(button().getAttribute('aria-expanded')).toBe('true')
    // While it is open the head carries the selection bar's panel rules (filter-bulk.css hangs the panel under it).
    expect(head().className).toBe('rr-panel-h rr-pbulk pbulk-head')
    // The bar's texts say "Filtredeki"; what is not offered over a filter is off with its reason, still listed.
    expect(item('status.activate').querySelector('small')!.textContent).toBe('Filtredeki ürünlerin hepsi zaten satışa açık')
    expect(item('edit.price').disabled).toBe(false)
    expect(item('edit.stock').disabled).toBe(false)
    expect(item('more.delete').querySelector('b')!.textContent).toBe('Filtredeki Ürünleri Sil')
    expect(item('more.delete').disabled).toBe(true)
    expect(item('marketplace.publish').disabled).toBe(false)
    // The selection is left alone: no bar.
    expect(container.querySelector('.rr-pbulk:not(.is-leaving) .rr-bulk-count')).toBeNull()
  })

  it('closes Satışa Kapat over every product of the filter after saying how many, past the page size', async () => {
    await mount('/products?status=ACTIVE', listed)
    await act(async () => { button().click() })
    await until(() => foot() === 'Filtredeki 25 model için 12 işlem')
    expect(item('status.archive').querySelector('small')!.textContent).toBe('25 kayıt satışa kapatılır')
    act(() => item('status.archive').click())
    await until(() => Boolean(document.querySelector('.rr-modal')))
    expect(document.querySelector('.rr-modal')!.textContent).toContain('Filtredeki 25 model satışa kapatılacak.')
    expect(head().className).toBe('rr-panel-h')
    const confirm = Array.from(document.querySelectorAll<HTMLButtonElement>('.rr-modal button.rr-danger')).find(entry => entry.textContent === 'Satışa Kapat')!
    await act(async () => { confirm.click() })
    await until(() => sent.some(entry => entry.path === '/products/bulk-status'))
    const body = sent.find(entry => entry.path === '/products/bulk-status')!.body as { productIds: string[]; status: string }
    expect(body.status).toBe('ARCHIVED')
    expect(body.productIds).toHaveLength(25)
    expect(body.productIds).toContain('p25')
  })
})
