import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it } from 'vitest'
import { queryKeys } from '../../../shared/api/query-keys'
import { ProfitBadge, type ProfitPrice } from './unit-profit'

// The server leaves the cost breakdown out of a price's profit for READONLY (CostVisibility: costs null, remaining kept).
// A null breakdown must not read as "Maliyet girilmemiş": READONLY gets the profit as text, nothing to open.
const withCosts: ProfitPrice = { price: 400, rate: 14.1, commission: 56.4, remaining: 74.61, costs: { cost: 160, cargo: 98.34, serviceFee: 13.19, stoppage: 3.5, netVat: 1.2, vatRate: 10 } }
const withoutCosts: ProfitPrice = { ...withCosts, costs: null }
const unknown: ProfitPrice = { price: 400, rate: 14.1, commission: 56.4, remaining: null, costs: null }

let container: HTMLDivElement
let root: Root
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
})
afterEach(() => { act(() => root.unmount()); container.remove() })

function show(role: string, price: ProfitPrice, props: { missing?: string; label?: string; compact?: boolean } = {}) {
  const client = new QueryClient()
  client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  act(() => root.render(<QueryClientProvider client={client}><ProfitBadge price={price} missing="Maliyet girilmemiş" {...props} /></QueryClientProvider>))
  return container.querySelector<HTMLElement>('.unit-profit-badge')!
}

describe('ProfitBadge for READONLY', () => {
  it('shows the profit the server still sends as plain text, with no calculation to open and no missing-cost message', () => {
    const badge = show('READONLY', withoutCosts)
    expect(badge.tagName).toBe('B')
    expect(badge.textContent).toBe('74,61 ₺ Kâr')
    expect(container.textContent).not.toContain('Maliyet')
  })

  it('shows a loss as a loss, and a range label as given', () => {
    expect(show('READONLY', { ...withoutCosts, remaining: -4.77 }).className).toContain('is-loss')
    act(() => root.unmount())
    expect(show('READONLY', withoutCosts, { label: '10,00 ₺ – 20,00 ₺ Kâr' }).textContent).toBe('10,00 ₺ – 20,00 ₺ Kâr')
  })

  it('says only that the profit was not worked out when it is unknown, never that the cost is missing', () => {
    expect(show('READONLY', unknown).textContent).toBe('Kâr hesaplanamadı')
  })
})

describe('ProfitBadge for a working role', () => {
  it('still opens the calculation with its cost lines', () => {
    const badge = show('OPERATIONS', withCosts)
    expect(badge.tagName).toBe('BUTTON')
    expect(badge.textContent).toContain('74,61 ₺ Kâr')
    act(() => badge.click())
    expect(document.body.textContent).toContain('Ürün Maliyeti')
  })

  it('still names the missing cost when the profit is unknown', () => {
    expect(show('OPERATIONS', unknown).textContent).toBe('Maliyet girilmemiş')
  })
})
