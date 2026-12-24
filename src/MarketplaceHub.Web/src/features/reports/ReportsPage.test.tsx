import type { ApiAnswer } from '../../shared/api/api-answer'
import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { type as typeInto, settleWhileBusy } from '../../test/render'
import { queryKeys } from '../../shared/api/query-keys'
import { formatHours, formatPercent, type ReportGroup, type ReportInventory, type ReportSales, type ReportSummary } from './report-format'

const group = (key: string, label: string, values: Partial<ReportGroup> = {}): ReportGroup => ({
  key, label, known: label !== 'Bilinmiyor', isTest: false, orders: 1, soldQuantity: 1, returnedQuantity: 0, returnClaims: 0, returnRate: 0, ordersWithAmount: 1,
  grossSales: 100, netRevenue: 100, estimatedCommission: 0, commissionCoveredRevenue: 0, children: [], split: [], ...values
})
const summary = (values: Partial<ReportSummary> = {}): ReportSummary => ({
  orders: 4, cancelledOrders: 1, cancelRate: 0.2, soldQuantity: 5, returnedQuantity: 1, keptQuantity: 4, returnClaims: 1, returnRate: 0.2, ordersWithAmount: 3,
  grossSales: 350, returnedAmount: 100, netRevenue: 250, averageOrderValue: 116.67, ordersWithoutCity: 1, ordersWithoutAmount: 1, otherCurrencyOrders: 0,
  listAmount: 380, returnedListAmount: 0, discountAmount: 30, soldVariants: 2, vatFreeNetRevenue: 227.27, exchangeClaims: 0, ...values
})
const report: ReportSales = {
  from: '2026-10-01', to: '2026-10-22', previousFrom: '2026-09-09', previousTo: '2026-09-30', granularity: 'day', includesTest: false, generatedAt: '2026-10-22T10:00:00Z', questionTimes: null, dataStartsOn: '2026-01-01',
  summary: summary(), previousSummary: summary({ orders: 2, netRevenue: 200, cancelRate: 0.1 }),
  commission: { coveredRevenue: 200, coverage: 0.8, estimatedCommission: 43, estimatedPayout: 157, effectiveRate: 0.215 },
  cost: { keptQuantity: 4, costedQuantity: 4, coverage: 1, costTotal: 80, costedRevenue: 200, costedSales: 240, keptRevenue: 200, grossProfit: 120, grossMargin: 0.6, profitQuantity: 2, profitCoverage: 0.5, profitRevenue: 200, profitCost: 80, profitCommission: 43, netProfit: 77, netMargin: 0.385, costedVariants: 1 },
  platforms: [
    group('TRENDYOL', 'TRENDYOL', { orders: 3, soldQuantity: 4, netRevenue: 250, grossSales: 350, ordersWithAmount: 3, estimatedCommission: 43, commissionCoveredRevenue: 200, children: [group('c1', 'Ravencia Trendyol')] }),
    group('SHOPIFY', 'SHOPIFY', { ordersWithAmount: 0, grossSales: 0, netRevenue: 0 })
  ],
  cities: [
    group('İstanbul', 'İstanbul', { soldQuantity: 2, returnedQuantity: 1, children: [group('KADIKÖY', 'Kadıköy')], split: [group('TRENDYOL', 'TRENDYOL')] }),
    group('Bilinmiyor', 'Bilinmiyor', { soldQuantity: 3 })
  ],
  timeSeries: [{ start: '2026-10-01', orders: 2, soldQuantity: 3, returnedQuantity: 1, netRevenue: 150, cancelledOrders: 1 }, { start: '2026-10-02', orders: 2, soldQuantity: 2, returnedQuantity: 0, netRevenue: 100, cancelledOrders: 0 }],
  previousTimeSeries: [{ start: '2026-09-09', orders: 1, soldQuantity: 1, returnedQuantity: 0, netRevenue: 100, cancelledOrders: 0 }],
  topProducts: [{ variantId: 'v1', productId: 'p1', title: 'Koltuk Kılıfı', sku: 'KLF-1', brand: 'Ravencia', category: 'Kılıf', soldQuantity: 2, returnedQuantity: 0, returnRate: 0, salesAmount: 200, estimatedCommission: 43, commissionCoveredAmount: 200, modelCode: 'KLF', imageUrl: '/api/v1/files/product-media/a1/content', options: [{ name: 'Kumaş Tipi', value: 'Viskon' }, { name: 'Beden', value: 'M' }, { name: 'Renk', value: 'Siyah' }], netAmount: 200, previousSoldQuantity: 1, available: 7 }],
  topReturned: [],
  rising: [{ variantId: 'v1', productId: 'p1', title: 'Koltuk Kılıfı', imageUrl: null, options: null, available: null, sku: 'KLF-1', brand: 'Ravencia', category: 'Kılıf', soldQuantity: 2, returnedQuantity: 0, returnRate: 0, salesAmount: 200, estimatedCommission: 43, commissionCoveredAmount: 200, modelCode: 'KLF', netAmount: 200, previousSoldQuantity: 1 }],
  falling: [{ variantId: 'v2', productId: 'p2', title: 'Masa Örtüsü', imageUrl: null, options: null, available: null, modelCode: null, sku: 'MSA-1', brand: 'Ravencia', category: 'Örtü', soldQuantity: 0, returnedQuantity: 0, returnRate: null, salesAmount: 0, estimatedCommission: 0, commissionCoveredAmount: 0, netAmount: 0, previousSoldQuantity: 3 }],
  brands: [group('Ravencia', 'Ravencia'), group('Bilinmiyor', 'Bilinmiyor')],
  categories: [group('Kılıf', 'Kılıf')],
  returnReasons: [{ reason: 'Beden uymadı', known: true, count: 1 }],
  cancellations: { cancelledOrders: 1, cancelledQuantity: 1, cancelRate: 0.2, warningRate: 0.02, platforms: [{ key: 'TRENDYOL', label: 'TRENDYOL', orders: 4, cancelledOrders: 1, cancelledQuantity: 1, cancelRate: 0.25 }], reasons: [{ reason: 'Bilinmiyor', known: false, count: 1 }], cancelledAmount: 120 },
  cargo: [{ label: 'Aras Kargo', known: true, packages: 3, share: 1, averageHoursToShip: 24, measuredShip: 1, averageHoursToDeliver: 48, measuredDeliver: 1, lateShipments: 1, measuredLate: 1, lateRate: 1 }],
  heatmap: Array.from({ length: 7 }, (_, day) => Array.from({ length: 24 }, (_, hour) => (day === 3 && hour === 12 ? 3 : 0))),
  platformHeatmaps: [
    { platformCode: 'TRENDYOL', heatmap: Array.from({ length: 7 }, (_, day) => Array.from({ length: 24 }, (_, hour) => (day === 3 && hour === 12 ? 2 : 0))) },
    { platformCode: 'SHOPIFY', heatmap: Array.from({ length: 7 }, (_, day) => Array.from({ length: 24 }, (_, hour) => (day === 3 && hour === 12 ? 1 : 0))) }
  ],
  customers: { identifiedOrders: 3, unidentifiedOrders: 1, uniqueCustomers: 2, repeatCustomers: 1, repeatRate: 0.5, ordersPerCustomer: 1.5 },
  invoices: { buckets: [{ key: 'INVOICED', label: 'Faturalı', packages: 2, amount: 200 }, { key: 'NOT_INVOICED', label: 'Faturasız', packages: 1, amount: 50 }, { key: 'UNKNOWN', label: 'Bilinmiyor', packages: 0, amount: 0 }], platforms: [{ platformCode: 'TRENDYOL', invoiced: 2, notInvoiced: 1, unknown: 0, returned: 0 }] },
  stock: { periodDays: 22, bestSellers: [{ variantId: 'v1', title: 'Koltuk Kılıfı', sku: 'KLF-1', soldQuantity: 2, available: 1, dailyAverage: 0.09, daysLeft: 11.1 }], soldOut: [] },
  channels: [{ id: 'c1', platformCode: 'TRENDYOL', displayName: 'Ravencia Trendyol', isTest: false }, { id: 'c2', platformCode: 'SHOPIFY', displayName: 'Shopify', isTest: false }],
  costs: { source: 'estimate', lastSyncedAt: null, coveredFrom: null, coveredThrough: null, financeOrders: 3, settledOrders: 0, coverage: null, realCostTotal: null, commission: null, cargo: null, lines: [], channels: [], products: [] },
  geography: {
    countries: [group('TR', 'Türkiye', { orders: 3 }), group('SA', 'Suudi Arabistan', { orders: 1, netRevenue: 300, grossSales: 300, split: [group('TRENDYOL', 'TRENDYOL', { netRevenue: 300 })] })],
    previousCities: [group('İstanbul', 'İstanbul', { netRevenue: 50 })], previousCountries: [], abroadOrders: 1
  },
  dataNotes: ['1 siparişte tutar yok (SHOPIFY 1).'],
  // The previous period: 350 of sales, 100 back, 30 of commission and 60 of cost leave 160 of profit.
  previousAccount: {
    commission: { coveredRevenue: 150, coverage: 0.75, estimatedCommission: 30, estimatedPayout: 120, effectiveRate: 0.2 },
    cost: { keptQuantity: 4, costedQuantity: 4, coverage: 1, costTotal: 60, costedRevenue: 150, costedSales: 150, keptRevenue: 150, grossProfit: 90, grossMargin: 0.6, profitQuantity: 2, profitCoverage: 0.5, profitRevenue: 150, profitCost: 60, profitCommission: 30, netProfit: 60, netMargin: 0.4, costedVariants: 1 },
    costs: { source: 'estimate', lastSyncedAt: null, coveredFrom: null, coveredThrough: null, financeOrders: 2, settledOrders: 0, coverage: null, realCostTotal: null, commission: null, cargo: null, lines: [], channels: [], products: [] }
  }
}

// The same period with Trendyol's account statement read: one settled order, one order's cargo billed, two not yet; the
// service fee and the withholding tax estimated for the orders. Beside them, as on 5 Nov 2026, the previous payment day's
// service fee and withholding tax and an advertising budget, dated in the period and tied to none of its orders: they
// are listed apart and taken off the net profit in a line of their own.
const withFinance: ReportSales = {
  ...report,
  costs: {
    source: 'trendyol-finance', lastSyncedAt: '2026-10-22T23:40:00Z', coveredFrom: '2026-07-24T23:39:00Z', coveredThrough: '2026-10-22T23:40:00Z', financeOrders: 3, settledOrders: 1, coverage: 0.3333, realCostTotal: 63.5,
    commission: { real: 20, realOrders: 1, estimatedForSettled: 21.5, estimatedForUnsettled: 21.5, combined: 41.5 },
    cargo: { real: 30, billedOrders: 1, unbilledOrders: 2, averagePerOrder: 98.34, sampleOrders: 40, estimated: 196.68, combined: 226.68, returnBilled: 20, returnBilledOrders: 1, returnOperationFees: 5, returnOperationRecords: 1 },
    lines: [
      { category: 'SALE', label: 'Satış', isCost: false, amount: -100, records: 1, orderLinked: -100 },
      { category: 'COMMISSION', label: 'Komisyon', isCost: true, amount: 20, records: 1, orderLinked: 20 },
      { category: 'CARGO', label: 'Kargo', isCost: true, amount: 30, records: 1, orderLinked: 30 },
      { category: 'SERVICE_FEE', label: 'Platform hizmet bedeli', isCost: true, amount: 12.5, records: 0, orderLinked: 0, estimated: 12.5 },
      { category: 'STOPPAGE', label: 'Stopaj', isCost: true, amount: 1, records: 0, orderLinked: 0, estimated: 1 }
    ],
    unlinked: [
      { category: 'SALE', label: 'Satış', isCost: false, amount: -80, records: 1 },
      { category: 'SERVICE_FEE', label: 'Platform hizmet bedeli', isCost: true, amount: 1079.54, records: 4 },
      { category: 'STOPPAGE', label: 'Stopaj', isCost: true, amount: 448.01, records: 1 },
      { category: 'ADVERTISING', label: 'Reklam', isCost: true, amount: 5000, records: 1 }
    ],
    unlinkedTotal: 6527.55,
    channels: [], products: []
  }
}

