import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// While another period, platform, search, order or page is read, the rows on screen are the previous list's: they read as
// loading and none of them opens (review B13, 22 Dec 2026).
const api = vi.hoisted(() => ({ hold: false, held: [] as Array<{ path: string; resolve: () => void; reject: (error: Error) => void }>, empty: false, profit: 300 }))
vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  const order = (no: string) => ({ orderId: no, orderNumber: no, orderedAt: '2026-11-05T10:00:00Z', platformCode: 'TRENDYOL', storeName: 'Mağaza', microExport: false, storeFront: null,
    state: 'SOLD', unreadableLines: 0, amount: 1000, cost: 400, profit: api.profit, profitOnCost: 75, margin: 30, costs: [], lines: [] })
  return { ...original, hubApi: vi.fn(async (path: string) => {
    const december = path.includes('dateFrom=2026-12-01')
    const held = api.hold
    if (held) await new Promise<void>((resolve, reject) => api.held.push({ path, resolve, reject }))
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
const release = async () => { api.hold = false; await act(async () => { api.held.splice(0).forEach(request => request.resolve()) }); await settle() }
const detail = () => host.querySelector<HTMLButtonElement>('.reports-order-detail')!
const wrap = () => host.querySelector('.reports-table-wrap')!
const summary = () => host.querySelector('.reports-order-summary')!
const modal = () => document.body.querySelector('.reports-order-modal')
const button = (label: string) => Array.from(host.querySelectorAll<HTMLButtonElement>('button')).find(item => item.getAttribute('aria-label') === label || item.textContent?.startsWith(label))!
const busy = (element: Element) => element.getAttribute('aria-busy') === 'true' && element.classList.contains('is-stale-data')

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  api.hold = false; api.held = []; api.empty = false; api.profit = 300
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

  // The empty state stays where it is, dimmed: swapped for the loading mark the block jumped from 150 to 420 px and back.
  it('keeps the empty state of the previous list in place, dimmed, while another is read', async () => {
    api.empty = true
    await draw()
    const empty = () => host.querySelector('.rv-empty-state')!
    const first = empty()
    expect(busy(first)).toBe(false)
    api.hold = true
    await draw('2026-12-01')
    expect(empty()).toBe(first)
    expect(busy(empty())).toBe(true)
    expect(host.querySelector('.reports-order-profit .rv-loading, .reports-order-profit [role="progressbar"]')).toBeNull()
    await release()
    expect(busy(empty())).toBe(false)
  })

  it('switches the pager off while the rows are the previous list\'s', async () => {
    await draw()
    const pages = () => [...host.querySelectorAll<HTMLButtonElement>('.reports-order-pager button')]
    expect(pages().some(item => !item.disabled)).toBe(true)
    api.hold = true
    await draw('2026-12-01')
    expect(pages().length).toBeGreaterThan(0)
    // Held, not disabled: the focus stays where it was and a click asks for nothing.
    const next = pages().find(item => item.getAttribute('aria-label') === 'Sonraki')!
    expect(next.disabled).toBe(false)
    expect(next.getAttribute('aria-disabled')).toBe('true')
    expect(busy(next.closest('.reports-order-pager')!)).toBe(true)
    next.focus()
    await act(async () => { next.click() })
    expect(document.activeElement).toBe(next)
    expect(api.held).toHaveLength(1)
    await release()
    expect(next.getAttribute('aria-disabled')).toBeNull()
  })

  it('shows the error, not the previous rows dimmed for ever, when the new list cannot be read', async () => {
    await draw()
    api.hold = true
    await draw('2026-12-01')
    api.hold = false
    await act(async () => { api.held.splice(0).forEach(request => request.reject(new Error('Sunucuya ulaşılamadı.'))) })
    await settle()
    expect(host.textContent).not.toContain('KASIM-1')
    expect(host.querySelector('.is-stale-data')).toBeNull()
    expect(host.textContent).toContain('Sunucuya ulaşılamadı.')
    await act(async () => { button('Şimdi Dene').click() })
    await settle()
    expect(host.querySelector('tbody')!.textContent).toContain('ARALIK-1')
  })

  it('shows only the last answer after quick filter changes, whatever order the answers come in', async () => {
    await draw()
    api.hold = true
    await draw('2026-12-01')
    await draw('2026-10-01', ['N11'])
    expect(api.held).toHaveLength(2)
    api.hold = false
    await act(async () => { api.held[1].resolve() })
    await settle()
    expect(host.querySelector('tbody')!.textContent).toContain('N11-1')
    await act(async () => { api.held[0].resolve() })
    await settle()
    expect(host.querySelector('tbody')!.textContent).toContain('N11-1')
    expect(host.querySelector('tbody')!.textContent).not.toContain('ARALIK-1')
    expect(busy(wrap())).toBe(false)
  })

  // A search applies 350 ms after typing: a row opened in between must not be taken away by the answer.
  it('never closes a window the owner opened, even when the new list does not hold its order', async () => {
    await draw()
    await act(async () => { detail().click() })
    await draw('2026-12-01')
    expect(host.querySelector('tbody')!.textContent).toContain('ARALIK-1')
    expect(modal()!.textContent).toContain('KASIM-1')
  })

  it('shows in the open window the figures the list has now, after it is read again', async () => {
    await draw()
    await act(async () => { detail().click() })
    const result = () => modal()!.querySelector('.reports-order-result strong')!.textContent
    expect(result()).toContain('300')
    api.profit = 175
    await act(async () => { await client.invalidateQueries() })
    await settle()
    expect(host.querySelector('tbody')!.textContent).toContain('175')
    expect(result()).toContain('175')
    // The order then leaves the list: the window keeps the last figures, not the ones it was opened with.
    await draw('2026-12-01')
    expect(host.querySelector('tbody')!.textContent).not.toContain('KASIM-1')
    expect(result()).toContain('175')
  })
})
