import { act } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useLocation } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { byText, cleanup, render, type, waitFor } from '../../../test/render'

const api = vi.hoisted(() => ({ paths: [] as string[] }))
const claim = (id: string, extra: Record<string, unknown> = {}) => ({
  id, externalClaimId: `CL-${id}`, orderNumber: `#${id}`, status: 'ACTION_REQUIRED', rawStatus: 'WaitingInAction', reasonText: 'Beden küçük', reasonCode: null, actionDueAt: null, version: 1,
  customerName: `Alıcı ${id}`, orderedAt: '2026-10-10T08:00:00Z', orderAmount: 100, currency: 'TRY', cargoProviderName: 'Aras Kargo', cargoTrackingNumber: null, primaryImageUrl: null,
  productCount: 1, primaryBarcode: null, lines: [], packageNumber: null, invoiceStatus: 'FATURA_BILINMIYOR', grossAmount: 100, discountAmount: 0, isMicroExport: false,
  connectionId: 'c', platformCode: 'TRENDYOL', platformDisplayName: 'Trendyol', lineStatuses: {}, returnAmounts: null, rowKey: null, ...extra
})
// Trendyol return 11700000003 as Trendyol's own panel shows it: 2 × 799,00 sold, 80,98 off, 1.517,02 invoiced.
const trendyolAmounts = { saleAmount: 1598, discountAmount: 80.98, invoicedAmount: 1517.02, refundAmount: null }
const returnedLine = {
  id: 'l1', sku: 'MZ035DYD25', barcode: 'MZ035DYD25', title: 'Penye Bluz', quantity: 2, orderedQuantity: 2, cancelledQuantity: 0, shippedQuantity: 2, deliveredQuantity: 2, returnedQuantity: 2,
  unitPrice: 758.51, vatRate: 10, rawStatus: 'Delivered', variantId: null, modelCode: null, optionSignature: null, imageUrl: 'https://img.pzrmcdn.com/asset/a.jpg', fallbackImageUrl: '/api/v1/files/product-media/1/content', returnAmounts: trendyolAmounts
}
const summary = {
  tabCounts: { ALL: 41, REQUESTED: 3, SHIPPING: 5, ACTION_REQUIRED: 7, APPROVED: 22, REJECTED: 4, REVIEW: 0, DISPUTED: 0, SUSPENDED: 0 },
  platforms: [{ platformCode: 'TRENDYOL', displayName: 'Trendyol' }], cargoProviders: ['Yurtiçi', 'Aras Kargo'],
  reasons: [{ value: 'SIZE', reasonCode: 'SIZE', reasonText: null }], invoiceStatuses: ['FATURA_BILINMIYOR'], unfilteredCount: 41,
  metrics: { rejectedAwaitingCargo: 3, rejectedCargoUnknown: 1, todayApproved: 6, todayRejected: 2 }
}

vi.mock('../../../shared/api', async importOriginal => ({
  ...(await importOriginal<typeof import('../../../shared/api')>()),
  get hubPoll() { return (this as unknown as { hubApi: unknown }).hubApi },
  hubApi: vi.fn(async (path: string) => {
    api.paths.push(path)
    const params = new URLSearchParams(path.split('?')[1])
    if (path.startsWith('/returns/summary')) return summary
    if (path.startsWith('/returns?')) {
      if (params.get('after') === 'next-1') return { items: [claim('21')], nextCursor: null, hasMore: false, totalCount: 41 }
      // Page 3 also exists at 50 a page (the address test opens it; a list of one page shows no page buttons).
      if (params.get('page') === '3') return { items: [claim('41')], nextCursor: null, hasMore: false, totalCount: 141 }
      return { items: [claim('1', { returnAmounts: trendyolAmounts, lines: [returnedLine] }), claim('2', { rowKey: '2:waiting' })], nextCursor: 'next-1', hasMore: true, totalCount: 41 }
    }
    return []
  }),
  loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') ? [{ id: 'c', platformCode: 'TRENDYOL', status: 'ACTIVE' }] : [], nextCursor: null, hasMore: false }))
}))

import { ReturnsPage } from './ReturnPages'

beforeEach(() => { api.paths = [] })
afterEach(cleanup)