const requests = vi.hoisted(() => [] as string[])
// The small reads that fail in a test (profit-rate, ad-report).
const failing = vi.hoisted(() => new Set<string>())
// The connections the cards' data source reads: undefined (not read) unless a test sets them.
const connectionsFixture = vi.hoisted(() => ({ items: undefined as Array<{ id: string; platformCode: string; status: string }> | undefined }))
const fixture = vi.hoisted(() => ({ current: null as ReportSales | null }))
// Trendyol's ad report: none uploaded unless a test sets one.
const adReports = vi.hoisted(() => ({ current: { reports: [] as unknown[], stores: [{ connectionId: 'c1', storeName: 'Ravencia Trendyol' }], totals: null as unknown } }))
const payouts: ApiAnswer<'getReportsPayouts'> = {
  paidUnread: 0, paidUnreadRecords: 0, otherCurrencies: null,
  today: '2026-11-04', daysBack: 90, expected: 1180, expectedRecords: 3, unknown: 240, unknownRecords: 1, earlyPaymentsTaken: 0, earlyPayments: 0, pendingDelivery: 1450.5, pendingDeliveryOrders: 3,
  next: { key: 'next:2026-11-05', kind: 'PAYOUT_DAY', connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region: 'TR_GULF', regionName: null, day: '2026-11-05', amount: 880, linesAmount: null, records: 2, status: 'EXPECTED', estimates: null, carried: null },
  lastPaid: { key: 'payout:store-1:78500001', kind: 'PAYOUT', connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region: 'TR_GULF', regionName: 'Türkiye', day: '2026-10-29', amount: 950, linesAmount: 950, records: 4, status: 'PAID', estimates: null, carried: null },
  platforms: [{ platformCode: 'TRENDYOL', expected: 1080, records: 3, nextDay: '2026-11-05', nextAmount: 780, unknown: 240, pendingDelivery: 1450.5, pendingDeliveryOrders: 3 }, { platformCode: 'PAZARAMA', expected: 100, records: 1, nextDay: '2026-11-05', nextAmount: 100, unknown: 0, pendingDelivery: 0, pendingDeliveryOrders: 0 }],
  regions: [{ region: 'TR_GULF', expected: 780, records: 2, nextDay: '2026-11-05', nextAmount: 780, unknown: 240, pendingDelivery: 1050.5, pendingDeliveryOrders: 2 }, { region: 'EUROPE', expected: 400, records: 1, nextDay: '2026-11-12', nextAmount: 400, unknown: -50, pendingDelivery: 400, pendingDeliveryOrders: 1 }],
  upcoming: [
    { key: 'due:store-1:2026-11-05:TR_GULF', kind: 'PAYOUT_DAY', connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region: 'TR_GULF', regionName: null, day: '2026-11-05', amount: 780, linesAmount: null, records: 2, status: 'EXPECTED', estimates: null, carried: null },
    { key: 'due:store-3:2026-11-05:NONE:DUE_DAY', kind: 'DUE_DAY', connectionId: 'store-3', platformCode: 'PAZARAMA', storeName: 'Pazarama', region: 'NONE', regionName: null, day: '2026-11-05', amount: 100, linesAmount: null, records: 1, status: 'EXPECTED', estimates: null, carried: null },
    { key: 'due:store-1:2026-11-12:EUROPE:DUE_DAY', kind: 'DUE_DAY', connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region: 'EUROPE', regionName: null, day: '2026-11-12', amount: 400, linesAmount: null, records: 1, status: 'EXPECTED', estimates: null, carried: null },
    { key: 'due:store-1:2026-11-04:EUROPE:OVERDUE', kind: 'OVERDUE', connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region: 'EUROPE', regionName: null, day: '2026-11-04', amount: 240, linesAmount: null, records: 1, status: 'EXPECTED', estimates: null, carried: null }
  ],
  past: [{ key: 'payout:store-1:78500001', kind: 'PAYOUT', connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', region: 'TR_GULF', regionName: 'Türkiye', day: '2026-10-29', amount: 950, linesAmount: 950, records: 4, status: 'PAID', estimates: null, carried: null }],
  coverage: [{ connectionId: 'store-1', platformCode: 'TRENDYOL', storeName: 'Ravencia', state: 'READ', lastSyncedAt: '2026-11-04T09:00:00Z' }, { connectionId: 'store-2', platformCode: 'PTTAVM', storeName: 'PTT', state: 'NOT_SUPPORTED', lastSyncedAt: null }]
}
const payoutLines: ApiAnswer<'getReportsPayoutsLines'> = { items: [{ externalId: '725041340', connectionId: 'store-1', platformCode: 'TRENDYOL', transactionType: 'Satış', category: 'SALE', transactionDate: '2026-10-20T10:00:00Z', dueDay: '2026-11-05',
  orderNumber: '10234', invoiceNumber: 'DCF2026000123', country: 'Türkiye', region: 'TR_GULF', gross: 1000, commission: 200, net: 800, status: 'EXPECTED', paymentOrderId: null, barcode: 'MZ042DSS14', currency: 'TRY' }], totalCount: 1, page: 0, pageSize: 100, net: 800, nextCursor: null, hasMore: false }

vi.mock('../../shared/api', () => ({
  loadAllPages: vi.fn(async () => { if (!connectionsFixture.items) throw new Error('connections not read'); return { items: connectionsFixture.items, nextCursor: null, hasMore: false } }),
  hubApi: vi.fn(async (path: string) => {
    requests.push(path)
    if (path.startsWith('/reports/sales?')) return fixture.current
    if (path.startsWith('/reports/stock?')) return inventory
    // The last three whole months' real profit on cost, worked out on the server (1.5875 is this report's own account).
    if (path.startsWith('/reports/profit-rate') && failing.has('profit-rate')) throw new Error('Sunucu yanıt vermedi.')
    if (path === '/reports/ad-report' && failing.has('ad-report')) throw new Error('Sunucu yanıt vermedi.')
    if (path.startsWith('/reports/profit-rate')) return { months: [{ from: '2026-08-01', to: '2026-08-31', rate: 1.5875 }, { from: '2026-09-01', to: '2026-09-30', rate: 1.5875 }, { from: '2026-10-01', to: '2026-10-31', rate: 1.5875 }] }
    if (path.startsWith('/reports/payouts/lines?')) return payoutLines
    if (path.startsWith('/reports/payouts?')) return payouts
    if (path === '/reports/ad-report') return adReports.current
    throw new Error(`Test API fixture does not handle ${path}`)
  })
}))

import { ReportsPage } from './ReportsPage'

let container: HTMLDivElement | null = null
let root: Root | null = null
let client: QueryClient | null = null

async function open(search = '', data: ReportSales = report, role?: string) {
  ;(globalThis as typeof globalThis & { IS_REACT_ACT_ENVIRONMENT: boolean }).IS_REACT_ACT_ENVIRONMENT = true
  fixture.current = data
  container = document.createElement('div')
  document.body.append(container)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  if (role) client.setQueryData(queryKeys.me(), { role })
  root = createRoot(container)
  await act(async () => { root!.render(<QueryClientProvider client={client!}><MemoryRouter initialEntries={[`/reports${search}`]}><ReportsPage /></MemoryRouter></QueryClientProvider>) })
  await settleWhileBusy(client, 1, 15)
  return container
}

const selectedTab = (page: HTMLElement) => page.querySelector('.reports-tabs [role="tab"][aria-selected="true"]')?.textContent ?? ''
const body = (page: HTMLElement) => page.querySelector('.reports-body')?.textContent ?? ''
const texts = (page: HTMLElement, selector: string) => [...page.querySelectorAll(selector)].map(item => item.textContent ?? '')
// A metric card's rows as "name value", without the explanation shown under the pointer.
// A figure card's large figure as "name value", its tiles as "name value", and a tile's explanation.
const heroCard = (page: HTMLElement, card: string) => page.querySelector(`.reports-hero-card.is-${card}`)!
const hero = (page: HTMLElement, card: string) => `${heroCard(page, card).querySelector('.reports-hero-value strong')?.textContent} / ${heroCard(page, card).querySelector('.reports-hero-aside')?.textContent}`
const heroTiles = (page: HTMLElement, card: string) => [...heroCard(page, card).querySelectorAll('.reports-hero-row')].map(row => `${row.querySelector('.reports-hero-row-label')?.textContent} ${row.querySelector('strong')?.textContent}`)
const tipOf = (page: HTMLElement, card: string, label: string) => [...heroCard(page, card).querySelectorAll('.reports-hero-rows > li')].find(item => item.querySelector('.reports-hero-row-label')?.textContent === label)?.querySelector('.reports-hover-tip')?.textContent
// The bridge's rows as "name amount", without their explanations.
// The Kargo line's explanation in Masraf Kalemleri.
const cargoTip = (page: HTMLElement) => [...page.querySelectorAll('.reports-costlines li')].find(line => line.textContent?.startsWith('Kargo'))?.querySelector('.reports-hover-tip')?.textContent
const bridgeRows = (page: HTMLElement) => [...page.querySelectorAll('.reports-bridge > li')].map(row => `${row.querySelector('.reports-bridge-label')?.textContent ?? ''} ${row.querySelector('b')?.textContent ?? ''}`)

// The page works its periods out from today in Istanbul, so every test runs on one pinned clock (only Date is faked, the
// timers stay real): a day on which no two ready periods cover the same days. On the wall clock the suite failed on the
// 30th of a month in Istanbul (Bu Ay and Son 30 Gün are then the same days, so the click asks for nothing new) and around
// midnight on a UTC runner. The tests that need another day set their own.
const pinnedNow = '2026-11-20T09:30:00+03:00'
beforeEach(() => { vi.useFakeTimers({ toFake: ['Date'] }); vi.setSystemTime(new Date(pinnedNow)) })
afterEach(() => { act(() => root?.unmount()); client?.clear(); container?.remove(); requests.length = 0; failing.clear(); adReports.current = { reports: [], stores: [{ connectionId: 'c1', storeName: 'Ravencia Trendyol' }], totals: null }; vi.useRealTimers() })

describe('ReportsPage', () => {
  it('asks for the last 30 days and shows the overview: the six figures, the costs, the bridge, the days and the metric cards', async () => {
    const page = await open()
    expect(requests[0]).toMatch(/^\/reports\/sales\?dateFrom=\d{4}-\d{2}-\d{2}&dateTo=\d{4}-\d{2}-\d{2}$/)
    // One account: 350 of sales, 100 back and an estimated commission of 43 taken off, the product cost of 80, 127 of
    // estimated profit (green); its margin over Net Ciro and over the cost; 4 orders against 2, 4 of 5 units kept.
    const figures = texts(page, '.reports-kpis > div')
    expect(figures).toHaveLength(6)
    expect(figures[0]).toContain('Net Ciro')
    // Money in a strip is shown in whole liras, the previous period's too: Net Ciro is the 350 of sales less the 100 back.
    expect(figures[0]).toContain('Net Ciro₺250')
    // Every figure has a short note of real figures under it (owner, 7 Nov 2026); the previous period's figure is in the
    // explanation, so no change chip opens it.
    expect(page.querySelectorAll('.reports-kpis .reports-kpi-note')).toHaveLength(6)
    expect(page.querySelector('.reports-kpis .reports-kpi-delta-toggle')).toBeNull()
    expect(figures[0]).toContain('Toplam ₺350, İade ₺100')
    expect(figures[0]).toContain('Önceki dönem: ₺200')
    expect(figures[1]).toContain('Sipariş başına ₺42')
    expect(figures[3]).toContain('Ürün maliyeti ₺80')
    expect(figures[4]).toContain('1 iptal, sepet ₺117')
    // O5: the overview's Ciro has the returns in it, Net Ciro not; the margin says which amount it is over.
    expect(figures[0]).toContain('iadeler düşülünce kalan')
    expect(figures[2]).toContain("Net kârın Net Ciro'ya oranı")
    // The owner's style (9 Nov 2026): no formula chains, no "Sipariş başına" line in the explanation.
    expect(figures[1]).toContain('Tüm kesintiler, ürün maliyeti ve reklam düşüldükten sonra kalan tahmini kâr. Dökümü Kâr Hesabı\'nda.')
    expect(figures[1]).not.toContain('Sipariş başına: Sipariş Başına Kâr')
    expect(figures[0]).toContain('+%25') // the change is of Net Ciro (250 against 200), not of the total sales (350 against 350)
    expect(figures[1]).toContain('Net Kâr')
    expect(figures[1]).toContain('Net Kâr₺127')
    expect(page.querySelectorAll('.reports-kpis > div')[1].classList.contains('is-good')).toBe(true)
    expect(figures[2]).toContain('%50,8')
    expect(figures[3]).toContain('%158,8')
    expect(figures[4]).toContain('+%100')
    // Satılan Adet: 5 sold (returns not taken off), the 4 kept and 1 return under it; the Satış card leads with it too.
    expect(figures[5]).toContain('Satılan Adet (İade Dahil)5')
    expect(figures[5]).toContain('Net 4, 1 iade')
    expect(figures[5]).toContain('iptaller sayılmaz, iadeler düşülmez')
    // Every figure against the previous period: the profit against its 160, the margin against 80,0 % (160 over 200 of Net Ciro) (a rate's change
    // written in per cent, not points); every change on its own line, so the notes under them start level.
    expect(figures[1]).toContain('−%20,6')
    expect(figures[1]).toContain('Önceki dönem: ₺160')
    expect(figures[2]).toContain('−29,2 puan')
    expect(figures[2]).toContain('Önceki dönem: %80,0')
    expect(page.querySelectorAll('.reports-kpis > div > .reports-kpi-change')).toHaveLength(6)
    // A rate's change is in percentage points, said so ("−29,2 puan"), not a relative "%" like the counts.
    // Masraf Kalemleri: the account's costs (not the returns, which are taken off the sales) and the product cost, largest
    // first, 123 in all (35,1 % of the sales); what is not read without Trendyol's statement is "—", never ₺0.
    const card = page.querySelector('.reports-card-costlines')!
    expect(card.querySelector('.reports-donut-centre')?.textContent).toContain('₺123')
    expect(card.querySelector('.reports-donut-centre')?.textContent).toContain('%35,1')
    const lines = [...card.querySelectorAll('.reports-costlines li')].map(line => [...line.children].slice(1, 4).map(cell => cell.textContent).join(' ').trim())
    expect(lines.slice(0, 2)).toEqual(['Ürün Maliyeti ₺80,00 %65,0', 'Tahmini Komisyon ₺43,00 %35,0'])
    expect(lines.slice(2)).toEqual(['Kargo —', 'Hizmet Bedeli —', 'Stopaj —', 'Reklam —', 'Ceza —', 'Erken Ödeme Kesintisi —', 'Net KDV —'])
    expect(card.textContent).not.toContain('₺0,00')
    // A cost picked beside the ring (by the pointer or the keyboard) is shown in its middle and thickens on the ring.
    await act(async () => { card.querySelector<HTMLButtonElement>('.reports-costlines li:first-child button')!.focus() })
    expect(card.querySelector('.reports-donut-centre')?.textContent).toBe('Ürün Maliyeti₺80Masraf payı %65,0')
    expect(card.querySelector('.reports-donut.has-active .reports-donut-part.is-active')).not.toBeNull()
    await act(async () => { card.querySelector<HTMLButtonElement>('.reports-costlines li:first-child button')!.blur() })
    expect(card.querySelector('.reports-donut-centre')?.textContent).toContain('Toplam Masraf')
    // Kâr Köprüsü: each deduction taken from where the one before ended, down to the same 127.
    expect(bridgeRows(page)).toEqual(['Satış Tutarı ₺350,00', '− İade Edilen Tutar − ₺100,00', '− Pazaryeri Masrafları − ₺43,00', '− Ürün Maliyeti − ₺80,00', 'Tahmini Net Kâr ₺127,00'])
    // A row's explanation is there for the pointer, not printed under it.
    expect(page.querySelector('.reports-bridge > li.is-end .reports-hover-tip')?.textContent).toContain('Net marj %50,8')
    // The sales open their platforms in a window over the page.
    expect(page.querySelector('.reports-journey-modal')).toBeNull()
    await act(async () => { page.querySelector<HTMLButtonElement>('.reports-bridge button[aria-label^="Satış tutarı"]')!.click() })
    expect(page.querySelector('.reports-journey-modal')?.textContent).toContain('Trendyol')
    // Günler: the day columns, the best one marked, and the best day, the average and the days that beat the previous.
    const days = page.querySelector('.reports-card-period')!
    expect(days.querySelector('h2')?.textContent).toBe('Günler')
    expect(days.querySelectorAll('.reports-columns li')).toHaveLength(2)
    expect(days.querySelector('.reports-columns li.is-peak')).not.toBeNull()
    expect(days.querySelector('.reports-period-facts')?.textContent).toContain('1 Ekim, Perşembe')
    expect(days.querySelector('.reports-period-facts')?.textContent).toContain('1 gün önde, 0 gün geride; toplam 1 gün')
    // The figure cards (design A): nine cards, one large figure each with its tiles; the numbers are the metric rows'.
    expect(texts(page, '.reports-hero-card h2')).toEqual(['Satış', 'Sipariş ve Müşteri', 'Kârlılık', 'Pazaryeri Kesintileri', 'Reklam (Trendyol)', 'Kargo ve Teslimat', 'İade', 'İptal', 'Yapılacaklar'])
    // Satılan Adet: 5 sold (returns not taken off), the 4 kept and 1 return in its explanation, 2 variants under it.
    expect(hero(page, 'sales')).toBe('5 adet / 2 farklı varyant')
    expect(heroCard(page, 'sales').querySelector('.reports-hero-head .reports-delta')).not.toBeNull()
    expect(heroCard(page, 'sales').querySelector('.reports-hero-top > .reports-hover-tip')?.textContent).toBe('Satılan AdetDönemde satılan ürün adedi ve satılan farklı varyant sayısı; iptaller sayılmaz, iadeler düşülmez.Önceki dönem: 5')
    expect(heroTiles(page, 'sales')).toEqual(['Net Satılan Adet 4', 'Adet Başına Satış ₺70,00', 'KDV Hariç Net Satış ₺227,27', 'Satıcı İndirimi %7,9'])
    expect(tipOf(page, 'sales', 'Satıcı İndirimi')).toContain('yalnız Trendyol ve Hepsiburada')
    expect(hero(page, 'orders')).toBe('₺116,67 / sepet ortalaması')
    expect(heroTiles(page, 'orders')).toEqual(['Sipariş Başına Adet 1,25', 'Tekrar Gelen Müşteri %50,0', 'Müşteri Başına Sipariş 1,5'])
    expect(hero(page, 'profit')).toBe('— / reklam öncesi marj')
    expect(heroTiles(page, 'profit')).toEqual(['Adet Başına Kâr ₺31,75', 'Sipariş Başına Kâr ₺42,33', 'Adet Başına Maliyet ₺20,00'])
    expect(hero(page, 'fees')).toBe('₺14,33 / sipariş başına')
    // Without Trendyol's statement the cargo and the return cargo are unknown, never ₺0.
    expect(heroTiles(page, 'fees')).toEqual(['Komisyon Oranı %21,5', 'Sipariş Başına Kargo —', 'Adet Başına Kargo —'])
    expect(hero(page, 'ads')).toBe('— / reklam harcaması')
    expect(heroTiles(page, 'ads')).toEqual(['Sipariş Başına Reklam —', 'Reklam Raporu Yüklenmedi'])
    expect(page.querySelector('.reports-hero-card.is-ads')?.textContent).not.toContain('Reklam Cirosu ve ROAS')
    // Without Trendyol's statement there is nothing tied to no order to list.
    expect(page.querySelector('.reports-card-unlinked')).toBeNull()
    // The late share against its 4 % line: a bar with the threshold tick, in the warning colour above it.
    expect(hero(page, 'cargo')).toBe('%100,0 / 1 paket gecikti')
    expect(heroCard(page, 'cargo').querySelector('.reports-hero-badge.is-warn')?.textContent).toBe('eşik %4')
    expect(page.querySelector('.reports-hero-card.is-cargo .reports-hero-value strong.is-warn')).not.toBeNull()
    expect(page.querySelector('.reports-hero-card.is-cargo .reports-hero-bar.is-warn b')).not.toBeNull()
    expect(heroTiles(page, 'cargo')).toEqual(['Kargoya Verme Süresi 24 sa', `Teslim Süresi ${formatHours(48)}`, 'Ölçülen Paket 1'])
    // The amount returned is what the customers paid, the İade Edilen Tutar of the bridge (₺100), not the list price;
    // the change names the previous rate.
    expect(hero(page, 'returns')).toMatch(/^%20,0 \/ önceki dönem %/u)
    expect(page.querySelector('.reports-hero-card.is-returns .reports-delta')?.getAttribute('title')).toMatch(/^Önceki dönem: /)
    expect(heroTiles(page, 'returns')).toEqual(['İade Edilen Adet 1', 'İade Talebi 1', 'İade Edilen Tutar ₺100', 'İade Kargo Bedeli —', 'Yurt Dışı Operasyon İade Bedeli —', 'Toplam İade Maliyeti —', 'En Sık Neden Beden uymadı (%100,0)'])
    expect(hero(page, 'cancels')).toBe('%20,0 / 1 sipariş iptal')
    expect(page.querySelector('.reports-hero-card.is-cancels .reports-hero-value strong.is-warn')).not.toBeNull()
    expect(heroTiles(page, 'cancels')).toEqual(['İptal Edilen Adet 1', 'İptal Edilen Tutar ₺120'])
    // No known cancel reason: no line for it.
    expect(heroCard(page, 'cancels').textContent).not.toContain('En Sık Neden')
    expect(hero(page, 'todo')).toBe('1 / 22 günde faturasız paket')
    expect(page.querySelector('.reports-hero-card.is-todo.is-alert')).not.toBeNull()
    expect(heroTiles(page, 'todo')).toEqual(['Stok Riski 0 ürün', 'Soru Yanıt Süresi —'])
    // Every figure explains itself under the pointer.
    expect(page.querySelectorAll('.reports-hero-card .reports-hover-tip')).toHaveLength(9 + 29)
    // The old cards are gone, and no card repeats another.
    expect(page.querySelector('.reports-journey, .reports-card-summary, .reports-operations, .reports-card-revenue')).toBeNull()
    // One tab per area, each with its headline figure.
    const tabs = [...page.querySelectorAll('.reports-tabs [role="tab"]')].map(tab => tab.textContent)
    expect(tabs.some(tab => tab?.includes('Genel Bakış'))).toBe(true)
    expect(tabs.some(tab => tab?.includes('Operasyon') && tab.includes('%'))).toBe(true)
    expect(page.querySelector('.reports-map-panel')).toBeNull()
  })

  // A made-up report of two campaigns: 3.250,10 spent, 16.000,75 of ad revenue (ROAS 4,92), as of 2 Nov; on 7 Nov it
  // is a campaign total, never the period's figure, kept apart from the statement's ad charge, and old after 7 days.
  it('shows the uploaded Trendyol ad report as a campaign total, with its campaigns in a window', async () => {
    const campaign = (name: string, spent: number, totalRevenue: number) => ({ name, status: 'Yayında', start: '2026-10-20 10:00', end: null, productCount: 3, totalBudget: null, dailyBudget: 500,
      remainingBudget: null, spent, cpcBid: null, actualCpc: null, clicks: 900, impressions: 50000, directSales: 2, indirectSales: 9, totalSales: 11, directRevenue: null, indirectRevenue: null, totalRevenue, roas: Math.round(totalRevenue / spent * 100) / 100 })
    const totals = { spent: 3250.1, revenue: 16000.75, directRevenue: 3500.5, indirectRevenue: 12500.25, roas: 4.92, clicks: 1800, impressions: 100000, cpc: 1.81, ctr: 0.018, sales: 22, directSales: 7, indirectSales: 15 }
    adReports.current = { reports: [{ id: 'r1', connectionId: 'c1', storeName: 'Ravencia Trendyol', fileName: 'Ürün Reklamları Raporum - 02.11.2026-09.00.xlsx', exportedAt: new Date(Date.now() - 10.5 * 86_400_000).toISOString(),
      exportedAtFromFileName: true, uploadedAt: '2026-11-02T07:00:00Z', campaigns: [campaign('Ürün-A', 2000, 6000.75), campaign('Ürün-B', 1250.1, 10000)],
      totals }],
      stores: [{ connectionId: 'c1', storeName: 'Ravencia Trendyol' }], totals }
      const page = await open()
      await settleWhileBusy(client, 1, 30)
      expect(heroTiles(page, 'ads')).toEqual(['Sipariş Başına Reklam —', 'ROAS (kampanya) 4,92', 'Reklam Cirosu (Kampanya) ₺16.001'])
      // Older than 7 days: in the warning colour.
      expect(heroCard(page, 'ads').querySelectorAll('.reports-hero-row strong.is-warn')).toHaveLength(2)
      expect(tipOf(page, 'ads', 'ROAS (kampanya)')).toContain('seçili dönemin rakamı değildir')
      await act(async () => { [...heroCard(page, 'ads').querySelectorAll<HTMLButtonElement>('.reports-hero-row')].find(tile => tile.textContent?.includes('ROAS'))!.click() })
      const modal = page.querySelector('.reports-ad-modal')!
      expect(modal.textContent).toContain('Kampanya toplamı')
      expect(modal.textContent).toContain('10 gün önce alındı')
      expect([...modal.querySelectorAll('.reports-ad-figures dt')].map(item => item.textContent)).toEqual(['Harcanan', 'Reklam Cirosu', 'ROAS', 'TBM', 'Tıklanma Oranı', 'Reklamla Satılan'])
      expect([...modal.querySelectorAll('.reports-ad-campaigns tbody tr')].map(item => item.textContent)).toEqual(['Ürün-AYayında₺2.000,00₺6.000,753,00', 'Ürün-BYayında₺1.250,10₺10.000,008,00'])
      expect(modal.textContent).toContain('toplanmaz')
  })

  it('shows the questions\' average answer time, Trendyol and Hepsiburada only', async () => {
    const page = await open('', { ...report, questionTimes: { answered: 12, waiting: 2, averageHours: 3.5, medianHours: 2, platforms: ['TRENDYOL', 'HEPSIBURADA'] } })
    expect(heroTiles(page, 'todo')[1]).toBe(`Soru Yanıt Süresi ${formatHours(3.5)}`)
    expect(tipOf(page, 'todo', 'Soru Yanıt Süresi')).toContain('12 yanıtta ölçüldü')
    expect(tipOf(page, 'todo', 'Soru Yanıt Süresi')).toContain('yalnız Trendyol ve Hepsiburada')
  })

  it('takes commission, cargo and fees from Trendyol\'s statement, real plus estimated, and names what is not read', async () => {
    const page = await open('', withFinance)
    // The statement's lines: commission 41,50, cargo 226,68, the service fee and the withholding tax; the categories it
    // has no record of are at zero, the VAT is not worked out.
    const lines = [...page.querySelectorAll('.reports-costlines li')].map(line => [...line.children].slice(1, 3).map(cell => cell.textContent).join(' '))
    // The deductions tied to no order (advertising 5.000, the service fee 1.079,54 and withholding tax 448,01 not shared
    // over their orders yet) are in their own category's line (owner, 7 Nov 2026: no separate card), so the ring holds
    // every cost Net Kâr takes off; the returns are taken off the sales apart: 350 − 100 − 6.889,23 = −6.639,23.
    expect(lines).toEqual(['Reklam ₺5.000,00', 'Hizmet Bedeli ₺1.092,04', 'Stopaj ₺449,01', 'Kargo ₺226,68', 'Ürün Maliyeti ₺80,00', 'Komisyon ₺41,50', 'Net KDV —'])
    expect(page.querySelector('.reports-card-costlines .reports-donut-centre')?.textContent).toContain('₺6.889')
    const feeTip = [...page.querySelectorAll('.reports-costlines li')].find(line => line.textContent?.startsWith('Hizmet Bedeli'))?.querySelector('.reports-hover-tip')?.textContent
    expect(feeTip).toBe('Hizmet BedeliPazaryerlerinin sipariş ya da satış başına aldığı hizmet bedeli; kesinleşmeyenlerde tahmini.')
    expect(cargoTip(page)).toContain('faturası gelmeyenlerde tahmini')
    // The bridge takes the same figures: 350 − 100 − 226,68 − 1.133,54 (commission 41,50 and the service fee 1.092,04) −
    // 449,01 of withholding tax (the ring's, 7 Nov 2026) − 80 − 5.000 of advertising (owner, 5 Nov 2026: every expense is
    // off the net profit) = −6.639,23, a loss, in red, on the bridge and the strip.
    expect(bridgeRows(page)).toEqual(['Satış Tutarı ₺350,00', '− İade Edilen Tutar − ₺100,00', '− Kargo − ₺226,68', '− Pazaryeri Masrafları − ₺1.133,54', '− Stopaj − ₺449,01', '− Ürün Maliyeti − ₺80,00',
      '− Reklam ve Diğer Kesintiler − ₺5.000,00', 'Tahmini Zarar − ₺6.639,23'])
    expect(page.querySelector('.reports-bridge > li.is-end.is-negative')).not.toBeNull()
    // Shopify is costed from its own settings (cargo, card fees) on the server, so nothing is left out for it.
    expect(page.querySelector('.reports-bridge > li.is-end .reports-hover-tip')?.textContent).not.toContain('kargo ve hizmet bedeli')
    // Every unit carries a cost and every platform's costs are read, so nothing is listed under the bridge.
    expect(texts(page, '.reports-card-bridge .reports-bridge-gaps > div')).toEqual([])
    const loss = page.querySelectorAll('.reports-kpis > div')[1]
    expect(loss.classList.contains('is-bad')).toBe(true)
    expect(loss.textContent).toContain('Tahmini Zarar')
    expect(loss.textContent).toContain('− ₺6.639')
    // A loss is called a loss in its tip too, not "kalan tahmini kâr".
    expect(loss.querySelector('.reports-hover-tip')?.textContent ?? loss.textContent).toContain('satışı aşan tahmini zarar')
    expect(page.querySelector('.reports-bridge > li.is-end .reports-hover-tip')?.textContent).toContain('satışı aşan tahmini zarar')
    // The previous period read no statement, so its profit is not set against this one.
    expect(loss.textContent).toContain('Önceki dönem: —')
    expect(loss.querySelector('.reports-delta')?.textContent).toBe('—')
    expect(loss.querySelector('.reports-delta')?.getAttribute('title')).toBe('İki dönem karşılaştırılamıyor')
    // The advertising spend is told from the deductions tied to no order.
    expect(hero(page, 'ads')).toBe('₺5.000 / sınır %5')
    // TACoS: the spend over Trendyol's net revenue (₺250), not every platform's.
    expect(heroCard(page, 'ads').querySelector('.reports-hero-badge.is-warn')?.textContent).toBe(`payı ${formatPercent(5000 / 250)}`)
    expect(heroCard(page, 'ads').querySelector('.reports-hero-value strong.is-warn')).not.toBeNull()
    // The spend over Trendyol's 3 orders with an amount; the margin before it gives the advertising back to the profit.
    expect(heroTiles(page, 'ads')[0]).toBe('Sipariş Başına Reklam ₺1.667')
    expect(hero(page, 'profit')).toMatch(/^−?%-?[\d.,]+ \/ reklam öncesi marj$/u)
    // The commission (41,50) and the service fee and withholding tax (1.092,04 + 449,01) over 3 orders, as on the bridge.
    expect(hero(page, 'fees')).toBe('₺527,52 / sipariş başına')
    // The billed return cargo (20) and the return operation fee (5), Trendyol's only, apart and in all on the İade card;
    // Kesintiler no longer repeats them and shows the cargo per kept unit beside the cargo per order.
    expect(heroTiles(page, 'returns').slice(3, 6)).toEqual(['İade Kargo Bedeli ₺20,00', 'Yurt Dışı Operasyon İade Bedeli ₺5,00', 'Toplam İade Maliyeti ₺25,00'])
    expect(tipOf(page, 'returns', 'Toplam İade Maliyeti')).toContain('yalnız Trendyol')
    expect(heroTiles(page, 'fees').join(' ')).not.toContain('İade')
    expect(heroTiles(page, 'fees')[2]).toMatch(/^Adet Başına Kargo ₺/u)
    expect(tipOf(page, 'fees', 'Adet Başına Kargo')).toContain('Müşteride kalan bir ürüne düşen ortalama kargo')
    // No separate card for them on the overview, and no "siparişe bağlı olmayan" anywhere on it.
    expect(page.querySelector('.reports-card-unlinked')).toBeNull()
    expect(page.querySelector('.reports-overview')?.textContent?.toLocaleLowerCase('tr')).not.toContain('siparişe bağlı olmayan')
    expect(heroTiles(page, 'fees')[1]).toBe('Sipariş Başına Kargo ₺75,56')

    await act(async () => { page.querySelector<HTMLButtonElement>('[aria-label="Kâr Köprüsü: Tümünü Gör"]')!.click() })
    expect(selectedTab(page)).toContain('Kârlılık')
    // The strip: the revenue, the part with a cost, then the same net profit as the overview's (the
    // unlinked deductions taken off) and its rates; no second "what is left" figure on another basis.
    const strip = texts(page, '.reports-kpis > div')
    expect(strip).toHaveLength(5)
    ;['Net Ciro₺250', 'Maliyeti Olan Ciro₺200', 'Tahmini Zarar− ₺6.639', 'Net Kâr / Satış Fiyatı Oranı− %2.655,7', 'Net Kâr / Ürün Maliyeti Oranı− %8.299,0']
      .forEach((figure, index) => expect(strip[index]).toContain(figure))
    expect(page.querySelector('.reports-kpis')?.textContent).not.toContain('Hakediş')
    // Kâr Hesabı: the deductions tied to no order on a line of their own before the result, which agrees with the strip.
    const ledger = [...page.querySelectorAll('.reports-ledger-panel .reports-ledger')][0]
    const rows = [...ledger.querySelectorAll(':scope > div')].map(row => `${row.querySelector('dt .reports-tip-label')?.textContent ?? ''} ${row.querySelector('dd')?.textContent ?? ''}`)
    expect(rows.slice(-2)).toEqual(['Reklam ve Diğer Kesintiler − ₺5.000,00', 'Tahmini Zarar − ₺6.639,23'])
    // The commission's rate and coverage, once in the strip, are under the account's commission row.
    expect(ledger.textContent).toContain('Ortalama komisyon oranı')
    expect(ledger.textContent).toContain('maliyeti girili')
    expect(body(page)).toContain('Trendyol Cari Hesap Kalemleri')
    expect(body(page)).toContain('Masraf Değil')
    // The deductions tied to no order are shown on Kârlılık too, and the statement puts them in their own column.
    expect(page.querySelector('.reports-card-unlinked h2')?.textContent).toBe('Reklam ve Diğer Kesintiler')
    expect(page.querySelector('.reports-card-unlinked .reports-unlinked > .is-total')?.textContent).toContain('₺5.000,00')
    const statement = [...page.querySelectorAll('.reports-panel')].find(panel => panel.textContent?.includes('Trendyol Cari Hesap Kalemleri'))!
    expect([...statement.querySelectorAll('thead th')].map(cell => cell.textContent?.trim())).toEqual(expect.arrayContaining(['Siparişlere Ait', 'Siparişe Bağlı', 'Tahmini', 'Siparişsiz']))
    const adRow = [...statement.querySelectorAll('tbody tr')].find(row => row.textContent?.startsWith('Reklam'))!
    expect([...adRow.querySelectorAll('td')].map(cell => cell.textContent)).toEqual(['Reklam', '₺0,00', '₺0,00', '₺0,00', '₺5.000,00', '1'])
    const feeRow = [...statement.querySelectorAll('tbody tr')].find(row => row.textContent?.startsWith('Hizmet Bedeli'))!
    expect([...feeRow.querySelectorAll('td')].map(cell => cell.textContent)).toEqual(['Hizmet Bedeli', '₺12,50', '₺0,00', '₺12,50', '₺1.079,54', '4'])
    // Another marketplace is picked above the statement; its statement is not read yet, so the card says so.
    await act(async () => { [...page.querySelectorAll<HTMLButtonElement>('.reports-segmented button')].find(button => button.textContent === 'Shopify')!.click() })
    expect(body(page)).toContain('Shopify Cari Hesap Kalemleri')
    expect(body(page)).toContain('Shopify cari hesabı henüz okunmuyor')
  })

  // Owner, 18 Nov 2026: an exchange is no return, yet the report counts it on its own row instead of losing it.
  it('shows the exchange claims on their own row of the return card, and no row without any', async () => {
    const page = await open('', { ...report, summary: summary({ exchangeClaims: 2 }) })
    expect(heroTiles(page, 'returns')).toContain('Değişim Talebi 2')
    expect(heroTiles(page, 'returns')).toContain('İade Talebi 1')
    const none = await open('', report)
    expect(heroTiles(none, 'returns').some(tile => tile.startsWith('Değişim Talebi'))).toBe(false)
  })

  it('says which cargo is a return\'s estimate and which could not be estimated', async () => {
    const costs = withFinance.costs!
    const page = await open('', { ...withFinance, costs: { ...costs, cargo: { ...costs.cargo!, unbilledReturns: 1, unestimatedOrders: 1 } } })
    const tip = cargoTip(page) ?? ''
    expect(tip).toContain('Siparişlerin ve iadelerin kargo ücreti')
    expect(tip).toContain('Tahmin edilemeyen kargo düşülmedi')
  })

  it('counts a deduction invoice of an unnamed kind among the Kesintiler', async () => {
    const costs = withFinance.costs!
    const page = await open('', { ...withFinance, costs: { ...costs, realCostTotal: 68, lines: [...costs.lines,
      { category: 'OTHER_DEDUCTION', label: 'Diğer kesinti', isCost: true, amount: 4.5, records: 1, orderLinked: 4.5 }] } })
    // It has its own line among the costs, and only when there is one (the other tests list none).
    const lines = [...page.querySelectorAll('.reports-costlines li')].map(line => [...line.children].slice(1, 3).map(cell => cell.textContent).join(' '))
    expect(lines).toContain('Diğer Kesintiler ₺4,50')
    // A kind no order carries: with the advertising on the bridge, not among the marketplace's fees.
    expect(bridgeRows(page)).toContain('− Pazaryeri Masrafları − ₺1.133,54')
    expect(bridgeRows(page)).toContain('− Reklam ve Diğer Kesintiler − ₺5.004,50')
  })

  it('compares the profit with a previous period worked out alike, its deductions tied to no order taken off too', async () => {
    // The previous period: the same sales and costs, with ten times the deductions tied to no order: −111,68 − 65.275,50
    // = −65.387,18 against this period's −111,68 − 6.527,55 = −6.639,23.
    const costs = withFinance.costs!
    const page = await open('', { ...withFinance, previousSummary: withFinance.summary,
      previousAccount: { commission: withFinance.commission, cost: withFinance.cost, costs: { ...costs, unlinked: costs.unlinked!.map(line => ({ ...line, amount: line.amount * 10 })), unlinkedTotal: 65275.5 } } })
    const loss = page.querySelectorAll('.reports-kpis > div')[1]
    expect(loss.textContent).toContain('− ₺6.639')
    expect(loss.textContent).toContain('Önceki dönem: − ₺65.387')
  })

  it('draws the cost ring to the total it writes, the net VAT to pay among its slices', async () => {
    const page = await open('', { ...withFinance, costs: { ...withFinance.costs!, netVat: { salesVat: 60, productCostVat: 10, expenseVat: 30, net: 20 } } })
    // 226,68 cargo + 100 returns + 80 cost + 41,50 commission + 12,50 fee + 1 withholding + 20 VAT = 481,68, and the
    // 6.527,55 tied to no order in their lines: 7.009,23, what Net Kâr takes off the 350 of sales.
    const card = page.querySelector('.reports-card-costlines')!
    expect(card.querySelector('.reports-donut-centre')?.textContent).toContain('₺6.909')
    const shares = [...card.querySelectorAll('.reports-costlines li em')].map(cell => cell.textContent).filter(Boolean)
    expect(shares).toContain('%0,3')
    expect(shares.reduce((sum, text) => sum + Number(text!.replace('%', '').replace(',', '.')), 0)).toBeCloseTo(100, 0)
  })

  it('shows one figure for each cost on Masraf Kalemleri, Kâr Köprüsü and Net Kâr, the stopaj tied to no order included', async () => {
    // 7 Nov 2026: the ring's Stopaj held the 448,01 charged in the period tied to no order, the bridge's only the orders'
    // 1, so the same name showed two numbers. A carried-forward VAT is no slice of the ring and is added back.
    const page = await open('', { ...withFinance, costs: { ...withFinance.costs!, netVat: { salesVat: 22.73, productCostVat: 7.27, expenseVat: 68.63, net: -53.17 } } })
    const ring = new Map([...page.querySelectorAll('.reports-costlines li')].map(line => [line.querySelector('.reports-tip-label')?.textContent ?? '', line.querySelector('b')?.textContent ?? '']))
    const bridge = new Map([...page.querySelectorAll('.reports-bridge > li')].map(row => [row.querySelector('.reports-bridge-label')?.textContent?.replace(/^[−+] /u, '') ?? '', row.querySelector('b')?.textContent?.replace(/^[−+] /u, '') ?? '']))
    for (const name of ['Stopaj', 'Kargo', 'Ürün Maliyeti']) expect(bridge.get(name), name).toBe(ring.get(name))
    // The returns are taken off the sales on the bridge, not drawn as a cost on the ring.
    expect(ring.get('İade Edilen Tutar')).toBeUndefined()
    const tl = (text: string | null | undefined) => Number((text ?? '').replace(/[^\d,−-]/gu, '').replace('−', '-').replace(/\./gu, '').replace(',', '.'))
    // Pazaryeri Masrafları is the ring's commission and service fee; Reklam ve Diğer Kesintiler its advertising.
    expect(tl(bridge.get('Pazaryeri Masrafları'))).toBeCloseTo(tl(ring.get('Komisyon')) + tl(ring.get('Hizmet Bedeli')), 2)
    expect(tl(bridge.get('Reklam ve Diğer Kesintiler'))).toBeCloseTo(tl(ring.get('Reklam')), 2)
    // Satış Tutarı − the returns (100) − the ring's lines + the VAT carried forward = the bridge's result, to the kuruş.
    const slices = [...ring.entries()].filter(([name]) => name !== 'Net KDV').reduce((sum, [, value]) => sum + (value === '—' ? 0 : tl(value)), 0)
    // (The map drops a row's leading sign; the result is a loss.)
    expect(bridge.get('Tahmini Zarar')).toBe('₺6.586,06')
    expect(Math.round((350 - 100 - slices + 53.17) * 100) / 100).toBe(-tl(bridge.get('Tahmini Zarar')))
  })

  it('says that the months\' profit rate could not be read, not that costs are missing (L53-8)', async () => {
    failing.add('profit-rate')
    const page = await open('?view=stock')
    const card = [...page.querySelectorAll('.reports-kpis > div')].find(item => item.textContent?.startsWith('Tahmini Kâr'))!
    expect(card.textContent).toContain('kâr oranı okunamadı')
    expect(card.textContent).not.toContain('maliyeti girili')
  })

  it('opens each Kâr Köprüsü row in a window whose lines add up to the row\'s figure to the kuruş', async () => {
    // Owner, 11 Nov 2026: "üstüne basınca detayları popupta açılmalıydı". The platforms' own costs here leave a kuruş of
    // rounding against Trendyol's statement, shown as Diğer; a split that does not add up is left out.
    const costs = withFinance.costs!
    const page = await open('', { ...withFinance, costs: { ...costs, netVat: { salesVat: 60.01, productCostVat: 7.27, expenseVat: 42.73, net: 10 },
      channels: [{ connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'Ravencia Trendyol', source: 'trendyol-finance', realCommission: 20, estimatedCommission: 21.49,
        amounts: [{ category: 'SERVICE_FEE', amount: 12.5 }, { category: 'STOPPAGE', amount: 1 }, { category: 'CARGO', amount: 30 }], estimatedCargo: 99, total: 0 }] } })
    const tl = (text: string | null | undefined) => { const value = Number((text ?? '').replace(/[^\d,]/gu, '').replace(',', '.')); return (text ?? '').includes('−') ? -value : value }
    const rows = [...page.querySelectorAll<HTMLLIElement>('.reports-bridge > li.is-minus')]
    expect(rows.map(row => row.querySelector('.reports-bridge-label')?.textContent)).toEqual(['− İade Edilen Tutar', '− Kargo', '− Pazaryeri Masrafları', '− Stopaj', '− Net KDV', '− Ürün Maliyeti', '− Reklam ve Diğer Kesintiler'])
    const opened = new Map<string, Element>()
    for (const row of rows) {
      const label = row.querySelector('.reports-bridge-label')!.textContent!.replace(/^[−+] /u, '')
      const figure = Math.abs(tl(row.querySelector('b')?.textContent))
      await act(async () => { row.querySelector<HTMLButtonElement>('.reports-bridge-open')!.click() })
      const modal = document.querySelector('.reports-bridge-modal')!
      expect(modal.querySelector('h2')?.textContent, label).toBe(label)
      // The short help is in the window's header.
      expect(modal.querySelector('header p')?.textContent?.length, label).toBeGreaterThan(10)
      for (const list of modal.querySelectorAll('.reports-bridge-detail ul')) {
        const lines = [...list.querySelectorAll('li:not(.is-total) > b')].map(cell => tl(cell.textContent))
        expect(Math.round(lines.reduce((sum, value) => sum + value, 0) * 100) / 100, label).toBe(figure)
        expect(tl(list.querySelector('li.is-total > b')?.textContent), label).toBe(figure)
      }
      opened.set(label, modal.cloneNode(true) as Element)
      // RrModal plays its closing motion (180 ms) before it goes.
      await act(async () => { modal.querySelector<HTMLButtonElement>('header button[aria-label="Pencereyi Kapat"]')!.click() })
      await settleWhileBusy(client, 1, 200)
      expect(document.querySelector('.reports-bridge-modal')).toBeNull()
    }
    const lines = (label: string) => [...opened.get(label)!.querySelectorAll('.reports-bridge-detail li')].map(line => `${line.querySelector('.reports-bridge-detail-name')?.firstChild?.textContent} ${line.querySelector('b')?.textContent}`)
    // Pazaryeri Masrafları: the real and estimated commission and the service fee by kind; by platform Trendyol's own
    // figures with the service fee charged tied to no order, and the kuruş they leave as Diğer.
    expect(lines('Pazaryeri Masrafları')).toEqual(['Gerçek Komisyon ₺20,00', 'Tahmini Komisyon ₺21,50', 'Hizmet Bedeli ₺1.092,04', 'Toplam ₺1.133,54',
      'Trendyol ₺53,99', 'Siparişe Bağlı Olmayan Kayıtlar ₺1.079,54', 'Diğer ₺0,01', 'Toplam ₺1.133,54'])
    // Kargo by kind only: the platforms' 129 does not make the row's 226,68, so no platform split is shown.
    expect(lines('Kargo')).toEqual(['Faturalı Gönderim Kargosu ₺10,00', 'Faturalı İade Kargosu ₺20,00', 'Faturası Gelmeyen, Tahmini ₺196,68', 'Toplam ₺226,68'])
    expect(lines('Stopaj')).toEqual(['Tahmini ₺1,00', 'Siparişe Bağlı Olmayan ₺448,01', 'Toplam ₺449,01', 'Trendyol ₺1,00', 'Siparişe Bağlı Olmayan Kayıtlar ₺448,01', 'Toplam ₺449,01'])
    // Net KDV: the sales' VAT less the cost's and the charges', the rounding kuruş as Diğer.
    expect(lines('Net KDV')).toEqual(['Satışların KDV\'si ₺60,01', 'Ürün Maliyetinin KDV\'si − ₺7,27', 'Masrafların KDV\'si − ₺42,73', 'Diğer − ₺0,01', 'Toplam ₺10,00'])
    expect(lines('Reklam ve Diğer Kesintiler')).toEqual(['Reklam ₺5.000,00', 'Toplam ₺5.000,00'])
    expect(opened.get('Ürün Maliyeti')!.textContent).toContain('4 / 4 (%100,0)')
    // VG4-2: the charges' VAT leaves out the advertising tied to no order, and the note says so.
    expect(opened.get('Net KDV')!.textContent).toContain('Siparişe bağlı olmayan reklamın KDV\'si düşülmez.')
    // The result opens the whole account.
    await act(async () => { page.querySelector<HTMLButtonElement>('.reports-bridge > li.is-end .reports-bridge-open')!.click() })
    expect(document.querySelector('.reports-bridge-modal .reports-ledger')).not.toBeNull()
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })) })
    await settleWhileBusy(client, 1, 200)
    expect(document.querySelector('.reports-bridge-modal')).toBeNull()
  })

  it('writes a carried-forward VAT\'s window total as the bridge writes it, added to the profit', async () => {
    const page = await open('', { ...withFinance, costs: { ...withFinance.costs!, netVat: { salesVat: 22.73, productCostVat: 7.27, expenseVat: 68.63, net: -53.17 } } })
    const row = [...page.querySelectorAll('.reports-bridge > li')].find(item => item.textContent?.includes('Net KDV'))!
    expect(row.querySelector('b')?.textContent).toBe('+ ₺53,17')
    await act(async () => { row.querySelector<HTMLButtonElement>('.reports-bridge-open')!.click() })
    const total = document.querySelector('.reports-bridge-modal li.is-total')!
    expect(total.textContent).toBe('Toplam (Kâra Eklenir)+ ₺53,17')
    expect([...document.querySelectorAll('.reports-bridge-modal li:not(.is-total) > b')].map(cell => cell.textContent)).toEqual(['₺22,73', '− ₺7,27', '− ₺68,63'])
  })

  it('tells a fee invoice of a payout not read yet as covered by the estimate and takes it off nowhere', async () => {
    // 5 Nov 2026: payout 78600001's 448,01 of withholding tax before its lines were read. Its orders carry the estimate.
    const costs = withFinance.costs!
    const page = await open('', { ...withFinance, costs: { ...costs, coveredByEstimate: [{ category: 'STOPPAGE', label: 'Stopaj', isCost: true, amount: 448.01, records: 1 }] } })
    const tip = [...page.querySelectorAll('.reports-costlines li')].find(line => line.textContent?.startsWith('Stopaj'))?.querySelector('.reports-hover-tip')?.textContent
    expect(tip).toContain('₺448,01 tutarındaki fatura tahminle karşılandı, ayrıca düşülmedi')
    expect([...page.querySelectorAll('.reports-bridge > li')].find(row => row.textContent?.includes('Stopaj'))?.querySelector('.reports-hover-tip')?.textContent).toContain('tahminle karşılandı')
    // The same figures as without it: the stopaj and the loss do not move.
    expect(bridgeRows(page)).toContain('− Stopaj − ₺449,01')
    expect(bridgeRows(page).at(-1)).toBe('Tahmini Zarar − ₺6.639,23')
  })

  it('ends the bridge where its steps end when no product cost is entered, the net VAT taken off', async () => {
    const page = await open('', { ...withFinance, cost: { ...withFinance.cost, costedQuantity: 0, coverage: 0, costTotal: 0 },
      costs: { ...withFinance.costs!, netVat: { salesVat: 60, productCostVat: 0, expenseVat: 50, net: 10 } } })
    // 350 − 100 − 226,68 − 1.133,54 − 449,01 − 10 = −1.569,23, less the 5.000 of advertising: −6.569,23.
    const rows = bridgeRows(page)
    expect(rows).toContain('− Net KDV − ₺10,00')
    expect(rows).toContain('− Reklam ve Diğer Kesintiler − ₺5.000,00')
    expect(rows.at(-1)).toBe('Maliyet Öncesi Kalan − ₺6.569,23')
  })

  it('adds a deduction credited back to the profit, on the bridge and in the account alike', async () => {
    const costs = withFinance.costs!
    const page = await open('', { ...withFinance, costs: { ...costs, lines: [...costs.lines,
      { category: 'PENALTY', label: 'Ceza', isCost: true, amount: -20, records: 1, orderLinked: -20 }] } })
    // The penalty credited back nets the advertising and penalties to 5.000 − 20 = 4.980, added back rather than dropped:
    // 350 − 100 − 226,68 − 1.133,54 − 449,01 − 80 − 4.980 = −6.619,23, on the bridge and the strip alike.
    const rows = bridgeRows(page)
    expect(rows.at(-1)).toBe('Tahmini Zarar − ₺6.619,23')
    expect(page.querySelectorAll('.reports-kpis > div')[1].textContent).toContain('− ₺6.619')
  })

  it('takes the net VAT off the profit after the deductions, and adds a carried-forward one back', async () => {
    const page = await open('', { ...withFinance, costs: { ...withFinance.costs!, netVat: { salesVat: 22.73, productCostVat: 7.27, expenseVat: 68.63, net: -53.17 } } })
    // −6.639,23 before the VAT; a VAT carried forward of 53,17 brings it to −6.586,06.
    expect(bridgeRows(page)).toContain('+ Net KDV + ₺53,17')
    expect(bridgeRows(page).at(-1)).toContain('6.586,06')
  })

  it('paints the provinces, ranks them beside the map, opens one and switches to the export countries', async () => {
    const page = await open('?view=geo')
    const map = page.querySelector('.reports-map-panel')!
    // Each scope's outlines load on their own; the world's are large enough to take longer than any fixed wait on CI.
    // React applies the loaded map only when an act scope ends, so the wait is short act steps, not one long act.
    const paths = () => map.querySelectorAll('.reports-map-regions path').length
    const loaded = async (done: (count: number) => boolean) => {
      for (let tries = 0; tries < 150 && !done(paths()); tries++)
        await settleWhileBusy(client, 1, 20)
      expect(done(paths())).toBe(true)
    }
    await loaded(count => count === 82)
    expect(map.querySelectorAll('.reports-map-regions path.is-active')).toHaveLength(1)
    const list = map.querySelector('.reports-map-list')!
    // Known provinces only; the unknown bucket is named under the map instead.
    expect(list.querySelectorAll('li')).toHaveLength(1)
    expect(list.textContent).toContain('İstanbul')
    expect(list.textContent).toContain('+%100')
    expect(map.querySelector('.reports-map-foot')?.textContent).toContain('1 siparişte il okunamadı')
    expect(map.querySelector('.reports-map-foot')?.textContent).toContain('1 sipariş yurt dışına gitti')

    await act(async () => { list.querySelector<HTMLButtonElement>('button')!.click() })
    expect(map.querySelector('.reports-map-detail h3')?.textContent).toBe('İstanbul')
    expect(map.querySelector('.reports-map-districts')?.textContent).toContain('Kadıköy')

    // The breakdown tabs: Istanbul's region, then its platforms; a platform repaints the map with its orders only.
    await act(async () => { [...map.querySelectorAll<HTMLButtonElement>('.reports-map-tabs button')].find(button => button.textContent === 'Bölgeler')!.click() })
    expect(map.querySelector('.reports-map-list.is-zones li')?.textContent).toContain('Marmara')
    await act(async () => { [...map.querySelectorAll<HTMLButtonElement>('.reports-map-tabs button')].find(button => button.textContent === 'Sıralama')!.click() })
    const metricSwitch = [...map.querySelectorAll<HTMLButtonElement>('.reports-map-seg-group [role="group"][aria-label="Ölçü"] button')]
    expect(metricSwitch.map(button => button.textContent)).toEqual(['Ciro', 'Sipariş', 'Sepet Ort.'])
    expect(metricSwitch[0].getAttribute('aria-pressed')).toBe('true')
    await act(async () => { metricSwitch[1].click() })
    expect(metricSwitch[1].getAttribute('aria-pressed')).toBe('true')
    expect(map.querySelector('.reports-map-strip')?.textContent).toContain('İstanbul')

    await act(async () => { [...map.querySelectorAll<HTMLButtonElement>('.reports-map-scope button')].find(button => button.textContent?.includes('Dünya'))!.click() })
    // The world's countries (more outlines than Turkey's 82 provinces).
    await loaded(count => count > 82)
    expect(map.querySelector('.reports-map-detail')).toBeNull()
    expect(map.querySelector('.reports-map-list')?.textContent).toContain('Suudi Arabistan')
    expect(map.querySelector('.reports-map-list')?.textContent).not.toContain('Türkiye')
    expect(map.querySelectorAll('.reports-map-regions path.is-active')).toHaveLength(1)
  })

  it('shows the day under the pointer with the previous period beside it and hides it when the pointer leaves', async () => {
    const page = await open()
    const chart = page.querySelector<HTMLElement>('.reports-columns')!
    const first = chart.querySelector<HTMLElement>('li')!
    await act(async () => { first.dispatchEvent(new MouseEvent('mouseover', { bubbles: true, relatedTarget: document.body })) })
    const tip = page.querySelector('.reports-columns-tip')!
    expect(tip.textContent).toContain('01.10.2026')
    expect(tip.textContent).toContain('Bu Dönem')
    expect(tip.textContent).toContain('150,00')
    expect(tip.textContent).toContain('100,00')
    expect(first.classList.contains('is-hover')).toBe(true)
    await act(async () => { chart.dispatchEvent(new MouseEvent('mouseout', { bubbles: true, relatedTarget: document.body })) })
    expect(page.querySelector('.reports-columns-tip')).toBeNull()
  })

  it('keeps the unknown bucket last and muted in the returns breakdown', async () => {
    // The unknown reason is the biggest and comes first: the order must come from the page, not from the answer.
    const page = await open('?view=ops&sub=returns', { ...report, returnReasons: [{ reason: 'Bilinmiyor', known: false, count: 5 }, ...report.returnReasons] })
    const list = Array.from(page.querySelectorAll('.reports-list')).find(panel => panel.textContent?.includes('İade Nedenleri'))!
    const rows = Array.from(list.querySelectorAll('.reports-bars li'))
    expect(rows.map(row => [row.textContent?.includes('Bilinmiyor'), row.classList.contains('is-unknown')])).toEqual([[false, false], [true, true]])
  })

  it('moves to the area\'s tab from a card, with its tables and CSV export', async () => {
    const page = await open()
    const more = page.querySelector<HTMLButtonElement>('button[aria-label="Kâr Köprüsü: Tümünü Gör"]')!
    await act(async () => { more.click() })
    expect(selectedTab(page)).toContain('Kârlılık')
    const panel = page.querySelector<HTMLElement>('.reports-body')!
    expect(panel.textContent).toContain('Platform Özeti')
    const shopify = Array.from(panel.querySelectorAll('.reports-table tbody tr')).find(row => row.textContent?.includes('Shopify'))!
    expect(shopify.textContent).toContain('—')
    expect(shopify.textContent).not.toContain('₺0,00')
    expect(Array.from(panel.querySelectorAll('button')).some(button => button.textContent?.includes('CSV'))).toBe(true)
    // The platforms add up into a Toplam row under the table.
    const total = Array.from(panel.querySelectorAll('.reports-table')).find(table => table.querySelector('.reports-total-row'))?.querySelector('.reports-total-row')
    expect(total?.textContent).toContain('Toplam')
    // Scan C-9: its İade Oranı is the server's rate (the summary's), never worked out again here (0 of 5 would read %0).
    const table = total!.closest('table')!
    const rateColumn = [...table.querySelectorAll('thead th')].findIndex(cell => cell.textContent?.includes('İade Oranı'))
    expect(rateColumn).toBeGreaterThan(-1)
    expect(total!.querySelectorAll('td')[rateColumn].textContent).toBe(formatPercent(report.summary.returnRate))
  })

  it('opens Kârlılık on the revenue, the costed revenue, the net profit and the net profit\'s two rates', async () => {
    const page = await open('?view=profit')
    expect(selectedTab(page)).toContain('Kârlılık')
    const strip = page.querySelector('.reports-kpis')!
    expect(strip.classList.contains('is-5')).toBe(true)
    expect(strip.getAttribute('aria-label')).toBe('Kârlılığın göstergeleri')
    expect([...strip.querySelectorAll('.reports-kpi-label')].map(label => label.textContent)).toEqual([
      'Net Ciro', 'Maliyeti Olan Ciro', 'Net Kâr', 'Net Kâr / Satış Fiyatı Oranı', 'Net Kâr / Ürün Maliyeti Oranı'])
    // 350 of sales less 100 back: 250 of Net Ciro; 200 of it carries a cost; the same 127 of net profit as the overview and
    // Kâr Hesabı, 50,8 % of Net Ciro and 158,8 % of the cost of 80. Each against the previous period: 200 of Net Ciro, 150
    // costed, 160 net.
    const figures = texts(page, '.reports-kpis > div')
    expect(figures[0]).toContain('Net Ciro₺250')
    expect(figures[0]).toContain('+%25')
    // Maliyeti Olan Ciro counts like Net Ciro, returns taken off: 200 against the previous period's 150.
    expect(figures[1]).toContain('Maliyeti Olan Ciro₺200')
    expect(figures[1]).toContain('+%33,3')
    expect(figures[1]).toContain('iadeler düşülmüş')
    expect(figures[2]).toContain('Net Kâr₺127')
    expect(figures[2]).toContain('−%20,6')
    expect(figures[2]).toContain('ürün maliyeti ve reklam düşüldükten sonra')
    expect(figures[3]).toContain('%50,8')
    expect(figures[4]).toContain('%158,8')
    expect(figures[4]).toContain('Net kârın ürün maliyetine oranı')
    expect(page.querySelectorAll('.reports-kpis > div')[2].classList.contains('is-good')).toBe(true)
    // The figures the strip held before stay on the page: the commission in Kâr Hesabı, its rate and coverage under it.
    const ledger = page.querySelector('.reports-ledger')!
    expect(ledger.textContent).toContain('Tahmini Komisyon− ₺43,00')
    expect(ledger.textContent).toContain('Ortalama komisyon oranı %21,5')
    expect(ledger.textContent).toContain('satışların %80,0 kadarının oranı biliniyor')
    expect(ledger.textContent).toContain('4 adedin hepsinin maliyeti girili')
  })

  // 9.1.3 of the operating guide: the deductions are taken off every sale, the cost only off the units that carry one, so
  // with part of the cost missing the profit came out too high by that part. Under 95 % of the kept units with a cost
  // (owner, 13 Nov 2026) it is not shown; the bridge ends at what the deductions leave and says how many units lack a cost.
  // From 95 % on the profit is shown, the cost of the units without one estimated by their share of the sales: 19 of 20
  // units carry 80 of cost over 200 of revenue (40 %), the one without a cost sold for 10, so 4 more; Tahmini Net Kâr
  // 127 − 4 = 123, said under the pointer.
  it('estimates the missing cost by its sales share at 95 % and marks the profit Tahmini', async () => {
    const page = await open('', { ...report, cost: { ...report.cost, keptQuantity: 20, costedQuantity: 19, coverage: 0.95, keptRevenue: 210 } })
    const figures = page.querySelectorAll('.reports-kpis > div')
    expect(figures[1].querySelector('.reports-kpi-label')?.textContent).toBe('Tahmini Net Kâr')
    expect(figures[1].textContent).toContain('₺123')
    const sentence = '1 adedin maliyeti eksik (%5,0); kâr, eksik adetlerin maliyeti satış payına göre tahmin edilerek hesaplandı (₺4,00).'
    expect(figures[1].textContent).toContain(sentence)
    expect(figures[2].textContent).toContain(sentence)
    expect(figures[3].textContent).toContain('Ürün maliyeti ₺84')
    // C-11: the entered cost and the estimated cost are two rows of the bridge.
    expect(bridgeRows(page).slice(-3)).toEqual(['− Ürün Maliyeti − ₺80,00', '− Tahmini Ürün Maliyeti − ₺4,00', 'Tahmini Net Kâr ₺123,00'])
    expect(texts(page, '.reports-card-bridge .reports-bridge-gaps > div')).toContain('Maliyeti Girili1 adet eksik, maliyeti tahmini%95,0')
    // L53-3: the window of the entered cost names what the estimate row takes off; it is not left out of the profit.
    const cost = [...page.querySelectorAll('.reports-bridge > li.is-minus')].find(row => row.textContent?.includes('− Ürün Maliyeti'))!
    await act(async () => { cost.querySelector<HTMLButtonElement>('.reports-bridge-open')!.click() })
    const detail = document.querySelector('.reports-bridge-modal')!.textContent
    expect(detail).toContain('Maliyeti Girilmeyen')
    expect(detail).toContain('Tahminle düşülür: ₺4,00')
    expect(detail).not.toContain('Düşülmeyen')
  })

  it('shows the profit without an estimate when every kept unit has a cost (100 %)', async () => {
    const page = await open('', { ...report, cost: { ...report.cost, keptRevenue: 200 } })
    const figures = page.querySelectorAll('.reports-kpis > div')
    expect(figures[1].querySelector('.reports-kpi-label')?.textContent).toBe('Net Kâr')
    expect(figures[1].textContent).toContain('₺127')
    expect(figures[1].textContent).not.toContain('tahmin edilerek')
  })

  it('shows no profit while under 95 % of the kept units have a cost (94,9 %), and says how many lack one', async () => {
    const partial = { ...withFinance, cost: { ...withFinance.cost, keptQuantity: 1000, costedQuantity: 949, coverage: 0.949, keptRevenue: 210 } }
    const page = await open('', partial)
    const profit = page.querySelectorAll('.reports-kpis > div')[1]
    expect(profit.textContent).toContain('Maliyet Eksik')
    expect(profit.textContent).not.toContain('₺6.639')
    expect(profit.textContent).toContain('Satılan 51 adedin ürün maliyeti girilmemiş (%5,1)')
    expect(profit.textContent).toContain('en az %95\'inin maliyeti girilince hesaplanır')
    // The margin and the profit on cost come from the profit, so they are not shown either.
    expect(page.querySelectorAll('.reports-kpis > div')[2].textContent).toContain('—')
    expect(page.querySelectorAll('.reports-kpis > div')[3].textContent).toContain('—')
    const rows = texts(page, '.reports-bridge > li')
    expect(rows.some(row => row.startsWith('− Ürün Maliyeti'))).toBe(false)
    expect(rows.at(-1)).toMatch(/^Maliyet Öncesi Kalan/u)
    expect(texts(page, '.reports-card-bridge .reports-bridge-gaps > div')).toEqual(['Maliyeti Girili51 adet eksik, kâr hesaplanamadı%94,9'])
    // The cost entered is still listed among the costs, with how much of it is entered.
    const cost = [...page.querySelectorAll('.reports-costlines li')].find(line => line.textContent?.startsWith('Ürün Maliyeti'))
    expect(cost?.querySelector('.reports-hover-tip')?.textContent).toContain('Net Kâr, en az %95\'inin maliyeti girilince hesaplanır')
  })

  it('says the cost is not entered on Kârlılık\'s cost figures when no cost is known', async () => {
    const page = await open('?view=profit', { ...report, cost: { ...report.cost, costedQuantity: 0, coverage: 0, costTotal: 0, costedRevenue: 0, profitQuantity: 0, profitCoverage: 0, netProfit: 0 } })
    const figures = texts(page, '.reports-kpis > div')
    expect(figures[0]).toContain('Net Ciro₺250')
    expect(figures[1]).toContain('Maliyet girilmemiş')
    expect(figures[2]).toContain('Maliyet girilmemiş')
    expect(figures[3]).toContain('—')
    expect(figures[4]).toContain('—')
  })

  it('reads a real zero as 0 with its unit when the sources exist and nothing sold; averages over a zero base stay a dash', async () => {
    const none = { orders: 0, ordersWithAmount: 0, grossSales: 0, netRevenue: 0, returnedAmount: 0, soldQuantity: 0, keptQuantity: 0, returnedQuantity: 0, cancelledOrders: 0, averageOrderValue: 0 }
    const page = await open('', { ...report, summary: { ...report.summary, ...none }, previousSummary: { ...report.previousSummary, ...none } })
    const figures = texts(page, '.reports-kpis > div')
    expect(figures[0]).toContain('Net Ciro₺0')
    expect(figures[1]).toContain('Sipariş başına ₺0')
    expect(figures[2]).toContain('Reklam öncesi %0')
    expect(figures[3]).toContain('Ürün maliyeti ₺0')
    expect(figures[4]).toContain('0 iptal, sepet ₺0')
    expect(figures[5]).toContain('Net 0, 0 iade')
    expect([...page.querySelectorAll('.reports-kpis > div > strong')].map(strong => strong.textContent ?? '').map(text => text.slice(0, text === '—' ? 1 : text.length / 2))).toEqual(['₺0', '₺0', '—', '—', '0', '0'])
    expect(page.querySelector('.reports-kpis .reports-delta.is-flat')?.textContent).toBe('■ %0')
    for (const badge of page.querySelectorAll('.rv-tab-count')) expect(badge.textContent).not.toBe('—')
  })

  it('reads a dash for every main value when no active connection feeds the report', async () => {
    connectionsFixture.items = []
    try {
      const page = await open()
      const strongs = [...page.querySelectorAll('.reports-kpis > div > strong')].map(strong => strong.textContent)
      expect(strongs.length).toBeGreaterThan(0)
      for (const text of strongs) expect(text).toBe('—')
    } finally { connectionsFixture.items = undefined }
  })

  it('lists the Genel Bakış Sipariş figure per platform only while its (i) mark is hovered, never the card or label', async () => {
    const page = await open(), card = Array.from(page.querySelectorAll<HTMLElement>('.reports-kpis > div')).find(cell => cell.querySelector('.reports-kpi-label')?.textContent === 'Sipariş')!
    await act(async () => { card.dispatchEvent(new MouseEvent('mouseover', { bubbles: true })); card.querySelector('.reports-kpi-text')!.dispatchEvent(new MouseEvent('mouseover', { bubbles: true })) })
    const mark = card.querySelector<HTMLButtonElement>('button.reports-tip-mark')!; expect(page.querySelector('.reports-hover-tip.is-floating')).toBeNull(); expect(mark.getAttribute('aria-label')).toBe('Sipariş hakkında')
    expect(page.querySelectorAll('.reports-qmark').length).toBe(page.querySelectorAll('button.reports-tip-mark > .reports-qmark').length)
    await act(async () => { mark.focus() }); expect(page.querySelectorAll('.reports-hover-tip.is-floating .reports-tip-split > div').length).toBeGreaterThan(0)
    await act(async () => { mark.blur(); mark.dispatchEvent(new MouseEvent('mouseover', { bubbles: true })) }); expect(page.querySelectorAll('.reports-hover-tip.is-floating .reports-tip-split > div').length).toBeGreaterThan(0)
  })

  it('opens an older shared link on its tab and keeps the unknown city row last', async () => {
    const page = await open('?detail=cities')
    expect(selectedTab(page)).toContain('Coğrafya')
    const table = Array.from(page.querySelectorAll('.reports-body .reports-panel')).find(panel => panel.textContent?.includes('İllere Göre Satış ve İade'))!
    const rows = Array.from(table.querySelectorAll('.reports-table tbody tr'))
    expect(rows.at(-1)?.textContent).toContain('Bilinmiyor')
    expect(rows.at(-1)?.classList.contains('is-unknown')).toBe(true)
  })

  it.each([
    ['products', 'Ürünler', 'En Çok Satan 20 Ürün'], ['brands', 'Ürünler', 'Markalar'], ['returns', 'Operasyon', 'İade Nedenleri'], ['cancellations', 'Operasyon', 'Platformlara Göre İptaller'],
    ['cargo', 'Operasyon', 'Kargo Firmaları'], ['time', 'Müşteriler', 'Gün ve Saate Göre Siparişler'], ['customers', 'Müşteriler', 'Tekrar Gelen Müşteri'],
    ['stock', 'Stok', 'En Çok Satanların Stoğu'], ['cost', 'Kârlılık', 'Maliyeti Olan Ciro'], ['invoices', 'Operasyon', 'Platformlara Göre Fatura Durumu']
  ])('opens the %s breakdown on its tab', async (key, tab, heading) => {
    const page = await open(`?detail=${key}`)
    // The Stok tab asks for its own report first.
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(page)).toContain(tab)
    expect(body(page)).toContain(heading)
  })

  it('switches the operations sub-tabs', async () => {
    const page = await open('?view=ops')
    const subtab = (label: string) => [...page.querySelectorAll<HTMLButtonElement>('.reports-subtabs [role="tab"]')].find(button => button.textContent?.includes(label))!
    expect(subtab('İadeler').getAttribute('aria-selected')).toBe('true')
    await act(async () => { subtab('Kargo').click() })
    expect(subtab('Kargo').getAttribute('aria-selected')).toBe('true')
    expect(body(page)).toContain('Kargo Firmalarının Payı')
  })

  it('says the cost is not entered instead of showing a profit when no cost is known', async () => {
    const page = await open('', { ...report, cost: { ...report.cost, costedQuantity: 0, coverage: 0, costTotal: 0, grossProfit: 0, profitQuantity: 0, profitCoverage: 0, netProfit: 0 } })
    const figures = texts(page, '.reports-kpis > div')
    expect(figures[1]).toContain('Maliyet girilmemiş')
    expect(figures[2]).toContain('—')
    // The product cost line says it is missing; the bridge ends at what the deductions leave, 207.
    const cost = [...page.querySelectorAll('.reports-costlines li')].find(line => line.textContent?.includes('Ürün Maliyeti'))!
    expect(cost.textContent).toContain('—')
    expect(cost.textContent).toContain('Ürün kartında maliyet girilince hesaplanır')
    expect(bridgeRows(page).at(-1)).toBe('Maliyet Öncesi Kalan ₺207,00')
    expect(bridgeRows(page).some(row => row.includes('Ürün Maliyeti'))).toBe(false)
    expect(heroTiles(page, 'profit')[0]).toBe('Adet Başına Kâr —')
    // The profit tab's account says the same instead of a row of zeros.
    await act(async () => { page.querySelector<HTMLButtonElement>('[aria-label="Kâr Köprüsü: Tümünü Gör"]')!.click() })
    expect(body(page)).toContain('Ürün MaliyetiÜrün kartında girilmediKâr hesaplanamadı')
  })

  it('lists a product with its picture, model code, stock code and the variant\'s size and colour', async () => {
    const page = await open('?view=products')
    const row = page.querySelector('.reports-table tbody tr')!
    expect(row.querySelector('img.reports-product-image')?.getAttribute('src')).toBe('/api/v1/files/product-media/a1/content')
    expect(row.textContent).toContain('KLF')
    expect(row.textContent).toContain('KLF-1')
    // Only the colour and the size, each in its own column; the other catalogue attributes stay out.
    const cells = [...page.querySelectorAll('.reports-table')][0].querySelectorAll('thead th')
    const column = (name: string) => [...cells].findIndex(cell => cell.textContent?.startsWith(name))
    expect(row.children[column('Renk')]?.textContent).toBe('Siyah')
    expect(row.children[column('Beden')]?.textContent).toBe('M')
    expect(row.textContent).not.toContain('Viskon')
    // As on the marketplace's own product report: net units and revenue, the average price, the commission rate, the
    // change against the previous period and the stock now.
    expect(row.textContent).toContain('₺100,00')
    expect(row.textContent).toContain('%21,5')
    expect(row.textContent).toContain('1 → 2')
    expect(row.textContent).toContain('+%100')
    // The products that rose and fell most, before and now.
    const rising = page.querySelector('.reports-movers.is-up li')!
    expect(rising.textContent).toContain('Koltuk Kılıfı')
    expect(rising.textContent).toContain('+1')
    expect(rising.textContent).toContain('1 → 2 adet')
    expect(page.querySelector('.reports-movers.is-down li')?.textContent).toContain('−33 → 0 adet')
  })

  it('narrows the hours to a weekday and to the picked platforms', async () => {
    const page = await open('?view=customers')
    const panel = page.querySelector('.reports-time-panel')!
    const summary = () => panel.querySelector('.reports-time-summary')?.textContent ?? ''
    const press = async (group: string, label: string) => {
      await act(async () => { [...panel.querySelectorAll<HTMLButtonElement>(`[aria-label="${group}"] button`)].find(button => button.textContent?.startsWith(label))!.click() })
    }
    expect(summary()).toContain('Tüm platformlar, tüm hafta')
    expect(summary()).toContain('3 sipariş')
    // Monday has no orders; Thursday has all three, at noon.
    await press('Gün', 'Pazartesi')
    expect(summary()).toContain('Pazartesi')
    expect(panel.textContent).toContain('Bu seçimde sipariş yok.')
    await press('Gün', 'Perşembe')
    expect(summary()).toContain('12:00–13:00')
    expect(panel.querySelector('.reports-columns li.is-peak small, .reports-columns li.is-peak')).not.toBeNull()
    // Shopify alone brought one of them; with Trendyol picked too, the two count together.
    await press('Platform', 'Shopify')
    expect(summary()).toContain('Shopify, Perşembe')
    expect(summary()).toContain('1 sipariş')
    await press('Platform', 'Trendyol')
    expect(summary()).toContain('Trendyol + Shopify')
    expect(summary()).toContain('3 sipariş')
  })

  it('asks for a ready period in one click and marks it', async () => {
    const page = await open()
    const preset = (label: string) => [...page.querySelectorAll<HTMLButtonElement>('[aria-label="Hazır dönemler"] button')].find(button => button.textContent === label)!
    expect(preset('Son 30 Gün').getAttribute('aria-pressed')).toBe('true')
    await act(async () => { preset('Bu Ay').click() })
    await settleWhileBusy(client, 1, 15)
    // 20 November in Istanbul: Son 30 Gün is 22 October – 20 November, Bu Ay 1–20 November.
    expect(requests.filter(path => path.startsWith('/reports/sales?'))).toEqual(['/reports/sales?dateFrom=2026-10-22&dateTo=2026-11-20', '/reports/sales?dateFrom=2026-11-01&dateTo=2026-11-20'])
    expect(preset('Bu Ay').getAttribute('aria-pressed')).toBe('true')
    expect(preset('Son 30 Gün').getAttribute('aria-pressed')).toBe('false')
  })

  // The ready periods follow Istanbul's day whatever the device's clock (TZ=UTC on the CI runners): just after midnight in
  // Istanbul it is still the day before in UTC. Each case is the report the page asks for after the click.
  it.each([
    // 30 November 00:33 in Istanbul (29 November in UTC): Bu Ay and Son 30 Gün cover the same days; the click asks for
    // nothing new, and the clicked one is marked.
    { now: '2026-11-29T21:33:00Z', label: 'Bu Ay', range: '2026-11-01&dateTo=2026-11-30', initial: '2026-11-01&dateTo=2026-11-30' },
    { now: '2026-11-29T21:33:00Z', label: 'Dün', range: '2026-11-29&dateTo=2026-11-29', initial: '2026-11-01&dateTo=2026-11-30' },
    // 1 December 00:30 in Istanbul (30 November in UTC): a new month.
    { now: '2026-11-30T21:30:00Z', label: 'Bu Ay', range: '2026-12-01&dateTo=2026-12-01', initial: '2026-11-02&dateTo=2026-12-01' },
    { now: '2026-11-30T21:30:00Z', label: 'Geçen Ay', range: '2026-11-01&dateTo=2026-11-30', initial: '2026-11-02&dateTo=2026-12-01' },
    { now: '2026-11-30T21:30:00Z', label: 'Bugün', range: '2026-12-01&dateTo=2026-12-01', initial: '2026-11-02&dateTo=2026-12-01' },
    // 1 January 2027 00:30 in Istanbul (31 December 2026 in UTC): a new year.
    { now: '2026-12-31T21:30:00Z', label: 'Bu Yıl', range: '2027-01-01&dateTo=2027-01-01', initial: '2026-12-03&dateTo=2027-01-01' },
    { now: '2026-12-31T21:30:00Z', label: 'Geçen Ay', range: '2026-12-01&dateTo=2026-12-31', initial: '2026-12-03&dateTo=2027-01-01' },
    { now: '2026-12-31T21:30:00Z', label: 'Bu Hafta', range: '2026-12-28&dateTo=2027-01-01', initial: '2026-12-03&dateTo=2027-01-01' },
  ])('asks for $label from Istanbul\'s day at $now', async ({ now, label, range, initial }) => {
    vi.setSystemTime(new Date(now))
    const page = await open()
    const preset = (name: string) => [...page.querySelectorAll<HTMLButtonElement>('[aria-label="Hazır dönemler"] button')].find(button => button.textContent === name)!
    expect(requests.filter(path => path.startsWith('/reports/sales?'))).toEqual([`/reports/sales?dateFrom=${initial}`])
    await act(async () => { preset(label).click() })
    await settleWhileBusy(client, 1, 15)
    expect(requests.filter(path => path.startsWith('/reports/sales?')).at(-1)).toBe(`/reports/sales?dateFrom=${range}`)
    expect([...page.querySelectorAll('[aria-label="Hazır dönemler"] button[aria-pressed="true"]')].map(button => button.textContent)).toEqual([label])
  })

  it('picks a custom range day by day: the first day stays picked until the second one asks for the range', async () => {
    const page = await open()
    const before = requests.length
    await act(async () => { page.querySelector<HTMLButtonElement>('.reports-period-custom .date-range-picker-trigger')!.click() })
    const day = (number: string) => [...document.querySelectorAll<HTMLButtonElement>('[role="gridcell"]')].find(button => button.textContent === number && !button.disabled)!
    await act(async () => { day('1').click() })
    // Half a range asks for nothing, and the picker keeps the first day.
    expect(requests.length).toBe(before)
    expect(day('1').getAttribute('aria-selected')).toBe('true')
    await act(async () => { day('2').click() })
    await settleWhileBusy(client, 1, 15)
    // The first and second day of the month the picker opened on.
    const [, from, to] = /dateFrom=([\d-]+)&dateTo=([\d-]+)/.exec(requests.at(-1) ?? '') ?? []
    expect(from?.slice(8)).toBe('01')
    expect(to).toBe(`${from?.slice(0, 8)}02`)
  })

  it('opens the Stok tab from the stock risk row, the best sellers\' stock moved there from Operasyon', async () => {
    const page = await open()
    await act(async () => { [...page.querySelectorAll<HTMLButtonElement>('.reports-hero-card.is-todo .reports-hero-row')].find(button => button.textContent?.includes('Stok Riski'))!.click() })
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(page)).toContain('Stok')
    expect(selectedTab(page)).not.toContain('Operasyon')
    expect(body(page)).toContain('En Çok Satanların Stoğu')
    expect(body(page)).toContain('Satıp Stoğu Biten Ürünler')
    expect(body(page)).toContain("Kalan Günü 7'den Az")
  })

  it('opens an old Operasyon Stok link on the Stok tab, and Operasyon has no Stok sub-tab', async () => {
    const page = await open('?view=ops&sub=stock')
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(page)).toContain('Stok')
    expect(body(page)).toContain('En Çok Satanların Stoğu')
    const ops = await open('?view=ops')
    expect([...ops.querySelectorAll('.reports-subtabs [role="tab"]')].map(tab => tab.textContent)).not.toContain('Stok')
    expect(ops.querySelector('.reports-subtabs')?.textContent).not.toContain('Stok')
  })

  it('keeps the payouts Temizle grey until the card holds a typed or applied filter, and greys it again after a click', async () => {
    const page = await open('?view=payouts')
    await settleWhileBusy(client, 1, 15)
    const clear = () => Array.from(page.querySelectorAll<HTMLButtonElement>('.reports-payout-filters .rr-fbtns button')).find(button => button.textContent === 'Temizle')!
    expect(clear().disabled).toBe(true)
    await act(async () => { typeInto(page.querySelector<HTMLInputElement>('input[aria-label="Sipariş veya fatura numarasıyla ara"]')!, 'ABC') })
    expect(clear().disabled).toBe(false)
    await act(async () => { clear().click() })
    expect(clear().disabled).toBe(true)
  })

  it('closes the Trendyol region list on an outside press and on Escape, keeps it for a press inside, and the button toggles it', async () => {
    const page = await open('?view=payouts')
    await settleWhileBusy(client, 1, 15)
    const trigger = () => page.querySelector<HTMLButtonElement>('.reports-payout-region-more')!
    const isOpen = () => trigger().getAttribute('aria-expanded') === 'true'
    const press = (target: Element) => act(async () => { target.dispatchEvent(new MouseEvent('mousedown', { bubbles: true })) })
    await act(async () => { trigger().click() })
    expect(isOpen()).toBe(true)
    await press(page.querySelector('.reports-payout-regionpop')!)
    expect(isOpen()).toBe(true)
    await press(document.body)
    expect(isOpen()).toBe(false)
    await act(async () => { trigger().click() })
    expect(isOpen()).toBe(true)
    await press(trigger())
    await act(async () => { trigger().click() })
    expect(isOpen()).toBe(false)
    await act(async () => { trigger().click() })
    await act(async () => { document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })) })
    expect(isOpen()).toBe(false)
    expect(document.activeElement).toBe(trigger())
  })

  it('opens the payouts tab: estimated figures, the regions, the upcoming and past payments and a payment\'s records', async () => {
    const page = await open('?view=payouts')
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(page)).toContain('Hakediş')
    expect(requests).toContain('/reports/payouts?')
    const figures = texts(page, '.reports-kpis > div')
    expect(figures[0]).toContain('Toplam Güncel Bakiye₺1.180')
    // The orders on their way to the customer, apart from the balance; Trendyol's own figure is its Türkiye-Körfez part.
    expect(figures).toHaveLength(6)
    expect(figures[1]).toContain('Teslim Bekleyen Sipariş₺1.451')
    expect(figures[1]).toContain('3 sipariş')
    expect(figures[1]).toContain('Teslimden sonra bakiyeye girer')
    expect(figures[2]).toContain('Sıradaki Ödeme₺880')
    expect(figures[4]).toContain('Vadesi Geçmiş Bekleyen₺240')
    // Every marketplace's total, adding up to the balance; Trendyol's regions in the list under its card.
    expect(texts(page, '.is-platforms .reports-payout-region')).toEqual([expect.stringContaining('Trendyol₺1.080'), expect.stringContaining('Pazarama₺100')])
    expect(texts(page, '.reports-payout-regionpop > button')[1]).toContain('Türkiye, Körfez₺780')
    expect(texts(page, '.reports-payout-regionpop > button')[1]).toContain('Vadesi Geçmiş ₺240,00')
    // Deductions waiting below zero are named as such, not as an overdue minus.
    expect(texts(page, '.reports-payout-regionpop > button')[2]).toContain('Bekleyen Kesinti ₺50,00')
    // The days to come, each with its total; the next one is marked, a Pazarama row carries no Trendyol region.
    const days = texts(page, '.reports-payout-day > header')
    expect(days[0]).toContain('05 Kas Per2026Sıradaki ÖdemeTahmini₺880,00')
    expect(days[1]).toContain('12 Kas Per2026Tahmini₺400,00')
    // The overdue records wait apart, out of the next payout.
    expect(days[2]).toContain('Vadesi Geçmiş, Ödeme Bekleyen₺240,00')
    const rows = texts(page, '.reports-payout-row')
    expect(rows).toHaveLength(4)
    expect(rows[0]).toContain('Türkiye, Körfez')
    expect(rows[0]).not.toContain('Tahmini')
    expect(rows[1]).toContain('Pazarama')
    expect(page.querySelectorAll('.reports-payout-row')[1].querySelector('.is-region')).toBeNull()
    // A region in the list sets the region filter: the payments and the figures narrow to it, and the address keeps it.
    await act(async () => { (page.querySelectorAll('.reports-payout-regionpop > button')[2] as HTMLButtonElement).click() })
    expect(texts(page, '.reports-payout-row')).toHaveLength(2)
    expect(texts(page, '.reports-kpis > div')[0]).toContain('Toplam Güncel Bakiye₺400')
    expect(texts(page, '.reports-kpis > div')[1]).toContain('Teslim Bekleyen Sipariş₺400')
    expect(texts(page, '.reports-kpis > div')[1]).toContain('1 sipariş')
    await act(async () => { (page.querySelector('.reports-payout-regionpop-all') as HTMLButtonElement).click() })
    expect(texts(page, '.reports-payout-row')).toHaveLength(4)
    // A marketplace card sets the platform filter: the server is asked for it, the other cards stay in view.
    await act(async () => { (page.querySelectorAll('.is-platforms .reports-payout-region')[1] as HTMLButtonElement).click() })
    await settleWhileBusy(client, 1, 15)
    expect(requests).toContain('/reports/payouts?platforms=PAZARAMA')
    expect(page.querySelectorAll('.is-platforms .reports-payout-region')).toHaveLength(2)
    // The picked card again clears the platform filter (there is no Tümü button).
    await act(async () => { (page.querySelectorAll('.is-platforms .reports-payout-region')[1] as HTMLButtonElement).click() })
    await settleWhileBusy(client, 1, 15)
    // A payment opens its records.
    await act(async () => { (page.querySelector('.reports-payout-row') as HTMLButtonElement).click() })
    await settleWhileBusy(client, 1, 15)
    expect(requests).toContain('/reports/payouts/lines?connectionId=store-1&day=2026-11-05&region=TR_GULF&kind=PAYOUT_DAY&limit=100')
    expect(page.querySelector('.reports-payout-lines')?.textContent).toContain('10234')
    // A record names its product: an order of two products has a sale for each.
    expect(page.querySelector('.reports-payout-lines')?.textContent).toContain('MZ042DSS14')
    // The past payments show the marketplace's payout, under its day.
    await act(async () => { ([...page.querySelectorAll('.reports-payout-list [role="tab"]')].find(tab => tab.textContent?.includes('Geçmiş')) as HTMLElement).click() })
    expect(texts(page, '.reports-payout-day > header')[0]).toContain('29 Eki Per2026Ödendi')
    // the day's heading already says Ödendi: the row does not repeat it
    expect(texts(page, '.reports-payout-row')[0]).not.toContain('Ödendi')
    expect(page.querySelector('.reports-payout-coverage')?.textContent).toContain('Henüz okunmayanlar: PttAVM')
  })

  it('adds the marketplaces\' cards up: each click toggles one, the Pazaryeri filter follows and Temizle clears them', async () => {
    const page = await open('?view=payouts')
    await settleWhileBusy(client, 1, 15)
    const card = (name: string) => [...page.querySelectorAll<HTMLButtonElement>('.reports-payout-regions.is-platforms .reports-payout-region')].find(button => button.textContent?.includes(name))!
    const field = () => [...page.querySelectorAll('.reports-payout-filters .rr-fld')].find(item => item.querySelector('small')?.textContent === 'Pazaryeri')?.querySelector('.rr-trigger')?.textContent
    await act(async () => { card('Trendyol').click() })
    await settleWhileBusy(client, 1, 15)
    await act(async () => { card('Pazarama').click() })
    await settleWhileBusy(client, 1, 15)
    expect(card('Trendyol').getAttribute('aria-pressed')).toBe('true')
    expect(card('Pazarama').getAttribute('aria-pressed')).toBe('true')
    expect(requests.at(-1)).toMatch(/^\/reports\/payouts\?.*TRENDYOL.*PAZARAMA/u)
    expect(field()).toBe('Trendyol, Pazarama')
    // A second click takes one out; the other stays.
    await act(async () => { card('Trendyol').click() })
    await settleWhileBusy(client, 1, 15)
    expect(card('Trendyol').getAttribute('aria-pressed')).toBe('false')
    expect(card('Pazarama').getAttribute('aria-pressed')).toBe('true')
    expect(field()).toBe('Pazarama')
    // The region menu's button opens the menu and leaves the picked cards as they are.
    const more = page.querySelector<HTMLButtonElement>('.reports-payout-region-more')
    if (more) {
      await act(async () => { more.click() })
      expect(card('Pazarama').getAttribute('aria-pressed')).toBe('true')
      await act(async () => { more.click() })
    }
    const clear = [...page.querySelectorAll<HTMLButtonElement>('.reports-payout-filters .rr-fbtns button')].find(button => button.textContent === 'Temizle')!
    await act(async () => { clear.click() })
    await settleWhileBusy(client, 1, 15)
    expect(card('Pazarama').getAttribute('aria-pressed')).toBe('false')
    expect(field()).toBe('Tümü')
  })

  it('follows the page\'s Platform filter on the payouts tab while it is open', async () => {
    const page = await open('?view=payouts')
    await settleWhileBusy(client, 1, 15)
    expect(requests).toContain('/reports/payouts?')
    await act(async () => { page.querySelector<HTMLButtonElement>('.reports-period-platforms .pf-trigger')!.click() })
    // Every platform starts ticked: Tümünü Kaldır clears the ticks, then Trendyol alone is picked.
    const clearAll = [...document.querySelectorAll<HTMLButtonElement>('.pf-pop .rr-ph button')].find(button => button.textContent === 'Tümünü Kaldır')!
    await act(async () => { clearAll.click() })
    const trendyol = [...document.querySelectorAll<HTMLLabelElement>('.pf-pop .rr-opt')].find(option => option.textContent?.startsWith('Trendyol'))!
    await act(async () => { trendyol.querySelector('input')!.click() })
    await settleWhileBusy(client, 1, 15)
    expect(requests).toContain('/reports/payouts?platforms=TRENDYOL')
  })

  it('narrows the payments by the filters kept in the address and says so when none is left', async () => {
    const page = await open('?view=payouts&hs=OVERDUE')
    await settleWhileBusy(client, 1, 15)
    expect(texts(page, '.reports-payout-row')).toHaveLength(1)
    expect(texts(page, '.reports-payout-day > header')[0]).toContain('Vadesi Geçmiş, Ödeme Bekleyen')
    // The figures follow the platforms and the region only.
    expect(texts(page, '.reports-kpis > div')[0]).toContain('Toplam Güncel Bakiye₺1.180')
    act(() => root?.unmount())
    const empty = await open('?view=payouts&hmin=100000')
    await settleWhileBusy(client, 1, 15)
    expect(empty.querySelector('.rv-empty-state')?.textContent).toContain('Bu filtrelerle ödeme yok.')
    await act(async () => { (empty.querySelector('.rv-empty-state button') as HTMLButtonElement).click() })
    expect(texts(empty, '.reports-payout-row')).toHaveLength(4)
    act(() => root?.unmount())
    // The explanations follow the picked marketplace: Hepsiburada's payout day, no Trendyol balance claim.
    const hepsiburada = await open('?view=payouts&hp=HEPSIBURADA')
    await settleWhileBusy(client, 1, 15)
    const tips = texts(hepsiburada, '.reports-kpis > div')
    expect(tips[2]).toContain('Hepsiburada her salı öder')
    expect(tips[2]).not.toContain('Trendyol Türkiye-Körfez')
    expect(tips[0]).not.toContain("Trendyol'un Toplam Güncel Bakiye")
    expect(tips[1]).not.toContain('Onaylanan/Kargolanan')
  })

  it('opens the stock tab with its capital, value, breakdowns and dead stock, asking for the picked platforms', async () => {
    const page = await open('?view=stock')
    // The stock report is asked for once the tabs are shown.
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(page)).toContain('Stok')
    expect(requests.some(path => /^\/reports\/stock\?dateFrom=\d{4}-\d{2}-\d{2}&dateTo=\d{4}-\d{2}-\d{2}$/.test(path))).toBe(true)
    const figures = texts(page, '.reports-kpis > div')
    expect(figures[0]).toContain('Stoktaki Sermaye₺1.200')
    expect(figures[0]).toContain('KDV hariç ₺1.091')
    expect(figures[1]).toContain('Envanter Satış Değeri₺5.000')
    expect(figures[1]).toContain('ürün kartındaki satış fiyatıyla')
    // The cards keep their label and value only; what the notes said is in the explanations.
    expect(page.querySelectorAll('.reports-kpis')).toHaveLength(1)
    expect([...page.querySelectorAll('.reports-kpis > div')].slice(0, 10).flatMap(card => [...card.querySelectorAll('.reports-kpi-note')])).toHaveLength(0)
    // The capital at the average real profit on cost of the last three whole months (each month answers the same here).
    expect(figures[2]).toMatch(/^Tahmini Kâr₺1\.905₺1\.905Stok, .*Ağustos – Ekim: ortalama %158,8$/u)
    // One small request for the rate instead of three whole monthly reports.
    expect(requests).toContain('/reports/profit-rate')
    expect(requests.filter(path => /^\/reports\/sales\?dateFrom=\d{4}-\d{2}-01&dateTo=\d{4}-\d{2}-\d{2}$/.test(path))).toHaveLength(0)
    expect(figures[4]).toContain('60 gün')
    // Ölü Stok is a table of the tab only, no box of the strip (owner, 7 Nov 2026): one group of thirteen boxes (money, state, best sellers; 1 Dec 2026).
    expect(page.querySelector('.reports-kpis')?.children).toHaveLength(13)
    expect(figures.slice(0, 5).join(' ')).not.toContain('Ölü Stok')
    expect(figures[8]).toContain('Maliyeti Eksik1')
    expect(page.querySelector('.reports-stock-scope')).toBeNull()
    expect(body(page)).toContain('Kategori Bazlı Stok')
    expect(body(page)).not.toContain('Fiyat Kaynağı')
    expect(body(page)).toContain('Ölü Stok')
    // L53-4: a category with a unit without a cost has no margin, one without any cost no capital either; never a ₺0 cost.
    const category = (label: string) => [...[...page.querySelectorAll('.reports-panel')].find(panel => panel.textContent?.includes('Kategori Bazlı Stok'))!.querySelectorAll('tbody tr')].find(row => row.textContent?.includes(label))?.textContent
    expect(category('Kısmen Maliyetli')).toContain('₺100,00₺500,00—')
    expect(category('Maliyetsiz')).toContain('—₺700,00—')
    // The unpriced band stays last and muted.
    const bands = [...page.querySelectorAll('.reports-panel')].find(panel => panel.textContent?.includes('Fiyat Bantları'))!
    const rows = [...bands.querySelectorAll('tbody tr')]
    expect(rows.at(-1)?.textContent).toContain('Fiyatı Yok')
    expect(rows.at(-1)?.classList.contains('is-unknown')).toBe(true)
  })

  // READONLY sees no capital, profit or missing-cost count (CostProfitVisibility): the Stok tab loses the Stoktaki Sermaye, Tahmini
  // Kâr and Maliyeti Eksik boxes, the Sermaye and Marj columns, the capital panels and the profit-rate request; a working role keeps all.
  const heads = (page: HTMLElement, title: string) => [...[...page.querySelectorAll('.reports-panel')].find(panel => panel.querySelector('h2, h3')?.textContent?.includes(title))!.querySelectorAll('thead th')].map(cell => cell.textContent?.replace(/[↑↓↕]/g, '').trim())
  const panelTitles = (page: HTMLElement) => [...page.querySelectorAll('.reports-panel')].map(panel => panel.querySelector('h2, h3')?.textContent ?? '')

  it('leaves every capital, profit and missing-cost figure out of the Stok tab for READONLY', async () => {
    const page = await open('?view=stock', report, 'READONLY')
    await settleWhileBusy(client, 1, 15)
    const strip = texts(page, '.reports-kpis > div').join(' | ')
    expect(page.querySelector('.reports-kpis')?.children).toHaveLength(10)
    expect(strip).toContain('Envanter Satış Değeri')
    expect(strip).not.toMatch(/Sermaye|Tahmini Kâr|Tahmini Zarar|Maliyeti Eksik/u)
    expect(heads(page, 'Kategori Bazlı Stok')).not.toContain('Sermaye')
    expect(heads(page, 'Kategori Bazlı Stok')).not.toContain('Marj')
    expect(heads(page, 'Fiyat Bantları')).not.toContain('Sermaye')
    expect(heads(page, 'Ölü Stok')).toEqual(['Ürün', 'Kategori', 'Adet', 'Satış Değeri', 'Dönem Satışı', 'Son 90 Gün', 'Stok Gün'])
    expect(panelTitles(page).join('|')).not.toMatch(/En Çok Sermaye|Stok Gün Dağılımı/u)
    expect(requests).not.toContain('/reports/profit-rate')
  })

  it('keeps the capital figures of the Stok tab for a working role', async () => {
    const page = await open('?view=stock', report, 'OPERATIONS')
    await settleWhileBusy(client, 1, 15)
    const strip = texts(page, '.reports-kpis > div').join(' | ')
    expect(page.querySelector('.reports-kpis')?.children).toHaveLength(13)
    expect(strip).toMatch(/Stoktaki Sermaye/u)
    expect(strip).toMatch(/Tahmini Kâr/u)
    expect(strip).toMatch(/Maliyeti Eksik/u)
    expect(heads(page, 'En Çok Sermaye Bağlayan Ürünler')).toContain('Sermaye')
    expect(heads(page, 'Ölü Stok')).toContain('Sermaye')
    expect(heads(page, 'Kategori Bazlı Stok')).toContain('Sermaye')
    expect(requests).toContain('/reports/profit-rate')
  })

  // Genel Bakış and the tabs for READONLY: no profit, margin, cost or net VAT anywhere (CostProfitVisibility).
  const tabNames = (page: HTMLElement) => [...page.querySelectorAll('.reports-tabs [role="tab"]')].map(tab => tab.textContent ?? '')

  it('shows READONLY a Genel Bakış without the profit figures, the cost lines, the profit bridge and the Kârlılık card, and no profit tabs', async () => {
    const page = await open('', report, 'READONLY')
    await settleWhileBusy(client, 1, 15)
    const figures = texts(page, '.reports-kpis > div')
    expect(figures).toHaveLength(3)
    expect(figures.join(' ')).not.toMatch(/Kâr|Maliyet|Zarar/u)
    expect(texts(page, '.reports-costlines li').join(' ')).not.toMatch(/Ürün Maliyeti|Net KDV/u)
    expect(page.querySelector('.reports-hero-card.is-profit')).toBeNull()
    expect(page.querySelectorAll('.reports-hero-card')).toHaveLength(8)
    expect(page.querySelector('.reports-hero-grid')?.classList.contains('is-ragged')).toBe(true)
    expect(page.querySelector('.reports-bridge')).toBeNull()
    expect(body(page)).not.toMatch(/Kâr Köprüsü|Net Kâr|Kâr Marjı|Maliyete Göre|Adet Başına Maliyet|Reklam Öncesi Marj/u)
    expect(tabNames(page).join('|')).not.toMatch(/Kârlılık|Sipariş Kârlılığı/u)
    expect(tabNames(page).join('|')).toMatch(/Platformlar/u)
  })

  it('opens Genel Bakış for READONLY on a link to the Sipariş Kârlılığı tab, and Platformlar without the profit account', async () => {
    const orders = await open('?view=orders', report, 'READONLY')
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(orders)).toContain('Genel Bakış')
    expect(requests.some(path => path.startsWith('/reports/order-profitability'))).toBe(false)
    act(() => root?.unmount()); client?.clear(); orders.remove()
    const platforms = await open('?view=profit', report, 'READONLY')
    await settleWhileBusy(client, 1, 15)
    expect(selectedTab(platforms)).toContain('Platformlar')
    expect(body(platforms)).toContain('Platform Özeti')
    expect(body(platforms)).not.toMatch(/Kâr Hesabı|Net Kâr|Maliyeti Olan Ciro/u)
    expect(platforms.querySelector('.reports-kpis')).toBeNull()
  })

  it('keeps the profit figures, the bridge, the Kârlılık card and both profit tabs for a working role', async () => {
    const page = await open('', report, 'OPERATIONS')
    await settleWhileBusy(client, 1, 15)
    expect(texts(page, '.reports-kpis > div')).toHaveLength(6)
    expect(page.querySelector('.reports-hero-card.is-profit')).not.toBeNull()
    expect(page.querySelectorAll('.reports-hero-card')).toHaveLength(9)
    expect(page.querySelector('.reports-hero-grid')?.classList.contains('is-ragged')).toBe(false)
    expect(page.querySelector('.reports-bridge')).not.toBeNull()
    expect(tabNames(page).join('|')).toMatch(/Kârlılık/u)
    expect(tabNames(page).join('|')).toMatch(/Sipariş Kârlılığı/u)
  })

  it('shows the empty state when no stocked product is on sale', async () => {
    const saved = inventory.summary
    inventory.summary = { ...saved, units: 0 }
    try {
      const page = await open('?view=stock')
      await settleWhileBusy(client, 1, 15)
      expect(body(page)).toContain('Ana depoda stoğu olan ürün yok.')
    } finally { inventory.summary = saved }
  })
})

