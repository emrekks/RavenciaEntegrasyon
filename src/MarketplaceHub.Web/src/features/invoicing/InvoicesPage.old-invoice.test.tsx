import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// The order's old invoice on the Faturalar page: the owner's "Sağlayıcıda Fatura Yok", the warning when it turned up at E-Faturam, and "Eski Faturayı Kullan".
const invoiceFixtures = [
  { id: 'inv-3', orderId: 'order-3', packageId: 'trendyol-package-3', orderNumber: 'TY-1003', customerName: 'Zeynep Demir', orderedAt: '2026-10-04T12:00:00Z', shipmentStatus: 'NEW', deliveredAt: null, invoiceDueAt: null, isDueSoon: true, currency: 'TRY', amount: 499, productCount: 1, primaryImageUrl: null, cargoProviderName: 'Aras', cargoTrackingNumber: 'TRK-3', invoiceId: null, invoiceStatus: 'FATURA_BEKLIYOR', invoiceNumber: null, canCreateInvoice: true, shipmentAddressJson: null, invoiceAddressJson: null, lines: [{ sku: 'TY-SKU-3', barcode: null, description: 'Kısmi iade ürünü', quantity: 2, unitPrice: 249.5, vatRate: 20, imageUrl: null, returnedQuantity: 1 }], invoiceErrorCode: null, invoiceDeliveryStatus: null, invoiceDeliveryReference: null, invoiceDocumentAvailable: false, marketplaceInvoiceUrl: null, platformInvoiceStatus: 'NOT_INVOICED', allowedActions: ['CHECK_PLATFORM'], platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', invoiceCreationEnabled: true, marketplaceConnectionId: 'trendyol-connection', externalOrderId: 'external-ty-1003', externalPackageNumber: 'package-ty-3', saleReturnScope: 'PARTIAL', saleReturnNote: 'İade edilen ürünler, fatura önizlemesinde dahil etmezsen faturaya girmez: Kısmi iade ürünü (1 adet).', returnChip: 'KISMI_IPTAL', movedToReturns: false, issueBlockCode: 'INVOICE_DISCOUNT_NOT_ALLOCATABLE' },
]
const apiState = vi.hoisted(() => ({ oldInvoice: null as unknown, useOldRequests: [] as unknown[], useOldError: null as string | null, noRemoteRequests: [] as Array<{ confirmed: boolean; searchedByOrderNumber: boolean }>, previewRequests: [] as unknown[], otherWrites: [] as string[], listFails: false }))

vi.mock('../../shared/api', () => ({
  get hubPoll() { return (this as unknown as { hubApi: unknown }).hubApi },
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    if (path.startsWith('/invoice-workspace/page?')) {
      if (apiState.listFails) throw new Error('Sunucuya ulaşılamadı.')
      return {
        items: invoiceFixtures.map(item => ({ ...item })), totalCount: invoiceFixtures.length, pageNumber: 1, pageSize: 20, totalPages: 1, uninvoicedCount: 1, invoicedCount: 0, dueSoonCount: 1, reviewCount: 1,
        totalPackageCount: 1, hasPendingMarketplaceInvoices: true, shipmentStatuses: ['NEW'], cargoProviders: ['Aras'], invoiceStatuses: ['FATURA_BEKLIYOR']
      }
    }
    if (path.endsWith('/confirm-no-remote-invoice')) {
      const body = JSON.parse(String(init?.body)) as { confirmed: boolean; searchedByOrderNumber: boolean }
      apiState.noRemoteRequests.push(body)
      if (!body.searchedByOrderNumber) throw Object.assign(new Error('Sipariş numarasıyla arayın.'), { code: 'INVOICE_ORDER_NUMBER_SEARCH_REQUIRED' })
      return { confirmed: true }
    }
    if (path === '/invoices/invoice-rq2') return { id: 'invoice-rq2', providerConnectionId: 'provider-1' }
    if (path === '/invoice-workspace/preview') { apiState.previewRequests.push(JSON.parse(String(init?.body))); return [] }
    if (path.endsWith('/confirm')) apiState.otherWrites.push(path)
    if (path.endsWith('/old-invoice')) return apiState.oldInvoice
    if (path.endsWith('/use-old-invoice')) {
      apiState.useOldRequests.push(JSON.parse(String(init?.body)))
      if (apiState.useOldError) throw new Error(apiState.useOldError)
      return { used: true, message: 'Eski fatura siparişin faturası oldu; yeni taslak kapatıldı.' }
    }
    throw new Error(`Test API fixture does not handle ${init?.method ?? 'GET'} ${path}`)
  }),
  loadAllPages: vi.fn(async () => ({ items: [{ id: 'shopify-connection', platformCode: 'SHOPIFY', displayName: 'Shopify', status: 'ACTIVE', environment: 'PRODUCTION', hasCredential: false }, { id: 'trendyol-connection', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE', environment: 'PRODUCTION', hasCredential: false }], nextCursor: null, hasMore: false })),
}))
vi.mock('../../shared/notifications', async importOriginal => ({ ...(await importOriginal<typeof import('../../shared/notifications')>()), appendNotification: vi.fn() }))

import { InvoicesPage } from './pages'
import { busyExcept, settleWhileBusy } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient
async function settle() { await settleWhileBusy(busyExcept(client, {}), 1, 15) }

beforeEach(async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  Object.assign(apiState, { oldInvoice: null, useOldRequests: [], useOldError: null, noRemoteRequests: [], previewRequests: [], otherWrites: [], listFails: false })
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false }, mutations: { retry: false } } })
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'ADMINISTRATOR', state: 'ACTIVE', tenantId: 'tenant-1' })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=DUE_SOON']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
  await settle()
  await settle()
})

