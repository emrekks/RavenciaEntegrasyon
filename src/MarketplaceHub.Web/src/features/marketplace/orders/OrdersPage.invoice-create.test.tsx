import { act } from 'react'
import { MemoryRouter } from 'react-router'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, render, until } from '../../../test/render'

// L49-1: Fatura Oluştur looked the order's marketplace connection up among the E-Faturam connections, so no provider was
// ever found and the window said "Fatura Önizlemesi Açılamadı" on every order.
const state = vi.hoisted(() => ({ posts: [] as Array<{ path: string; body: string }>, eInvoice: { environment: 'PRODUCTION', hasCredential: true }, cancelledFirst: false, trendyolPanelInvoices: false }))
const order = vi.hoisted(() => (id: string, platformCode: string) => ({
  id, orderNumber: `NO-${id}`, derivedStatus: 'NEW', currency: 'TRY', grossAmount: 100, discountAmount: 0, netAmount: 100, orderedAt: '2026-12-20T10:00:00Z', lineCount: 1, packageCount: 1, version: 1,
  connectionId: `store-${platformCode}`, platformCode, platformDisplayName: platformCode, shipmentDueAt: null, invoiceStatus: 'FATURA_BEKLIYOR', invoiceId: null,
  packages: [{ id: `p-${id}`, orderId: id, externalPackageId: '3180000008', status: 'NEW', rawStatus: 'Created', statusOccurredAt: '2026-12-20T10:00:00Z', cargoTrackingNumber: null, cargoProviderName: null }]
}))
const store = (platformCode: string) => ({ panelInvoices: platformCode === 'TRENDYOL' ? state.trendyolPanelInvoices : null, id: `store-${platformCode}`, platformCode, displayName: platformCode, environment: 'PRODUCTION', status: 'ACTIVE', hasCredential: true, lastErrorCode: null, invoiceCreationEnabled: true })

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const connections = () => ({ items: [store('N11'), store('SHOPIFY'), store('TRENDYOL'), { ...store('TRENDYOL_EFATURAM'), id: 'e-invoice', ...state.eInvoice }], nextCursor: null, hasMore: false })
  const answer = async (path: string, init?: RequestInit) => {
    if (init?.method === 'POST') { state.posts.push({ path, body: String(init.body) }); return path.endsWith('/instant-process') ? new Promise(() => undefined) : [] }
    if (path.startsWith('/orders?')) return { items: [order('n1', 'N11'), order('s1', 'SHOPIFY'), order('t1', 'TRENDYOL')], nextCursor: null, hasMore: false, totalCount: 3 }
    if (path === '/orders/n1') {
      const detail = order('n1', 'N11')
      return state.cancelledFirst ? { ...detail, packages: [{ ...detail.packages[0], id: 'p-cancelled', status: 'CANCELLED' }, ...detail.packages] } : detail
    }
    if (path.startsWith('/orders/facets')) return { platforms: {}, cargos: {} }
    if (path.startsWith('/dashboard/cancellations')) return { stores: [] }
    if (path.startsWith('/dashboard/bootstrap')) return { channels: [] }
    if (path.startsWith('/connections')) return connections()
    if (path.startsWith('/settings/shipping-label')) return { settings: null, version: 0 }
    return {}
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer), loadAllPages: vi.fn(async (path: string) => path.startsWith('/connections') ? connections() : { items: [], nextCursor: null, hasMore: false }) }
})

import { OrdersPage } from './OrdersPage'

afterEach(() => { cleanup(); state.posts.length = 0; state.cancelledFirst = false; state.trendyolPanelInvoices = false; state.eInvoice = { environment: 'PRODUCTION', hasCredential: true } })

async function openRow(orderNumber: string) {
  const { host } = render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><MemoryRouter initialEntries={['/orders']}><OrdersPage /></MemoryRouter></QueryClientProvider>)
  const row = () => [...host.querySelectorAll<HTMLTableRowElement>('tbody tr')].find(candidate => candidate.textContent?.includes(orderNumber))
  await until(row, 'the order row')
  return row()!
}
async function openInvoiceMenu(orderNumber: string) {
  const row = await openRow(orderNumber)
  await act(async () => { row.querySelector<HTMLButtonElement>('.rr-inv-trigger')!.click() })
  return [...document.querySelectorAll<HTMLButtonElement>('[role="menu"][aria-label$="fatura işlemleri"] [role="menuitem"]')]
}
async function pressCreate() {
  const create = (await openInvoiceMenu('NO-n1')).find(item => item.textContent === 'Fatura Oluştur')!
  expect(create.disabled).toBe(false)
  await act(async () => { create.click() })
}

