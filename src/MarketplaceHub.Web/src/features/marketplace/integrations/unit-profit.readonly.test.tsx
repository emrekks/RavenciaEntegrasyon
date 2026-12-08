import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { ProfitBadge, type ProfitPrice } from './unit-profit'

// READONLY sees no cost and no profit (CostProfitVisibility: remaining and costs null): a price's profit badge is not drawn
// at all, neither as a figure nor as "Kâr hesaplanamadı" / "Maliyet girilmemiş". A working role sees it as before.
const withCosts: ProfitPrice = { price: 400, rate: 14.1, commission: 56.4, remaining: 74.61, costs: { cost: 160, cargo: 98.34, serviceFee: 13.19, stoppage: 3.5, netVat: 1.2, vatRate: 10 } }
const unknown: ProfitPrice = { price: 400, rate: 14.1, commission: 56.4, remaining: null, costs: null }

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

function show(role: string, price: ProfitPrice) {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  act(() => root.render(<QueryClientProvider client={client}><ProfitBadge price={price} missing="Maliyet girilmemiş" /></QueryClientProvider>))
  return container.querySelector<HTMLElement>('.unit-profit-badge')
}

describe('ProfitBadge for READONLY', () => {
  it('draws nothing, whether the profit is known or not', () => {
    expect(show('READONLY', withCosts)).toBeNull()
    expect(container.textContent).toBe('')
    act(() => root.unmount())
    expect(show('READONLY', unknown)).toBeNull()
    expect(container.textContent).toBe('')
  })
})

describe('ProfitBadge for a working role', () => {
  it('still opens the calculation with its cost lines', () => {
    const badge = show('OPERATIONS', withCosts)!
    expect(badge.tagName).toBe('BUTTON')
    expect(badge.textContent).toContain('74,61 ₺ Kâr')
    act(() => badge.click())
    expect(document.body.textContent).toContain('Ürün Maliyeti')
  })

  it('still names the missing cost when the profit is unknown', () => {
    expect(show('OPERATIONS', unknown)!.textContent).toBe('Maliyet girilmemiş')
  })
})
