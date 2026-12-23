import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const invoiceFixtures = [
  { id: 'inv-1', orderId: 'order-1', packageId: 'shopify-package-1', orderNumber: 'SH-1001', customerName: 'DSM IGA', orderedAt: '2026-10-04T10:00:00Z', shipmentStatus: 'NEW', deliveredAt: null, invoiceDueAt: null, isDueSoon: true, currency: 'TRY', amount: 899, productCount: 1, primaryImageUrl: null, cargoProviderName: 'Yurtiçi', cargoTrackingNumber: '7330000000007', invoiceId: 'invoice-1', invoiceStatus: 'FATURA_BEKLIYOR', invoiceNumber: null, canCreateInvoice: true, shipmentAddressJson: '{"addressLine1":"Yakacık mahallesi çeltik sokak 3/27","district":"Keçiören","city":"Ankara","postalCode":"06000"}', invoiceAddressJson: null, lines: [{ sku: 'SKU-1', barcode: '0012345678901', description: 'Ravencia test ürün', quantity: 1, unitPrice: 899, vatRate: 10, imageUrl: 'https://images.example.test/pants.jpg' }], invoiceErrorCode: null, invoiceDeliveryStatus: null, invoiceDeliveryReference: null, invoiceDocumentAvailable: false, marketplaceInvoiceUrl: 'https://documents.example.test/current-invoice.pdf', platformInvoiceStatus: 'INVOICED', platformCode: 'SHOPIFY', platformDisplayName: 'Shopify', invoiceCreationEnabled: true, marketplaceConnectionId: 'shopify-connection', externalOrderId: 'gid://shopify/Order/1001' },
  { id: 'inv-2', orderId: 'order-2', packageId: 'shopify-package-2', orderNumber: 'SH-1002', customerName: 'Mehmet Kaya', orderedAt: '2026-10-04T11:00:00Z', shipmentStatus: 'DELIVERED', deliveredAt: '2026-10-04T12:30:00Z', invoiceDueAt: null, isDueSoon: true, currency: 'TRY', amount: 1250, productCount: 2, primaryImageUrl: null, cargoProviderName: 'Yurtiçi', cargoTrackingNumber: 'TRK-2', invoiceId: 'invoice-2', invoiceStatus: 'FATURA_BEKLIYOR', invoiceNumber: null, canCreateInvoice: true, shipmentAddressJson: null, invoiceAddressJson: null, lines: [], invoiceErrorCode: null, invoiceDeliveryStatus: null, invoiceDeliveryReference: null, invoiceDocumentAvailable: false, marketplaceInvoiceUrl: 'https://documents.example.test/stale-invoice.pdf', platformInvoiceStatus: 'NOT_INVOICED', platformCode: 'SHOPIFY', platformDisplayName: 'Shopify', invoiceCreationEnabled: true, marketplaceConnectionId: 'shopify-connection', externalOrderId: 'gid://shopify/Order/1002', manualInvoiceDocumentId: 'manual-doc-2', manualInvoiceIssuedAt: '2026-10-04T11:00:00Z', manualInvoiceDeliveryStatus: null },
  { id: 'inv-3', orderId: 'order-3', packageId: 'trendyol-package-3', orderNumber: 'TY-1003', customerName: 'Zeynep Demir', orderedAt: '2026-10-04T12:00:00Z', shipmentStatus: 'NEW', deliveredAt: null, invoiceDueAt: null, isDueSoon: true, currency: 'TRY', amount: 499, productCount: 1, primaryImageUrl: null, cargoProviderName: 'Aras', cargoTrackingNumber: 'TRK-3', invoiceId: null, invoiceStatus: 'FATURA_BEKLIYOR', invoiceNumber: null, canCreateInvoice: true, shipmentAddressJson: null, invoiceAddressJson: null, lines: [{ sku: 'TY-SKU-3', barcode: null, description: 'Kısmi iade ürünü', quantity: 2, unitPrice: 249.5, vatRate: 20, imageUrl: null, returnedQuantity: 1 }], invoiceErrorCode: null, invoiceDeliveryStatus: null, invoiceDeliveryReference: null, invoiceDocumentAvailable: false, marketplaceInvoiceUrl: null, platformInvoiceStatus: 'NOT_INVOICED', allowedActions: ['CHECK_PLATFORM'], platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', invoiceCreationEnabled: true, marketplaceConnectionId: 'trendyol-connection', externalOrderId: 'external-ty-1003', externalPackageNumber: 'package-ty-3', saleReturnScope: 'PARTIAL', saleReturnNote: 'İade edilen ürünler faturaya girmez: Kısmi iade ürünü (1 adet).', returnChip: 'KISMI_IPTAL', movedToReturns: false, issueBlockCode: 'INVOICE_DISCOUNT_NOT_ALLOCATABLE' },
]

// The 1-based page a workspace request names: its offset cursor (after = base64url "o" + offset) over limit.
function pageOf(path: string) {
  const params = new URLSearchParams(path.split('?')[1])
  const after = params.get('after')
  return after ? Number(atob(after.replace(/-/g, '+').replace(/_/g, '/')).slice(1)) / Number(params.get('limit') ?? 20) + 1 : 1
}

const apiState = vi.hoisted(() => ({ deliveryKeys: [] as string[], uploads: [] as Array<{ path: string; fileName: string | null }>, statusUpdates: [] as Array<{ path: string; status: string; packageIds: string[] }>, pageRequests: [] as string[], returnMoves: [] as Array<{ path: string; orderIds: string[] }>, orderSyncRequests: [] as Array<{ path: string; body: unknown }>, reconcileRequests: [] as string[], hiddenRequests: [] as Array<{ packageIds: string[]; hidden: boolean }>, reviewRequests: [] as Array<{ path: string; body: unknown; key: string }>, oldInvoice: null as unknown, useOldRequests: [] as unknown[], useOldError: null as string | null, noRemoteRequests: [] as Array<{ confirmed: boolean; searchedByOrderNumber: boolean }>, reviewCount: 2, totalPages: 1, pageDelayMs: 0, holdDelivery: null as Promise<void> | null, retryRequests: [] as string[], replaceRequests: [] as string[] }))

vi.mock('../../shared/api', () => ({
  // polling reads go through hubPoll; the fixture answers them like any read
  get hubPoll() { return (this as unknown as { hubApi: unknown }).hubApi },
  hubApi: vi.fn(async (path: string, init?: RequestInit) => {
    if (path.startsWith('/invoice-workspace/page?')) {
      apiState.pageRequests.push(path)
      // The server answers the page it was asked for (clamped to the last one), after an optional delay.
      const requestedPage = Math.min(apiState.totalPages, pageOf(path))
      if (apiState.pageDelayMs) await new Promise(resolve => setTimeout(resolve, apiState.pageDelayMs))
      // A later page holds other packages (the same rows under other ids), so a pick on page 1 is off screen there.
      return { items: invoiceFixtures.map(item => requestedPage > 1 ? { ...item, id: `${item.id}-p${requestedPage}`, orderId: `${item.orderId}-p${requestedPage}`, packageId: `${item.packageId}-p${requestedPage}`, orderNumber: `${item.orderNumber}-${requestedPage}` } : { ...item }), totalCount: invoiceFixtures.length * apiState.totalPages, pageNumber: requestedPage, pageSize: 20, totalPages: apiState.totalPages, uninvoicedCount: 3, invoicedCount: 0, dueSoonCount: 3, reviewCount: apiState.reviewCount, totalPackageCount: 3, hasPendingMarketplaceInvoices: true, shipmentStatuses: ['DELIVERED'], cargoProviders: ['Aras', 'Yurtiçi'], invoiceStatuses: ['FATURA_BEKLIYOR'] }
    }
    if (path === '/invoice-workspace/manual-status') {
      const body = JSON.parse(String(init?.body)) as { status: string; packageIds: string[] }
      apiState.statusUpdates.push({ path, status: body.status, packageIds: body.packageIds })
      return { updatedCount: body.packageIds.length }
    }
    if (path.startsWith('/invoice-workspace/return-moves')) {
      apiState.returnMoves.push({ path, orderIds: (JSON.parse(String(init?.body)) as { orderIds: string[] }).orderIds })
      return { changed: 1, skipped: 0 }
    }
    if (path === '/invoice-workspace/hidden') {
      const body = JSON.parse(String(init?.body)) as { packageIds: string[]; hidden: boolean }
      apiState.hiddenRequests.push(body)
      return { updatedCount: body.packageIds.length }
    }
    if (path === '/invoice-workspace/review-marks' || path === '/invoice-workspace/review-marks/clear') {
      const body = JSON.parse(String(init?.body)) as { packageIds?: string[]; items?: Array<{ packageId: string; reviewKey: string | null }> }
      apiState.reviewRequests.push({ path, body, key: (init?.headers as Record<string, string>)['Idempotency-Key'] })
      return path.endsWith('/clear') ? { cleared: body.packageIds!.length } : { marked: body.items!.length, skipped: 0, changed: 0 }
    }
    if (path.endsWith('/order-sync-jobs')) {
      apiState.orderSyncRequests.push({ path, body: init?.body ? JSON.parse(String(init.body)) : null })
      return { jobId: 'order-sync-job' }
    }
    if (path.endsWith('/reconcile-jobs')) {
      apiState.reconcileRequests.push(path)
      return { jobId: 'invoice-check-job' }
    }
    if (path === '/jobs/invoice-check-job') return { job: { status: 'SUCCEEDED' } }
    if (path.endsWith('/delivery-retry-jobs')) {
      apiState.retryRequests.push(path)
      if (apiState.holdDelivery) await apiState.holdDelivery
      return { jobId: 'delivery-retry-job' }
    }
    if (path === '/jobs/delivery-retry-job') return { job: { status: 'PENDING' } }
    if (path.endsWith('/confirm-no-remote-invoice')) {
      const body = JSON.parse(String(init?.body)) as { confirmed: boolean; searchedByOrderNumber: boolean }
      apiState.noRemoteRequests.push(body)
      if (!body.searchedByOrderNumber) throw Object.assign(new Error('Sipariş numarasıyla arayın.'), { code: 'INVOICE_ORDER_NUMBER_SEARCH_REQUIRED' })
      return { confirmed: true }
    }
    if (path.endsWith('/old-invoice')) return apiState.oldInvoice
    if (path.endsWith('/use-old-invoice')) {
      apiState.useOldRequests.push(JSON.parse(String(init?.body)))
      if (apiState.useOldError) throw new Error(apiState.useOldError)
      return { used: true, message: 'Eski fatura siparişin faturası oldu; yeni taslak kapatıldı.' }
    }
    if (path.endsWith('/replace-cancelled-invoice')) {
      apiState.replaceRequests.push(path)
      return { replaced: true }
    }
    if (path === '/invoice-workspace/manual-documents' && init?.body instanceof FormData) {
      apiState.uploads.push({ path, fileName: init.body.get('orderId') as string | null })
      return { id: 'manual-doc-new', documentType: 'URL', documentUrl: init.body.get('invoiceUrl'), invoiceNumber: init.body.get('invoiceNumber'), status: 'ACTIVE', duplicate: false }
    }
    if (path === '/invoice-workspace/manual-documents/manual-doc-2/delivery-jobs') {
      apiState.deliveryKeys.push((init?.headers as Record<string, string>)['Idempotency-Key'])
      if (apiState.holdDelivery) await apiState.holdDelivery
      return { jobIds: ['manual-delivery-job'], queuedPackageCount: 1, inspectionOnlyPackageCount: 0 }
    }
    throw new Error(`Test API fixture does not handle ${init?.method ?? 'GET'} ${path}`)
  }),
  loadAllPages: vi.fn(async () => ({ items: [{ id: 'shopify-connection', platformCode: 'SHOPIFY', displayName: 'Shopify', status: 'ACTIVE', environment: 'LIVE', hasCredential: false }, { id: 'trendyol-connection', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE', environment: 'LIVE', hasCredential: false }], nextCursor: null, hasMore: false })),
}))
vi.mock('../../shared/notifications', async importOriginal => ({ ...(await importOriginal<typeof import('../../shared/notifications')>()), appendNotification: vi.fn() }))

import { InvoicesPage } from './pages'
import { PhoneDock, taskBarButtons } from '../../test/phone-dock'
import { busyExcept, settleWhileBusy, until } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

function button(label: string) {
  const found = Array.from(container.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent?.trim().includes(label))
  if (!found) throw new Error(`Could not find button containing “${label}”`)
  return found
}
// Requests a test leaves unanswered on purpose (a held delivery): the settle waits for everything else.
let held: Parameters<typeof busyExcept>[1] = {}
async function settle() { await settleWhileBusy(busyExcept(client, held), 1, 15) }

beforeEach(async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.deliveryKeys = []
  apiState.uploads = []
  apiState.statusUpdates = []
  apiState.pageRequests = []
  apiState.orderSyncRequests = []
  apiState.reconcileRequests = []
  apiState.hiddenRequests = []
  apiState.returnMoves = []
  apiState.reviewRequests = []
  apiState.reviewCount = 2
  apiState.totalPages = 1
  apiState.pageDelayMs = 0
  apiState.holdDelivery = null
  held = {}
  apiState.retryRequests = []
  apiState.replaceRequests = []
  apiState.noRemoteRequests = []
  apiState.useOldRequests = []
  apiState.useOldError = null
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false }, mutations: { retry: false } } })
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'ADMINISTRATOR', state: 'ACTIVE', tenantId: 'tenant-1' })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=DUE_SOON']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
  // the page waits for the connections (its key carries the provider credential), so it lands one round later
  await settle()
  await settle()
})

