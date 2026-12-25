import { act } from 'react'
import { MemoryRouter, useLocation, useNavigate } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, settleWhileBusy, type, waitFor } from '../../../test/render'

const requested = vi.hoisted(() => [] as string[])
vi.mock('../../../shared/api', async importOriginal => {
  const answer = async (path: string) => {
    requested.push(path)
    if (path.startsWith('/orders?')) return { items: [], nextCursor: null, hasMore: false, totalCount: 0 }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    return {}
  }
  return { ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { OrdersPage } from './OrdersPage'

afterEach(() => { cleanup(); requested.length = 0 })

let go: ReturnType<typeof useNavigate>
function Links() { go = useNavigate(); return <output>{useLocation().search}</output> }
async function open(address: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}><OrdersPage /><Links /></MemoryRouter></QueryClientProvider>)
  const settle = () => settleWhileBusy(client, 12, 20)
  await settle()
  const tab = () => host.querySelector('.order-tabs [role="tab"][aria-selected="true"]')?.textContent
  const list = () => Object.fromEntries(new URLSearchParams(requested.filter(path => path.startsWith('/orders?')).at(-1)!.split('?')[1]))
  const search = () => host.querySelector<HTMLInputElement>('input[aria-label="Sipariş ara"]')!
  return { host, settle, tab, list, search, address: () => host.querySelector('output')!.textContent }
}

// L49-2: with Siparişler open, a notice's link changed the address but kept the tab and the filters.
describe('a link opened while Siparişler is on screen', () => {
  it.each([['pushes', false], ['replaces (the phone\'s notification sheet)', true]])('shows the order it names when it %s the address', async (_name, replace) => {
    const page = await open('/orders?status=CANCELLED&cargo=Aras%20Kargo&platforms=TRENDYOL&page=2')
    expect(page.list()).toMatchObject({ status: 'CANCELLED', cargo: 'Aras Kargo', page: '2' })
    await act(async () => { await go('/orders?search=1001', { replace }) })
    await page.settle()
    expect(page.tab()).toContain('Tümü')
    expect(page.search().value).toBe('1001')
    expect(page.list()).toEqual({ limit: '50', search: '1001', sort: 'DATE_DESC' })
    expect(page.address()).toBe('?search=1001')
  })

  it('switches the tab for a link that names one, and drops the search of the list before', async () => {
    const page = await open('/orders?search=1001')
    await act(async () => { await go('/orders?status=LATE') })
    await page.settle()
    expect(page.tab()).toContain('Geciken')
    expect(page.list()).toEqual({ limit: '50', status: 'LATE', sort: 'DATE_DESC' })
    // Back shows the list before again.
    await act(async () => { await go(-1) })
    await page.settle()
    expect(page.tab()).toContain('Tümü')
    expect(page.search().value).toBe('1001')
    expect(page.address()).toBe('?search=1001')
  })

  // No order of the İptal tab is partly cancelled, so that choice is neither offered nor kept there.
  it('drops the Kısmi İptali Olanlar filter in the İptal tab and does not offer it', async () => {
    const page = await open('/orders?cancelPart=PARTIAL')
    const offered = () => page.host.querySelector('button[aria-label="Bilgiler filtresini aç"]')
    expect(page.list()).toMatchObject({ partialCancel: 'true' })
    expect(offered()).not.toBeNull()
    click(byText(page.host, '.order-tabs [role="tab"]', 'İptal'))
    await page.settle()
    expect(page.list()).toEqual({ limit: '50', status: 'CANCELLED', sort: 'DATE_DESC' })
    expect(offered()).toBeNull()
  })

  it('does not take the list\'s own address for a link: a typed search stays while tabs change', async () => {
    const page = await open('/orders')
    type(page.search(), 'yarım')
    click(byText(page.host, '.order-tabs [role="tab"]', 'Yeni'))
    click(byText(page.host, '.order-tabs [role="tab"]', 'Kargoda'))
    await waitFor(() => page.address() === '?status=SHIPPED')
    await page.settle()
    expect(page.search().value).toBe('yarım')
    expect(page.list()).toEqual({ limit: '50', status: 'SHIPPED', sort: 'DATE_DESC' })
  })
})
