import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Owner, 18 Nov 2026: the Yeniden Gönderimler row of an exchange shows the exchange package Trendyol named (package,
// carrier, tracking, its tracking link) and the first package as "İlk Paket"; no invoice actions or label print for it.
// An exchange only the owner marked shows that Trendyol named no package.
const order = (
  id: string,
  orderNumber: string,
  exchangeResend: unknown
) => (
  {
    id,
    orderNumber,
    derivedStatus: 'DELIVERED',
    currency: 'TRY',
    grossAmount: 100,
    discountAmount: 0,
    netAmount: 100,
    orderedAt: '2026-11-09T10:00:00Z',
    lineCount: 1,
    packageCount: 1,
    version: 1,
    connectionId: 'c1',
    platformCode: 'TRENDYOL',
    platformDisplayName: 'Trendyol',
    customerName: 'Ayşe Yılmaz',
    customerTaxOrIdentityNumber: null,
    orderType: 'STANDARD',
    isMicroExport: false,
    shipmentAddress: null,
    shipmentDueAt: null,
    isDeadlineCritical: false,
    invoiceStatus: 'NONE',
    invoiceId: null,
    hasInvoiceDocumentLink: false,
    cargoProviderName: 'PTT Kargo',
    cargoTrackingNumber: 'OLD-TRK',
    primaryImageUrl: null,
    productQuantity: 1,
    lines: null,
  packages: [{ id: `p-${id}`, orderId: id, orderNumber, externalPackageId: '2000000000', status: 'DELIVERED', rawStatus: 'Delivered', cargoTrackingNumber: 'OLD-TRK', cargoProviderName: 'PTT Kargo' }], exchangeResend })

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string) => {
    if (path.startsWith('/orders?')) return { items: [
      order('o1', '1000000001', { packageId: '2000000001', cargoProviderName: 'Trendyol Express Marketplace', cargoTrackingNumber: 'NEW-TRK', cargoTrackingLink: 'https://tracking.example.test/new', shipped: true }),
      order('o2', '1000000002', { packageId: null, cargoProviderName: null, cargoTrackingNumber: null, cargoTrackingLink: null, shipped: false }),
      order('o3', '1000000003', { packageId: '2000000002', cargoProviderName: 'Trendyol Express Marketplace', cargoTrackingNumber: 'WAIT-TRK', cargoTrackingLink: null, shipped: false, claimId: 'cl3', claimVersion: 4, shippedSource: null }),
      order('o4', '1000000004', { packageId: '2000000003', cargoProviderName: 'Trendyol Express Marketplace', cargoTrackingNumber: 'HAND-TRK', cargoTrackingLink: null, shipped: true, claimId: 'cl4', claimVersion: 7, shippedSource: 'MANUAL' })
    ], nextCursor: null, hasMore: false, totalCount: 4, supportedFilters: ['labelPrinted'] }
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

describe('OrdersPage exchange package', () => {
  it('shows the exchange package with the first package beside it, and a note when Trendyol named none', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders?status=RESENT']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
    await until(() => container.textContent?.includes('1000000002'), 'the expected content')
    const rows = [...container.querySelectorAll<HTMLTableRowElement>('tbody tr')]
    const exchange = rows.find(row => row.textContent?.includes('1000000001'))!
    const marked = rows.find(row => row.textContent?.includes('1000000002'))!
    const orderCell = exchange.querySelector('.rr-ordercell')!.textContent!
    expect(orderCell).toContain('2000000001')
    expect(orderCell).toContain('İlk Paket:')
    expect(orderCell).toContain('2000000000')
    const cargo = exchange.querySelector('[data-l="Kargo"]')!
    expect(cargo.textContent).toContain('NEW-TRK')
    expect(cargo.querySelector('a[href="https://tracking.example.test/new"]')).not.toBeNull()
    expect(cargo.textContent).toContain('İlk Paket:')
    expect(exchange.querySelector('[data-l="Fatura"] .rr-inv-trigger')).toBeNull()
    expect(exchange.querySelector('[data-l="Fatura"]')!.textContent).toContain('İlk paketin faturası')
    expect(marked.querySelector('.rr-ordercell')!.textContent).toContain('Değişim paketi bilgisi Trendyol\'dan gelmedi')
    expect(marked.querySelector('[data-l="Fatura"] .rr-inv-trigger')).not.toBeNull()
  })
})

// Owner, 23 Nov 2026: Trendyol names the exchange package's tracking number but no link, so the row says it waits for the
// carrier and İşlemler offers "Kargoya Verildi Olarak İşaretle" (panel only); a marked one reads "Kargoya Verildi (Elle)"
// and offers "İşareti Kaldır".
describe('OrdersPage exchange package shipped mark', () => {
  it('marks a waiting exchange package handed to the carrier and offers to remove a hand mark', async () => {
    const { hubApi } = await import('../../../shared/api')
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders?status=RESENT']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
    await until(() => container.textContent?.includes('1000000004'), 'the expected content')
    const rows = [...container.querySelectorAll<HTMLTableRowElement>('tbody tr')]
    const waiting = rows.find(row => row.textContent?.includes('1000000003'))!
    const handMarked = rows.find(row => row.textContent?.includes('1000000004'))!
    expect(waiting.querySelector('.rr-ordercell')!.textContent).toContain('Değişim: Kargoya Verilmesi Bekleniyor')
    expect(handMarked.querySelector('.rr-ordercell')!.textContent).toContain('Değişim: Kargoya Verildi (Elle)')

    const menuItems = async (row: HTMLTableRowElement) => {
      await act(async () => { row.querySelector<HTMLButtonElement>('[data-l="İşlemler"] .rr-trigger')!.click() })
      return [...document.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')]
    }
    const removeOffer = (await menuItems(handMarked)).find(item => item.textContent === 'İşareti Kaldır')
    expect(removeOffer).toBeDefined()
    await act(async () => { document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    await act(async () => { handMarked.querySelector<HTMLButtonElement>('[data-l="İşlemler"] .rr-trigger')!.click() })

    const mark = (await menuItems(waiting)).find(item => item.textContent === 'Kargoya Verildi Olarak İşaretle')!
    expect(mark).toBeDefined()
    await act(async () => { mark.click() })
    const confirm = [...document.querySelectorAll<HTMLButtonElement>('.rr-primary')].find(button => button.textContent === 'Kargoya Verildi Olarak İşaretle')!
    await act(async () => { confirm.click() })
    const call = vi.mocked(hubApi).mock.calls.find(([path]) => path === '/returns/cl3/replacement-shipped')
    expect(call).toBeDefined()
    const init = call![1] as RequestInit & { headers: Record<string, string> }
    expect(init.method).toBe('POST')
    expect(init.headers['If-Match']).toBe('"v4"')
    expect(JSON.parse(init.body as string)).toEqual({ marked: true })
  })
})

// The batch printed the FIRST package's label for an exchange row, a parcel delivered long ago (scan 1 Jan 2027); the single print was
// already closed for it.
describe('OrdersPage exchange package labels', () => {
  it('leaves exchange packages out of the bulk label print and says how many', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders?status=RESENT']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
    await until(() => container.textContent?.includes('1000000004'), 'the expected content')
    for (const box of container.querySelectorAll<HTMLInputElement>('tbody input[type="checkbox"]')) await act(async () => { box.click() })
    const print = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.getAttribute('aria-label')?.startsWith('Etiketleri Yazdır'))!
    expect(print.getAttribute('aria-label')).toBe('Etiketleri Yazdır (1)')
    expect(print.title).toContain('3 değişim gönderisi atlanır')
  })
})
