import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, useLocation } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const apiState = vi.hoisted(() => ({ failing: new Set<string>() }))
// GET /reports/payouts (PayoutView), the Hakediş tab's answer; undefined answers with no payout to come.
const payoutState = vi.hoisted(() => ({ answer: undefined as unknown }))
const bootstrapOverride = vi.hoisted(() => ({ connections: true, units: undefined as Record<string, number> | null | undefined, due: 3 as number | null, cancelled: [2, 1] }))

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  const respond = async (path: string) => {
    const route = path.split('?')[0]
    // '/orders/summary?resent': the Yeniden Gönderim card's read alone, not the Bekleyen Siparişler card's.
    if (apiState.failing.has(route) || (path.includes('resentNotShipped') && apiState.failing.has(`${route}?resent`))) throw new Error(`${route} failed`)
    // The worker's snapshot is a step behind (9 against 4): the Bekleyen card reads the menu badge's /orders/summary instead.
    if (route === '/orders/summary') return { new: 3, processing: 1, pending: 4, resent: 2, pendingByConnection: { ty: 3, hb: 1 }, pendingUnitsByConnection: bootstrapOverride.units === undefined ? { ty: 34, hb: 1 } : bootstrapOverride.units }
    if (
      route === '/dashboard/bootstrap'
    ) return {
      metrics: { pendingOrders: 9, lateOrders: 1, pendingReturns: 2, pendingByConnection: { ty: 9 }, pendingUnitsByConnection: { ty: 90 }, recentJobCount: 1846, deadJobCount: 2, manualReviewJobCount: 1 },
      channels: [{ connectionId: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', status: 'ACTIVE' }, { connectionId: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', status: 'ACTIVE' }]
    }
    if (route === '/dashboard/cancellations') return { stores: [
      { connectionId: 'ty', cancelledOrders: bootstrapOverride.cancelled[0], partialOrders: bootstrapOverride.cancelled[1], cancelledUnits: 4, unknownTimeOrders: 0, unknownTimeUnits: 0 },
      { connectionId: 'hb', cancelledOrders: 0, partialOrders: 0, cancelledUnits: 0, unknownTimeOrders: 1, unknownTimeUnits: 3 },
    ] }
    if (route === '/invoice-workspace/summary') return { dueSoonCount: bootstrapOverride.due ?? undefined, uninvoicedCount: 7 }
    if (route === '/products/summary') return { totalCount: 10, activeCount: 8, outOfStockCount: 1, lowStockCount: 2 }
    if (route === '/dashboard/integration-matrix') return [{ connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Trendyol', externalStoreId: '9999', status: 'ACTIVE', cells: {}, issue: 'Son sipariş çekimi hata verdi' }]
    if (route === '/dashboard/performance') return { from: '2026-10-01', to: '2026-10-31', previousFrom: '2026-09-01', previousTo: '2026-09-30', current: [], previous: [], channels: [], partialDay: false, currentEnd: '2026-10-31T20:59:59Z' }
    if (route === '/reports/payouts') return payoutState.answer ?? payoutAnswer(null, [], true)
    if (route.endsWith('/instant-notifications')) return { state: 'UNSUPPORTED', endpoint: null, registeredAt: null, lastReceivedAt: null, receivedLast24Hours: 0, message: null }
    throw new Error(`unhandled ${path}`)
  }
  return {
    ...original,
    hubApi: vi.fn(respond),
    hubPoll: vi.fn(respond),
    loadAllPages: vi.fn(async (path: string) => ({ items: path.startsWith('/connections') && bootstrapOverride.connections ? [{ id: 'conn-1', platformCode: 'TRENDYOL', status: 'ACTIVE' }] : [], totalCount: 0 }))
  }
})

