import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { testProduct, testVariant } from '../../../test/product'

// The products list between two answers: a page address whose cursor ran out, and the rows of the list before while another loads.
const card = (id: string, title: string, modelCode: string) => testProduct({ id, title, modelCode, variants: [testVariant({ id: `${id}-v`, productId: id, sku: modelCode, modelCode })] })
const state = vi.hoisted(() => ({ requested: [] as string[], expired: false, broken: false, held: null as Promise<void> | null, jump: null as Promise<void> | null }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/products/summary')) return { totalCount: 40, activeCount: 40, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (!path.startsWith('/products?')) return []
    const params = new URLSearchParams(path.split('?')[1])
    if (params.get('limit') === '1') return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
    state.requested.push(path)
    if (state.broken) throw new original.ApiRequestError('Sunucu yanıt vermedi.', 500)
    if (params.get('after') && state.expired) throw new original.ApiRequestError('Sayfa imleci geçersiz.', 400, 'INVALID_CURSOR')
    if (params.get('after')) await state.jump
    if (params.get('search')) { await state.held; return { items: [card('p3', 'Yün Kazak', 'RYP003')], nextCursor: 'yun-2', hasMore: true, totalCount: 60 } }
    return { items: [card('p1', 'Triko Kazak', 'RYP001')], nextCursor: 'fresh-2', hasMore: true, totalCount: 60 }
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { cleanup, render, type, waitFor } from '../../../test/render'
import { ProductsPage } from './ProductsPage'

beforeEach(() => { localStorage.clear(); Object.assign(state, { requested: [], expired: false, broken: false, held: null, jump: null }) })
afterEach(cleanup)

const open = (address = '/products') => render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={[address]}><ProductsPage /></MemoryRouter></QueryClientProvider>)
const headCount = () => document.querySelector('.rr-panel-h h2 + p')!.textContent

// L43-3: page 3's address of an hour ago said INVALID_CURSOR and "Toplam 0 model", and Tekrar Dene could not help.
it('opens page 1 when the address holds a cursor that has run out', async () => {
  state.expired = true
  open('/products?page=3&after=old-cursor')
  await waitFor(() => document.body.textContent!.includes('Triko Kazak'))
  expect(state.requested.map(path => new URLSearchParams(path.split('?')[1]).get('after')).slice(0, 2)).toEqual(['old-cursor', null])
  expect(headCount()).toContain('Toplam 60 model')
  expect(document.querySelector('.rr-error')).toBeNull()
})

it('does not call a list that could not be read empty', async () => {
  state.broken = true
  open()
  await waitFor(() => headCount() === 'Ürünler okunamadı')
  expect(document.querySelector('.rr-empty-row')).toBeNull()
})

// L43-7: the page number of a jump begun on the list before was set on the new list.
it('drops a jump to a page when the filter changes meanwhile', async () => {
  let release = () => {}
  state.jump = new Promise(resolve => { release = resolve })
  open()
  await waitFor(() => document.body.textContent!.includes('Triko Kazak'))
  const page = (label: string) => [...document.querySelectorAll<HTMLButtonElement>('.rr-pager button')].find(button => button.textContent === label)!
  act(() => page('3').click())
  type(document.querySelector<HTMLInputElement>('input[aria-label="Ürün ara"]')!, 'yün')
  await waitFor(() => document.querySelector('.rr-tblwrap')!.textContent!.includes('Yün Kazak'))
  await act(async () => { release(); await new Promise(resolve => setTimeout(resolve, 20)) })
  expect(state.requested.filter(path => path.includes('after='))).not.toEqual([])
  expect(page('1').getAttribute('aria-current')).toBe('page')
})

// L43-8: a row of the list before, ticked while the new filter loads, stayed in the new list's selection.
it('locks the rows of the list before while another filter loads', async () => {
  let release = () => {}
  state.held = new Promise(resolve => { release = resolve })
  open()
  await waitFor(() => document.body.textContent!.includes('Triko Kazak'))
  const table = () => document.querySelector('.rr-tblwrap')!
  expect(table().hasAttribute('inert')).toBe(false)
  type(document.querySelector<HTMLInputElement>('input[aria-label="Ürün ara"]')!, 'yün')
  await waitFor(() => table().hasAttribute('inert'))
  expect(table().textContent).toContain('Triko Kazak')
  act(() => table().querySelector<HTMLInputElement>('thead input[type="checkbox"]')!.click())
  await act(async () => release())
  await waitFor(() => table().textContent!.includes('Yün Kazak'))
  expect(table().hasAttribute('inert')).toBe(false)
  expect(document.querySelector('.rr-pbulk .rr-bulk-count')).toBeNull()
})
