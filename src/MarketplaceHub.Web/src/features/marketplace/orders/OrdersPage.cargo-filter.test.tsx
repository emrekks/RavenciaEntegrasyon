import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The Kargo column filter lists each cargo company once (owner, 20 Dec 2026: "birden çok ptt aras vs var, teke
// indirelim"): the facets name companies (CargoCompanies on the server), the page's own raw names ("PTT Kargo
// Marketplace", "ptt") do not come back as more rows, and a pick sends the company for the server to match every name.
const order = (index: number, cargo: string) => ({
  id: `o${index}`, orderNumber: `TY-${index}`, derivedStatus: 'NEW', currency: 'TRY', grossAmount: 100, discountAmount: 0, netAmount: 100,
  orderedAt: '2026-12-14T10:00:00Z', lineCount: 1, packageCount: 1, version: 1, connectionId: 'c1', platformCode: 'TRENDYOL',
  platformDisplayName: 'Trendyol', customerName: 'Ayşe Yılmaz', customerTaxOrIdentityNumber: null, orderType: 'STANDARD', isMicroExport: false,
  shipmentAddress: null, shipmentDueAt: null, isDeadlineCritical: false, invoiceStatus: 'NONE', invoiceId: null, hasInvoiceDocumentLink: false,
  cargoProviderName: cargo, cargoTrackingNumber: `TRK-${index}`, primaryImageUrl: null, productQuantity: 1, lines: null,
  packages: [{ id: `p${index}`, orderId: `o${index}`, externalPackageId: `PK${index}`, status: 'NEW', statusOccurredAt: '2026-12-14T10:00:00Z', cargoProviderName: cargo, cargoTrackingNumber: `TRK-${index}` }]
})
// The live companies of 20 Dec 2026 with their summed counts (Aras Kargo 38 + Aras Kargo Marketplace 116, ptt 1 +
// PTT Kargo 3 + PTT Kargo Marketplace 226 + PTT Posta 1, Other 9).
const facets = { platforms: { TRENDYOL: 2 }, cargos: { 'Aras Kargo': 154, BoxNow: 1, 'DHL eCommerce': 1, 'Diğer': 9, HepsiJET: 82, LOGISTIQ: 8, 'PTT Kargo': 231, SHIPA: 2, 'Trendyol Express': 2311 } }
const requested: string[] = []

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    requested.push(path)
    if (path.startsWith('/orders?')) return { items: [order(1, 'PTT Kargo Marketplace'), order(2, 'ptt'), order(3, 'Aras Kargo Marketplace')], nextCursor: null, hasMore: false, totalCount: 3 }
    if (path.startsWith('/orders/facets')) return facets
    if (path.startsWith('/orders/summary')) return { tabCounts: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    if (path.startsWith('/connections')) return { items: [{ id: 'c1', platformCode: 'TRENDYOL', status: 'ACTIVE' }], nextCursor: null, hasMore: false }
    return null
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { OrdersPage } from './OrdersPage'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient
beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  requested.length = 0
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = '' })

const choices = () => [...document.querySelectorAll<HTMLButtonElement>('[aria-label="Kargo Firması"] .rr-opt')]
  .map(option => [option.querySelector('.rr-grow')?.textContent, option.querySelector('.rr-opt-count')?.textContent ?? null])

describe('OrdersPage cargo filter', () => {
  it('lists each company once with its summed count and sends the company it picks', async () => {
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
    await settleWhileBusy(client, 12, 20)
    act(() => container.querySelector<HTMLButtonElement>('button[aria-label="Kargo filtresini aç"]')!.click())
    expect(choices()).toEqual([
      ['Tüm Kargolar', null], ['Aras Kargo', '154'], ['BoxNow', '1'], ['DHL eCommerce', '1'], ['Diğer', '9'], ['hepsiJET', '82'],
      ['LOGISTIQ', '8'], ['PTT Kargo', '231'], ['SHIPA', '2'], ['Trendyol Express', '2.311']
    ])
    act(() => [...document.querySelectorAll<HTMLButtonElement>('[aria-label="Kargo Firması"] .rr-opt')].find(option => option.textContent?.startsWith('PTT Kargo'))!.click())
    await settleWhileBusy(client, 12, 20)
    const list = requested.filter(path => path.startsWith('/orders?')).at(-1)!
    expect(new URLSearchParams(list.split('?')[1]).get('cargo')).toBe('PTT Kargo')
  })
})
