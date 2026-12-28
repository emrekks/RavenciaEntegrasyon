import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { testProduct, testVariant } from '../../../test/product'

// The low stock window between two openings: a stock written while it was closed (owner, 28 Dec 2026: a colour with stock stood as sold out).
const colour = (name: string, onHand: number) => testProduct({ id: `p-${name}`, title: `Triko Kazak ${name}`, modelCode: 'RYP001', familyKey: 'model:b1:ryp001',
  variants: ['L', 'XL'].map(size => testVariant({ id: `${name}-${size}`, productId: `p-${name}`, sku: `RYP001-${name}-${size}`, modelCode: 'RYP001', optionSignature: `Renk:${name}|Beden:${size}`, options: { Renk: name, Beden: size }, onHand })) })
const state = vi.hoisted(() => ({ LOW: [] as unknown[], GAP: [] as unknown[], held: null as Promise<void> | null }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/products/summary')) return { totalCount: 2, activeCount: 2, outOfStockCount: 0, lowStockCount: 1, platforms: [] }
    if (!path.startsWith('/products?')) return []
    return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
  }
  const lists = async (path: string) => {
    const items = path.includes('stock=LOW') ? state.LOW : path.includes('stock=GAP') ? state.GAP : []
    await state.held
    return { items, nextCursor: null, hasMore: false }
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(lists) }
})

import { cleanup, render, waitFor } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'
import { ProductsPage } from './ProductsPage'

let client: QueryClient
beforeEach(() => { localStorage.clear(); Object.assign(state, { LOW: [], GAP: [], held: null }); client = new QueryClient({ defaultOptions: { queries: { retry: false } } }) })
afterEach(cleanup)

const show = () => render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/products']}><ProductsPage /></MemoryRouter></QueryClientProvider>)
const modal = () => document.querySelector<HTMLElement>('.rr-lowstock-modal')
const text = () => modal()?.textContent ?? ''
const press = (label: string, scope: ParentNode = document) => act(async () => [...scope.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent === label)!.click())
const open = async () => { await act(async () => document.querySelector<HTMLButtonElement>('button.rr-metric-btn')!.click()); await waitFor(() => modal() !== null) }
const openModel = () => act(async () => modal()!.querySelector<HTMLButtonElement>('.rr-lowf-t')!.click())
// What a saved stock or a realtime announcement does to every product read.
const stockChanged = () => act(async () => { void client.invalidateQueries({ queryKey: queryKeys.products() }); await Promise.resolve() })
const hold = () => { let release = () => {}; state.held = new Promise(resolve => { release = resolve }); return () => act(async () => { state.held = null; release() }) }

it('never shows the list of the last opening while the new one is read', async () => {
  state.LOW = [colour('Bej', 0)]
  show()
  await open()
  await waitFor(() => text().includes('1 model, 1 katalog kaydı, 2 eksik varyant'))
  await press('Kapat', modal()!)
  await waitFor(() => modal() === null)

  state.LOW = [colour('Lacivert', 0)]
  await stockChanged()
  const release = hold()
  await open()
  expect(text()).toContain('Düşük stok ürünleri yükleniyor…')
  expect(text()).not.toContain('eksik varyant')
  await release()
  await waitFor(() => text().includes('1 model, 1 katalog kaydı, 2 eksik varyant'))
  await openModel()
  expect(text()).toContain('Lacivert')
  expect(text()).not.toContain('Bej')
})

it('never shows a tab as it was before the other tab was looked at', async () => {
  state.LOW = [colour('Bej', 0)]
  state.GAP = [colour('Bej', 0), colour('Lacivert', 0)]
  show()
  await open()
  await waitFor(() => text().includes('2 eksik varyant'))
  await press('Tükenen Varyantlar', modal()!)
  await waitFor(() => text().includes('4 eksik varyant'))

  state.LOW = [colour('Lacivert', 0)]
  await stockChanged()
  const release = hold()
  await press('Düşük Stok Renkleri', modal()!)
  expect(text()).toContain('Düşük stok ürünleri yükleniyor…')
  await release()
  await waitFor(() => text().includes('2 eksik varyant'))
  await openModel()
  expect(text()).not.toContain('Bej')
})

it('keeps the open window on screen while a stock change reads it again', async () => {
  state.LOW = [colour('Bej', 0), colour('Lacivert', 0)]
  show()
  await open()
  await waitFor(() => text().includes('4 eksik varyant'))
  state.LOW = [colour('Lacivert', 0)]
  const release = hold()
  await stockChanged()
  expect(text()).toContain('4 eksik varyant')
  await release()
  await waitFor(() => text().includes('1 model, 1 katalog kaydı, 2 eksik varyant'))
})