afterEach(() => { act(() => root?.unmount()); client?.clear(); container.remove() })

describe('InvoicesPage Shopify bulk invoice status', () => {
  it('reads the page once, after the connections, not again when they arrive (audit 7)', () => {
    expect(apiState.pageRequests).toHaveLength(1)
  })

  it('shows only the invoice package result count in the table summary', () => {
    const summary = container.querySelector('.invoice-reference-workspace > header p')
    expect(summary?.textContent).toBe('Filtreleme sonuçları: 3 paket')
    expect(summary?.textContent).not.toContain('Fatura işlemleri kayıt bazında yürütülür')
  })

  it('a summary card opens its tab (mouse and keyboard), the open tab card is pressed', async () => {
    const card = (name: string) => container.querySelector<HTMLElement>(`.invoice-reference-metrics .${name}`)!
    const activeTab = () => container.querySelector('.invoice-reference-tabs [aria-selected="true"], .invoice-reference-tabs .is-active')?.textContent ?? ''
    expect(card('invoice-metric-due').getAttribute('aria-pressed')).toBe('true')
    expect(card('invoice-metric-review').getAttribute('aria-pressed')).toBe('false')
    act(() => card('invoice-metric-review').click())
    await settle()
    expect(activeTab()).toContain('İncelenecekler')
    expect(card('invoice-metric-review').getAttribute('aria-pressed')).toBe('true')
    expect(card('invoice-metric-due').getAttribute('aria-pressed')).toBe('false')
    act(() => { card('invoice-metric-pending').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
    await settle()
    expect(activeTab()).toContain('Fatura Bekleyen')
    act(() => { card('invoice-metric-complete').dispatchEvent(new KeyboardEvent('keydown', { key: ' ', bubbles: true, cancelable: true })) })
    await settle()
    expect(activeTab()).toContain('Faturalandırılmışlar')
    act(() => card('invoice-metric-due').click())
    await settle()
    expect(activeTab()).toContain('Süresi Yaklaşanlar')
  })

  // Owner, 29 Nov 2026: four cards, Toplam Paket gone (the total stays on the Tümü badge); İncelenecekler is the fourth,
  // red while it holds rows, and opens its tab.
  it('shows İncelenecekler as the fourth card, red while it holds rows, opening its tab', async () => {
    const card = () => container.querySelector<HTMLElement>('.invoice-reference-metrics .invoice-metric-review')!
    expect([...container.querySelectorAll('.invoice-reference-metrics > article')].map(item => item.querySelector('small')?.textContent))
      .toEqual(['Fatura Bekleyen', 'Süresi Yaklaşan', 'Faturalandırılan', 'İncelenecekler'])
    expect(card().querySelector('strong')?.textContent).toBe('2')
    expect(card().classList.contains('rr-metric-alarm')).toBe(true)
    act(() => card().click())
    await settle()
    expect(card().getAttribute('aria-pressed')).toBe('true')
    expect(apiState.pageRequests.at(-1)).toContain('tab=REVIEW')

    apiState.reviewCount = 0
    await act(async () => { await client.refetchQueries() })
    await settle()
    expect(card().querySelector('strong')?.textContent).toBe('0')
    expect(card().classList.contains('rr-metric-alarm')).toBe(false)
  })

  it('shows all seven tabs in the row, in order, with no Diğer when they fit', () => {
    const labels = [...container.querySelectorAll('.invoice-reference-tabs [role="tab"] .rv-tab-text:not(.rv-tab-short)')].map(text => text.textContent ?? '')
    expect(labels).toEqual(['Tümü', 'Fatura Bekleyen', 'Faturalandırılmışlar', 'Süresi Yaklaşanlar', 'İncelenecekler', 'İptaller', 'İadeler'])
    // The two long labels carry a shorter one the row shows only when nothing else makes the seven tabs fit.
    expect([...container.querySelectorAll('.invoice-reference-tabs .rv-tab-short')].map(text => text.textContent)).toEqual(['Faturalandı', 'Süresi Yaklaşan'])
    expect(container.querySelector('.invoice-reference-tabs .rv-view-tabs-more')).toBeNull()
  })

  it('opens İncelenecekler from its old Sorunlular link (tab=PROBLEM)', async () => {
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter key="legacy" initialEntries={['/invoices?tab=PROBLEM']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
    await settle()
    await settle()
    expect(apiState.pageRequests.at(-1)).toContain('tab=REVIEW')
    expect(container.querySelector('.invoice-reference-workspace > header h2')?.textContent).toBe('İncelenecekler')
  })

  // Owner, 29 Nov 2026: "Çözüldü Olarak İşaretle" is a mark only; the window says so and the request carries nothing else.
  it('marks a row handled from its menu after the confirmation, and takes a mark back', async () => {
    const base = { ...invoiceFixtures[2], invoiceId: 'invoice-r', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false }
    const rows = [
      { ...base, id: 'inv-rv', orderId: 'order-rv', packageId: 'ty-package-rv', orderNumber: 'TY-REVW', invoiceProblem: 'creation-refused', reviewReason: 'creation-refused', reviewKey: 'creation-refused:EFATURAM_REQUEST_REJECTED', reviewMark: null },
      { ...base, id: 'inv-mk', orderId: 'order-mk', packageId: 'ty-package-mk', orderNumber: 'TY-MARK', invoiceProblem: 'creation-refused', reviewReason: 'creation-refused', reviewMark: { packageId: 'ty-package-mk', reasonKey: 'creation-refused:EFATURAM_REQUEST_REJECTED', note: 'Portalda kesildi.', markedByName: 'Test Sahibi', markedAt: '2026-11-20T09:15:00Z' } }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
      const menuItems = (number: string) => {
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        return Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
      }
      expect([...row('TY-MARK').querySelectorAll('.invoice-review-mark-line > span')].map(line => line.textContent)).toEqual(['Çözüldü İşaretlendi', '20.11.2026, Test Sahibi'])
      expect(row('TY-REVW').querySelector('.invoice-review-mark-line')).toBeNull()
      // The owner's note opens from the line (hover, focus or a tap), not only a browser title.
      const markLine = row('TY-MARK').querySelector<HTMLElement>('.invoice-review-mark-line')!
      expect(markLine.getAttribute('title')).toBeNull()
      act(() => markLine.focus())
      await settle()
      expect(document.body.textContent).toContain('Çözüldü olarak işaretlendi: 20.11.2026, Test Sahibi. Not: Portalda kesildi.')
      // Outside İncelenecekler the row does not repeat its review reason.
      expect(row('TY-REVW').querySelector('.invoice-review-reason')).toBeNull()

      // A row without a review reason offers neither.
      const plain = menuItems('SH-1001').map(item => item.textContent ?? '')
      expect(plain.some(text => text.includes('Çözüldü Olarak İşaretle') || text.includes('İşareti Kaldır'))).toBe(false)
      act(() => row('SH-1001').querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())

      const open = menuItems('TY-REVW')
      expect(open.some(item => item.textContent?.includes('İşareti Kaldır'))).toBe(false)
      act(() => open.find(item => item.textContent?.includes('Çözüldü Olarak İşaretle'))!.click())
      await settle()
      const dialog = document.body.querySelector<HTMLElement>('.invoice-review-mark-modal')!
      expect(dialog.textContent).toContain('Bu yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam\'a bir şey göndermez.')
      expect(dialog.textContent).toContain('TY-REVW')
      expect(apiState.reviewRequests).toEqual([])
      const note = dialog.querySelector<HTMLTextAreaElement>('textarea')!
      act(() => {
        Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value')?.set?.call(note, '  Portalda kestim.  ')
        note.dispatchEvent(new Event('input', { bubbles: true }))
      })
      act(() => Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === 'Çözüldü Olarak İşaretle')!.click())
      await settle()
      expect(apiState.reviewRequests).toHaveLength(1)
      expect(apiState.reviewRequests[0]).toMatchObject({ path: '/invoice-workspace/review-marks', body: { items: [{ packageId: 'ty-package-rv', reviewKey: 'creation-refused:EFATURAM_REQUEST_REJECTED' }], note: 'Portalda kestim.' } })
      expect(apiState.reviewRequests[0].key).toMatch(/^invoice-review-mark/)
      expect(document.body.querySelector('.invoice-review-mark-modal')).toBeNull()

      const marked = menuItems('TY-MARK')
      expect(marked.some(item => item.textContent?.includes('Çözüldü Olarak İşaretle'))).toBe(false)
      act(() => marked.find(item => item.textContent?.includes('İşareti Kaldır'))!.click())
      await settle()
      expect(apiState.reviewRequests.at(-1)).toMatchObject({ path: '/invoice-workspace/review-marks/clear', body: { packageIds: ['ty-package-mk'] } })
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  it('offers the bulk mark and its undo on the İncelenecekler tab only, for the rows they fit', async () => {
    const base = { ...invoiceFixtures[2], invoiceId: 'invoice-r', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false }
    const rows = [
      { ...base, id: 'inv-b1', orderId: 'order-b1', packageId: 'ty-package-b1', orderNumber: 'TY-BLK1', reviewReason: 'adjustment-required', reviewKey: 'adjustment-required:X', reviewReasonHelp: 'Sipariş iptal edildi. Ne yapmalı: faturayı iptal edin.', reviewMark: null },
      { ...base, id: 'inv-b2', orderId: 'order-b2', packageId: 'ty-package-b2', orderNumber: 'TY-BLK2', reviewReason: 'adjustment-required', reviewMark: { packageId: 'ty-package-b2', reasonKey: 'adjustment-required:X', note: null, markedByName: null, markedAt: '2026-11-20T09:15:00Z' } }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const toolbar = () => container.querySelector('.invoice-reference-bulk-toolbar')?.textContent ?? ''
      const pickAll = () => act(() => container.querySelector<HTMLInputElement>('[aria-label="Bu sayfadaki tüm siparişleri seç"]')!.click())
      pickAll()
      await settle()
      // Süresi Yaklaşanlar: no review action even with review rows picked.
      expect(toolbar()).not.toContain('Çözüldü Olarak İşaretle')
      act(() => container.querySelector<HTMLElement>('.invoice-reference-metrics .invoice-metric-review')!.click())
      await settle()
      // Inside İncelenecekler every row says why it is there, in visible text.
      const reason = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))?.querySelector('.invoice-review-reason')?.textContent
      expect(reason('TY-BLK1')).toBe('Faturadan Sonra İptal ya da İade')
      expect(reason('TY-BLK2')).toBe('Faturadan Sonra İptal ya da İade')
      // The full why and what to do open from the line (hover, focus or a tap), not repeated as a second line.
      const reasonLine = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes('TY-BLK1'))!.querySelector<HTMLElement>('.invoice-review-reason')!
      act(() => reasonLine.focus())
      await settle()
      expect(document.body.textContent).toContain('Sipariş iptal edildi. Ne yapmalı: faturayı iptal edin.')
      expect(container.textContent).not.toContain('İnceleme Nedeni')
      pickAll()
      await settle()
      expect(toolbar()).toContain('Çözüldü Olarak İşaretle (1)')
      expect(toolbar()).toContain('İşareti Kaldır (1)')
      act(() => button('Çözüldü Olarak İşaretle (1)').click())
      await settle()
      const dialog = document.body.querySelector<HTMLElement>('.invoice-review-mark-modal')!
      act(() => Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === 'Çözüldü Olarak İşaretle')!.click())
      await settle()
      expect(apiState.reviewRequests.at(-1)).toMatchObject({ path: '/invoice-workspace/review-marks', body: { items: [{ packageId: 'ty-package-b1', reviewKey: 'adjustment-required:X' }], note: null } })
      act(() => button('İşareti Kaldır (1)').click())
      await settle()
      expect(apiState.reviewRequests.at(-1)).toMatchObject({ path: '/invoice-workspace/review-marks/clear', body: { packageIds: ['ty-package-b2'] } })
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  // K2-4: the order's old invoice turned up at E-Faturam. The warning is on the new invoice's row on every tab (here Süresi
  // Yaklaşanlar), until he marks it; another reason is said only inside İncelenecekler.
  it('keeps the old-invoice warning on the row outside İncelenecekler too', async () => {
    const mark = { packageId: 'p', reasonKey: 'replaced-invoice-found:', note: null, markedByName: null, markedAt: '2026-12-23T09:15:00Z' }
    const row = (key: string, extra: object) => ({ ...invoiceFixtures[2], id: key, orderId: key, packageId: key, orderNumber: key, reviewMark: null, reviewReasonHelp: 'Neden. Ne yapmalı: bakın.', ...extra })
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

  it('writes the structured address fields of the invoice details as an address block', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1001'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
    await settle()

    const addresses = container.querySelector('.invoice-detail-addresses')!
    expect(addresses.textContent).toContain('Teslimat Adresi')
    expect(addresses.querySelector('address p.is-street')?.textContent).toBe('Yakacık mahallesi çeltik sokak 3/27')
    expect(addresses.textContent).not.toMatch(/Adres satırı:|İlçe:|İl:/)
    expect(addresses.textContent).toContain('Keçiören / Ankara')
    expect(addresses.textContent).toContain('06000')
    expect(container.textContent).not.toContain('Manuel Fatura Belgesi Ekle')
    expect(Array.from(document.body.querySelectorAll('button')).some(item => item.textContent?.includes('Siparişi Gizle'))).toBe(false)
  })

  it('keeps the current marketplace invoice link inside the invoice details', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1001'))

    expect(row?.querySelector('a[href]')).toBeNull()
    expect(row?.querySelector('.invoice-reference-status')?.textContent).toContain('Faturası Mevcut')
    expect(row?.querySelector('.invoice-reference-status .status-ring.is-done')).not.toBeNull()
    expect(row?.querySelector('.invoice-reference-status')?.textContent).not.toContain('Fatura Bekliyor')
    expect(row?.querySelector('.invoice-reference-shipment')?.textContent).not.toContain('Henüz teslim edilmedi')

    act(() => button('Detayları Aç').click())
    await settle()
    const link = Array.from(container.querySelectorAll<HTMLAnchorElement>('.invoice-document-link'))
      .find(item => item.textContent?.includes('Pazaryerindeki Güncel Fatura Bağlantısını Aç'))
    expect(link?.href).toBe('https://documents.example.test/current-invoice.pdf')
    expect(link?.rel).toContain('noreferrer')
  })

  it('opens invoice detail product images in the shared image lightbox', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1001'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
    await settle()

    const thumbnail = container.querySelector<HTMLButtonElement>('.invoice-detail-line-image-button')
    expect(thumbnail?.getAttribute('aria-label')).toBe('Ravencia test ürün görselini büyüt')
    act(() => thumbnail!.click())

    // The shared preview (RrImagePreview): the product's name is the window's title and the image's text.
    const dialog = document.querySelector<HTMLElement>('.rr-modal.rr-img[role="dialog"]')
    expect(dialog?.getAttribute('aria-label')).toBe('Ravencia test ürün')
    expect(dialog?.querySelector('img')?.getAttribute('alt')).toBe('Ravencia test ürün')
    await act(async () => { dialog?.querySelector<HTMLButtonElement>('button[aria-label="Pencereyi Kapat"]')?.click() })
    await until(() => !document.querySelector('.rr-modal.rr-img'), 'the image preview to close')
    expect(document.querySelector('.rr-modal.rr-img')).toBeNull()
  })

  // Owner's rule of 6 Nov 2026: a partly returned order not invoiced yet is invoiced without its returned units.
  it('shows which returned units a partial invoice leaves out, on the row and in the details', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('TY-1003'))!
    expect(row.querySelector('.invoice-reference-status')?.textContent).toContain('Kısmi İptal')
    // A discounted partial return that cannot be invoiced says why on the row before anyone tries (review 1 Dec 2026).
    const block = row.querySelector<HTMLElement>('.invoice-issue-block')
    expect(block?.textContent).toBe('İndirim Dağıtılamadı, Tutar Doğrulanamıyor')
    expect(block?.title).toBe('İndirim satırlara dağıtılamadı, tutar doğrulanamıyor; fatura kesilmedi.')

    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
    await settle()
    const callout = Array.from(container.querySelectorAll<HTMLElement>('.invoice-return-document')).find(item => item.textContent?.includes('Kısmi İade'))
    expect(callout?.textContent).toContain('İade edilen ürünler faturaya girmez: Kısmi iade ürünü (1 adet).')
    expect(container.querySelector('.invoice-detail-line .invoice-line-returned')?.textContent).toBe('1 adet iade edildi, faturaya 1 adet girer')
  })

  it('does not present a stale marketplace document link while the platform says invoice pending', () => {
    const rows = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
    const row = rows.find(item => item.textContent?.includes('SH-1002'))!
    expect(row.querySelector('a[href]')).toBeNull()
    expect(row.querySelector('.invoice-reference-status')?.textContent).toContain('Fatura Bekliyor')
  })

  it('shows the marketplace refresh control inside the invoice details, not on the row', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('TY-1003'))!
    expect(row.querySelector('[aria-label="Pazaryeri fatura bilgisini yenile"]')).toBeNull()

    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
    await settle()
    const refresh = container.querySelector<HTMLButtonElement>('.invoice-detail-platform-refresh')
    expect(refresh?.textContent).toBe('Platformdan Bilgileri Güncelle')
    expect(refresh?.querySelector('.ui-icon')).toBeNull()
    expect(refresh?.closest('.invoice-detail-footer')).not.toBeNull()
  })

  it('shows every invoice operation and locks actions that are unavailable for the Trendyol order', () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('TY-1003'))!
    expect(row.querySelector('.invoice-reference-shipment')?.textContent).not.toContain('Henüz teslim edilmedi')
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    const actionButtons = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menu"] button'))
    const create = actionButtons.find(item => item.textContent?.includes('Fatura Oluştur'))
    const sync = actionButtons.find(item => item.textContent?.includes('Sipariş Durumunu Güncelle'))
    const manual = actionButtons.find(item => item.textContent?.includes('Manuel Fatura Ekle'))
    const send = actionButtons.find(item => item.textContent?.includes('Manuel Faturayı Pazaryerine Gönder'))
    expect(create).not.toBeUndefined()
    expect(create?.disabled).toBe(true)
    // Trendyol keeps the order status on the marketplace, so the row offers no status action.
    expect(sync).toBeUndefined()
    expect(manual?.disabled).toBe(false)
    expect(send?.disabled).toBe(true)
    expect(container.querySelector('[role="dialog"]')).toBeNull()
  })

  it('refreshes the invoice status of one order from its row menu and reloads the rows once the check has ended', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('TY-1003'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    const refresh = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
      .find(item => item.textContent?.includes('Fatura Durumu Güncelle'))
    expect(refresh?.disabled).toBe(false)
    const pageReads = apiState.pageRequests.length
    act(() => refresh!.click())
    await settle()
    expect(apiState.reconcileRequests).toEqual(['/invoice-workspace/orders/order-3/reconcile-jobs'])
    expect(apiState.orderSyncRequests).toEqual([])
    expect(apiState.pageRequests.length).toBeGreaterThan(pageReads)
  })

  // 2 Dec 2026: a marketplace without a package number (Pazarama, PttAVM) keeps the internal key order:<number>; its Paket No
  // line is left out, a real package number is shown as it is.
  it('hides the Paket No line for a virtual order: key and shows a real package number', async () => {
    invoiceFixtures.push({ ...invoiceFixtures[2], id: 'inv-5', orderId: 'order-5', packageId: 'pazarama-package-5', orderNumber: 'PZ-739518832', externalPackageNumber: 'order:PZ-739518832' } as typeof invoiceFixtures[number])
    invoiceFixtures.push({ ...invoiceFixtures[2], id: 'inv-6', orderId: 'order-6', packageId: 'n11-package-6', orderNumber: 'N11-7001', externalPackageNumber: '3280000009' } as typeof invoiceFixtures[number])
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const rows = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      const virtual = rows.find(item => item.textContent?.includes('PZ-739518832'))!
      const real = rows.find(item => item.textContent?.includes('N11-7001'))!
      expect(virtual.querySelector('.invoice-package-no')).toBeNull()
      expect(virtual.textContent).not.toContain('order:')
      expect(real.querySelector('.invoice-package-no')?.textContent).toBe('3280000009')
    } finally { invoiceFixtures.length = 3 }
  })

  // G-4 (29 Oct 2026): n11, Pazarama and PTT AVM report no invoice state, so the same menu item sets it by hand and
  // "Fatura Bekliyor" reopens an order whose invoice was cancelled.
  it('sets an n11 invoice status by hand from the row menu instead of reading the marketplace', async () => {
    invoiceFixtures.push({ ...invoiceFixtures[2], id: 'inv-4', orderId: 'order-4', packageId: 'n11-package-4', orderNumber: 'N11-1004', invoiceId: 'invoice-4', invoiceStatus: 'FATURA_KONTROLDE', invoiceNumber: 'GIB2026000000004', canCreateInvoice: false, platformInvoiceStatus: 'INVOICED', allowedActions: ['CHECK_PLATFORM'], platformCode: 'N11', platformDisplayName: 'n11', marketplaceConnectionId: 'n11-connection', externalOrderId: 'external-n11-1004', externalPackageNumber: 'package-n11-4' } as unknown as (typeof invoiceFixtures)[number])
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
        .find(item => item.textContent?.includes('N11-1004'))!
      act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
      const refresh = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
        .find(item => item.textContent?.includes('Fatura Durumu Güncelle'))
      // The n11 connection is not active in this page's connection list, yet the hand-set status needs no read.
      expect(refresh?.disabled).toBe(false)
      act(() => refresh!.click())
      await settle()
      expect(apiState.reconcileRequests).toEqual([])
      const dialog = document.body.querySelector<HTMLElement>('[aria-labelledby="invoice-workspace-bulk-status-title"]')!
      expect(dialog.textContent).toContain('Fatura Durumunu Güncelle')
      expect(dialog.textContent).toContain('yeni faturanın linki gönderildiğinde eskisinin yerine geçer')
      act(() => Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent?.includes('Siparişi Güncelle'))!.click())
      await settle()
      expect(apiState.statusUpdates).toEqual([{ path: '/invoice-workspace/manual-status', status: 'PENDING', packageIds: ['n11-package-4'] }])
    } finally {
      invoiceFixtures.pop()
    }
  })

  // Review of 29 Nov 2026: a submission a job retries by itself and an unknown provider outcome no longer read
  // "Oluşturulamadı" (display only): the row menu offers exactly what it offered before, read from the raw label.
  it('shows a self-retried submission and an unknown outcome truthfully without changing the row actions', async () => {
    const base = { ...invoiceFixtures[2], invoiceId: 'invoice-x', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: null }
    const rows = [
      { ...base, id: 'inv-r', orderId: 'order-r', packageId: 'ty-package-r', orderNumber: 'TY-RATE', fiscalStatus: 'SUBMITTING', invoiceErrorCode: 'EFATURAM_RATE_LIMITED', invoiceProblem: null },
      { ...base, id: 'inv-u', orderId: 'order-u', packageId: 'ty-package-u', orderNumber: 'TY-UNKN', fiscalStatus: 'MANUAL_REVIEW', invoiceErrorCode: 'EFATURAM_CONTRACT_VIOLATION', invoiceProblem: 'result-unknown' },
      { ...base, id: 'inv-c', orderId: 'order-c', packageId: 'ty-package-c', orderNumber: 'TY-REFU', fiscalStatus: 'REJECTED', invoiceErrorCode: 'EFATURAM_REQUEST_REJECTED', invoiceProblem: 'creation-refused' },
      { ...base, id: 'inv-v', orderId: 'order-v', packageId: 'ty-package-v', orderNumber: 'TY-REVQ', fiscalStatus: 'MANUAL_REVIEW', invoiceErrorCode: 'PLATFORM_INVOICE_ALREADY_PRESENT', invoiceProblem: 'review-required' }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
      const status = (number: string) => row(number).querySelector('.invoice-reference-status strong')?.textContent
      expect(status('TY-RATE')).toBe('Fatura İşleniyor (Otomatik Yeniden Denenecek)')
      expect(status('TY-UNKN')).toBe('Fatura Sonucu Belirsiz')
      expect(status('TY-REFU')).toBe('Fatura Oluşturulamadı')
      // An issued invoice waiting for review is not "Oluşturulamadı" (display only).
      expect(status('TY-REVQ')).toBe('Fatura İnceleme Gerekiyor')
      const menu = (number: string) => {
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        const items = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).map(item => [item.textContent, item.disabled] as const)
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        return items
      }
      const refused = menu('TY-REFU')
      expect(refused.length).toBeGreaterThan(0)
      expect(menu('TY-RATE')).toEqual(refused)
      expect(menu('TY-UNKN')).toEqual(refused)
      expect(menu('TY-REVQ')).toEqual(refused)
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  // B14A-05 (audit 6 Dec 2026): an invoice E-Faturam read as a document error (29) or faulty (405) can be closed and the
  // order invoiced anew, only on the owner's confirmation; a refusal of the request itself (no provider status) cannot.
  it('offers a new invoice for an invoice the provider rejected, only after the confirmation', async () => {
    const base = { ...invoiceFixtures[2], invoiceId: 'invoice-rj', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: 'GIB2026000000405' }
    const rows = [
      { ...base, id: 'inv-rj', orderId: 'order-rj', packageId: 'ty-package-rj', orderNumber: 'TY-RJ405', fiscalStatus: 'REJECTED', invoiceErrorCode: 'REMOTE_STATUS_405' },
      { ...base, id: 'inv-rq', orderId: 'order-rq', packageId: 'ty-package-rq', orderNumber: 'TY-RQ400', fiscalStatus: 'REJECTED', invoiceErrorCode: 'EFATURAM_REQUEST_REJECTED', invoiceNumber: null }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
      const openMenu = async (number: string) => {
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        await settle()
        return Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
      }
      expect((await openMenu('TY-RQ400')).some(item => item.textContent?.includes('Sağlayıcı Reddetti, Yeni Fatura Kes'))).toBe(false)
      act(() => row('TY-RQ400').querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
      const reissue = (await openMenu('TY-RJ405')).find(item => item.textContent?.includes('Sağlayıcı Reddetti, Yeni Fatura Kes'))!
      expect(reissue.disabled).toBe(false)
      act(() => reissue.click())
      await until(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).some(item => item.textContent?.trim() === 'Kaydı Kapat, Yeni Fatura Kes'), 'the reissue confirmation')
      // Nothing is sent before the owner confirms.
      expect(apiState.replaceRequests).toEqual([])
      act(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).find(item => item.textContent?.trim() === 'Kaydı Kapat, Yeni Fatura Kes')!.click())
      await until(() => apiState.replaceRequests.length > 0, 'the reissue request')
      await settle()
      expect(apiState.replaceRequests).toEqual(['/invoice-workspace/orders/order-rj/replace-cancelled-invoice'])
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  // Owner, 23 Dec 2026: only the row whose draft waits for its old invoice offers "Eski Faturayı Kullan"; the window shows what differs, and
  // nothing is sent before the box is ticked. A refusal stays in the window with its reason.
  it('uses the old invoice only from the stopped row, after the owner saw the difference and ticked the box', async () => {
    const row0 = { ...invoiceFixtures[2], id: 'inv-keep', invoiceId: 'invoice-keep', orderId: 'order-keep', packageId: 'ty-package-keep', orderNumber: 'TY-KEEP', invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: null, invoiceErrorCode: 'INVOICE_REPLACED_DRAFT_AT_PROVIDER', fiscalStatus: 'MANUAL_REVIEW', canUseOldInvoice: true }
    invoiceFixtures.push(row0 as unknown as typeof invoiceFixtures[number])
    apiState.oldInvoice = { oldInvoiceId: 'old-1', newInvoiceId: 'invoice-keep', oldInvoiceNumber: null, oldIssuedAt: '2026-12-20T09:00:00Z', issueDateCertain: false, deliveryHold: 'ISSUE_DATE_UNVERIFIED', oldReceiver: 'Test Alıcı', oldTotal: '120,00 TL', differences: [{ label: 'Adres', old: 'İzmir', new: 'Bursa' }] }
    apiState.useOldError = 'Eski fatura E-Faturam\'dan okunamadı; hiçbir şey değişmedi.'
    const opener = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!
    const entry = () => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Eski Faturayı Kullan'))
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      act(() => opener(invoiceFixtures[2].orderNumber).click())
      expect(entry()).toBeUndefined()
      act(() => opener(invoiceFixtures[2].orderNumber).click())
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

  // B14A-05 (third review): the server never re-issues an e-Archive, so its re-issue action is shown closed with the way
  // that works, and that way ("Portalda İptal Ettim") is on every row the provider refused. "Sağlayıcıda Fatura Yok" is not
  // offered where the provider holds the invoice (refused by the provider, or found with its date unverified): the server
  // always refuses it there.
  it('shows the e-Archive re-issue closed and offers the portal cancellation on provider-refused rows', async () => {
    const base = { ...invoiceFixtures[2], invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: 'GIB2026000000406', fiscalStatus: 'REJECTED' }
    const rows = [
      { ...base, id: 'inv-ea', invoiceId: 'invoice-ea', orderId: 'order-ea', packageId: 'ty-package-ea', orderNumber: 'TY-EA405', invoiceErrorCode: 'REMOTE_STATUS_405', invoiceType: 'EARSIVFATURA' },
      { ...base, id: 'inv-ef', invoiceId: 'invoice-ef', orderId: 'order-ef', packageId: 'ty-package-ef', orderNumber: 'TY-EF405', invoiceErrorCode: 'REMOTE_STATUS_405', invoiceType: 'TEMELFATURA' },
      { ...base, id: 'inv-du', invoiceId: 'invoice-du', orderId: 'order-du', packageId: 'ty-package-du', orderNumber: 'TY-DUNV', invoiceErrorCode: 'INVOICE_ISSUE_DATE_UNVERIFIED', invoiceType: 'EARSIVFATURA', fiscalStatus: 'MANUAL_REVIEW' },
      { ...base, id: 'inv-md', invoiceId: 'invoice-md', orderId: 'order-md', packageId: 'ty-package-md', orderNumber: 'TY-MDOC', invoiceErrorCode: 'MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS', invoiceType: 'EARSIVFATURA', fiscalStatus: 'MANUAL_REVIEW' },
      { ...base, id: 'inv-old', invoiceId: 'invoice-old', orderId: 'order-old', packageId: 'ty-package-old', orderNumber: 'TY-OLD1', invoiceErrorCode: 'INVOICE_REPLACED_DRAFT_AT_PROVIDER', invoiceType: 'EARSIVFATURA', fiscalStatus: 'MANUAL_REVIEW', invoiceNumber: null },
      { ...base, id: 'inv-rq2', invoiceId: 'invoice-rq2', orderId: 'order-rq2', packageId: 'ty-package-rq2', orderNumber: 'TY-RQ401', invoiceErrorCode: 'EFATURAM_REQUEST_REJECTED', invoiceType: 'EARSIVFATURA', invoiceNumber: null }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
      const menu = async (number: string) => {
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        await settle()
        const items = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
        const found = (label: string) => items.find(item => item.textContent?.includes(label))
        const result = { reissue: found('Sağlayıcı Reddetti, Yeni Fatura Kes'), portal: found('Portalda İptal Ettim, Yeni Fatura Kes'), noRemote: found('Sağlayıcıda Fatura Yok') }
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        return result
      }
      const eArchive = await menu('TY-EA405')
      expect(eArchive.reissue?.disabled).toBe(true)
      expect(eArchive.reissue?.title).toContain('Portalda İptal Ettim')
      expect(eArchive.portal?.disabled).toBe(false)
      expect(eArchive.noRemote).toBeUndefined()
      const eInvoice = await menu('TY-EF405')
      expect(eInvoice.reissue?.disabled).toBe(false)
      expect(eInvoice.portal?.disabled).toBe(false)
      expect((await menu('TY-DUNV')).noRemote).toBeUndefined()
      // The order's earlier invoice is at E-Faturam (K2-1): "no invoice there" is no way out of it.
      expect((await menu('TY-OLD1')).noRemote).toBeUndefined()
      // (Fourth review) a valid invoice beside a manual document: the owner may cancel the surplus one on the portal.
      const manualDocument = await menu('TY-MDOC')
      expect(manualDocument.noRemote).toBeUndefined()
      expect(manualDocument.portal?.disabled).toBe(false)
      // A refusal of the request itself (no provider record): the confirmation stays, no portal cancellation.
      const refused = await menu('TY-RQ401')
      expect(refused.noRemote).toBeDefined()
      expect(refused.portal).toBeUndefined()
      // K2-5: the server says the panel cannot read E-Faturam on this connection; the dialog comes back asking for the search by
      // order number, and only that second statement carries it. Both carry the tick (K2-6).
      act(() => row('TY-RQ401').querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
      await settle()
      act(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Sağlayıcıda Fatura Yok'))!.click())
      const state = async () => {
        await settle()
        const dialog = document.body.querySelector<HTMLElement>('.invoice-confirm-modal')!
        const text = dialog.textContent
        act(() => dialog.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click())
        act(() => Array.from(dialog.querySelectorAll<HTMLButtonElement>('button')).find(item => item.textContent === 'Yeniden Gönderilebilir Yap')!.click())
        return text
      }
      expect(await state()).not.toContain('sipariş numarasıyla')
      expect(await state()).toContain('sipariş numarasıyla aradım, fatura yok.')
      await settle()
      expect(apiState.noRemoteRequests).toEqual([{ confirmed: true, searchedByOrderNumber: false }, { confirmed: true, searchedByOrderNumber: true }])
      expect(document.body.querySelector('.invoice-confirm-modal')).toBeNull()
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  // 8 Dec 2026: E-Faturam 105, the buyer rejected the commercial invoice, which E-Faturam holds. The menu offers no retry,
  // no "Sağlayıcıda Fatura Yok" and no portal cancellation (only an e-Archive is cancelled there); Manuel Fatura Ekle stays.
  it('offers no retry, no resend and no portal cancellation for an invoice the buyer rejected', async () => {
    const base = { ...invoiceFixtures[2], invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: 'GIB2026000000105', fiscalStatus: 'REJECTED', invoiceType: 'TICARIFATURA' }
    const rows = [
      { ...base, id: 'inv-br', invoiceId: 'invoice-br', orderId: 'order-br', packageId: 'ty-package-br', orderNumber: 'TY-BR105', invoiceErrorCode: 'REMOTE_STATUS_105' },
      { ...base, id: 'inv-pr', invoiceId: 'invoice-pr', orderId: 'order-pr', packageId: 'ty-package-pr', orderNumber: 'TY-PR405', invoiceErrorCode: 'REMOTE_STATUS_405', invoiceType: 'TEMELFATURA' }
    ]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      await act(async () => { await client.refetchQueries() })
      await settle()
      const row = (number: string) => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
      const menu = async (number: string) => {
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        await settle()
        const items = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
        const found = (label: string) => items.find(item => item.textContent?.includes(label))
        const result = { first: items[0], retry: found('Tekrar Dene'), portal: found('Portalda İptal Ettim'), noRemote: found('Sağlayıcıda Fatura Yok'), manual: found('Manuel Fatura Ekle'), seen: found('Pazaryerinde Gördüm') ?? found('İletildi Say') }
        act(() => row(number).querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        return result
      }
      const buyer = await menu('TY-BR105')
      expect(buyer.retry).toBeUndefined()
      expect(buyer.noRemote).toBeUndefined()
      expect(buyer.portal).toBeUndefined()
      expect(buyer.seen).toBeUndefined()
      expect(buyer.first.disabled).toBe(true)
      expect(buyer.first.title).toContain('Manuel Fatura Ekle')
      expect(buyer.manual?.disabled).toBe(false)
      // Its status says what happened: issued, rejected by the buyer.
      expect(row('TY-BR105').textContent).toContain('Alıcı Reddetti')
      expect(row('TY-BR105').textContent).not.toContain('Fatura Oluşturulamadı')

      // The way on: the manual document is uploaded and its answer handled (saved, the page read again, the window closed).
      act(() => row('TY-BR105').querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
      await settle()
      act(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Manuel Fatura Ekle'))!.click())
      await settle()
      const dialog = container.querySelector<HTMLElement>('[role="dialog"]')!
      const set = (selector: string, value: string) => act(() => {
        const input = dialog.querySelector<HTMLInputElement>(selector)!
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(input, value)
        input.dispatchEvent(new Event('input', { bubbles: true }))
      })
      set('input[type="url"]', 'https://invoices.example.com/br105.pdf')
      set('input[type="datetime-local"]', '2026-12-08T10:00')
      const pagesBefore = apiState.pageRequests.length
      act(() => button('Belgeyi Kaydet').click())
      await until(() => apiState.uploads.length > 0, 'the manual document upload')
      await settle()
      expect(apiState.uploads).toEqual([{ path: '/invoice-workspace/manual-documents', fileName: 'order-br' }])
      expect(container.textContent).toContain('Platforma iletim başlamadı; iletimi ayrı düğmeden başlatabilirsiniz.')
      expect(container.querySelector('[role="dialog"]')).toBeNull()
      expect(apiState.pageRequests.length).toBeGreaterThan(pagesBefore)
      // A provider refusal (405) keeps its ways as before.
      const provider = await menu('TY-PR405')
      expect(provider.retry?.disabled).toBe(false)
      expect(provider.portal?.disabled).toBe(false)
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  // Owner's rule: putting a manual document in place of a buyer-rejected invoice is the owner's and the administrators' call
  // (the server answers 403 to the others); an ordinary row keeps "Manuel Fatura Ekle" open for them.
  it('keeps Manuel Fatura Ekle closed for operations on a buyer-rejected row only', async () => {
    const base = { ...invoiceFixtures[2], invoiceStatus: 'FATURA_REDDEDILDI', canCreateInvoice: false, invoiceNumber: 'GIB2026000000107', fiscalStatus: 'REJECTED', invoiceType: 'TICARIFATURA' }
    const rows = [{ ...base, id: 'inv-bo', invoiceId: 'invoice-bo', orderId: 'order-bo', packageId: 'ty-package-bo', orderNumber: 'TY-BO105', invoiceErrorCode: 'REMOTE_STATUS_105' }]
    invoiceFixtures.push(...rows as unknown as typeof invoiceFixtures)
    try {
      client.setQueryData(['me'], { id: 'user-2', email: 'o@example.invalid', displayName: 'O', role: 'OPERATIONS', state: 'ACTIVE', tenantId: 'tenant-1' })
      await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=DUE_SOON']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
      await act(async () => { await client.refetchQueries() })
      await settle()
      const manualOf = async (number: string) => {
        const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(number))!
        act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        await settle()
        const manual = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Manuel Fatura Ekle'))!
        act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        return manual
      }
      const buyer = await manualOf('TY-BO105')
      expect(buyer.disabled).toBe(true)
      expect(buyer.title).toContain('yalnız sahip ve yöneticiler içindir')
      expect((await manualOf('SH-1001')).disabled).toBe(false)
    } finally {
      invoiceFixtures.splice(-rows.length, rows.length)
    }
  })

  it('locks the invoice status refresh when the row offers no marketplace check', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1001'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    const refresh = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
      .find(item => item.textContent?.includes('Fatura Durumu Güncelle'))
    expect(refresh?.disabled).toBe(true)
  })

  // Owner, 1 Dec 2026: "Gizlenenleri kaldır." A Shopify row offers no hiding (and no order status update).
  it('offers no hiding on a Shopify order and no status update', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1001'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    await settle()
    const items = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    expect(items.some(item => item.textContent?.includes('Sipariş Durumunu Güncelle'))).toBe(false)
    expect(items.some(item => /Gizle/u.test(item.textContent ?? ''))).toBe(false)
    expect(apiState.hiddenRequests).toEqual([])
  })

  // Owner, 1 Dec 2026 evening: a returned order without an invoice ("Kısmi İptal") can be moved to İadeler by hand.
  it('moves a returned order without an invoice to İadeler from its row menu', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('TY-1003'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    await settle()
    const invalidated = vi.spyOn(client, 'invalidateQueries')
    act(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('İadeler’e Taşı'))!.click())
    await settle()
    expect(apiState.returnMoves).toEqual([{ path: '/invoice-workspace/return-moves', orderIds: ['order-3'] }])
    expect(invalidated.mock.calls.some(([filters]) => JSON.stringify(filters?.queryKey) === '["invoice-workspace-summary"]')).toBe(true)
  })

  it('locks only the row whose manual invoice is being queued, not the other rows’ menus', async () => {
    let release: () => void = () => undefined
    apiState.holdDelivery = new Promise<void>(resolve => { release = resolve })
    const openMenu = async (orderNumber: string) => {
      const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(orderNumber))!
      act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
      await settle()
      return Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]'))
    }
    const first = await openMenu('SH-1002')
    // The delivery stays unanswered until release(): wait for it to be sent, then for everything else.
    held = { mutations: [{ status: 'pending' }] }
    act(() => first.find(item => item.textContent?.includes('Manuel Faturayı Pazaryerine Gönder'))!.click())
    await until(() => apiState.deliveryKeys.length > 0, 'the held delivery request')
    await settle()
    expect(apiState.deliveryKeys).toHaveLength(1)
    const send = (await openMenu('SH-1001')).filter(item => /Pazaryerine Gönder|Kuyruğa Alınıyor/u.test(item.textContent ?? ''))
    expect(send.map(item => item.textContent)).toEqual(['Manuel Faturayı Pazaryerine Gönder'])
    expect(send[0].title).not.toBe('Fatura iletimi zaten sırada.')
    held = {}
    await act(async () => { release() })
    await settle()
  })

  it('keeps Tekrar Gönder shut on its row while the resend it confirmed is on its way', async () => {
    const original = { ...invoiceFixtures[2] }
    Object.assign(invoiceFixtures[2], { invoiceId: 'invoice-3', invoiceStatus: 'FATURA_PLATFORMA_AKTARILMADI', deliveryRetry: { state: 'MANUAL_ONLY', nextAttemptAt: null } })
    try {
      await act(async () => { await client.invalidateQueries() })
      await settle()
      let release: () => void = () => undefined
      apiState.holdDelivery = new Promise<void>(resolve => { release = resolve })
      const resendItem = async () => {
        const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes('TY-1003'))!
        act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
        await settle()
        return Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Tekrar Gönder'))!
      }
      // One wait at a time: the menu opened inside a running act() overlapped the next settle (React warns of overlapping
      // act calls) and left the later tests' pages empty under load.
      const first = await resendItem()
      act(() => first.click())
      await until(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).some(item => item.textContent?.trim() === 'Tekrar Gönder'), 'the resend confirmation')
      // The resend stays unanswered until release(): wait for it to be sent, then for everything else.
      held = { mutations: [{ status: 'pending' }] }
      act(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="dialog"] button')).find(item => item.textContent?.trim() === 'Tekrar Gönder')!.click())
      await until(() => apiState.retryRequests.length > 0, 'the held resend request')
      await settle()
      expect(apiState.retryRequests).toHaveLength(1)
      expect((await resendItem()).disabled).toBe(true)
      held = {}
      await act(async () => { release() })
      await settle()
    } finally {
      Object.keys(invoiceFixtures[2]).forEach(key => { if (!(key in original)) delete (invoiceFixtures[2] as Record<string, unknown>)[key] })
      Object.assign(invoiceFixtures[2], original)
    }
  })

  it('opens manual invoice upload from the row actions menu without sending it', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1001'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    await settle()
    act(() => Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Manuel Fatura Ekle'))!.click())
    await settle()
    expect(container.querySelector('[role="dialog"]')?.textContent).toContain('Siparişe Manuel Fatura Belgesi Ekle')
    expect(apiState.orderSyncRequests).toEqual([])
    act(() => button('Vazgeç').click())
  })

  it('offers marketplace delivery when a manual invoice document already exists', async () => {
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1002'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    await settle()
    const send = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Manuel Faturayı Pazaryerine Gönder'))
    expect(send).not.toBeUndefined()
    act(() => send!.click())
    await settle()
    expect(container.textContent).toContain('1 paket için taze durum kontrolü ve manuel fatura iletimi başladı; henüz iletilmedi')
  })

  it('keeps sending a manual invoice to the marketplace closed for operations, with the reason', async () => {
    client.setQueryData(['me'], { id: 'user-2', email: 'o@example.invalid', displayName: 'O', role: 'OPERATIONS', state: 'ACTIVE', tenantId: 'tenant-1' })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=DUE_SOON']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
    await settle()
    const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
      .find(item => item.textContent?.includes('SH-1002'))!
    act(() => row.querySelector<HTMLButtonElement>('.invoice-reference-actions-trigger')!.click())
    await settle()
    const send = Array.from(document.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(item => item.textContent?.includes('Manuel Faturayı Pazaryerine Gönder'))!
    expect(send.disabled).toBe(true)
    expect(send.title).toContain('yalnız sahip ve yöneticiler içindir')
  })

  it('copies the raw invoice order number using the copy control', async () => {
    const originalClipboard = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
    const writeText = vi.fn().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText } })
    try {
      const row = Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row'))
        .find(item => item.textContent?.includes('TY-1003'))!
      const copy = row.querySelector<HTMLButtonElement>('.invoice-reference-order .order-number-copy')!
      expect(copy.getAttribute('aria-label')).toBe('Sipariş numarası TY-1003 kopyala')
      act(() => copy.click())
      await settle()
      expect(writeText).toHaveBeenCalledWith('TY-1003')
      expect(copy.getAttribute('aria-label')).toBe('Sipariş numarası TY-1003 kopyalandı')
    } finally {
      if (originalClipboard) Object.defineProperty(navigator, 'clipboard', originalClipboard)
      else Reflect.deleteProperty(navigator, 'clipboard')
    }
  })

  it('renders selection controls for every platform order and selects the whole page', async () => {
    expect(apiState.pageRequests[0]).toContain('/invoice-workspace/page?')
    expect(apiState.pageRequests[0]).toContain('tab=DUE_SOON')
    expect(container.querySelector('[aria-label="Shopify #SH-1001 siparişini seç"]')).not.toBeNull()
    expect(container.querySelector('[aria-label="Shopify #SH-1002 siparişini seç"]')).not.toBeNull()
    expect(container.querySelector('[aria-label="Trendyol #TY-1003 siparişini seç"]')).not.toBeNull()
    expect(container.querySelector('.invoice-reference-buyer > strong')?.textContent).toBe('DSM IGA')

    const selectAll = container.querySelector<HTMLInputElement>('[aria-label="Bu sayfadaki tüm siparişleri seç"]')!
    act(() => selectAll.click())
    await settle()
    for (const item of invoiceFixtures) {
      expect(container.querySelector<HTMLInputElement>(`[aria-label$="#${item.orderNumber} siparişini seç"]`)?.checked).toBe(true)
    }
    expect(container.querySelector('.invoice-reference-bulk-toolbar')?.textContent).toContain('3 sipariş seçildi')
    expect(Array.from(document.body.querySelectorAll('button')).some(item => item.textContent?.includes('Siparişleri Gizle'))).toBe(false)
  })

  it('moves to the next page while that page loads instead of falling back to the shown one', async () => {
    apiState.totalPages = 3
    await act(async () => { await client.invalidateQueries({ queryKey: ['invoice-workspace-page'] }) })
    await settle()
    apiState.pageDelayMs = 60
    act(() => container.querySelector<HTMLButtonElement>('button[aria-label="Sonraki"]')!.click())
    // The pager turns to 2 once that page's rows are in (a render after the read ends), then nothing else is read.
    await until(() => container.querySelector('.rr-pager [aria-current="page"]')?.textContent?.includes('2'), 'the pager on page 2')
    await settle()

    expect(pageOf(apiState.pageRequests.at(-1)!)).toBe(2)
    expect(apiState.pageRequests.filter(path => pageOf(path) === 1).length).toBe(2)
    expect(container.querySelector('.rr-pager [aria-current="page"]')?.textContent).toContain('2')
  })

  it('goes back to the first page when the tab changes', async () => {
    apiState.totalPages = 3
    await act(async () => { await client.invalidateQueries({ queryKey: ['invoice-workspace-page'] }) })
    await settle()
    act(() => container.querySelector<HTMLButtonElement>('button[aria-label="Sonraki"]')!.click())
    await settle()
    expect(pageOf(apiState.pageRequests.at(-1)!)).toBe(2)
    apiState.pageDelayMs = 60
    act(() => button('Tümü').click())
    await until(() => apiState.pageRequests.some(path => path.includes('tab=ALL')), 'the Tümü tab request')
    await settle()

    expect(apiState.pageRequests.at(-1)).toContain('tab=ALL')
    expect(pageOf(apiState.pageRequests.at(-1)!)).toBe(1)
  })

  it('shows the all invoices tab and requests unhidden invoice records', async () => {
    expect(button('Tümü').textContent).toContain('3')
    act(() => button('Tümü').click())
    await settle()
    expect(apiState.pageRequests.at(-1)).toContain('tab=ALL')
  })

  it('asks for the search once on Filtrele, not on every key (W-F10, filter card like Siparişler)', async () => {
    const input = container.querySelector<HTMLInputElement>('input[aria-label="Fatura Ara"]')!
    const before = apiState.pageRequests.length
    for (const value of ['D', 'DS', 'DSM']) {
      act(() => {
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set?.call(input, value)
        input.dispatchEvent(new Event('input', { bubbles: true }))
      })
    }
    // The one fixed wait left: it proves a search typed-ahead read does NOT come, so there is nothing to wait for; it
    // gives a debounced read (if one came back) longer than any debounce the list uses.
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 300)) })
    await settle()
    expect(apiState.pageRequests.slice(before).some(path => path.includes('search='))).toBe(false)
    const apply = [...container.querySelectorAll<HTMLButtonElement>('.invoice-filter-scope .rr-fbtns button')].find(button => button.textContent === 'Filtrele')!
    act(() => apply.click())
    await settle()
    const searched = apiState.pageRequests.slice(before).filter(path => path.includes('search='))
    expect(searched).toHaveLength(1)
    expect(searched[0]).toContain('search=DSM')
  })

  // W6 (scan 2026-11-15), owner 15 Nov 2026: like Siparişler, every list change clears the selection, a sort change on
  // page 1 too; owner 16 Nov 2026: a page change keeps it on all four lists.
  it('clears the selection on a sort or a tab change, keeps it across pages, and a bulk action hits every row it names', async () => {
    const selected = () => container.querySelector('.invoice-reference-bulk-toolbar')?.textContent ?? ''
    const pick = (orderNumber: string) => act(() => container.querySelector<HTMLInputElement>(`[aria-label$="#${orderNumber} siparişini seç"]`)!.click())
    apiState.totalPages = 3
    await act(async () => { await client.invalidateQueries({ queryKey: ['invoice-workspace-page'] }) })
    await settle()
    pick('SH-1001')
    await settle()
    expect(selected()).toContain('1 sipariş seçildi')

    act(() => container.querySelector<HTMLButtonElement>('button[aria-label^="Sıralama:"]')!.click())
    act(() => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'En Eski Siparişler')!.click())
    act(() => [...container.querySelectorAll<HTMLButtonElement>('.invoice-filter-scope .rr-fbtns button')].find(item => item.textContent === 'Filtrele')!.click())
    await settle()
    expect(apiState.pageRequests.at(-1)).toContain('sort=ORDER_ASC')
    expect(Array.from(container.querySelectorAll<HTMLInputElement>('.invoice-reference-select')).some(input => input.checked)).toBe(false)

    pick('SH-1001')
    await settle()
    expect(selected()).toContain('1 sipariş seçildi')

    // The bulk action names the selected row on the page, and only that one.
    act(() => button('Fatura Durumunu Güncelle').click())
    await settle()
    const status = container.querySelector<HTMLButtonElement>('button[aria-label^="Yeni fatura durumu"]')!
    act(() => status.click())
    act(() => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'Faturası Yüklendi')!.click())
    act(() => button('1 Siparişi Güncelle').click())
    await settle()
    expect(apiState.statusUpdates).toEqual([{ path: '/invoice-workspace/manual-status', status: 'UPLOADED', packageIds: ['shopify-package-1'] }])

    // Owner, 16 Nov 2026 ("Hepsi korusun"): a page change keeps the pick; the package left on page 1 still counts and is
    // in the bulk action with the one picked on page 2.
    pick('SH-1002')
    await settle()
    expect(selected()).toContain('1 sipariş seçildi')
    act(() => container.querySelector<HTMLButtonElement>('button[aria-label="Sonraki"]')!.click())
    await settle()
    expect(pageOf(apiState.pageRequests.at(-1)!)).toBe(2)
    expect(Array.from(container.querySelectorAll<HTMLInputElement>('.invoice-reference-select')).some(input => input.checked)).toBe(false)
    expect(selected()).toContain('1 sipariş seçildi')

    pick('SH-1001-2')
    await settle()
    expect(selected()).toContain('2 sipariş seçildi')
    act(() => button('Fatura Durumunu Güncelle').click())
    await settle()
    act(() => container.querySelector<HTMLButtonElement>('button[aria-label^="Yeni fatura durumu"]')!.click())
    act(() => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'Faturası Yüklendi')!.click())
    act(() => button('2 Siparişi Güncelle').click())
    await settle()
    expect(apiState.statusUpdates.at(-1)?.packageIds.toSorted()).toEqual(['shopify-package-1-p2', 'shopify-package-2'])

    // A tab change clears the selection.
    pick('SH-1001-2')
    await settle()
    expect(selected()).toContain('1 sipariş seçildi')
    act(() => button('Tümü').click())
    await settle()
    expect(Array.from(container.querySelectorAll<HTMLInputElement>('.invoice-reference-select')).some(input => input.checked)).toBe(false)
  })

  it('changes only Shopify invoice statuses when mixed platforms are selected', async () => {
    const selectAll = container.querySelector<HTMLInputElement>('[aria-label="Bu sayfadaki tüm siparişleri seç"]')!
    act(() => selectAll.click())
    await settle()
    act(() => button('Fatura Durumunu Güncelle').click())
    await settle()
    const hint = container.querySelector<HTMLButtonElement>('[role="dialog"] h2 button.title-hint')!
    expect(document.getElementById(hint.getAttribute('aria-describedby')!)?.textContent).toContain('fatura dosyası yüklenmez')
    const platformCells = Array.from(container.querySelectorAll<HTMLElement>('.invoice-bulk-status-orders .invoice-bulk-status-platform'))
    expect(platformCells.length).toBeGreaterThan(0)
    for (const cell of platformCells) {
      expect(cell.textContent).toBe('')
      const mark = cell.querySelector<HTMLElement>('.platform-square-mark.platform-logo-shopify')
      expect(mark?.getAttribute('role')).toBe('img')
      expect(mark?.getAttribute('aria-label')).toBeTruthy()
      expect(mark?.querySelector('img')?.getAttribute('src')).toBe('/platforms/shopify.webp')
    }
    const status = container.querySelector<HTMLButtonElement>('button[aria-label^="Yeni fatura durumu"]')!
    act(() => status.click())
    act(() => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'Faturası Yüklendi')!.click())
    act(() => button('2 Siparişi Güncelle').click())
    await settle()

    expect(apiState.statusUpdates).toEqual([{ path: '/invoice-workspace/manual-status', status: 'UPLOADED', packageIds: ['shopify-package-1', 'shopify-package-2'] }])
    expect(apiState.uploads).toEqual([])
    expect(container.querySelector('[role="dialog"]')).toBeNull()
    expect(container.textContent).toContain('2 sipariş “Faturası yüklendi” olarak işaretlendi')
  })
})

