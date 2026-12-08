import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The server leaves an order's product cost and its return on cost out for READONLY, and a line's cost price (CostVisibility);
// the profit, the margin and the amount stay. READONLY gets no Kâr Oranı column or sort, no cost line, and an order whose profit
// is unknown is never called "Maliyet eksik" (its cost is null for READONLY whatever the order is). A working role sees all of it.
const apiState = vi.hoisted(() => ({ readonly: false }))

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  return { ...original, hubApi: vi.fn(async () => {
    const hidden = apiState.readonly
    const order = (id: string, values: Record<string, unknown>) => ({
      orderId: id, orderNumber: `N-${id}`, platformCode: 'TRENDYOL', orderedAt: '2026-10-20T09:00:00Z', storeName: 'Ravencia', storeFront: null, microExport: false, state: 'SOLD', unreadableLines: 0,
      amount: 500, cost: hidden ? null : 160, profit: 120, profitOnCost: hidden ? null : 75, margin: 24,
      costs: [{ key: 'commission', label: 'Komisyon', amount: 90, estimated: false, source: null }, { key: 'cargo', label: 'Kargo', amount: 40, estimated: false, source: null }],
      lines: [{ sku: 'S1', title: 'Bluz', options: 'Renk: Siyah | Beden: M', barcode: 'B1', quantity: 1, returnedQuantity: 0, commissionRate: 18, commission: 90, costPrice: hidden ? null : 160, vatRate: 10, amount: 500, imageUrl: null }],
      ...values
    })
    return {
      items: [order('1', {}), order('2', { profit: null, margin: null, profitOnCost: null, cost: hidden ? null : 160, costs: [{ key: 'commission', label: 'Komisyon', amount: 90, estimated: false, source: null }, { key: 'cargo', label: 'Kargo', amount: null, estimated: true, source: null }] })],
      totalCount: 2, page: 0, pageSize: 50, amount: 1000, profit: 120, missingCost: 0, profitAmount: 500, profitOrders: 1, margin: 24, missingCargo: 1, missingCommission: 0
    }
  }) }
})

import { queryKeys } from '../../shared/api/query-keys'
import { OrderProfitability } from './OrderProfitability'
import { settleWhileBusy } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

async function show(role: string) {
  apiState.readonly = role === 'READONLY'
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => { root.render(<QueryClientProvider client={client}><OrderProfitability from="2026-10-01" to="2026-10-31" platforms={null} /></QueryClientProvider>) })
  await settleWhileBusy(client, 1, 20)
}

const heads = () => [...container.querySelectorAll('thead th')].map(cell => cell.textContent?.replace(/[↑↓↕]/g, '').trim())
const sortOptions = () => [...container.querySelectorAll('.reports-order-sortbar option')].map(option => option.textContent)
const openFirstOrder = async () => { await act(async () => { container.querySelector<HTMLButtonElement>('.reports-order-detail')!.click() }) }

describe('OrderProfitability', () => {
  beforeEach(() => {
    ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); client.clear(); container.remove() })

  it('leaves Kâr Oranı out of the list and the sort for READONLY and keeps the profit and the margin', async () => {
    await show('READONLY')
    expect(heads()).toEqual(['Sipariş Numarası', 'Sipariş Tarihi', 'Sipariş Tutarı', 'Kâr Tutarı', 'Kâr Marjı', 'Ayrıntı'])
    expect(sortOptions()).toEqual(['Sipariş Tarihi', 'Sipariş Tutarı', 'Kâr Tutarı', 'Kâr Marjı'])
    expect(container.querySelector('.reports-order-table')?.classList.contains('is-cost-hidden')).toBe(true)
    expect(container.querySelectorAll('tbody tr:first-child td[data-l]')).toHaveLength(4)
    expect(container.querySelector('tbody tr:first-child td[data-l="Kâr Tutarı"]')?.textContent).toBe('₺120,00')
  })

  it('does not call an unknown profit "Maliyet eksik" for READONLY, in the list or in the order window', async () => {
    await show('READONLY')
    const unknown = container.querySelector('tbody tr:nth-child(2) td[data-l="Kâr Tutarı"]')!
    expect(unknown.textContent).toBe('Kargo bilinmiyor')
    await act(async () => { container.querySelectorAll<HTMLButtonElement>('.reports-order-detail')[1].click() })
    expect(document.body.textContent).not.toContain('Maliyet')
    expect(document.body.textContent).not.toContain('Eksik')
  })

  it('shows READONLY the order window without the product cost line and the line costs', async () => {
    await show('READONLY')
    await openFirstOrder()
    expect(document.body.textContent).toContain('Siparişteki Ürünler')
    expect(document.body.textContent).toContain('Komisyon')
    expect(document.body.textContent).not.toContain('Maliyet')
  })

  it('keeps Kâr Oranı, the cost lines and the missing-cost reason for a working role', async () => {
    await show('OPERATIONS')
    expect(heads()).toContain('Kâr Oranı')
    expect(sortOptions()).toContain('Kâr Oranı')
    expect(container.querySelector('tbody tr:first-child td[data-l="Kâr Oranı"]')?.textContent).toBe('%75,00')
    await openFirstOrder()
    expect(document.body.textContent).toContain('Ürün Maliyeti')
    expect(document.body.textContent).toContain('Maliyet ₺160,00')
  })
})