function payoutAnswer(next: { day: string; amount: number; platformCode: string } | null, platforms: Array<{ platformCode: string; nextDay: string | null; nextAmount: number | null }>, read: boolean) {
  return {
    today: '2026-12-01', daysBack: 90, expected: 0, expectedRecords: 0, unknown: 0, unknownRecords: 0, earlyPaymentsTaken: 0, earlyPayments: 0, lastPaid: null,
    next: next && {
      key: `next:${next.day}`,
      kind: 'PAYOUT_DAY',
      connectionId: 'ty',
      platformCode: next.platformCode,
      storeName: 'Mağaza',
      region: 'TR_GULF',
      regionName: null,
      day: next.day,
      amount: next.amount,
      linesAmount: null,
      records: 3,
      status: 'EXPECTED',
      estimates: null,
      carried: null
    },
    regions: [], upcoming: [], past: [],
    platforms: platforms.map(item => ({ ...item, expected: 0, records: 0, unknown: 0, pendingDelivery: 0, pendingDeliveryOrders: 0 })),
    coverage: read ? [{ connectionId: 'ty', platformCode: 'TRENDYOL', storeName: 'Mağaza', state: 'READ', lastSyncedAt: null }] : [],
  }
}

import { DashboardPage, knownCount, matrixJobsLink } from './DashboardPage'
import { pendingOrdersQuery } from '../../shared/order-navigation-count'
import { settleWhileBusy } from '../../test/render'

let container: HTMLDivElement
let root: Root
let client: QueryClient

