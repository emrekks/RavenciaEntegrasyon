import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type { ApiAnswer } from '../../shared/api/api-answer'

const row = vi.hoisted(() => ({ invoiceType: null as string | null }))

vi.mock('../../shared/api', () => ({
  get hubPoll() { return (this as unknown as { hubApi: unknown }).hubApi },
  hubApi: vi.fn(async (path: string) => {
    if (path.startsWith('/invoice-workspace/page?')) {
      return {
        items: [{
          orderId: 'order-1', packageId: 'package-1', orderNumber: 'TY-1001', customerName: 'Test Alıcı', orderedAt: '2026-10-04T10:00:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-04T12:30:00Z', invoiceDueAt: null, isDueSoon: false, currency: 'TRY', amount: 499, productCount: 1, primaryImageUrl: null, cargoProviderName: null, cargoTrackingNumber: null,
          invoiceId: 'invoice-1', invoiceStatus: 'FATURA_DUZELTME_GEREKLI', invoiceNumber: 'GIB2026000000001', canCreateInvoice: false, shipmentAddressJson: null, invoiceAddressJson: null, lines: [], invoiceErrorCode: 'INVOICE_ADJUSTMENT_REQUIRED', invoiceDeliveryStatus: null, invoiceDeliveryReference: null, invoiceDocumentAvailable: false,
          platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', invoiceCreationEnabled: true, panelInvoices: false, marketplaceInvoiceReadErrorCode: null, marketplaceInvoiceReadErrorSummary: null, environment: 'PRODUCTION', marketplaceInvoiceUrl: null,
          manualInvoiceDocumentId: null, manualInvoiceDocumentType: null, manualInvoiceDocumentUrl: null, manualInvoiceNumber: null, manualInvoiceIssuedAt: null, manualInvoiceDeliveryStatus: null, manualInvoiceDeliveryErrorCode: null,
          fiscalStatus: 'ACCEPTED', platformInvoiceStatus: 'INVOICED', deliveryStatus: 'CONFIRMED', currentPlatformInvoiceUrl: null, lastSuccessfulCheckAt: null, allowedActions: [], previousPlatformInvoiceReferences: [], marketplaceConnectionId: 'trendyol-connection', externalOrderId: 'external-1001', externalPackageNumber: 'package-1001',
          deliveryRetry: null, returnDocumentNote: null, manualInvoiceStatus: null, saleReturnScope: null, saleReturnNote: null, invoiceProblem: null, reviewReason: null, reviewMark: null, reviewKey: null, reviewReasonHelp: null, noInvoiceDue: null, returnChip: null, movedToReturns: false, issueBlockCode: null, invoiceType: row.invoiceType, buyerType: null, recipient: null, canUseOldInvoice: false
        }],
        totalCount: 1, pageNumber: 1, pageSize: 20, totalPages: 1, uninvoicedCount: 0, invoicedCount: 1, dueSoonCount: 0, hiddenCount: 0, totalPackageCount: 1, hasPendingMarketplaceInvoices: false, shipmentStatuses: [], cargoProviders: [], invoiceStatuses: [], platformCounts: {}, nextCursor: null, hasMore: false, reviewCount: 0, cancelledCount: 0, returnsCount: 0, problemCount: 0
      } satisfies ApiAnswer<'getInvoiceWorkspacePage'>
    }
    throw new Error(`Test API fixture does not handle ${path}`)
  }),
  loadAllPages: vi.fn(async () => ({ items: [{ id: 'trendyol-connection', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE', environment: 'PRODUCTION', hasCredential: false }], nextCursor: null, hasMore: false }))
}))
vi.mock('../../shared/notifications', async importOriginal => ({ ...(await importOriginal<typeof import('../../shared/notifications')>()), appendNotification: vi.fn() }))

import { InvoicesPage } from './pages'
import { settleWhileBusy } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

const settle = () => settleWhileBusy(client, 4, 15)

async function openDetail(invoiceType: string | null) {
  row.invoiceType = invoiceType
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  localStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false }, mutations: { retry: false } } })
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'ADMINISTRATOR', state: 'ACTIVE', tenantId: 'tenant-1' })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=ALL']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
  await settle()
  act(() => container.querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
  await settle()
  return container.querySelector('.invoice-detail-modal [role="alert"]')?.textContent
}

// The list row of the same invoice: the sub-line under its ring.
const rowReason = () => container.querySelector('.invoice-reference-status .is-danger')?.textContent

afterEach(() => { act(() => root?.unmount()); client?.clear(); container.remove() })

describe('Faturalar › detail window of an invoice that needs correcting', () => {
  it('asks for the cancellation of an e-Arşiv', async () => {
    expect(await openDetail('EARSIVFATURA')).toBe('Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade faturası gerekli. E-Arşiv iptal isteği gönderin veya iade faturasını E-Faturam portalında düzenleyin.')
  })

  it.each(['TEMELFATURA', 'TICARIFATURA'])('does not offer the panel cancellation for an e-Fatura (%s)', async invoiceType => {
    expect(await openDetail(invoiceType)).toBe('Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; faturanın düzeltilmesi gerekli. e-Fatura panelden iptal edilmez; mevzuata uygun itiraz/iptal sürecini elle yürütün veya iade faturasını E-Faturam portalında düzenleyin.')
  })

  it('says both ways with their condition when the document type is unknown', async () => {
    expect(await openDetail(null)).toBe('Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; faturanın düzeltilmesi gerekli. Belge e-Arşiv ise iptal isteği gönderin; e-Fatura ise panelden iptal edilmez, mevzuata uygun itiraz/iptal sürecini elle yürütün. İki türde de iade faturasını E-Faturam portalında düzenleyebilirsiniz.')
  })

  // The server writes INVOICE_ADJUSTMENT_REQUIRED on the invoice; the row must not tell an e-Fatura to cancel an e-Arşiv.
  it.each([
    ['EARSIVFATURA', 'Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade faturası gerekli.'],
    ['TEMELFATURA', 'Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; faturanın düzeltilmesi gerekli.'],
    [null, 'Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; faturanın düzeltilmesi gerekli.']
  ])('names the same reason on the list row (%s)', async (invoiceType, reason) => {
    await openDetail(invoiceType)
    expect(rowReason()).toBe(reason)
  })
})