afterEach(() => { act(() => root?.unmount()); client?.clear(); container.remove() })

describe('InvoicesPage, the order\'s old invoice', () => {
  // K2-4: the order's old invoice turned up at E-Faturam. The warning is on the new invoice's row on every tab (here Süresi
  // Yaklaşanlar), until he marks it; another reason is said only inside İncelenecekler.
  it('keeps the old-invoice warning on the row outside İncelenecekler too', async () => {
    const mark = { packageId: 'p', reasonKey: 'replaced-invoice-found:', note: null, markedByName: null, markedAt: '2026-12-23T09:15:00Z' }
    const row = (key: string, extra: object) => ({ ...invoiceFixtures[0], id: key, orderId: key, packageId: key, orderNumber: key, reviewMark: null, reviewReasonHelp: 'Neden. Ne yapmalı: bakın.', ...extra })
    const rows = [row('TY-OLDA', { reviewReason: 'replaced-invoice-found' }), row('TY-OLDB', { reviewReason: 'replaced-invoice-found', reviewMark: mark }), row('TY-OLDC', { reviewReason: 'adjustment-required' })]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const reason = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!.querySelector('.invoice-review-reason')?.textContent
      expect([reason('TY-OLDA'), reason('TY-OLDB'), reason('TY-OLDC')]).toEqual(['Eski Fatura da Kesilmiş Görünüyor', undefined, undefined])
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  // Owner, 23 Dec 2026: only the row whose draft waits for its old invoice offers "Eski Faturayı Kullan"; the window shows what differs, and
  // nothing is sent before the box is ticked. A refusal stays in the window with its reason.
  it('uses the old invoice only from the stopped row, after the owner saw the difference and ticked the box', async () => {
    const row0 = { ...invoiceFixtures[0], id: 'inv-keep', invoiceId: 'invoice-keep', orderId: 'order-keep', packageId: 'ty-package-keep', orderNumber: 'TY-KEEP', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: null, invoiceErrorCode: 'INVOICE_REPLACED_DRAFT_AT_PROVIDER', fiscalStatus: 'MANUAL_REVIEW', canUseOldInvoice: true }
    invoiceFixtures.push(row0 as unknown as typeof invoiceFixtures[number])
    apiState.oldInvoice = { oldInvoiceId: 'old-1', newInvoiceId: 'invoice-keep', oldInvoiceNumber: null, oldIssuedAt: '2026-12-20T09:00:00Z', issueDateCertain: false, deliveryHold: 'ISSUE_DATE_UNVERIFIED', oldReceiver: 'Test Alıcı', oldTotal: '120,00 TL', differences: [{ label: 'Adres', old: 'İzmir', new: 'Bursa' }] }
    apiState.useOldError = 'Eski fatura E-Faturam\'dan okunamadı; hiçbir şey değişmedi.'
    const opener = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!
    const entry = () => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Eski Faturayı Kullan'))
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      act(() => opener(invoiceFixtures[0].orderNumber).click())
      expect(entry()).toBeUndefined()
      act(() => opener(invoiceFixtures[0].orderNumber).click())
      act(() => opener('TY-KEEP').click())
      act(() => entry()!.click())
      await settle()
      const modal = () => document.body.querySelector<HTMLElement>('.invoice-old-modal')!
      expect(modal().textContent).toContain('Bursa')
      expect(modal().textContent).toContain('Eski faturanın tarihi doğrulanamadı')
      expect(modal().textContent).toContain('kendiliğinden gönderilmez, İncelenecekler’de kalır')
      expect(modal().textContent).toContain('E-Faturam’dan okunmaz')
      expect(modal().textContent).not.toContain(' · ')
      const confirm = () => modal().querySelector<HTMLButtonElement>('button.primary')!
      expect(confirm().disabled).toBe(true)
      act(() => modal().querySelector<HTMLInputElement>('input[type="checkbox"]')!.click())
      // The panel does not know the number: without a whole one the button stays closed.
      expect(confirm().disabled).toBe(true)
      const write = (value: string) => act(() => {
        const input = modal().querySelector<HTMLInputElement>('.invoice-old-number input')!
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, value)
        input.dispatchEvent(new Event('input', { bubbles: true }))
      })
      write('ABC2026')
      expect(confirm().disabled).toBe(true)
      write(' abc2026000000001 ')
      expect(confirm().disabled).toBe(false)
      await act(async () => { confirm().click() })
      await settle()
      expect(apiState.useOldRequests).toEqual([{ confirmed: true, oldInvoiceId: 'old-1', newInvoiceId: 'invoice-keep', oldInvoiceNumber: 'ABC2026000000001' }])
      expect(modal().textContent).toContain('okunamadı; hiçbir şey değişmedi')
      apiState.useOldError = null
      await act(async () => { confirm().click() })
      await settle()
      expect(apiState.useOldRequests).toHaveLength(2)
      expect(document.body.querySelector('.invoice-old-modal')).toBeNull()
      // A known number is not asked again, and a delivery that will start is said before the decision.
      client.removeQueries({ queryKey: ['old-invoice'] })
      apiState.oldInvoice = { ...apiState.oldInvoice as object, oldInvoiceNumber: 'ABC2026000000009', issueDateCertain: true, deliveryHold: null }
      act(() => opener('TY-KEEP').click())
      act(() => entry()!.click())
      await settle()
      expect(modal().querySelector('.invoice-old-number')).toBeNull()
      expect(modal().textContent).toContain('Belgesi okununca fatura bağlantısı')
    } finally { invoiceFixtures.splice(invoiceFixtures.findIndex(item => (item as { id: string }).id === 'inv-keep'), 1) }
  })

  // K2-1: where the old invoice is at E-Faturam, "no invoice there" is no way out. K2-5: the server says the panel cannot read E-Faturam on this
  // connection; the dialog comes back asking for the search by order number, and only that second statement carries it. Both carry the tick (K2-6).
  // The statement only opens the resend: the current preview opens by itself after it (29 Dec 2026, an owner took the menu's name for the
  // send), and nothing is sent before he approves it. With the connection's switch off there is nothing to approve, so none opens.
  it.each([true, false])('states "no invoice at the provider" with the tick, and again after the search the server asks for (switch on: %s)', async invoiceCreationEnabled => {
    const base = { ...invoiceFixtures[0], invoiceCreationEnabled, invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: null, invoiceType: 'EARSIVFATURA' }
    const rows = [
      { ...base, id: 'inv-old', invoiceId: 'invoice-old', orderId: 'order-old', packageId: 'ty-package-old', orderNumber: 'TY-OLD1', invoiceErrorCode: 'INVOICE_REPLACED_DRAFT_AT_PROVIDER', fiscalStatus: 'MANUAL_REVIEW' },
      { ...base, id: 'inv-rq2', invoiceId: 'invoice-rq2', orderId: 'order-rq2', packageId: 'ty-package-rq2', orderNumber: 'TY-RQ401', invoiceErrorCode: 'EFATURAM_REQUEST_REJECTED', fiscalStatus: 'REJECTED' }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
      const toggle = async (number: string) => { act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click()); await settle() }
      const entry = () => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Sağlayıcıda Fatura Yok'))
      await toggle('TY-OLD1')
      expect(document.body.querySelectorAll('[role="menuitem"]').length).toBeGreaterThan(0)
      expect(entry()).toBeUndefined()
      await toggle('TY-OLD1')
      await toggle('TY-RQ401')
      act(() => entry()!.click())
      const state = async () => {
        await settle()
        const dialog = document.body.querySelector<HTMLElement>('.invoice-confirm-modal')!
        const text = dialog.textContent
        act(() => dialog.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click())
        act(() => Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(item => /^Fatura Yok, /.test(item.textContent ?? ''))!.click())
        return text
      }
      expect(await state()).not.toContain('sipariş numarasıyla')
      await settle()
      expect(apiState.noRemoteRequests).toHaveLength(1)
      expect(apiState.previewRequests).toEqual([])
      expect(document.body.querySelector('.invoice-workspace-preview-modal')).toBeNull()
      expect(await state()).toContain('sipariş numarasıyla aradım, fatura yok.')
      await settle()
      expect(apiState.noRemoteRequests).toEqual([{ confirmed: true, searchedByOrderNumber: false }, { confirmed: true, searchedByOrderNumber: true }])
      expect(document.body.querySelector('.invoice-confirm-modal')).toBeNull()
      const target = { orderId: 'order-rq2', packageId: 'ty-package-rq2', providerConnectionId: 'provider-1' }
      expect(apiState.previewRequests).toEqual(invoiceCreationEnabled ? [expect.objectContaining({ items: [target] })] : [])
      expect(apiState.otherWrites).toEqual([])
    } finally { invoiceFixtures.splice(-rows.length, rows.length) }
  })
})

