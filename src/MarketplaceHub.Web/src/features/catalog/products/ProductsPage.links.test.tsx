import { act } from 'react'
import { MemoryRouter, useLocation, useNavigate } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, settleWhileBusy, type } from '../../../test/render'

const server = vi.hoisted(() => ({ paths: [] as string[], total: 41 }))
const card = (id: string) => ({
  id, title: `Ürün ${id}`, description: '', brandId: 'b1', categoryId: 'c1', status: 'ACTIVE', updatedAt: '2026-11-01T00:00:00Z', version: 3,
  variants: [{ id: `${id}-v1`, sku: `${id}-S`, modelCode: id, optionSignature: 'Beden:S', status: 'ACTIVE', version: 1, onHand: 4, available: 4, salePrice: 450, listPrice: 500, currency: 'TRY', options: { Beden: 'S' }, productId: id }],
  primaryImageUrl: null, totalStock: 4, startingPrice: 450, currency: 'TRY', modelCode: id, activePlatforms: [], platformStatuses: [], categoryPath: 'Giyim', hasCustomMediaOrder: false
})
vi.mock('../../../shared/api', async importOriginal => {
  const answer = async (path: string) => {
    if (path.startsWith('/products/summary')) return { totalCount: 41, activeCount: 41, outOfStockCount: 0, lowStockCount: 0, platforms: [] }
    if (path.startsWith('/products?')) {
      const params = new URLSearchParams(path.split('?')[1])
      if (params.get('limit') === '1') return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
      server.paths.push(path)
      const page = Number(params.get('after')?.slice(1) ?? 1)
      // The searched list names no next page, so the page ahead is not read and the last request is the page shown.
      const more = page * 20 < server.total && !params.get('search')
      return { items: (page - 1) * 20 < server.total ? [card(`s${page}`)] : [], nextCursor: more ? `c${page + 1}` : null, hasMore: more, totalCount: server.total }
    }
    return []
  }
  return { ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { ProductsPage } from './ProductsPage'

afterEach(() => { cleanup(); server.paths = []; server.total = 41; localStorage.clear() })

let go: ReturnType<typeof useNavigate>
function Links() { go = useNavigate(); return <output>{useLocation().search}</output> }
async function open(address: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}><ProductsPage /><Links /></MemoryRouter></QueryClientProvider>)
  const settle = async () => { await settleWhileBusy(client, 4, 10); await act(async () => { await new Promise(resolve => setTimeout(resolve, 270)) }); await settleWhileBusy(client, 6, 10) }
  await settle()
  return {
    host, client, settle, list: () => Object.fromEntries(new URLSearchParams(server.paths.at(-1)!.split('?')[1])),
    address: () => host.querySelector('output')!.textContent, search: () => host.querySelector<HTMLInputElement>('input[aria-label="Ürün ara"]')!
  }
}

describe('a link opened while Ürünler is on screen', () => {
  it('shows the products it names, with nothing left of the list before', async () => {
    const page = await open('/products?q=eski&status=ACTIVE&stock=LOW&page=2&after=c2')
    expect(page.list()).toMatchObject({ search: 'eski', status: 'ACTIVE', stock: 'LOW', after: 'c2' })
    await act(async () => { await go('/products?q=1001') })
    await page.settle()
    expect(page.search().value).toBe('1001')
    expect(page.list()).toMatchObject({ search: '1001' })
    for (const gone of ['status', 'stock', 'after']) expect(page.list()).not.toHaveProperty(gone)
    expect(page.address()).toBe('?q=1001')
    // Back shows the list before, on its page.
    await act(async () => { await go(-1) })
    await page.settle()
    expect(page.search().value).toBe('eski')
    expect(Object.fromEntries(new URLSearchParams(page.address()!))).toEqual({ q: 'eski', status: 'ACTIVE', stock: 'LOW', page: '2', after: 'c2' })
    expect(page.host.textContent).toContain('Ürün s2')
  })

  it('does not take the list\'s own address for a link: a search being typed stays', async () => {
    const page = await open('/products')
    type(page.search(), 'kazak')
    await page.settle()
    expect(page.address()).toBe('?q=kazak')
    type(page.search(), 'kazak t')
    expect(page.search().value).toBe('kazak t')
    await page.settle()
    expect(page.address()).toBe('?q=kazak+t')
  })
})

it('goes to an earlier page when the products of the last page are gone', async () => {
  const page = await open('/products')
  for (let turn = 0; turn < 2; turn += 1) { act(() => page.host.querySelector<HTMLButtonElement>('.rr-pager button[aria-label="Sonraki"]')!.click()); await page.settle() }
  expect(page.host.textContent).toContain('Ürün s3')
  server.total = 40
  await act(async () => { await page.client.invalidateQueries({ queryKey: ['products'] }) })
  await page.settle()
  expect(page.host.textContent).toContain('Ürün s2')
})