function Address() { const { pathname, search } = useLocation(); return <output>{pathname + search}</output> }
async function render() {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  root = createRoot(container)
  await act(async () => { root.render(<QueryClientProvider client={client}><MemoryRouter><DashboardPage /><Address /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 1, 30)
}

const card = (label: string) => Array.from(container.querySelectorAll('.rr-opcard')).find(item => item.querySelector('small')?.textContent === label)?.querySelector('strong')?.textContent

beforeEach(() => {
  // Only the date is held (timers stay real): the payout days below are always days to come, whatever day the tests run.
  vi.useFakeTimers({ toFake: ['Date'], now: new Date('2026-12-01T09:00:00Z') })
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  apiState.failing = new Set()
  payoutState.answer = undefined
  bootstrapOverride.units = undefined
  bootstrapOverride.due = 3
  bootstrapOverride.cancelled = [2, 1]
  container = document.createElement('div')
  document.body.append(container)
})

afterEach(() => {
  act(() => root.unmount())
  client.clear()
  container.remove()
  vi.useRealTimers()
})

describe('DashboardPage', () => {
  it('its figures count up from nought, as on the other screens; the second figure beside one does not', async () => {
    payoutState.answer = payoutAnswer({ day: '2026-12-03', amount: 1250.5, platformCode: 'TRENDYOL' }, [], true)
    const media = window.matchMedia
    window.matchMedia = (query: string) => ({ ...media(query), matches: false })
    // No frame runs: every figure stays where its counting starts.
    vi.spyOn(window, 'requestAnimationFrame').mockImplementation(() => 1)
    try {
      await render()
      expect(card('Bekleyen Siparişler')).toBe('0Paket | 35 Adet Ürün')
      expect(card('Bugünkü Hakediş') ?? card('Gelecek Hakediş')).toMatch(/^₺0,00/)
      const active = [...container.querySelectorAll('.rr-kc')].find(item => item.querySelector('small')!.textContent === 'Aktif Ürün')!
      expect(active.querySelector('strong')!.textContent).toBe('0')
    } finally {
      window.matchMedia = media
      vi.restoreAllMocks()
    }
  })

  it('shows the counts it read', async () => {
    await render()
    expect(card('Bekleyen Siparişler')).toBe('4Paket | 35 Adet Ürün')
    expect(card('Faturalar')).toBe('7Bekleyen | 3 Yaklaşan')
    expect(container.querySelector('.rr-callout.rr-warn')).toBeNull()
  })

  it('reads a dash without its unit word on every card when no active connection feeds the values', async () => {
    bootstrapOverride.connections = false
    try {
      await render()
      expect(card('Bekleyen Siparişler')).toBe('—')
      expect(card('Faturalar')).toBe('—')
      expect(card('Geciken Siparişler')).toBe('—')
    } finally { bootstrapOverride.connections = true }
  })

  // Geciken Siparişler is bad-toned only with something late; the mock has 1 late and 0 of nothing else bad.
  it('tones the late orders card only when there are late orders', async () => {
    await render()
    const toned = (label: string) => Array.from(container.querySelectorAll('.rr-opcard')).find(item => item.querySelector('small')?.textContent === label)?.classList.contains('rr-bad')
    expect(toned('Geciken Siparişler')).toBe(true)
    expect(toned('Bekleyen İadeler')).toBe(false)
  })

  it('has no separate pending products card', async () => {
    await render()
    expect(Array.from(container.querySelectorAll('.rr-opcard small')).map(label => label.textContent)).toEqual([
      'Bekleyen Siparişler', 'Geciken Siparişler', 'Bekleyen İadeler', 'Faturalar',
      'İptal', 'Yeniden Gönderim', 'Gelecek Hakediş',
    ])
  })

  // Gelecek Hakediş (owner, 1 Dec 2026): the Hakediş tab's Sıradaki Ödeme, the nearest day only, with its date and marketplace.
  it('shows the nearest payout to come with its date and marketplace, and opens the Hakediş tab', async () => {
    // Hepsiburada's own next payout is a later day: only the nearest day's marketplace is named.
    payoutState.answer = payoutAnswer({ day: '2027-12-02', amount: 12345.67, platformCode: 'TRENDYOL' }, [
      { platformCode: 'TRENDYOL', nextDay: '2027-12-02', nextAmount: 12345.67 }, { platformCode: 'HEPSIBURADA', nextDay: '2027-12-07', nextAmount: 900 },
    ], true)
    await render()
    expect(card('Gelecek Hakediş')?.replace(/\s/g, ' ')).toBe('₺12.345,672 Aralık Perşembe | Trendyol')
    const link = container.querySelector<HTMLAnchorElement>('.rr-op-payout')!
    expect(link.getAttribute('href')).toBe('/reports?view=payouts')
    expect(link.querySelectorAll('.rr-op-mp .rr-logo')).toHaveLength(1)
    expect(link.querySelector('.rr-bd')).toBeNull()
  })

  it('adds up two marketplaces paying on the same nearest day, with both logos and a breakdown', async () => {
    payoutState.answer = payoutAnswer({ day: '2027-12-07', amount: 1500, platformCode: 'HEPSIBURADA' }, [
      { platformCode: 'TRENDYOL', nextDay: '2027-12-07', nextAmount: 1000 }, { platformCode: 'HEPSIBURADA', nextDay: '2027-12-07', nextAmount: 500 },
    ], true)
    await render()
    const link = container.querySelector('.rr-op-payout')!
    expect(card('Gelecek Hakediş')?.replace(/\s/g, ' ')).toBe('₺1.500,007 Aralık Salı | 2 Pazaryeri')
    expect(link.querySelectorAll('.rr-op-mp .rr-logo')).toHaveLength(2)
    expect(Array.from(link.querySelectorAll('.rr-bd-r')).map(row => row.textContent?.replace(/\s/g, ' '))).toEqual(['Trendyol₺1.000,00', 'Hepsiburada₺500,00'])
  })

  it('reads a dash, never 0, when no payout is coming, when none is read and when the answer fails', async () => {
    await render()
    expect(card('Gelecek Hakediş')).toBe('—Bekleyen Hakediş Yok')
    act(() => root.unmount()); client.clear()
    payoutState.answer = payoutAnswer(null, [], false)
    await render()
    expect(card('Gelecek Hakediş')).toBe('—Hakediş Kayıtları Okunmadı')
    act(() => root.unmount()); client.clear()
    apiState.failing = new Set(['/reports/payouts'])
    await render()
    expect(card('Gelecek Hakediş')).toBe('—')
  })

  it('the Yeniden Gönderim card shows the waiting resends, opens the Yeniden Gönderimler tab and turns orange while any wait', async () => {
    await render()
    const link = Array.from(container.querySelectorAll('a.rr-opcard')).find(item => item.querySelector('small')?.textContent === 'Yeniden Gönderim')!
    expect(link.getAttribute('href')).toBe('/orders?status=RESENT')
    expect(link.querySelector('strong')?.textContent).toBe('2Paket')
    expect(link.classList.contains('rr-warn')).toBe(true)
    expect(container.querySelector('button.rr-opcard')).toBeNull()
  })

  it("counts today's cancellations, whole and partial, and shows the partial ones beside the number, and lists unknown times apart", async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-11-01T09:00:00Z'))
    try { await render() } finally { vi.useRealTimers() }
    const cancel = Array.from(container.querySelectorAll<HTMLAnchorElement>('a.rr-opcard')).find(item => item.querySelector('small')?.textContent?.startsWith('İptal'))!
    expect(cancel.querySelector('strong')?.firstChild?.textContent).toBe('3')
    expect(cancel.querySelector('.rr-op-partial')?.textContent).toBe('1 Kısmi İptal')
    expect(cancel.getAttribute('href')).toBe('/orders?status=CANCELLED&cancelFrom=2026-11-01&cancelTo=2026-11-01')
    expect(Array.from(cancel.querySelectorAll('.rr-bd-r')).map(row => row.textContent)).toEqual(['Trendyol2 sipariş, 1 kısmi', 'Hepsiburada (Zamanı Bilinmiyor)1 sipariş'])
  })

  // The İptal tab lists whole cancellations only, so every number of the card opens the tab that lists its orders.
  it.each([
    ['only whole ones', [2, 0], { card: 'CANCELLED', row: 'CANCELLED' }],
    ['only partial ones', [0, 4], { card: 'PARTIALLY_CANCELLED', part: 'PARTIALLY_CANCELLED', row: 'PARTIALLY_CANCELLED', rowPart: 'PARTIALLY_CANCELLED' }],
    ['both', [2, 1], { card: 'CANCELLED', part: 'PARTIALLY_CANCELLED', row: 'CANCELLED', rowPart: 'PARTIALLY_CANCELLED' }],
  ])('opens the list that holds the counted cancellations: %s', async (_name, [whole, partial], opens) => {
    bootstrapOverride.cancelled = [whole, partial]
    await render()
    const cancel = Array.from(container.querySelectorAll<HTMLAnchorElement>('a.rr-opcard')).find(item => item.querySelector('small')?.textContent?.startsWith('İptal'))!
    expect(cancel.querySelector('strong')?.firstChild?.textContent).toBe(String(whole + partial))
    expect(container.querySelector('a a')).toBeNull()
    const spots = { card: cancel.querySelector('small'), part: cancel.querySelector('.rr-op-partial'), row: cancel.querySelector('.rr-bd-r > span'), rowPart: cancel.querySelector('.rr-bd-r b span') }
    const listed = { CANCELLED: whole, PARTIALLY_CANCELLED: partial } as Record<string, number>
    const opened: Record<string, string> = {}
    for (const [spot, element] of Object.entries(spots)) {
      if (!element) continue
      act(() => { element.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })) })
      const query = new URLSearchParams(container.querySelector('output')!.textContent!.split('?')[1])
      opened[spot] = query.get('status')!
      expect(listed[opened[spot]]).toBeGreaterThan(0)
      expect([query.get('cancelFrom'), query.get('cancelTo'), query.get('platforms')]).toEqual(['2026-12-01', '2026-12-01', spot.startsWith('row') ? 'TRENDYOL' : null])
      if (spot.endsWith('art')) expect(element.textContent).toMatch(new RegExp(`^${listed[opened[spot]]} `))
    }
    expect(opened).toEqual(opens)
    if (!spots.part) return
    act(() => { spots.card!.dispatchEvent(new MouseEvent('click', { bubbles: true, cancelable: true })) })
    act(() => { spots.part!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
    expect(container.querySelector('output')!.textContent).toContain('status=PARTIALLY_CANCELLED')
  })

  it('shows unread cancellations as unknown, not 0', async () => {
    apiState.failing = new Set(['/dashboard/cancellations'])
    await render()
    expect(card('İptal')).toBe('—')
  })

  it('opens the performance panel on today', async () => {
    await render()
    expect(container.querySelector('.rr-seg [aria-checked="true"]')?.textContent).toBe('Bugün')
    expect(container.querySelector('.rr-pf-h p')?.textContent).toBe('Bugün, Tüm Platformlar')
  })

  const pendingCard = () => Array.from(container.querySelectorAll<HTMLAnchorElement>('a.rr-opcard')).find(item => item.querySelector('small')?.textContent === 'Bekleyen Siparişler')!

  it('reads "N Paket | M Adet Ürün" in one card, splits both by store and opens the pending orders', async () => {
    await render()
    expect(pendingCard().querySelector('strong')?.textContent).toBe('4Paket | 35 Adet Ürün')
    expect(pendingCard().getAttribute('href')).toBe('/orders?status=PENDING')
    expect(Array.from(pendingCard().querySelectorAll('.rr-bd-r')).map(row => row.textContent)).toEqual(['Trendyol3 paket, 34 adet', 'Hepsiburada1 paket, 1 adet'])
  })

  // Owner, 6 Nov 2026: the badge said 13 while the card still said 12 from the worker's snapshot. The card now reads the
  // badge's own query, so a new answer there (a realtime order change, a poll) moves both at once.
  it('shows the menu badge\'s Bekleyen answer, not the dashboard snapshot, and follows it when it changes', async () => {
    await render()
    expect(pendingCard().querySelector('strong')?.textContent).toBe('4Paket | 35 Adet Ürün')
    await act(async () => { client.setQueryData(pendingOrdersQuery.queryKey, { new: 13, processing: 0, pending: 13, pendingByConnection: { ty: 13 }, pendingUnitsByConnection: { ty: 17 } }) })
    await settleWhileBusy(client, 1, 30)
    expect(pendingCard().querySelector('strong')?.textContent).toBe('13Paket | 17 Adet Ürün')
    expect(Array.from(pendingCard().querySelectorAll('.rr-bd-r')).map(row => row.textContent)).toEqual(['Trendyol13 paket, 17 adet'])
  })

  it('leaves the units out while they are unknown, never as 0', async () => {
    bootstrapOverride.units = null
    await render()
    expect(pendingCard().querySelector('strong')?.textContent).toBe('4Paket')
    expect(Array.from(pendingCard().querySelectorAll('.rr-bd-r')).map(row => row.textContent)).toEqual(['Trendyol3 paket', 'Hepsiburada1 paket'])
  })

  it('reads "N Bekleyen | M Yaklaşan" in one wide invoice card that opens the pending invoices', async () => {
    await render()
    const invoice = Array.from(container.querySelectorAll<HTMLAnchorElement>('a.rr-opcard')).find(item => item.querySelector('small')?.textContent === 'Faturalar')!
    expect(invoice.classList.contains('rr-opcard-wide')).toBe(false)
    expect(invoice.getAttribute('href')).toBe('/invoices?tab=UNINVOICED')
    expect(invoice.querySelector('a')).toBeNull()
  })

  it('leaves the due count out while it is unknown, never as 0', async () => {
    bootstrapOverride.due = null
    await render()
    expect(card('Faturalar')).toBe('7Bekleyen')
  })

  it('shows an unread invoice summary or bootstrap as unknown, not 0, and says data is missing', async () => {
    apiState.failing = new Set(['/invoice-workspace/summary', '/dashboard/bootstrap', '/orders/summary'])
    await render()
    expect(card('Faturalar')).toBe('—')
    expect(card('Bekleyen Siparişler')).toBe('—')
    expect(card('Geciken Siparişler')).toBe('—')
    expect(card('Yeniden Gönderim')).toBe('—')
    expect(container.querySelector('.rr-callout.rr-warn')?.textContent).toContain('Bazı rapor verileri alınamadı')
  })

  const kpi = (label: string) => Array.from(container.querySelectorAll('.rr-kc')).find(item => item.querySelector('small')?.firstChild?.textContent === label)!

  it('reads a dash, never 0, on the performance card when its answer fails, and says it could not be read', async () => {
    apiState.failing = new Set(['/dashboard/performance'])
    await render()
    for (const label of ['Satış', 'Toplam Sipariş', 'Ortalama Sepet']) {
      expect(kpi(label).querySelector('strong')?.textContent).toBe('—')
      expect(kpi(label).textContent).not.toMatch(/[0-9]/)
    }
    expect(kpi('Aktif Ürün').querySelector('strong')?.textContent).toBe('8')
    const body = container.querySelector('.rr-pf-body')!.textContent
    expect(body).toContain('Gelir Verisi Okunamadı')
    expect(body).toContain('Kanal Dağılımı Okunamadı')
    expect(body).not.toContain('bulunmuyor')
  })

  it('reads a real 0 on the performance card when the period sold nothing', async () => {
    await render()
    expect(kpi('Satış').querySelector('strong')?.textContent).toBe('₺0')
    expect(kpi('Toplam Sipariş').querySelector('strong')?.textContent).toBe('0Sipariş | 0 Net Adet')
    const body = container.querySelector('.rr-pf-body')!.textContent
    expect(body).toContain('Gelir Verisi Yok')
    expect(body).toContain('Kanal Dağılımı Yok')
  })

  it.each([['Gelecek Hakediş', '/reports/payouts'], ['Yeniden Gönderim', '/orders/summary?resent']])('says data is missing when only the %s card is not read', async (label, route) => {
    apiState.failing = new Set([route])
    await render()
    expect(card(label)).toBe('—')
    expect(card('Bekleyen Siparişler')).toBe('4Paket | 35 Adet Ürün')
    expect(container.querySelector('.rr-callout.rr-warn')?.textContent).toContain('Bazı rapor verileri alınamadı')
  })

  // recentJobCount counts the jobs created in the last 24 hours (DashboardReadService), not the requests they sent.
  it('names the last 24 hours\' count as jobs under the integration matrix', async () => {
    await render()
    expect(container.querySelector('.rr-mx-foot > span')?.textContent?.replace(/\s+/g, ' ')).toBe('Son 24 saatte 1.846 iş, Açıkta kalan: 2 tamamlanamayan, 1 karar bekleyen iş')
  })

  it('opens the failed jobs of the matrix row\'s 7 days and platform', async () => {
    await render()
    const link = Array.from(container.querySelectorAll<HTMLAnchorElement>('.rr-mx-act a')).find(item => item.textContent === 'İncele')!
    expect(link.getAttribute('href')).toBe('/jobs?durum=hata&aralik=7g&platform=trendyol')
  })

  it('keeps a missing count unknown and builds the jobs link with the names İşlem Takibi reads', () => {
    expect(knownCount(false, undefined)).toBeNull()
    expect(knownCount(true, 5)).toBeNull()
    expect(knownCount(false, 0)).toBe(0)
    expect(matrixJobsLink('HEPSIBURADA')).toBe('/jobs?durum=hata&aralik=7g&platform=hepsiburada')
  })
  // Touch screens: the mark beside an operation card's name opens the card's store breakdown in place (owner, 16 Dec 2026:
  // "i çalışmıyor mobilde"; the open list was hidden by a touch-only display: none, see the dashboard-touch-breakdown
  // contract in tests/visual). A tap on the mark never follows the card's link.
  it('opens a card\'s store breakdown from its mark and closes it on a second tap, a tap elsewhere and Esc', async () => {
    await render()
    const opcard = () => Array.from(container.querySelectorAll<HTMLElement>('.rr-opcard')).find(item => item.querySelector('small')?.textContent === 'Bekleyen Siparişler')!
    const mark = () => opcard().querySelector<HTMLElement>('.rr-op-q')!
    const tap = () => { const event = new MouseEvent('click', { bubbles: true, cancelable: true }); act(() => { mark().dispatchEvent(event) }); return event }
    expect(mark().getAttribute('role')).toBe('button')
    expect(mark().tabIndex).toBe(0)
    expect(mark().getAttribute('aria-label')).toBe('Bekleyen Siparişler: mağazalara göre')
    expect(mark().getAttribute('aria-expanded')).toBe('false')
    // The mark names the list it opens, and the list is the card's own.
    const tip = document.getElementById(mark().getAttribute('aria-controls') ?? '-')
    expect(tip?.getAttribute('role')).toBe('tooltip')
    expect(tip?.parentElement).toBe(opcard())
    expect(tip?.textContent).toContain('Trendyol')

    expect(tap().defaultPrevented).toBe(true)
    expect(mark().getAttribute('aria-expanded')).toBe('true')
    expect(opcard().classList.contains('rr-bd-open')).toBe(true)
    tap()
    expect(mark().getAttribute('aria-expanded')).toBe('false')
    expect(opcard().classList.contains('rr-bd-open')).toBe(false)

    tap()
    act(() => { document.body.dispatchEvent(new Event('pointerdown', { bubbles: true })) })
    expect(opcard().classList.contains('rr-bd-open')).toBe(false)

    act(() => { mark().dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })) })
    expect(mark().getAttribute('aria-expanded')).toBe('true')
    act(() => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    expect(mark().getAttribute('aria-expanded')).toBe('false')
    // Only one card is open at a time.
    tap()
    const other = Array.from(container.querySelectorAll<HTMLElement>('.rr-op-q')).find(item => item !== mark())!
    act(() => { other.click() })
    expect(container.querySelectorAll('.rr-opcard.rr-bd-open')).toHaveLength(1)
    expect(mark().getAttribute('aria-expanded')).toBe('false')
  })
})
