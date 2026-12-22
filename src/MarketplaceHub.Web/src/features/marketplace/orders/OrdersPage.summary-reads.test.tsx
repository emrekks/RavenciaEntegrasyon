import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// One action reads the order summary once: the refresh of every order query (queryKeys.orders()) covers it, and neither the
// notice nor the window waits for a second read (review B17, 22 Dec 2026).
const order = (index: number) => (
  {
    id: `o${index}`,
    orderNumber: `TY-${index}`,
    derivedStatus: 'NEW',
    currency: 'TRY',
    grossAmount: 100,
    discountAmount: 0,
    netAmount: 100,
    orderedAt: '2026-11-14T10:00:00Z',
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
    cargoProviderName: 'Yurtiçi',
    cargoTrackingNumber: `TRK-${index}`,
    primaryImageUrl: null,
    productQuantity: 1,
    lines: null,
    packages: [{ id: `p${index}`, orderId: `o${index}`, externalPackageId: `PK${index}`, status: 'NEW', statusOccurredAt: '2026-11-14T10:00:00Z', cargoProviderName: 'Yurtiçi', cargoTrackingNumber: `TRK-${index}` }]
  }
)
const gate = vi.hoisted(() => ({ on: false, held: [] as Array<() => void> }))
const requested: Array<{ path: string; init?: RequestInit }> = []

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  // A new answer object on every call with the same content, as a poll brings it.
  const answer = async (path: string, init?: RequestInit) => {
    requested.push({ path, init })
    if (path.startsWith('/orders?')) return { items: Array.from({ length: 3 }, (_, index) => order(index + 1)), nextCursor: null, hasMore: false, totalCount: 3 }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/orders/summary') && gate.on) await new Promise<void>(resolve => gate.held.push(resolve))
    if (path.startsWith('/orders/summary')) return { new: 50, processing: 0, tabCounts: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    if (path === '/orders/shopify-csv-import') return { fileRows: 1, fileOrders: 1, matchedOrders: 1, updatedOrders: 1, updatedLines: 1, unmatchedOrders: 0, ambiguousOrders: 0, unmatchedLines: 0, unmatchedOrderNumbers: [], issues: [] }
    if (path.startsWith('/connections')) return { items: [{ id: 'c1', platformCode: 'TRENDYOL', status: 'ACTIVE', invoiceCreationEnabled: true }, { id: 'c2', platformCode: 'SHOPIFY', status: 'ACTIVE', displayName: 'Shop', externalStoreId: 's', invoiceCreationEnabled: true }], nextCursor: null, hasMore: false }
    if (/^\/orders\/o\d+\/instant-process$/.test(path)) return { id: 'p3', orderId: 'o3', status: 'PROCESSING', statusOccurredAt: '2026-11-14T11:00:00Z' }
    return null
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async (path: string) => ({ items: String(path).startsWith('/connections') ? [{ id: 'c2', platformCode: 'SHOPIFY', status: 'ACTIVE', displayName: 'Shop', externalStoreId: 's' }] : [], nextCursor: null, hasMore: false })) }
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

async function settle(rounds = 12) { await settleWhileBusy(client, rounds, 20) }
async function openPage() {
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/orders']}><OrdersPage /></MemoryRouter></QueryClientProvider>) })
  await settle()
  expect(container.querySelectorAll('tbody tr input[aria-label$=" seç"]')).toHaveLength(3)
}
const row = (number: number) => container.querySelector<HTMLInputElement>(`input[aria-label="Sipariş TY-${number} seç"]`)!.closest('tr')!
const menuItem = (label: string) => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')).find(button => button.textContent === label)!
const summaries = () => requested.filter(call => call.path.startsWith('/orders/summary')).length
const turn = async (times = 6) => { for (let i = 0; i < times; i++) await act(async () => { await new Promise(resolve => setTimeout(resolve, 15)) }) }
// Answers the summary reads one by one: after the first one nothing may still be waiting.
const answerFirst = async () => { await act(async () => { gate.held.shift()!() }); await turn() }
const said = (text: string) => document.body.textContent!.includes(text)
afterEach(() => { gate.on = false; gate.held.splice(0).forEach(resolve => resolve()) })

describe('Siparişler: summary reads after an action', () => {
  it('İşleme Al reads the summary once and says so after that read', async () => {
    await openPage()
    const before = summaries()
    gate.on = true
    act(() => row(3).querySelector<HTMLButtonElement>('.rr-actcell .rr-trigger')!.click())
    await act(async () => { menuItem('İşleme Al').click() })
    await turn()
    expect(summaries() - before).toBe(1)
    expect(said('panelde güncellendi')).toBe(false)
    await answerFirst()
    expect(said('panelde güncellendi')).toBe(true)
    expect(summaries() - before).toBe(1)
  })

  it('a Shopify CSV import reads the summary once and frees the window after that read', async () => {
    await openPage()
    const open = Array.from(document.querySelectorAll<HTMLButtonElement>('button')).find(button => button.textContent === 'İçe Aktar')!
    await act(async () => { open.click() })
    await turn()
    const input = document.querySelector<HTMLInputElement>('input[type=file][accept*=csv]')!
    Object.defineProperty(input, 'files', { value: [new File(['x'], 'a.csv', { type: 'text/csv' })] })
    await act(async () => { input.dispatchEvent(new Event('change', { bubbles: true })) })
    await turn()
    const send = () => Array.from(document.querySelectorAll<HTMLButtonElement>('button.rr-primary')).find(button => /Shopify Siparişlerini Aktar|Aktarılıyor/.test(button.textContent ?? ''))!
    const before = summaries()
    gate.on = true
    await act(async () => { send().click() })
    await turn()
    expect(requested.filter(call => call.path === '/orders/shopify-csv-import')).toHaveLength(1)
    expect(said('CSV dışa aktarımından güncellendi')).toBe(true)
    expect(summaries() - before).toBe(1)
    expect(send().disabled).toBe(true)
    await answerFirst()
    expect(send().disabled).toBe(false)
    expect(send().textContent).toBe('Shopify Siparişlerini Aktar')
    expect(summaries() - before).toBe(1)
  })
})
