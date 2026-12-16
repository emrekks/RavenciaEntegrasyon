import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Siparişler shows every product of an order in its row, at every width (owner, 16 Dec 2026): a phone card showed three
// and hid the rest behind "N Ürün Daha". The lines keep the order the API sends them in (the marketplace's line order).
const line = (order: number, index: number) => ({
  id: `l${order}-${index}`, title: `Ürün ${order}-${index}`, sku: `SKU-${order}-${index}`, barcode: `869${order}${index}`,
  orderedQuantity: 1, cancelledQuantity: 0, unitPrice: 100 + index, imageUrl: null
})
const order = (index: number, lineCount: number) => ({
  id: `o${index}`, orderNumber: `TY-${index}`, derivedStatus: 'NEW', currency: 'TRY', grossAmount: 100, discountAmount: 0, netAmount: 100, orderedAt: '2026-11-14T10:00:00Z',
  lineCount, packageCount: 1, version: 1, connectionId: 'c1', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', customerName: 'Ayşe Yılmaz', customerTaxOrIdentityNumber: null,
  orderType: 'STANDARD', isMicroExport: false, shipmentAddress: null, shipmentDueAt: null, isDeadlineCritical: false, invoiceStatus: 'NONE', invoiceId: null, hasInvoiceDocumentLink: false,
  cargoProviderName: 'Yurtiçi', cargoTrackingNumber: `TRK-${index}`, primaryImageUrl: null, productQuantity: lineCount,
  lines: Array.from({ length: lineCount }, (_, at) => line(index, at + 1)),
  packages: [{ id: `p${index}`, orderId: `o${index}`, externalPackageId: `PK${index}`, status: 'NEW', statusOccurredAt: '2026-11-14T10:00:00Z', cargoProviderName: 'Yurtiçi', cargoTrackingNumber: `TRK-${index}` }]
})
// Order number -> its number of products.
const COUNTS = [1, 2, 3, 5, 12]

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/orders?')) return { items: COUNTS.map(count => order(count, count)), nextCursor: null, hasMore: false, totalCount: COUNTS.length }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/orders/summary')) return { new: COUNTS.length, processing: 0, tabCounts: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    if (path.startsWith('/connections')) return { items: [{ id: 'c1', platformCode: 'TRENDYOL', status: 'ACTIVE', invoiceCreationEnabled: true }], nextCursor: null, hasMore: false }
    return null
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { OrdersPage } from './OrdersPage'
import { settleWhileBusy } from '../../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient
let originalMatchMedia: typeof window.matchMedia

// The window is as wide as the widest query that still matches: 375 (phone cards), 900 (tablet cards), 1440 (table).
function setWidth(width: number) {
  window.matchMedia = ((query: string) => {
    const max = /max-width:\s*(\d+)px/.exec(query), min = /min-width:\s*(\d+)px/.exec(query)
    const matches = (!max || width <= Number(max[1])) && (!min || width >= Number(min[1])) && Boolean(max || min)
    return { matches, media: query, addEventListener: () => undefined, removeEventListener: () => undefined, addListener: () => undefined, removeListener: () => undefined, onchange: null, dispatchEvent: () => false }
  }) as unknown as typeof window.matchMedia
}

beforeEach(() => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  originalMatchMedia = window.matchMedia
  container = document.createElement('div')
  document.body.append(container)
  root = createRoot(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => { act(() => root.unmount()); container.remove(); document.body.innerHTML = ''; window.matchMedia = originalMatchMedia })

async function openPage(width: number) {
  setWidth(width)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 12, 20)
  expect(container.querySelectorAll('tbody tr input[aria-label$=" seç"]')).toHaveLength(COUNTS.length)
}
const row = (number: number) => container.querySelector<HTMLInputElement>(`input[aria-label="Sipariş TY-${number} seç"]`)!.closest('tr')!
const titles = (number: number) => Array.from(row(number).querySelectorAll('.rr-plines > .rr-pline > div > b')).map(title => title.textContent)

describe.each([['phone', 375], ['tablet', 900], ['desktop', 1440]])('OrdersPage product lines on a %s (%i px)', (_name, width) => {
  it.each(COUNTS)('shows all %i products of an order, in the order they came, with no "more" control', async count => {
    await openPage(width)
    expect(titles(count)).toEqual(Array.from({ length: count }, (_, at) => `Ürün ${count}-${at + 1}`))
    expect(row(count).querySelectorAll('.rr-prices > .rr-pr')).toHaveLength(count)
    expect(row(count).querySelector('.rr-more-lines')).toBeNull()
    expect(row(count).textContent).not.toMatch(/Ürün Daha|Daha Az Göster|Daha Fazla/)
  })
})