describe('InvoicesPage list when its refresh fails (L51-6)', () => {
  const heading = () => container.querySelector('.invoice-reference-workspace > header p')?.textContent
  const stale = () => container.querySelector('.invoice-list-stale')

  it('keeps the packages already read and says the list is not renewed, until a read answers again', async () => {
    expect(heading()).toBe('Filtreleme sonuçları: 1 paket')
    apiState.listFails = true
    await act(async () => { await client.refetchQueries() })
    await settle()
    expect(container.querySelectorAll('.invoice-reference-row')).toHaveLength(1)
    expect(container.textContent).not.toContain('Sunucuya ulaşılamadı.')
    expect(heading()).toBe('Filtreleme sonuçları: 1 paket')
    expect(stale()?.textContent).toContain('Liste yenilenemedi')
    apiState.listFails = false
    await act(async () => { stale()!.querySelector('button')!.click() })
    await settle()
    expect(heading()).toBe('Filtreleme sonuçları: 1 paket')
    expect(stale()).toBeNull()
  })

  it('shows the error when nothing was read', async () => {
    apiState.listFails = true
    await act(async () => { await client.resetQueries() })
    await settle()
    expect(container.querySelectorAll('.invoice-reference-row')).toHaveLength(0)
    expect(container.textContent).toContain('Sunucuya ulaşılamadı.')
    expect(heading()).toBe('Filtreleme sonuçları: — paket')
    expect(stale()).toBeNull()
  })
})
