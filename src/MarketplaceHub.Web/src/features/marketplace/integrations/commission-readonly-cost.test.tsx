import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The server leaves the product cost out of a tariff's rows for READONLY (CostVisibility): the row's costPrice is null and
// every band's cost breakdown is null, the profit (remaining) stays. The tab shows no Maliyet line and never says the cost is
// missing; the band cards show the profit as plain text. A working role sees everything as before.
const apiState = vi.hoisted(() => ({ readonly: false, items: [] as unknown[] }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const costs = { cost: 154, cargo: 98.34, serviceFee: 13.19, stoppage: 4.5, netVat: 10, vatRate: 10 }
  const bands = [{ tier: 1, min: 563.84, max: null, rate: 21.5 }, { tier: 2, min: 510.42, max: 563.83, rate: 20.8 }, { tier: 3, min: 457.01, max: 510.41, rate: 19.3 }, { tier: 4, min: null, max: 457, rate: 17.5 }]
  const choice = (tier: number, price: number, remaining: number) => {
    const rate = bands[tier - 1].rate
    return { tier, price, rate, commission: Math.round(price * rate) / 100, remaining, costs: apiState.readonly ? null : costs }
  }
  const tariff = { id: 't1', platformCode: 'TRENDYOL', periodStart: '2026-11-01T05:00:00Z', periodEnd: '2026-11-08T05:00:00Z', periodText: '1 – 8 Kasım', fileName: 'f.xlsx', uploadedAt: '2026-11-01T00:00:00Z',
    rowCount: 1, matchedRowCount: 1, isCurrent: true, periodLabel: null, groupId: null }
  const respond = async (path: string) => {
    if (path.endsWith('/commission-tariffs')) return [tariff]
    if (path.includes('/selection')) return { bulk: null, tier: null, minRate: null, minAmount: null, maxRate: null, maxAmount: null, choices: [] }
    if (path.includes('/facets')) return { categories: [], brands: [] }
    if (path.includes('/rows')) {
      const items = [{
        id: 'r1', barcode: 'B1', sellerSku: null, modelCode: 'MZ1', productName: 'Tek Ürün', size: 'Std', color: null, stock: 5, basisPrice: 535, currentSalePrice: 535, currentRate: 20.8, currentTier: 2, currentBandRate: 20.8,
        bands, nextLowerBand: null, matchesPanel: true, costPrice: apiState.readonly ? null : 154, imageUrl: null, recommendedTier: 1,
        choices: [choice(1, 563.84, 120), choice(2, 535, 110), choice(3, 510.41, 100), choice(4, 457, 80)]
      }]
      apiState.items = items
      return (await import('./commission-tariff-rows.test-util')).compactRowPage({ items: items as never, totalCount: 1, page: 0, pageSize: 50 })
    }
    throw new Error(`unexpected ${path}`)
  }
  return { ...original, hubApi: vi.fn(respond) }
})

import { queryKeys } from '../../../shared/api/query-keys'
import { CommissionTariffsPanel } from './CommissionTariffsPanel'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let busyClient: QueryClient | null = null
const desktopMatchMedia = window.matchMedia

function viewport(phone: boolean) {
  window.matchMedia = (query: string) => ({
    matches: query.includes('prefers-reduced-motion: reduce') || (phone && query.includes('max-width: 760px')),
    media: query, onchange: null, addListener: () => undefined, removeListener: () => undefined,
    addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false
  }) as MediaQueryList
}

async function show(role: string, phone: boolean) {
  apiState.readonly = role === 'READONLY'
  viewport(phone)
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  busyClient = client
  act(() => root.render(<QueryClientProvider client={client}><CommissionTariffsPanel connectionId={`c-${role}-${phone}`} platformName="Trendyol" /></QueryClientProvider>))
  await settleWhileBusy(busyClient, 1, 30)
  await settleWhileBusy(busyClient, 1, 30)
}

describe('commission tariff rows for READONLY', () => {
  beforeEach(() => {
    ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
    container = document.createElement('div')
    document.body.append(container)
    root = createRoot(container)
  })
  afterEach(() => { act(() => root.unmount()); container.remove(); window.matchMedia = desktopMatchMedia })

  it('shows no Maliyet line and no missing-cost message in the table, only the profit the server sent', async () => {
    await show('READONLY', false)
    const row = [...container.querySelectorAll('tr')].find(item => item.textContent?.includes('Tek Ürün'))!
    expect(row.textContent).not.toContain('Maliyet')
    const badges = [...row.querySelectorAll<HTMLElement>('.unit-profit-badge')]
    expect(badges).toHaveLength(4)
    expect(badges.map(badge => badge.tagName)).toEqual(['B', 'B', 'B', 'B'])
    expect(badges[1].textContent).toBe('110,00 ₺ Kâr')
    expect(container.textContent).not.toContain('Maliyet girilmemiş')
  })

  it('shows the barcode alone under the product on a phone card', async () => {
    await show('READONLY', true)
    const card = container.querySelector('.commission-card')!
    expect(card.querySelector('.technical-text')?.textContent).toBe('B1')
    expect(card.textContent).not.toContain('Maliyet')
  })

  it('still shows the product cost and the openable profit calculation to a working role', async () => {
    await show('OPERATIONS', false)
    const row = [...container.querySelectorAll('tr')].find(item => item.textContent?.includes('Tek Ürün'))!
    expect(row.textContent).toContain('Maliyet 154,00 ₺')
    expect(row.querySelectorAll('button.unit-profit-badge')).toHaveLength(4)
  })

  it('still shows the product cost on a phone card to a working role', async () => {
    await show('ACCOUNTING', true)
    expect(container.querySelector('.commission-card .technical-text')?.textContent).toBe('B1 · Maliyet 154,00 ₺')
  })
})
