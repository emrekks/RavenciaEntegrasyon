import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// While another period, platform, search, order or page is read, the rows on screen are the previous list's: they read as
// loading and none of them opens (review B13, 22 Dec 2026).
const api = vi.hoisted(() => ({ hold: false, held: [] as Array<() => void>, empty: false }))
vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  const order = (no: string) => ({ orderId: no, orderNumber: no, orderedAt: '2026-11-05T10:00:00Z', platformCode: 'TRENDYOL', storeName: 'Mağaza', microExport: false, storeFront: null,
    state: 'SOLD', unreadableLines: 0, amount: 1000, cost: 400, profit: 300, profitOnCost: 75, margin: 30, costs: [], lines: [] })
  return { ...original, hubApi: vi.fn(async (path: string) => {
    const december = path.includes('dateFrom=2026-12-01')
    const held = api.hold
    if (held) await new Promise<void>(resolve => api.held.push(resolve))
    const items = api.empty ? [] : [order(december ? 'ARALIK-1' : 'KASIM-1'), ...(path.includes('platforms=N11') ? [order('N11-1')] : [])]
    return { items, totalCount: items.length ? 120 : 0, page: 0, pageSize: 50, amount: 1000, profit: 300, missingCost: 0, profitAmount: 1000, profitOrders: 1, margin: 30, missingCargo: 0 }
  }) }
})

import { OrderProfitability } from './OrderProfitability'
import { settleWhileBusy } from '../../test/render'

let host: HTMLDivElement
let root: Root
let client: QueryClient

// A held answer never settles: then only a few turns pass.
const settle = () => settleWhileBusy(api.hold ? null : client, 3, 20)
async function draw(from = '2026-11-01', platforms: string[] | null = null) {
  await act(async () => { root.render(<QueryClientProvider client={client}><OrderProfitability from={from} to="2026-12-31" platforms={platforms} /></QueryClientProvider>) })
  await settle()
}
const release = async () => { api.hold = false; await act(async () => { api.held.splice(0).forEach(resolve => resolve()) }); await settle() }
const detail = () => host.querySelector<HTMLButtonElement>('.reports-order-detail')!
const wrap = () => host.querySelector('.reports-table-wrap')!
const summary = () => host.querySelector('.reports-order-summary')!
const modal = () => document.body.querySelector('.reports-order-modal')
const button = (label: string) => Array.from(host.querySelectorAll<HTMLButtonElement>('button')).find(item => item.getAttribute('aria-label') === label || item.textContent?.startsWith(label))!
const busy = (element: Element) => element.getAttribute('aria-busy') === 'true' && element.classList.contains('is-stale-data')

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  api.hold = false; api.held = []; api.empty = false
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  host = document.createElement('div')
  document.body.append(host)
  root = createRoot(host)
})
afterEach(() => { act(() => root.unmount()); client.clear(); document.body.innerHTML = '' })

const changes: Array<[string, () => Promise<void>]> = [
  ['another period', () => draw('2026-12-01')],
  ['another platform', () => draw('2026-11-01', ['N11'])],
  ['another order', async () => { await act(async () => { button('Sipariş Tutarı').click() }) }],
  ['another page', async () => { await act(async () => { button('Sonraki').click() }) }],
  ['a search', async () => {
    const input = host.querySelector<HTMLInputElement>('input[aria-label="Sipariş ara"]')!
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, 'abc')
      input.dispatchEvent(new Event('input', { bubbles: true }))
    })
    await act(async () => { input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })) })
  }]
]

describe('OrderProfitability while another list is read', () => {
  it.each(changes)('%s: the previous rows and figures read as loading and none opens', async (_name, change) => {
    await draw()
    expect(detail().disabled).toBe(false)
    expect(busy(wrap())).toBe(false)
    api.hold = true
    await change()
    await settle()
    expect(api.held).toHaveLength(1)
    expect(host.textContent).toContain('KASIM-1')
    expect(busy(wrap())).toBe(true)
    expect(busy(summary())).toBe(true)
    expect(detail().disabled).toBe(true)
    await act(async () => { detail().click() })
    expect(modal()).toBeNull()
    await release()
    expect(busy(wrap())).toBe(false)
    expect(busy(summary())).toBe(false)
    expect(detail().disabled).toBe(false)
  })

  it('does not say there are no orders about the previous period', async () => {
    api.empty = true
    await draw()
    expect(host.textContent).toContain('Sipariş Yok')
    api.hold = true
    await draw('2026-12-01')
    expect(host.textContent).not.toContain('Sipariş Yok')
    await release()
    expect(host.textContent).toContain('Sipariş Yok')
  })

  it('closes a window whose order the new list does not hold', async () => {
    await draw()
    await act(async () => { detail().click() })
    expect(modal()!.textContent).toContain('KASIM-1')
    await draw('2026-12-01')
    expect(host.querySelector('tbody')!.textContent).toContain('ARALIK-1')
    expect(modal()).toBeNull()
  })

  it('keeps a window whose order the new list still holds', async () => {
    await draw()
    await act(async () => { detail().click() })
    await draw('2026-11-01', ['N11'])
    expect(host.querySelector('tbody')!.textContent).toContain('N11-1')
    expect(modal()!.textContent).toContain('KASIM-1')
  })

  it('keeps a window open when its own list is only read again and no longer holds the order', async () => {
    await draw()
    await act(async () => { detail().click() })
    api.empty = true
    await act(async () => { await client.invalidateQueries() })
    await settle()
    expect(host.textContent).toContain('Sipariş Yok')
    expect(modal()!.textContent).toContain('KASIM-1')
  })
})