describe('InvoicesPage on a phone (375 px)', () => {
  function phoneViewport() {
    return vi.spyOn(window, 'matchMedia').mockImplementation(query => ({ matches: query.includes('760px'), media: query, onchange: null, addListener: () => undefined, removeListener: () => undefined, addEventListener: () => undefined, removeEventListener: () => undefined, dispatchEvent: () => false }))
  }
  function row(orderNumber: string) {
    return Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(orderNumber))!
  }

  it('starts bulk selection from a card round dot and picks cards with a tap', async () => {
    const media = phoneViewport()
    try {
      act(() => { row('SH-1001').querySelector<HTMLInputElement>('.invoice-reference-select')!.click() })

      expect(container.querySelector('.invoice-reference-bulk-toolbar')?.textContent).toContain('1 sipariş seçildi')
      expect(row('SH-1001').classList.contains('is-selected')).toBe(true)
      expect(container.querySelector('.invoice-detail-modal')).toBeNull()

      act(() => { row('TY-1003').querySelector<HTMLElement>('.invoice-reference-buyer')!.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
      expect(container.querySelector('.invoice-reference-bulk-toolbar')?.textContent).toContain('2 sipariş seçildi')
      expect(container.querySelector('.invoice-reference-bulk-toolbar')?.textContent).toContain('2 sipariş seçildi')

      act(() => { row('TY-1003').querySelector<HTMLElement>('.invoice-reference-buyer')!.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
      expect(container.querySelector('.invoice-reference-bulk-toolbar')?.textContent).toContain('1 sipariş seçildi')

      act(() => button('Seçimi Temizle').click())
      expect(container.querySelector('.invoice-reference-bulk-toolbar:not(.is-leaving)')).toBeNull()
      expect(container.querySelectorAll('.invoice-reference-row.is-selected')).toHaveLength(0)
    } finally {
      media.mockRestore()
    }
  })

  it('on a phone offers Sayfadakileri Seç in the task bar, with the desktop header handler, until the whole page is picked', async () => {
    const media = phoneViewport()
    try {
      act(() => root.unmount())
      root = createRoot(container)
      await act(async () => { root.render(<QueryClientProvider client={client}><PhoneDock><MemoryRouter initialEntries={['/invoices?tab=DUE_SOON']}><InvoicesPage /></MemoryRouter></PhoneDock></QueryClientProvider>) })
      await settle()
      await settle()
      const total = container.querySelectorAll('.invoice-reference-row').length
      expect(taskBarButtons(container).some(label => label.includes('Sayfadakileri Seç'))).toBe(false)
      act(() => { row('SH-1001').querySelector<HTMLInputElement>('.invoice-reference-select')!.click() })
      expect(taskBarButtons(container)).toContain(`Sayfadakileri Seç (${total})`)
      act(() => Array.from(container.querySelectorAll<HTMLButtonElement>('.rv-taskbar-actions button')).find(item => item.textContent?.includes('Sayfadakileri Seç'))!.click())
      expect(container.querySelectorAll('.invoice-reference-row.is-selected')).toHaveLength(total)
      expect(taskBarButtons(container).some(label => label.includes('Sayfadakileri Seç'))).toBe(false)
    } finally {
      media.mockRestore()
    }
  })

  it('does not open the detail on a short tap outside selection mode (Detayları Aç opens it)', async () => {
    const media = phoneViewport()
    try {
      act(() => { row('TY-1003').querySelector<HTMLElement>('.invoice-reference-buyer')!.dispatchEvent(new MouseEvent('click', { bubbles: true })) })
      await settle()
      expect(container.querySelector('.invoice-detail-modal')).toBeNull()
      expect(container.querySelector('.invoice-reference-bulk-toolbar:not(.is-leaving)')).toBeNull()
    } finally {
      media.mockRestore()
    }
  })
})

describe('InvoicesPage detail window', () => {
  it('turns "Platforma İlet" off once the delivery is queued and sends one fresh key per attempt', async () => {
    act(() => row('SH-1002').querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
    await settle()
    const deliver = () => Array.from(container.querySelectorAll<HTMLButtonElement>('.invoice-detail-document-actions button')).find(item => /Platforma İle/.test(item.textContent ?? ''))!
    expect(deliver().textContent).toBe('Platforma İlet')

    act(() => deliver().click())
    await settle()

    // One request, keyed for this attempt alone: a retry after a failed delivery gets a new key, never the same one.
    expect(apiState.deliveryKeys).toHaveLength(1)
    expect(apiState.deliveryKeys[0]).toMatch(/^manual-invoice-delivery:manual-doc-2:[0-9a-f-]{36}$/)
    expect(deliver().textContent).toBe('Platforma İletim Sırada')
    expect(deliver().disabled).toBe(true)
  })

  it('follows the latest page data instead of the row copied when it opened', async () => {
    const fixture = invoiceFixtures[1] as Record<string, unknown>
    const before = fixture.manualInvoiceDeliveryStatus
    try {
      act(() => row('SH-1002').querySelector<HTMLButtonElement>('.invoice-reference-details-trigger')!.click())
      await settle()
      expect(container.querySelector('.invoice-detail-document-actions')?.textContent).toContain('Platforma İlet')

      fixture.manualInvoiceDeliveryStatus = 'CONFIRMED'
      await act(async () => { await client.invalidateQueries({ queryKey: ['invoice-workspace-page'] }) })
      await settle()

      expect(container.querySelector('.invoice-detail-modal')?.textContent).toContain('Pazaryerinde Doğrulandı')
      expect(container.querySelector('.invoice-detail-document-actions')?.textContent).not.toContain('Platforma İlet')
    } finally {
      fixture.manualInvoiceDeliveryStatus = before
    }
  })

  function row(orderNumber: string) {
    return Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-row')).find(item => item.textContent?.includes(orderNumber))!
  }
})
