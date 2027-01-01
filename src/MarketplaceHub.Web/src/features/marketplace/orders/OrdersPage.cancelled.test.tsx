import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, render, settleWhileBusy } from '../../../test/render'

const server = vi.hoisted(() => ({ statuses: {} as Record<string, string>, pages: null as Record<number, string[]> | null, requested: [] as string[] }))
const order = (id: string) => ({
  id, orderNumber: `TY-${id}`, derivedStatus: server.statuses[id] ?? 'NEW', currency: 'TRY', grossAmount: 100, discountAmount: 0, netAmount: 100, orderedAt: '2026-11-14T10:00:00Z', lineCount: 1,
  packageCount: 1, version: 1, connectionId: 'c1', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', customerName: 'Örnek Alıcı', customerTaxOrIdentityNumber: null, orderType: 'STANDARD',
  isMicroExport: false, shipmentAddress: null, shipmentDueAt: null, isDeadlineCritical: false, invoiceStatus: 'NONE', invoiceId: null, hasInvoiceDocumentLink: false, cargoProviderName: 'Yurtiçi',
  cargoTrackingNumber: `TRK-${id}`, primaryImageUrl: null, productQuantity: 1, lines: null, packages: null
})
vi.mock('../../../shared/api', async importOriginal => {
  const answer = async (path: string) => {
    server.requested.push(path)
    if (path.startsWith('/orders?')) {
      const page = Number(new URLSearchParams(path.split('?')[1]).get('page') ?? 1)
      const ids = server.pages ? server.pages[page] ?? [] : ['1', '2']
      return { items: ids.map(order), nextCursor: null, hasMore: false, totalCount: server.pages ? (Object.keys(server.pages).length - 1) * 50 + server.pages[Object.keys(server.pages).length].length : 2 }
    }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    return {}
  }
  return { ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { OrdersPage } from './OrdersPage'

afterEach(() => { cleanup(); server.statuses = {}; server.pages = null; server.requested = [] })

async function open(address: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}><OrdersPage /></MemoryRouter></QueryClientProvider>)
  const settle = () => settleWhileBusy(client, 8, 10)
  const refresh = async () => { await act(async () => { await client.invalidateQueries({ queryKey: ['orders'] }) }); await settle() }
  await settle()
  return { host, refresh, bar: () => host.querySelector('.rr-bulk')?.textContent ?? '', labels: () => host.querySelector('button[aria-label^="Etiketleri Yazdır"]')?.getAttribute('aria-label') }
}

describe('an order cancelled after it was picked', () => {
  it('leaves the bulk bar and the label print; a partly cancelled one stays', async () => {
    const page = await open('/orders')
    for (const id of ['1', '2']) act(() => page.host.querySelector<HTMLInputElement>(`input[aria-label="Sipariş TY-${id} seç"]`)!.click())
    expect(page.bar()).toContain('2 sipariş seçildi')
    server.statuses = { 1: 'CANCELLED', 2: 'PARTIALLY_CANCELLED' }
    await page.refresh()
    expect(page.bar()).toContain('1 sipariş seçildi')
    expect(page.labels()).toBe('Etiketleri Yazdır (1)')
  })
})

describe('the last page of Siparişler', () => {
  it('goes to the page that is the last one now when its orders are gone', async () => {
    server.pages = { 1: ['1'], 2: ['2'], 3: ['3'] }
    const page = await open('/orders?page=3')
    expect(page.host.textContent).toContain('TY-3')
    server.pages = { 1: ['1'], 2: ['2'] }
    server.requested = []
    await page.refresh()
    expect(page.host.textContent).toContain('TY-2')
    // Page 3 once (found empty), page 2 after it: no loop.
    expect(server.requested.filter(path => path.startsWith('/orders?')).map(path => new URLSearchParams(path.split('?')[1]).get('page'))).toEqual(['3', '2'])
  })
})
