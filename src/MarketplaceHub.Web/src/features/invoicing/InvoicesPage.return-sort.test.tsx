import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

// Owner, 9 Dec 2026: "İade onay tarihine göre diye de seçenek olsun". Only İadeler offers the return approval sorts; the
// server sorts (InvoiceWorkspaceReader.OrderWorkspacePoolAsync), another tab reads its default.
const apiState = vi.hoisted(() => ({ pageRequests: [] as string[] }))

vi.mock('../../shared/api', () => ({
  get hubPoll() { return (this as unknown as { hubApi: unknown }).hubApi },
  hubApi: vi.fn(async (path: string) => {
    if (path.startsWith('/invoice-workspace/page?')) {
      apiState.pageRequests.push(path)
      return {
        items: [], totalCount: 0, pageNumber: 1, pageSize: 20, totalPages: 1, uninvoicedCount: 0, invoicedCount: 0, dueSoonCount: 0,
        totalPackageCount: 0, hasPendingMarketplaceInvoices: false, shipmentStatuses: [], cargoProviders: [], invoiceStatuses: [], returnsCount: 0
      }
    }
    throw new Error(`Test API fixture does not handle ${path}`)
  }),
  loadAllPages: vi.fn(async () => ({ items: [{ id: 'shopify-connection', platformCode: 'SHOPIFY', displayName: 'Shopify', status: 'ACTIVE', environment: 'PRODUCTION', hasCredential: false }], nextCursor: null, hasMore: false }))
}))
vi.mock('../../shared/notifications', async importOriginal => ({ ...(await importOriginal<typeof import('../../shared/notifications')>()), appendNotification: vi.fn() }))

import { InvoicesPage } from './pages'
import { settleWhileBusy } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

const settle = () => settleWhileBusy(client, 4, 15)
const sortButton = () => container.querySelector<HTMLButtonElement>('button[aria-label^="Sıralama:"]')!
const lastPage = () => apiState.pageRequests.at(-1) ?? ''

function choices() {
  act(() => sortButton().click())
  const labels = Array.from(document.querySelectorAll('[role="listbox"][aria-label="Sıralama"] [role="option"]')).map(option => option.textContent)
  act(() => sortButton().click())
  return labels
}

async function openTab(label: string) {
  act(() => Array.from(container.querySelectorAll<HTMLElement>('.invoice-reference-tabs [role="tab"]')).find(tab => tab.textContent?.startsWith(label))!.click())
  await settle()
}

beforeEach(async () => {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.pageRequests = []
  localStorage.clear()
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false }, mutations: { retry: false } } })
  client.setQueryData(['me'], { id: 'user-1', email: 'u@example.invalid', displayName: 'U', role: 'ADMINISTRATOR', state: 'ACTIVE', tenantId: 'tenant-1' })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=UNINVOICED']}><InvoicesPage /></MemoryRouter></QueryClientProvider>) })
  await settle()
})

afterEach(() => { act(() => root?.unmount()); client?.clear(); container.remove() })

describe('Faturalar › Sıralama by return approval', () => {
  it('is offered on İadeler only, sends the picked sort to the server, and another tab reads its default', async () => {
    expect(choices()).toHaveLength(9)
    expect(choices()).not.toContain('En Yeni İade Onayları')

    await openTab('İadeler')
    expect(choices().slice(-2)).toEqual(['En Yeni İade Onayları', 'En Eski İade Onayları'])
    act(() => sortButton().click())
    act(() => Array.from(document.querySelectorAll<HTMLButtonElement>('[role="option"]')).find(option => option.textContent === 'En Yeni İade Onayları')!.click())
    act(() => [...container.querySelectorAll<HTMLButtonElement>('.invoice-filter-scope .rr-fbtns button')].find(button => button.textContent === 'Filtrele')!.click())
    await settle()
    expect(lastPage()).toContain('tab=RETURNS')
    expect(lastPage()).toContain('sort=RETURN_APPROVED_DESC')
    expect(sortButton().textContent).toBe('En Yeni İade Onayları')

    await openTab('Fatura Bekleyen')
    expect(lastPage()).toContain('tab=UNINVOICED')
    expect(lastPage()).toContain('sort=INVOICE_DESC')
    expect(sortButton().textContent).toBe('En Yeni Faturalar')

    // The remembered pick comes back on İadeler.
    await openTab('İadeler')
    expect(lastPage()).toContain('sort=RETURN_APPROVED_DESC')
  })
})
