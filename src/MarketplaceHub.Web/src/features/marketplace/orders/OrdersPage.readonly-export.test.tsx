import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// SEC-009: the server masks the buyer's data for READONLY ("A*** Y***", "***" address parts); the list renders those rows
// as any other, and the order file (it lists the buyers) is not offered to READONLY: the button is disabled with the reason.
const order = (id: string, orderNumber: string) => ({
  id, orderNumber, derivedStatus: 'NEW', currency: 'TRY', grossAmount: 100, discountAmount: 0, netAmount: 100, orderedAt: new Date().toISOString(), lineCount: 1, packageCount: 1,
  platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', customerName: 'A*** Y***', customerTaxOrIdentityNumber: '***',
  shipmentAddress: { fullName: 'A*** Y***', fullAddress: '***', address1: '***', address2: null, neighborhood: '***', district: 'Kadıköy', city: 'İstanbul', postalCode: '***', countryCode: 'TR' },
  packages: [{ id: `p-${id}`, orderId: id, orderNumber, externalPackageId: '3180000008', status: 'NEW', rawStatus: 'Created', cargoTrackingNumber: null, cargoProviderName: null }]
})

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/orders?')) return { items: [order('o1', '10000000001')], nextCursor: null, hasMore: false, totalCount: 1, supportedFilters: ['labelPrinted'] }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/orders/summary')) return {}
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/returns/')) return {}
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    return null
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { OrdersPage } from './OrdersPage'
import { until } from '../../../test/render'
import { queryKeys } from '../../../shared/api/query-keys'

let container: HTMLDivElement
let root: Root

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
})

afterEach(() => {
  act(() => root.unmount())
  container.remove()
})

async function renderAs(role: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  client.setQueryData(queryKeys.me(), { role })
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
  await until(() => container.textContent?.includes('10000000001'), 'the order row')
  return [...container.querySelectorAll<HTMLButtonElement>('.rr-acts button')].find(button => button.textContent?.includes('Dışa Aktar'))!
}

describe('OrdersPage for READONLY', () => {
  it('renders the masked buyer and keeps the order file from READONLY with the reason', async () => {
    const exportButton = await renderAs('READONLY')
    expect(container.textContent).toContain('A*** Y***')
    expect(exportButton.disabled).toBe(true)
    expect(exportButton.title).toContain('Salt okunur rol dışa aktaramaz')
  })

  it('offers the order file to a working role', async () => {
    const exportButton = await renderAs('ACCOUNTING')
    expect(exportButton.disabled).toBe(false)
    expect(exportButton.title).toBe('')
  })
})
