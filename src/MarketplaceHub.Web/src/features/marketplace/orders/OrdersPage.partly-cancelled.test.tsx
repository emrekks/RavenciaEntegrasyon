import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, settleWhileBusy } from '../../../test/render'

// An order going on with a cancelled package whose products could not be read: no line of it says what was cancelled.
const order = {
  id: 'o1', orderNumber: 'TY-1', derivedStatus: 'SHIPPED', currency: 'TRY', grossAmount: 100, discountAmount: 0, netAmount: 100, orderedAt: '2026-12-20T10:00:00Z',
  lineCount: 1, packageCount: 2, version: 1, connectionId: 'c1', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', customerName: 'Test Alıcı', customerTaxOrIdentityNumber: null,
  orderType: 'STANDARD', isMicroExport: false, shipmentAddress: null, shipmentDueAt: null, isDeadlineCritical: false, invoiceStatus: 'NONE', invoiceId: null, hasInvoiceDocumentLink: false,
  cargoProviderName: 'Yurtiçi', cargoTrackingNumber: 'TRK-1', primaryImageUrl: null, productQuantity: 1, unreadableLineCount: 1,
  lines: [{ id: 'l1', title: 'Ürün 1', sku: 'SKU-1', barcode: '8691', orderedQuantity: 1, cancelledQuantity: 0, unitPrice: 100, imageUrl: null }],
  packages: [
    { id: 'p1', orderId: 'o1', externalPackageId: 'PK1', status: 'SHIPPED', statusOccurredAt: '2026-12-20T10:00:00Z', cargoProviderName: 'Yurtiçi', cargoTrackingNumber: 'TRK-1' },
    { id: 'p2', orderId: 'o1', externalPackageId: 'PK2', status: 'CANCELLED', statusOccurredAt: '2026-12-20T10:00:00Z', cargoProviderName: 'Yurtiçi', cargoTrackingNumber: null }
  ]
}

vi.mock('../../../shared/api', async importOriginal => {
  const answer = async (path: string) => {
    if (path.startsWith('/orders?')) return { items: [order], nextCursor: null, hasMore: false, totalCount: 1 }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    return {}
  }
  return { ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { OrdersPage } from './OrdersPage'

afterEach(cleanup)

async function row(address: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}><OrdersPage /></MemoryRouter></QueryClientProvider>)
  await settleWhileBusy(client, 12, 20)
  return host.querySelector('input[aria-label="Sipariş TY-1 seç"]')!.closest('tr')!
}

// L19-4: the row's mark follows the list the server put it in, so tab and row never disagree.
describe('the Kısmi İptal mark of an order row', () => {
  it.each(['/orders?status=PARTIALLY_CANCELLED', '/orders?cancelPart=PARTIAL'])('is shown in %s, with every product as it is', async address => {
    const shown = await row(address)
    expect(shown.querySelector('.rr-wordmark-row')?.textContent).toContain('Kısmi İptal')
    expect(shown.querySelectorAll('.rr-pline')).toHaveLength(1)
    expect(shown.querySelector('.rr-pline-off')).toBeNull()
  })

  it('is not shown in the order\'s own tab', async () => {
    expect((await row('/orders?status=SHIPPED')).textContent).not.toContain('Kısmi İptal')
  })
})
