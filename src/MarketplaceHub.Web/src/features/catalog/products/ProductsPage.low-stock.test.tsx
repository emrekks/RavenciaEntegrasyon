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
  await waitFor(() => text().includes('1 model, 1 renk, 2 eksik varyant'))
  await press('Kapat', modal()!)
  await waitFor(() => modal() === null)

  state.LOW = [colour('Lacivert', 0)]
  await stockChanged()
  const release = hold()
  await open()
  expect(text()).toContain('Düşük stok ürünleri yükleniyor…')
  expect(text()).not.toContain('eksik varyant')
  await release()
  await waitFor(() => text().includes('1 model, 1 renk, 2 eksik varyant'))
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
  await waitFor(() => text().includes('1 model, 1 renk, 2 eksik varyant'))
})

// A card that holds the whole model stood as one row named after its first colour, with the sold-out sizes of the other colours counted there.
it('lists a card of many colours by its colours, each with its own sold-out sizes', async () => {
  const whole = testProduct({ id: 'p-all', title: 'Triko Kazak', modelCode: 'RYP001', familyKey: 'model:b1:ryp001', primaryImageUrl: 'https://cdn.example.test/bej.jpg',
    variants: ([['Bej', [1, 1, 1, 1]], ['Lacivert', [0, 0, 0, 1]], ['Pembe', [1, 1, 0, 1]]] as const).flatMap(([name, counts]) => counts.map((onHand, index) =>
      testVariant({ id: `${name}-${index}`, productId: 'p-all', sku: `RYP001-${name}-${index}`, modelCode: 'RYP001', optionSignature: `Renk:${name}|Beden:${['L', 'XL', '2XL', '3XL'][index]}`, onHand }))) })
  state.LOW = [whole]
  state.GAP = [whole]
  show()
  await open()
  await waitFor(() => text().includes('1 model, 1 renk, 3 eksik varyant'))
  await openModel()
  const rows = () => [...modal()!.querySelectorAll<HTMLElement>('.rr-lowc-h')].map(row => row.textContent)
  expect(rows()).toEqual(['Lacivert3 eksik varyant'])
  // No picture of its own: the neutral mark, never another colour's.
  expect(modal()!.querySelector('.rr-lowc img')).toBeNull()
  await act(async () => modal()!.querySelector<HTMLButtonElement>('.rr-lowc-h')!.click())
  expect([...modal()!.querySelectorAll('.rr-lowv b')].map(size => size.textContent)).toEqual(['Beden: L', 'Beden: XL', 'Beden: 2XL'])

  await press('Tükenen Varyantlar', modal()!)
  await waitFor(() => text().includes('1 model, 2 renk, 4 eksik varyant'))
  await openModel()
  expect(rows()).toEqual(['Lacivert3 eksik varyant', 'Pembe1 eksik varyant'])
})

// Owner, 28 Dec 2026: the sizes stood by name (2XL, L, XL); they go small to large on both tabs, numbered sizes too.
it('lists the sold-out sizes of a colour small to large on both tabs', async () => {
  const card = (name: string, sizes: string[]) => testProduct({ id: `p-${name}`, title: `Triko ${name}`, modelCode: 'RYP001', familyKey: 'model:b1:ryp001',
    variants: sizes.map(size => testVariant({ id: `${name}-${size}`, productId: `p-${name}`, sku: `${name}-${size}`, modelCode: 'RYP001', optionSignature: `Renk:${name}|Beden:${size}`, onHand: 0 })) })
  state.LOW = state.GAP = [card('Bej', ['4XL', '2XL', 'L', '5XL', 'S', 'XL', '3XL', 'M']), card('Mavi', ['100', '42', '38'])]
  show()
  await open()
  const sizesOf = async (index: number) => {
    await act(async () => modal()!.querySelectorAll<HTMLButtonElement>('.rr-lowc-h')[index].click())
    return [...modal()!.querySelectorAll('.rr-lowv b')].map(size => size.textContent!.replace('Beden: ', ''))
  }
  for (const tab of ['Düşük Stok Renkleri', 'Tükenen Varyantlar']) {
    await press(tab, modal()!)
    await waitFor(() => text().includes('1 model, 2 renk, 11 eksik varyant'))
    await openModel()
    expect(await sizesOf(0)).toEqual(['S', 'M', 'L', 'XL', '2XL', '3XL', '4XL', '5XL'])
    expect(await sizesOf(1)).toEqual(['38', '42', '100'])
  }
})