function Address() { const location = useLocation(); return <output data-testid="address">{location.search}</output> }
function renderPage(initialEntry = '/returns') {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: 60_000 } } })
  return render(<QueryClientProvider client={client}><MemoryRouter initialEntries={[initialEntry]}><ReturnsPage /><Address /></MemoryRouter></QueryClientProvider>)
}

describe('returns page', () => {
  it('says on the empty Analiz and Askıda tabs which returns each one lists', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementation(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string) => path.startsWith('/returns/summary') ? { ...summary, unfilteredCount: 0 }
      : path.startsWith('/returns?') ? { items: [], nextCursor: null, hasMore: false, totalCount: 0 } : original(path))
    try {
      for (const [status, text] of [['REVIEW', 'Panelin tanımadığı bir durumla gelen iadeler'], ['SUSPENDED', 'Trendyol’un incelemeye aldığı iadeler, sonuç gelene kadar']]) {
        const { host } = renderPage(`/returns?status=${status}`)
        await waitFor(() => host.textContent?.includes(text))
        expect(host.textContent).toContain(text)
        cleanup()
      }
    } finally {
      hubApi.mockImplementation(original)
    }
  })

  it('reads one page of cards and the tab counts from the server instead of every return', async () => {
    const { host } = renderPage()
    await waitFor(() => host.textContent?.includes('#2'))
    await waitFor(() => host.querySelector('.rr-metrics')?.textContent?.includes('Red3'))

    const returnRequests = api.paths.filter(path => path.startsWith('/returns'))
    expect(returnRequests).toContain('/returns?limit=20')
    expect(returnRequests).toContain('/returns/summary?')
    expect(returnRequests).toHaveLength(2)
    const cards = Array.from(host.querySelectorAll<HTMLElement>('.rr-metrics article'))
    expect(cards.map(card => card.querySelector('small')!.textContent)).toEqual(['Aksiyon Bekleyen', 'Kargolanmayı Bekleyen Red', 'Bugün Onaylanan', 'Bugün Reddedilen'])
    expect(cards[0].querySelector('strong')!.textContent).toBe('7')
    // Rejected returns whose package back to the customer is not with the cargo yet, not every rejected return (4).
    expect(cards[1].querySelector('strong')!.textContent).toBe('3')
    expect(cards[1].className).toBe('rr-metric-alarm')
    expect(cards[1].textContent).toContain('1 iadede kargo durumu bilinmiyor')
    expect(cards[2].querySelector('strong')!.textContent).toBe('6')
    expect(cards[3].querySelector('strong')!.textContent).toBe('2')
    expect(host.textContent).toContain('Toplam 41 iade bilgisi')
    // The return's amounts as the marketplace wrote them, never ones calculated from the order.
    expect(host.textContent).not.toContain('Siparişten hesaplanan')
    expect(host.textContent).not.toContain('Faturalanacak Tutar')
  })

  // L103-3: the server writes every tab's count and every card's figure, zeros too; one that is missing is not known.
  it('reads a dash, never 0, on the card and the tab the summary gives no counter for', async () => {
    const saved = summary.tabCounts
    const { ACTION_REQUIRED: _omitted, ...rest } = saved
    ;(summary as { tabCounts: Record<string, number> }).tabCounts = rest
    try {
      const { host } = renderPage()
      await waitFor(() => host.querySelector('.rr-metrics')?.textContent?.includes('Red3'))
      expect(host.querySelectorAll<HTMLElement>('.rr-metrics article')[0].querySelector('strong')!.textContent).toBe('—')
      expect(byText(host, '.return-reference-tabs [role="tab"]', 'Aksiyon Bekleyen').textContent).toContain('—')
    } finally {
      summary.tabCounts = saved
    }
  })

  it('reads a dash on every card the read summary has no figure for, all in the neutral ink', async () => {
    const saved = { tabCounts: summary.tabCounts, metrics: summary.metrics }
    const empty = summary as unknown as { tabCounts: Record<string, number>; metrics: unknown }
    empty.tabCounts = {}
    empty.metrics = null
    try {
      const { host } = renderPage()
      await waitFor(() => host.querySelector('.rr-metrics')?.textContent?.includes('Aksiyon Bekleyen'))
      await waitFor(() => host.querySelector('.rr-metrics strong')?.textContent === '—')
      const cards = [...host.querySelectorAll<HTMLElement>('.rr-metrics article')]
      expect(cards.map(card => card.querySelector('strong')!.textContent)).toEqual(['—', '—', '—', '—'])
      expect(host.querySelector('.rr-metrics .rr-warn, .rr-metrics .rr-metric-ok, .rr-metrics .rr-metric-bad, .rr-metrics .rr-metric-alarm')).toBeNull()
    } finally {
      empty.tabCounts = saved.tabCounts
      empty.metrics = saved.metrics
    }
  })

  it('shows the amounts the marketplace wrote for the return and a dash where it wrote none', async () => {
    const { host } = renderPage()
    await waitFor(() => host.textContent?.includes('#2'))
    const [first, second] = Array.from(host.querySelectorAll<HTMLElement>('.rr-invcell'))
    expect(first.textContent).toContain('Satış Tutarı')
    expect(first.textContent).toContain('1.598,00')
    expect(first.textContent).toContain('İndirim Tutarı')
    expect(first.textContent).toContain('80,98')
    expect(first.textContent).toContain('Faturalanmış Tutar')
    expect(first.textContent).toContain('1.517,02')
    // The unit price column shows the sale price the marketplace sold at, as Trendyol does (799,00, not 758,51).
    const prices = host.querySelector<HTMLElement>('.rr-price-col')!.textContent!
    expect(prices).toContain('799,00')
    expect(prices).not.toContain('758,51')
    // No amount from the marketplace: unknown, not calculated.
    expect(second.textContent).toContain('İade Tutarı')
    expect(second.textContent).toContain('—')
    expect(second.querySelector('[title="Pazaryeri iade tutarını bildirmedi."]')).not.toBeNull()
  })

  // Live 6 Nov 2026: Pazarama return 674000001's img.pzrmcdn.com photo answered 403 and the row showed "Görsel yok";
  // the catalog's photo of the line now stands behind the marketplace's.
  it('falls back to the catalog photo when the marketplace photo of a returned line does not load', async () => {
    const { host } = renderPage()
    await waitFor(() => host.querySelector('.rr-pline img') !== null)
    const image = host.querySelector<HTMLImageElement>('.rr-pline img')!
    const row = image.closest('.rr-pline')!
    expect(image.getAttribute('src')).toBe('https://img.pzrmcdn.com/asset/a.jpg')
    act(() => { image.dispatchEvent(new Event('error')) })
    expect(row.querySelector('img')!.getAttribute('src')).toBe('/api/v1/files/product-media/1/content')
    expect(row.querySelector('.rr-thumb-none')).toBeNull()
  })

  it('shows a Pazarama return cargo code in the Kargo column under its own label (owner, 18 Nov 2026), with a hint, and never links it', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementationOnce(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementationOnce(async (path: string) => {
      if (path.startsWith('/returns/summary')) return original(path)
      return { items: [claim('9', { platformCode: 'PAZARAMA', platformDisplayName: 'Pazarama', cargoTrackingNumber: 'PZ10000000001', cargoTrackingLink: 'https://example.com/track' })], nextCursor: null, hasMore: false, totalCount: 1 }
    })
    const { host } = renderPage()
    await waitFor(() => host.textContent!.includes('PZ10000000001'))
    const cargoCell = host.querySelector<HTMLElement>('[data-l="Kargo"]')!
    expect(cargoCell.textContent).toContain('PZ10000000001')
    expect(cargoCell.textContent).toContain('İade Kargo Kodu')
    expect(host.querySelector('.rr-ordercell')!.textContent).not.toContain('İade Kargo Kodu')
    expect(cargoCell.querySelector('[title="Pazarama\'nın iade talebiyle verdiği anlaşmalı kargo kodu; paketin kargoya verildiğini göstermez."]')).not.toBeNull()
    expect(cargoCell.querySelector('a')).toBeNull()
  })

  // Owner, 18 Nov 2026 (Trendyol 1000000001, reason WRONGCHANGEREQUEST): an exchange request reads "Değişim Talebi" beside the
  // order number; a refund or an unknown request shows no tag.
  // Owner, 18 Nov 2026: Trendyol handles an exchange request with "Değişim Yap" in its seller panel, an action its API
  // does not document; the panel offers no approval for it and keeps it out of the bulk decision. Hepsiburada's exchange
  // is approved here as before (Para İadesi / Değişim choice).
  it('offers no approval and no bulk selection for a Trendyol exchange request, and keeps both for Hepsiburada', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementation(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string) => {
      if (!path.startsWith('/returns?')) return original(path)
      return { items: [claim('7', { customerRequest: 'CHANGE', reasonCode: 'WRONGCHANGEREQUEST' }), claim('8', { customerRequest: 'CHANGE', platformCode: 'HEPSIBURADA', platformDisplayName: 'Hepsiburada', rawStatus: 'AwaitingAction' })], nextCursor: null, hasMore: false, totalCount: 2 }
    })
    try {
      const { host } = renderPage('/returns?status=ACTION_REQUIRED')
      await waitFor(() => host.textContent!.includes('#8'))
      const rows = [...host.querySelectorAll<HTMLTableRowElement>('tbody tr')]
      const box = (row: HTMLElement) => row.querySelector<HTMLInputElement>('.rr-ordercell input.rr-cb')!
      expect(box(rows[0]).disabled).toBe(true)
      expect(box(rows[0]).title).toContain('Değişim Yap')
      expect(box(rows[1]).disabled).toBe(false)
      const menu = (row: HTMLElement) => {
        act(() => { byText<HTMLButtonElement>(row, 'button.rr-trigger', 'İşlemler').click() })
        const items = [...host.ownerDocument.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')].map(item => ({ text: item.textContent, disabled: item.disabled }))
        act(() => { byText<HTMLButtonElement>(row, 'button.rr-trigger', 'İşlemler').click() })
        return items
      }
      const trendyolMenu = menu(rows[0])
      expect(trendyolMenu.some(item => item.text === 'İadeyi Onayla')).toBe(false)
      expect(trendyolMenu.find(item => item.text === 'Değişim Trendyol Panelinde')?.disabled).toBe(true)
      expect(trendyolMenu.some(item => item.text === 'İade Ret Talebi')).toBe(true)
      expect(menu(rows[1]).find(item => item.text === 'İadeyi Onayla')?.disabled).toBe(false)
    } finally {
      hubApi.mockImplementation(original)
    }
  })

  // Owner, 18 Nov 2026: the panel-only mark for a Trendyol exchange request Trendyol answered Rejected, and its removal.
  it('offers the Değişim Onaylandı mark on a rejected Trendyol exchange request with the panel-only wording, and its removal once set', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementation(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string) => {
      if (!path.startsWith('/returns?')) return original(path)
      return { items: [claim('3', { customerRequest: 'CHANGE', status: 'REJECTED', rawStatus: 'Rejected', exchangeMarkAvailable: true }), claim('4', { customerRequest: 'CHANGE', status: 'EXCHANGE_APPROVED', rawStatus: 'Rejected', exchangeApproved: true, exchangeMarkedByOwner: true }), claim('5', { status: 'REJECTED', rawStatus: 'Rejected' })], nextCursor: null, hasMore: false, totalCount: 3 }
    })
    try {
      const { host } = renderPage('/returns?status=ALL')
      await waitFor(() => host.textContent!.includes('#5'))
      const rows = [...host.querySelectorAll<HTMLTableRowElement>('tbody tr')]
      const items = (row: HTMLElement) => {
        act(() => { byText<HTMLButtonElement>(row, 'button.rr-trigger', 'İşlemler').click() })
        const texts = [...host.ownerDocument.body.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')].map(item => item.textContent)
        act(() => { byText<HTMLButtonElement>(row, 'button.rr-trigger', 'İşlemler').click() })
        return texts
      }
      expect(items(rows[0])).toContain('Değişim Onaylandı Olarak İşaretle')
      expect(items(rows[1])).toContain('İşareti Kaldır')
      expect(items(rows[2]).some(text => text?.includes('Değişim Onaylandı') || text === 'İşareti Kaldır')).toBe(false)
      act(() => { byText<HTMLButtonElement>(rows[0], 'button.rr-trigger', 'İşlemler').click() })
      act(() => { byText<HTMLButtonElement>(host.ownerDocument.body, '[role="menuitem"]', 'Değişim Onaylandı Olarak İşaretle').click() })
      expect(host.ownerDocument.body.textContent).toContain('Bu işlem Trendyol\'a hiçbir şey göndermez; kaydı panelde Değişim Onaylandı olarak gösterir ve Onaylananlar\'a taşır. Reddedilmiş iade zaten fatura işlemi gerektirmez.')
      expect(rows[1].querySelector('[data-l="Durum"] b')?.textContent).toBe('Değişim Onaylandı')
    } finally {
      hubApi.mockImplementation(original)
    }
  })

  it('tags an exchange request "Değişim Talebi" in the order cell and nothing on a refund or an unknown request', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementation(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string) => {
      if (!path.startsWith('/returns?')) return original(path)
      return { items: [claim('7', { customerRequest: 'CHANGE', reasonCode: 'WRONGCHANGEREQUEST', reasonText: 'Trendyol Oto Not: değişim', actionDueAt: new Date(Date.now() + 30 * 3_600_000).toISOString(), actionDueAtEstimated: true }), claim('8', { customerRequest: 'REFUND' }), claim('9', { customerRequest: null }), claim('6', { customerRequest: 'CHANGE', status: 'REJECTED', rawStatus: 'Rejected', exchangeApproved: true }), claim('5', { customerRequest: 'CHANGE', status: 'REJECTED', rawStatus: 'Rejected', exchangeApproved: false })], nextCursor: null, hasMore: false, totalCount: 5 }
    })
    try {
      const { host } = renderPage()
      await waitFor(() => host.textContent!.includes('#9'))
      const cells = [...host.querySelectorAll<HTMLElement>('.rr-ordercell')]
      expect(cells).toHaveLength(5)
      expect(cells[0].querySelector('.rr-return-exchange')?.textContent).toBe('Değişim Talebi')
      expect(cells[1].querySelector('.rr-return-exchange')).toBeNull()
      expect(cells[2].querySelector('.rr-return-exchange')).toBeNull()
      // The reason as Trendyol's seller panel names it, the customer note beside it; the countdown says it is Trendyol's own
      // automatic acceptance (48 h after WaitingInAction), the status stays Aksiyon Bekliyor.
      const row = cells[0].closest('tr')!
      expect(row.querySelector('.rr-reasoncell b')?.textContent).toBe('Yanlış gelen ürünümü değiştirmek istiyorum')
      expect(row.querySelector('.rr-reasoncell small')?.textContent).toContain('Trendyol Oto Not: değişim')
      expect(row.querySelector('[data-l="Durum"] small')?.getAttribute('title')).toMatch(/^Trendyol otomatik onayına kalan süre: .+ \(tahmini\)$/u)
      expect(row.querySelector('[data-l="Durum"] b')?.textContent).toBe('Aksiyon Bekliyor')
      // Owner, 18 Nov 2026: an exchange Trendyol made (it answers Rejected) reads Değişim Onaylandı; without its word it stays a rejection.
      expect(cells[3].closest('tr')!.querySelector('[data-l="Durum"] b')?.textContent).toBe('Değişim Onaylandı')
      expect(cells[4].closest('tr')!.querySelector('[data-l="Durum"] b')?.textContent).not.toBe('Değişim Onaylandı')
    } finally {
      hubApi.mockImplementation(original)
    }
  })

  it('continues with the cursor and jumps to a page by number', async () => {
    const { host } = renderPage()
    await waitFor(() => host.textContent?.includes('#2'))
    act(() => { byText<HTMLButtonElement>(host, 'button[aria-label="Sonraki"]', '').click() })
    await waitFor(() => host.textContent?.includes('#21'))
    expect(api.paths.at(-1)).toBe('/returns?limit=20&after=next-1')

    act(() => { byText<HTMLButtonElement>(host, '.rr-pages button', '3').click() })
    await waitFor(() => host.textContent?.includes('#41'))
    expect(api.paths.at(-1)).toBe('/returns?limit=20&page=3')
    // Moving between pages never asks for the summary again.
    expect(api.paths.filter(path => path.startsWith('/returns/summary'))).toHaveLength(1)
  })

  it('opens the page, page size and filters the address carries and keeps them there (W-F11)', async () => {
    const { host } = renderPage('/returns?status=APPROVED&page=3&size=50&cargo=Aras%20Kargo&from=2026-10-01&to=2026-10-10')
    await waitFor(() => api.paths.some(path => path.startsWith('/returns?')))
    const listRequest = api.paths.find(path => path.startsWith('/returns?'))!
    const params = new URLSearchParams(listRequest.split('?')[1])
    expect(params.get('page')).toBe('3')
    expect(params.get('limit')).toBe('50')
    expect(params.get('status')).toBe('APPROVED')
    expect(params.get('cargo')).toBe('Aras Kargo')
    expect(params.get('dateFrom')).toBeTruthy()
    await waitFor(() => host.textContent?.includes('#41'))
    const address = new URLSearchParams(host.querySelector('[data-testid="address"]')!.textContent!)
    expect(address.get('page')).toBe('3')
    expect(address.get('size')).toBe('50')
    expect(address.get('cargo')).toBe('Aras Kargo')

    act(() => { byText<HTMLButtonElement>(host, '.rr-pages button', '1').click() })
    await waitFor(() => !new URLSearchParams(host.querySelector('[data-testid="address"]')!.textContent!).has('page'))
  })

  // Owner, 16 Nov 2026 ("Hepsi korusun", WEB-SAYFALAR-11): a page change keeps the bulk selection; the returns picked on
  // another page still count and go into the decision with their versions.
  it('keeps the bulk selection across pages and decides the returns picked on another page too', async () => {
    const { host } = renderPage('/returns?status=ACTION_REQUIRED')
    await waitFor(() => host.textContent?.includes('#2'))
    act(() => { host.querySelector<HTMLInputElement>('input[aria-label="Tüm iadeleri seç"]')!.click() })
    await waitFor(() => host.textContent?.includes('iade seçildi'))
    const picked = Array.from(host.querySelectorAll<HTMLInputElement>('tbody input.rr-cb')).filter(box => box.checked).length
    expect(picked).toBeGreaterThan(0)
    const bar = () => host.querySelector('.rr-bulk:not(.is-leaving)')?.textContent ?? ''
    act(() => { byText<HTMLButtonElement>(host, 'button[aria-label="Sonraki"]', '').click() })
    await waitFor(() => host.textContent?.includes('#21'))
    expect(Array.from(host.querySelectorAll<HTMLInputElement>('tbody input.rr-cb')).some(box => box.checked)).toBe(false)
    expect(bar()).toContain(`${picked} iade seçildi`)
    act(() => { host.querySelector<HTMLInputElement>('tbody input.rr-cb')!.click() })
    expect(bar()).toContain(`${picked + 1} iade seçildi`)
    act(() => { byText<HTMLButtonElement>(host, '.rr-pages button', '1').click() })
    await waitFor(() => host.textContent?.includes('#2'))
    expect(Array.from(host.querySelectorAll<HTMLInputElement>('tbody input.rr-cb')).filter(box => box.checked)).toHaveLength(picked)
    expect(bar()).toContain(`${picked + 1} iade seçildi`)
  })

  it('does not apply search text that was typed but not submitted when a tab is chosen', async () => {
    const { host } = renderPage()
    await waitFor(() => host.textContent?.includes('#2'))
    type(host.querySelector<HTMLInputElement>('input[aria-label="İadelerde ara"]')!, 'yarım')
    act(() => { byText<HTMLButtonElement>(host, '.return-reference-tabs button', 'Onaylanan').click() })
    await waitFor(() => api.paths.some(path => path.startsWith('/returns?') && path.includes('status=APPROVED')))
    const listRequest = api.paths.filter(path => path.startsWith('/returns?')).at(-1)!
    expect(new URLSearchParams(listRequest.split('?')[1]).get('search')).toBeNull()
  })
  it('keeps Temizle grey until a filter or a typed search differs from its default, and greys it again after a click', async () => {
    const { host } = renderPage()
    await waitFor(() => host.textContent?.includes('#2'))
    const clear = () => byText<HTMLButtonElement>(host, '.rr-fbtns button', 'Temizle')
    expect(clear().disabled).toBe(true)
    type(host.querySelector<HTMLInputElement>('input[aria-label="İadelerde ara"]')!, 'yarım')
    await waitFor(() => !clear().disabled)
    act(() => { clear().click() })
    await waitFor(() => clear().disabled)
  })

  it('sorts every tab by the newest return request unless another order is chosen', async () => {
    const { host } = renderPage()
    await waitFor(() => host.textContent?.includes('#2'))
    const trigger = () => byText<HTMLButtonElement>(host, '.rr-return-sort button.rr-trigger', '')
    expect(trigger().textContent).toBe('En Yeni İade Talebi')
    // The default order is the server's own: the address and the request name none.
    expect(api.paths).toContain('/returns?limit=20')

    act(() => { trigger().click() })
    const options = Array.from(host.querySelectorAll<HTMLButtonElement>('.rr-return-sort .rr-opt')).map(option => option.textContent)
    expect(options).toEqual(['En Yeni İade Talebi', 'En Eski İade Talebi', 'En Yeni Sipariş', 'En Eski Sipariş'])
    act(() => { byText<HTMLButtonElement>(host, '.rr-return-sort .rr-opt', 'En Eski Sipariş').click() })
    await waitFor(() => api.paths.at(-1) === '/returns?sort=ORDERED_ASC&limit=20')
    expect(trigger().textContent).toBe('En Eski Sipariş')
    await waitFor(() => host.ownerDocument.querySelector('[data-testid="address"]')?.textContent?.includes('sort=ORDERED_ASC'))
  })

  // GET /returns/{id} sends no request date (ReturnDetailView): the facts strip showed it from the row until the claim was
  // read, then dropped it.
  it('keeps the request date of the row in the detail popup once the claim is read', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementation(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string) => {
      if (path.startsWith('/returns?')) return { items: [claim('5', { status: 'APPROVED', requestedAt: '2026-10-11T09:00:00Z' })], nextCursor: null, hasMore: false, totalCount: 1 }
      if (path === '/returns/5') {
        api.paths.push(path)
        return claim('5', { status: 'APPROVED', allowedActions: [], stockDispositionAvailable: false, externalWritesEnabled: true, decisionPending: false, wholeClaimDecision: false, rejectNeedsReturnShipment: false, actionDueAtEstimated: false, customerRequest: null, lines: [] })
      }
      return original(path)
    })
    try {
      const { host } = renderPage()
      await waitFor(() => host.textContent?.includes('#5'))
      act(() => { byText<HTMLButtonElement>(host, 'button.rr-trigger', 'İşlemler').click() })
      act(() => { byText<HTMLButtonElement>(host.ownerDocument.body, '[role="menuitem"]', 'Detaylı Bilgi').click() })
      await waitFor(() => api.paths.includes('/returns/5') && host.ownerDocument.body.querySelector('.rr-facts') !== null && !host.ownerDocument.body.textContent?.includes('İade detayları yükleniyor'))
      expect(host.ownerDocument.body.querySelector('.rr-facts')!.textContent).toContain('Talep Tarihi')
    } finally {
      hubApi.mockImplementation(original)
    }
  })
})