const stockGroup = (key: string, label: string, units: number, capital: number, value: number | null, known = true) =>
  ({ key, label, known, products: 1, variants: 1, units, capital, value, pricedUnits: value === null ? 0 : units, costedUnits: units, soldUnits: 3, coverDays: 60 })
const inventory: ReportInventory = {
  generatedAt: '2026-10-31T09:00:00Z', from: '2026-10-02', to: '2026-10-31', periodDays: 30, deadDays: 90,
  summary: { units: 6, availableUnits: 6, products: 1, stockedProducts: 1, variants: 3, stockedVariants: 2, emptyVariants: 1, lowStockProducts: 0, capital: 1200, capitalExVat: 1090.91,
    missingCostVariants: 1, missingCostUnits: 2, value: 5000, pricedUnits: 6, missingPriceUnits: 0, profit: 2000, margin: 0.625, profitOnCost: 1.6667, soldUnits: 3, dailySales: 0.1,
    coverDays: 60, deadVariants: 1, deadUnits: 2, deadCapital: 0 },
  platforms: [{ connectionId: 's1', platformCode: 'TRENDYOL', storeName: 'Trendyol', isTest: false, offers: 2, activeOffers: 2, listedUnits: 6, unlistedUnits: 0, value: 5000, pricedUnits: 6, averagePrice: 833.33 }],
  categories: [stockGroup('Bluz', 'Bluz', 6, 1200, 5000), { ...stockGroup('k', 'Kısmen Maliyetli', 2, 100, 500), costedUnits: 1 }, { ...stockGroup('y', 'Maliyetsiz', 2, 0, 700), costedUnits: 0 }],
  colors: [stockGroup('Siyah', 'Siyah', 4, 1200, 3200), stockGroup('Beyaz', 'Beyaz', 2, 0, 1800)],
  sizes: [stockGroup('M', 'M', 6, 1200, 5000)],
  priceBands: [stockGroup('band-2', '750 – 1.000 TL', 6, 1200, 5000), stockGroup('none', 'Fiyatı Yok', 1, 100, null, false)],
  cover: [stockGroup('31-90', '31 – 90 gün', 6, 1200, 5000)],
  topCapital: [{ key: 'p1', productId: 'p1', variantId: null, title: 'Bluz Siyah', options: null, modelCode: 'M1', category: 'Bluz', imageUrl: null, units: 6, capital: 1200, value: 5000, soldUnits: 3, recentSoldUnits: 3, coverDays: 60 }],
  dead: [{ key: 'v2', productId: 'p1', variantId: 'v2', title: 'Bluz Beyaz', options: 'Beyaz / M', modelCode: 'M1', category: 'Bluz', imageUrl: null, units: 2, capital: null, value: 1800, soldUnits: 0, recentSoldUnits: 0, coverDays: null }],
  channels: []
}
