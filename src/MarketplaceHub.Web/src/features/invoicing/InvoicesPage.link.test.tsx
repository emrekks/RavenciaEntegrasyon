import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useNavigate } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, until } from '../../test/render'

const state = vi.hoisted(() => ({ pages: [] as string[] }))

vi.mock('../../shared/api', () => {
  const respond = vi.fn(async (path: string) => {
    if (!path.startsWith('/invoice-workspace/page?')) return {}
    state.pages.push(path)
    return { items: [], totalCount: 0, totalPages: 1, pageNumber: 1, cargoProviders: ['Aras Kargo'], shipmentStatuses: ['NEW'], invoiceStatuses: ['FATURA_BEKLIYOR'] }
  })
  return { hubApi: respond, hubPoll: respond, loadAllPages: vi.fn(async () => ({ items: [] })) }
})

import { InvoicesPage } from './pages'

afterEach(() => { cleanup(); state.pages = []; localStorage.clear() })

let navigate: ReturnType<typeof useNavigate>
function Navigator() { navigate = useNavigate(); return null }

const asked = () => new URLSearchParams(state.pages.at(-1)?.split('?')[1])

async function open() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchInterval: false } } })
  render(<QueryClientProvider client={client}><MemoryRouter initialEntries={['/invoices?tab=UNINVOICED']}><Navigator /><InvoicesPage /></MemoryRouter></QueryClientProvider>)
  await until(() => state.pages.length && document.querySelector('button[aria-label="Kargo filtresini aç"]'), 'the list')
}

function filterBy(trigger: string, option: string) {
  click(document.querySelector<HTMLButtonElement>(`button[aria-label="${trigger}"]`)!)
  click(byText(document.body, '[role="radio"]', option))
}

async function follow(link: string) {
  act(() => { void navigate(link) })
  await act(async () => { await new Promise(resolve => setTimeout(resolve, 100)) })
}

// A bell notice's "Faturaya Git" on the open page left the earlier filters standing, and the invoice it named was "not found".
describe('Faturalar and its address', () => {
  it('drops the filters a link does not name, and keeps them when the tab is picked by hand', async () => {
    await open()
    filterBy('Kargo filtresini aç', 'Aras')
    await until(() => asked().get('cargoProviderName') === 'Aras Kargo', 'the cargo filter')

    click(byText(document.body, '[role="tab"]', 'Faturalandırılmışlar'))
    await until(() => asked().get('tab') === 'INVOICED', 'the tab')
    await act(async () => { await new Promise(resolve => setTimeout(resolve, 20)) })
    expect(asked().get('cargoProviderName')).toBe('Aras Kargo')

    filterBy('Fatura durumu filtresini aç', 'Bekli')
    await until(() => asked().get('invoiceStatus') === 'FATURA_BEKLIYOR', 'the invoice status filter')
    // A link without an order first: on the old page this one fails on the filters, a link with a search never settled there.
    await follow('/invoices?tab=ALL')
    expect(asked().get('tab')).toBe('ALL')
    expect(asked().get('invoiceStatus')).toBeNull()
    expect(asked().get('cargoProviderName')).toBeNull()

    filterBy('Kargo filtresini aç', 'Aras')
    await until(() => asked().get('cargoProviderName') === 'Aras Kargo', 'the cargo filter again')
    await follow('/invoices?tab=INVOICED&q=10000000001')
    expect(asked().get('tab')).toBe('INVOICED')
    expect(asked().get('search')).toBe('10000000001')
    expect(asked().get('cargoProviderName')).toBeNull()
  }, 30_000)
})
