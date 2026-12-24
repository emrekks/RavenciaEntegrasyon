import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const apiState = vi.hoisted(() => ({ paths: [] as string[], total: (() => 120) as (query: URLSearchParams) => number }))
// The 0-based page a request asks for: the offset cursor (after) over the limit, the first page without one.
const pageOf = vi.hoisted(() => (query: URLSearchParams) => { const after = query.get('after'); return after ? Number(atob(after.replace(/-/g, '+').replace(/_/g, '/')).slice(1)) / Number(query.get('limit')) : 0 })

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  return { ...original, hubApi: vi.fn(async (path: string) => {
    apiState.paths.push(path)
    const query = new URLSearchParams(path.split('?')[1])
    return { items: [], totalCount: apiState.total(query), page: pageOf(query), pageSize: 50, amount: 0, profit: null, missingCost: 0, profitAmount: 0, profitOrders: 0, margin: null, missingCargo: 0 }
  }) }
})

import { OrderProfitability } from './OrderProfitability'
import { settleWhileBusy } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

const settle = () => settleWhileBusy(client, 1, 20)

async function render(from: string, platforms: string[] | null = null) {
  await act(async () => { root.render(<QueryClientProvider client={client}><OrderProfitability from={from} to="2026-10-31" platforms={platforms} /></QueryClientProvider>) })
  await settle()
}

const lastPage = () => String(pageOf(new URLSearchParams(apiState.paths.at(-1)!.split('?')[1])))
const next = () => Array.from(container.querySelectorAll<HTMLButtonElement>('button')).find(button => button.getAttribute('aria-label') === 'Sonraki')!

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.paths = []
  apiState.total = () => 120
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  client.clear()
  container.remove()
})

describe('OrderProfitability paging', () => {
  it('tells a search without a match from a period without orders (L53-12)', async () => {
    apiState.total = query => query.get('search') ? 0 : 120
    await render('2026-10-01')
    expect(container.textContent).toContain('Bu dönemde sipariş yok.')
    const box = container.querySelector<HTMLInputElement>('.reports-order-search input')!
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(box, 'TY-1')
      box.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await act(async () => { box.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
    await settle()
    expect(container.textContent).toContain('Bu dönemde aramanıza uyan sipariş yok.')
  })

  it('opens another period or platform choice on its first page', async () => {
    await render('2026-10-01')
    await act(async () => { next().click() })
    await settle()
    await act(async () => { next().click() })
    await settle()
    expect(lastPage()).toBe('2')

    await render('2026-09-01')
    expect(lastPage()).toBe('0')
    expect(apiState.paths.some(path => path.includes('dateFrom=2026-09-01') && pageOf(new URLSearchParams(path.split('?')[1])) === 2)).toBe(false)

    await act(async () => { next().click() })
    await settle()
    await render('2026-09-01', ['TRENDYOL'])
    expect(lastPage()).toBe('0')
  })

  it('moves a page past the end to the last page there is', async () => {
    await render('2026-10-01')
    await act(async () => { next().click() })
    await settle()
    await act(async () => { next().click() })
    await settle()
    // The list shrank to two pages while the third was asked for.
    apiState.total = () => 60
    await act(async () => { await client.invalidateQueries() })
    await settle()
    expect(lastPage()).toBe('1')
    expect(container.querySelector('.rr-pages button[aria-current="page"]')?.textContent).toBe('2')
  })
})