describe('the detail of a return with an earlier decision', () => {
  // Scan row L47-2: a decision whose outcome was never confirmed leaves no hold on the return, so the return says it.
  it('names the earlier decision whose outcome could not be confirmed', async () => {
    const hubApi = (await import('../../../shared/api')).hubApi as unknown as { getMockImplementation(): ((path: string) => Promise<unknown>) | undefined; mockImplementation(fn: (path: string) => Promise<unknown>): void }
    const original = hubApi.getMockImplementation()!
    hubApi.mockImplementation(async (path: string) => {
      if (path.startsWith('/returns?')) return { items: [claim('6', { status: 'ACTION_REQUIRED' })], nextCursor: null, hasMore: false, totalCount: 1 }
      if (path === '/returns/6') return claim('6', { platformCode: 'TRENDYOL', status: 'ACTION_REQUIRED', allowedActions: ['APPROVE', 'REJECT'], stockDispositionAvailable: false, externalWritesEnabled: true, decisionPending: false, unresolvedDecision: { action: 'APPROVE', sentAt: '2026-12-20T09:00:00Z' }, wholeClaimDecision: false, rejectNeedsReturnShipment: false, actionDueAtEstimated: false, customerRequest: null, lines: [] })
      return original(path)
    })
    try {
      const { host } = renderPage()
      await waitFor(() => host.textContent?.includes('#6'))
      act(() => { byText<HTMLButtonElement>(host, 'button.rr-trigger', 'İşlemler').click() })
      act(() => { byText<HTMLButtonElement>(host.ownerDocument.body, '[role="menuitem"]', 'Detaylı Bilgi').click() })
      await waitFor(() => host.ownerDocument.body.textContent?.includes('Önceki Karar Doğrulanamadı.'))
      expect(host.ownerDocument.body.textContent).toContain('20.12.2026 12:00 tarihinde gönderilen onay kararının sonucu Trendyol’dan doğrulanamadı')
    } finally {
      hubApi.mockImplementation(original)
    }
  })
})