describe('Fatura Oluştur on Siparişler', () => {
  it('opens the preview with the E-Faturam connection of the store\'s environment and issues nothing by itself', async () => {
    await pressCreate()
    await until(() => state.posts.length, 'the preview request')
    expect(document.body.textContent).toContain('Fatura Oluşturma Önizlemesi')
    expect(state.posts.map(post => post.path)).toEqual(['/invoice-workspace/preview'])
    expect(JSON.parse(state.posts[0].body)).toMatchObject({ items: [{ orderId: 'n1', packageId: 'p-n1', providerConnectionId: 'e-invoice' }] })
  })

  it('previews the first package that is not cancelled', async () => {
    state.cancelledFirst = true
    await pressCreate()
    await until(() => state.posts.length, 'the preview request')
    expect(JSON.parse(state.posts[0].body)).toMatchObject({ items: [{ packageId: 'p-n1' }] })
  })

  it('says that the preview cannot open when E-Faturam is only connected in the other environment', async () => {
    state.eInvoice = { environment: 'STAGE', hasCredential: true }
    await pressCreate()
    await until(() => document.body.textContent?.includes('Fatura Önizlemesi Açılamadı'), 'the refusal')
    expect(state.posts).toEqual([])
  })

  // V8b-2: on a Shopify order it opened the very window Fatura Yükle opens; the panel issues no Shopify invoice.
  it('is not offered on a Shopify order, which keeps Fatura Yükle', async () => {
    const items = (await openInvoiceMenu('NO-s1')).map(item => item.textContent)
    expect(items).toEqual(['Fatura Bilgileri', 'Fatura Durumunu Değiştir', 'Fatura Yükle'])
  })

  it('is offered on a Trendyol order whose connection issues its invoices in the panel', async () => {
    state.trendyolPanelInvoices = true
    expect((await openInvoiceMenu('NO-t1')).map(item => item.textContent)).toContain('Fatura Oluştur')
  })

  // Off by default whatever the connection's Faturalama switch says; the rule is the one of Faturalar.
  it('is not offered on a Trendyol order, in the menu or in the detail sheet, while other marketplaces keep it', async () => {
    const items = (await openInvoiceMenu('NO-t1')).map(item => item.textContent)
    expect(items).toEqual(['Fatura Bilgileri', 'Fatura Yükle'])
    cleanup()
    const sheetActions = async (orderNumber: string) => {
      const row = await openRow(orderNumber)
      await act(async () => { row.querySelector<HTMLButtonElement>('.rr-detail-open')!.click() })
      await act(async () => { byText<HTMLButtonElement>(document.querySelector<HTMLElement>('.rr-sheet-full')!, 'button', 'İşlemler').click() })
      const text = document.querySelector('.rr-sheet-full')!.textContent
      cleanup()
      return text
    }
    expect(await sheetActions('NO-t1')).not.toContain('Fatura Oluştur')
    expect(await sheetActions('NO-n1')).toContain('Fatura Oluştur')
  })
})

// L49-11: the notice of a running "İşleme Al" went away after five seconds although the marketplace had not answered yet.
describe('İşleme Al on Siparişler', () => {
  afterEach(() => { vi.useRealTimers() })
  it('keeps its notice while the marketplace has not answered', async () => {
    const row = await openRow('NO-n1')
    await act(async () => { byText<HTMLButtonElement>(row, 'button.rr-trigger', 'İşlemler').click() })
    vi.useFakeTimers()
    await act(async () => { byText<HTMLButtonElement>(document.body, '[role="menuitem"]', 'İşleme Al').click() })
    expect(document.body.textContent).toContain('Pazaryeri Yanıtı Bekleniyor')
    await act(async () => { await vi.advanceTimersByTimeAsync(12_000) })
    expect(document.body.textContent).toContain('Pazaryeri Yanıtı Bekleniyor')
  })
})
