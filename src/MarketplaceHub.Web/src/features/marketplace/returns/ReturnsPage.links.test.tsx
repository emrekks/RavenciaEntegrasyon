import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useLocation, useNavigate } from 'react-router'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, click, render, settleWhileBusy } from '../../../test/render'

const server = vi.hoisted(() => ({ paths: [] as string[], total: 41, listFails: false }))
const claim = (id: string) => ({
  id, externalClaimId: `CL-${id}`, orderNumber: `#${id}`, status: 'ACTION_REQUIRED', rawStatus: 'WaitingInAction', reasonText: 'Beden küçük', reasonCode: null, actionDueAt: null, version: 1,
  customerName: `Alıcı ${id}`, orderedAt: '2026-10-10T08:00:00Z', orderAmount: 100, currency: 'TRY', cargoProviderName: 'Aras Kargo', cargoTrackingNumber: null, primaryImageUrl: null,
  productCount: 1, primaryBarcode: null, lines: [], packageNumber: null, invoiceStatus: 'FATURA_BILINMIYOR', grossAmount: 100, discountAmount: 0, isMicroExport: false,
  connectionId: 'c', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', lineStatuses: {}, returnAmounts: null, rowKey: null
})
vi.mock('../../../shared/api', async importOriginal => {
  const answer = async (path: string) => {
    server.paths.push(path)
    if (path.startsWith('/returns/summary')) return { tabCounts: {}, platforms: [], cargoProviders: ['Aras Kargo'], reasons: [], invoiceStatuses: [], unfilteredCount: server.total, metrics: null }
    if (path.startsWith('/returns?')) {
      if (server.listFails) throw new Error('Sunucu yanıt vermedi')
      const params = new URLSearchParams(path.split('?')[1])
      const page = Number(params.get('page') ?? 1); const limit = Number(params.get('limit'))
      return { items: (page - 1) * limit < server.total ? [claim(`s${page}`)] : [], nextCursor: null, hasMore: false, totalCount: server.total }
    }
    return []
  }
  return { ...await importOriginal<typeof import('../../../shared/api')>(), hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async () => ({ items: [], nextCursor: null, hasMore: false })) }
})

import { ReturnsPage } from './ReturnPages'

afterEach(() => { cleanup(); server.paths = []; server.total = 41; server.listFails = false; localStorage.clear() })

let go: ReturnType<typeof useNavigate>
function Links() { go = useNavigate(); return <output>{useLocation().search}</output> }
async function open(address: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const { host } = render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[address]}><ReturnsPage /><Links /></MemoryRouter></QueryClientProvider>)
  const settle = () => settleWhileBusy(client, 6, 10)
  await settle()
  const lists = () => server.paths.filter(path => path.startsWith('/returns?')).map(path => Object.fromEntries(new URLSearchParams(path.split('?')[1])))
  return {
    host, settle, lists, list: () => lists().at(-1)!, address: () => host.querySelector('output')!.textContent,
    tab: () => host.querySelector('[role="tab"][aria-selected="true"]')?.textContent, search: () => host.querySelector<HTMLInputElement>('input[aria-label="İadelerde ara"]')!.value,
    refresh: async () => { await act(async () => { await client.invalidateQueries({ queryKey: ['returns'] }) }); await settle() }
  }
}

describe('a link opened while İadeler is on screen', () => {
  it('shows the returns it names, with nothing left of the list before', async () => {
    const page = await open('/returns?status=APPROVED&cargo=Aras%20Kargo&platforms=TRENDYOL&search=eski&page=2')
    expect(page.list()).toMatchObject({ status: 'APPROVED', cargo: 'Aras Kargo', search: 'eski', page: '2' })
    await act(async () => { await go('/returns?search=1001') })
    await page.settle()
    expect(page.tab()).toContain('Tüm İadeler')
    expect(page.search()).toBe('1001')
    expect(page.list()).toEqual({ limit: '20', search: '1001' })
    expect(page.address()).toBe('?search=1001')
    // Back shows the list before, on its page.
    await act(async () => { await go(-1) })
    await page.settle()
    expect(page.search()).toBe('eski')
    expect(page.list()).toMatchObject({ status: 'APPROVED', cargo: 'Aras Kargo', search: 'eski', page: '2' })
  })

  it('does not take the list\'s own address for a link: the search stays while tabs change', async () => {
    const page = await open('/returns?search=1001')
    click(byText(page.host, '[role="tab"]', 'Onaylanan'))
    await page.settle()
    expect(page.address()).toBe('?search=1001&status=APPROVED')
    expect(page.list()).toEqual({ limit: '20', search: '1001', status: 'APPROVED' })
  })
})

describe('the head of İadeler', () => {
  it('names the total it read, and no 0 for a list that was not read', async () => {
    expect((await open('/returns')).host.querySelector('.rr-panel-h p')?.textContent).toBe('Toplam 41 iade bilgisi')
    cleanup()
    server.listFails = true
    expect((await open('/returns')).host.querySelector('.rr-panel-h p')?.textContent).toBe('Toplam — iade bilgisi')
  })
})

describe('the last page of İadeler', () => {
  it('goes to the page that is the last one now when its returns are decided', async () => {
    const page = await open('/returns?page=3')
    expect(page.host.textContent).toContain('#s3')
    server.total = 40
    server.paths = []
    await page.refresh()
    expect(page.host.textContent).toContain('#s2')
    expect(page.address()).toBe('?page=2')
    // Page 3 once (found empty), page 2 after it: no loop.
    expect(page.lists().map(list => list.page)).toEqual(['3', '2'])
  })
})
