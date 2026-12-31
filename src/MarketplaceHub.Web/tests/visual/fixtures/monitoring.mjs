// What the overview (Genel Bakış), the notification bell and İşlem Takibi read besides the job list: the day's revenue
// per store and the cancellations, background notices, notification and product-activity logs, the API health and the
// price/stock monitor. Synthetic data; stores are the shell's connections.
import { channelDay, channelProfiles, connectionIds, ist, orders } from './sales.mjs'

const stores = Object.keys(channelProfiles).map(code => ({ platformCode: code, connectionId: connectionIds[code] }))
const names = { TRENDYOL: 'Ravencia Moda Trendyol', HEPSIBURADA: 'Ravencia Moda Hepsiburada', SHOPIFY: 'Ravencia Shopify Mağazası', N11: 'Ravencia Moda n11', PAZARAMA: 'Ravencia Moda Pazarama' }
const channels = stores.map(store => ({ connectionId: store.connectionId, platformCode: store.platformCode, displayName: names[store.platformCode], status: 'ACTIVE' }))

const frozenDay = '2026-10-20'
const addDays = (day, count) => new Date(Date.parse(`${day}T00:00:00Z`) + count * 86_400_000).toISOString().slice(0, 10)
// The shared generator gives a part of the day on the frozen day and nothing after it; a clock past it (a preview in a
// live browser) still shows whole days.
const dayActivity = (code, day) => day > frozenDay ? channelDay(code, addDays(frozenDay, -1)) : channelDay(code, day)
const rows = (from, to) => {
  const result = []
  for (let day = from, guard = 0; day <= to && guard < 400; day = addDays(day, 1), guard += 1) {
    for (const { platformCode, connectionId } of stores) {
      const part = dayActivity(platformCode, day)
      result.push({ day, connectionId, currency: 'TRY', amount: part.amount, orderCount: part.orderCount, productQuantity: part.productQuantity, packageCount: part.shipmentCount, returnedAmount: Math.round(part.amount * 0.04), returnedOrderCount: Math.round(part.orderCount * 0.04) })
    }
  }
  return result
}
const dayCount = (from, to) => Math.round((Date.parse(`${to}T00:00:00Z`) - Date.parse(`${from}T00:00:00Z`)) / 86_400_000) + 1
const hours = (day, from) => stores.flatMap(({ platformCode, connectionId }) => {
  const part = dayActivity(platformCode, day)
  return Array.from({ length: 24 }, (_, hour) => {
    const weight = Math.max(0.2, Math.sin(((hour - 6) / 17) * Math.PI)) / 9
    return { hour: `${from}T${String(hour).padStart(2, '0')}:00`, connectionId, currency: 'TRY', amount: Math.round(part.amount * weight), orderCount: Math.round(part.orderCount * weight), productQuantity: Math.round(part.productQuantity * weight), packageCount: Math.round(part.shipmentCount * weight), returnedAmount: 0, returnedOrderCount: 0 }
  })
})

function performance({ url }) {
  const from = url.searchParams.get('dateFrom') ?? url.searchParams.get('from') ?? frozenDay
  const to = url.searchParams.get('dateTo') ?? url.searchParams.get('to') ?? from
  const length = dayCount(from, to)
  const previousTo = addDays(from, -1), previousFrom = addDays(previousTo, -(length - 1))
  const single = from === to
  return {
    from, to, previousFrom, previousTo, currentStart: ist(`${from} 00:00`), currentEnd: ist(`${to} 23:59`), previousStart: ist(`${previousFrom} 00:00`), previousEnd: ist(`${previousTo} 23:59`),
    partialDay: false, channels, current: rows(from, to), previous: rows(previousFrom, previousTo),
    currentHours: single ? hours(from, from) : null, previousHours: single ? hours(previousTo, previousTo) : null,
    unreadableLineOrders: 0, firstOrderDays: Object.fromEntries(stores.map(store => [store.connectionId, '2026-01-12'])),
  }
}

const cancellations = ({ url }) => {
  const day = url.searchParams.get('day') ?? frozenDay
  return {
    day, start: ist(`${day} 00:00`), end: ist(`${day} 23:59`),
    stores: [
      { connectionId: 'c-ty', cancelledOrders: 2, partialOrders: 1, cancelledUnits: 3, unknownTimeOrders: 0, unknownTimeUnits: 0, wholeUnits: 2, partialUnits: 1 },
      { connectionId: 'c-hb', cancelledOrders: 1, partialOrders: 0, cancelledUnits: 1, unknownTimeOrders: 0, unknownTimeUnits: 0, wholeUnits: 1, partialUnits: 0 },
    ],
  }
}

const countBy = (items, key) => items.reduce((counts, item) => ({ ...counts, [item[key]]: (counts[item[key]] ?? 0) + 1 }), {})
const orderFacets = { platforms: countBy(orders, 'platformCode'), cargos: {} }

const minutesBefore = minutes => new Date(Date.parse(ist('2026-10-20 09:20')) - minutes * 60_000).toISOString()
const notification = (id, severity, category, title, message, minutes, extra = {}) => ({
  id, clientKey: `k-${id}`, severity, category, title, message, href: null, actionLabel: null, platformCode: null, storeName: null, count: 1, payload: null, shared: true,
  createdAt: minutesBefore(minutes), updatedAt: minutesBefore(minutes), readAt: null, dismissedAt: null, ...extra,
})
// A bulk return approval running in the background (BackgroundRunView): 12 returns, 7 done, 1 refused, 4 still to go.
const backgroundRuns = [{ id: 'run-fixture-1', kind: 'RETURN_BULK_APPROVE', title: 'Toplu İade Kabulü', status: 'RUNNING', total: 12, succeeded: 7, failed: 1, unknown: 0, running: 1, queued: 3,
  startedAt: minutesBefore(4), platformCodes: ['TRENDYOL'], completedAt: null }]
const backgroundRunItems = [
  { id: 'bri-1', subjectId: 'rt-fixture-1', label: '#10928374651', platformCode: 'TRENDYOL', status: 'SUCCEEDED', message: null, jobId: 'job-1', completedAt: minutesBefore(3) },
  { id: 'bri-2', subjectId: 'rt-fixture-2', label: '#10928374652', platformCode: 'TRENDYOL', status: 'FAILED', message: 'İade artık karar beklemiyor.', jobId: 'job-2', completedAt: minutesBefore(2) },
  { id: 'bri-3', subjectId: 'rt-fixture-3', label: '#10928374653', platformCode: 'TRENDYOL', status: 'QUEUED', message: null, jobId: 'job-3', completedAt: null },
]
// Two ended invoice runs of 16 (BackgroundRunInvoiceView): one with an n11 invoice E-Faturam refused, one whose refused invoice was issued by a later try. Invented numbers and amounts.
const invoicePlatforms = ['TRENDYOL', 'TRENDYOL', 'HEPSIBURADA', 'TRENDYOL', 'PAZARAMA', 'TRENDYOL', 'HEPSIBURADA', 'TRENDYOL']
const invoiceRunItems = (run, settled) => Array.from({ length: 16 }, (_, index) => {
  const refused = index === 6
  const issuedAt = minutesBefore(settled && refused ? 10 : 70 - index)
  const issued = !refused || settled
  return { id: `${run}-i${index}`, subjectId: `inv-${run}-${index}`, label: refused ? '221000006' : String(10400000040 + index), platformCode: refused ? 'N11' : invoicePlatforms[index % invoicePlatforms.length],
    status: refused ? 'FAILED' : 'SUCCEEDED', message: refused ? 'Fatura kesilmedi.' : null, jobId: `0190a1b2-0000-7000-8000-0000000000${10 + index}`, completedAt: minutesBefore(60),
    invoice: { outcome: issued ? 'DELIVERED' : 'NOT_ISSUED', settledLater: refused && settled, deliveryOnly: false, amount: 449.9 + index * 135, currency: 'TRY', invoiceNumber: issued ? `ORN20260000001${String(10 + index)}` : null,
      issuedAt: issued ? issuedAt : null, reason: issued ? null : 'Fatura oluşturulamadı, hiçbir fatura kesilmedi. Neden: E-Faturam isteği reddetti.',
      nextStep: issued ? null : 'Nedenini düzeltin, ardından İşlemler menüsünden faturayı yeniden deneyin.', firstReason: refused && settled ? 'E-Faturam isteği reddetti.' : null, markedAt: null } }
})
const endedInvoiceRun = (id, settled) => ({ run: { id, kind: 'INVOICE_ISSUE', title: 'Toplu Fatura Kesimi', status: 'COMPLETED', total: 16, succeeded: 15, failed: 1, unknown: 0, running: 0, queued: 0,
  startedAt: minutesBefore(75), platformCodes: ['TRENDYOL', 'HEPSIBURADA', 'PAZARAMA', 'N11'], completedAt: minutesBefore(58) }, items: invoiceRunItems(id, settled) })
const endedInvoiceRuns = [endedInvoiceRun('run-fixture-2', false), endedInvoiceRun('run-fixture-3', true)]
const invoiceRunNotice = (run, minutes) => ({
  ...notification(`n-${run.run.id}`, 'WARNING', 'INVOICE', 'Faturaların Bir Kısmı Kesildi', '15 fatura kesildi ve pazaryerlerine iletildi, 1 fatura kesilmedi; nedenleri ayrıntısında.', minutes,
    { clientKey: `background-run:${run.run.id}`, href: '/invoices?tab=REVIEW', actionLabel: 'Faturalara Git' }),
  payload: JSON.stringify({ operation: 'Toplu Fatura Kesimi', runId: run.run.id, items: run.items.map(item => ({ kind: 'invoice', id: item.subjectId, label: `#${item.label}`, href: `/invoices?tab=ALL&q=${item.label}`,
    result: item.status === 'FAILED' ? 'error' : 'success', ...(item.message ? { reason: item.message } : {}) })) }),
})
const notifications = [
  notification('n1', 'ERROR', 'CONNECTION', 'Pazarama Yetkisi Doldu', 'Pazarama API anahtarı reddedildi; yeni anahtarı Entegrasyonlar bölümünden girin.', 12, { platformCode: 'PAZARAMA', storeName: 'Ravencia Moda Pazarama', href: '/integrations' }),
  notification('n2', 'WARNING', 'JOB', 'Stok Gönderimi Gecikiyor', 'Hepsiburada stok gönderimi hız sınırına takıldı; otomatik yeniden denenecek.', 55, { platformCode: 'HEPSIBURADA', storeName: 'Ravencia Moda Hepsiburada' }),
  notification('n3', 'SUCCESS', 'INVOICE', 'Faturalar Gönderildi', '6 faturanın bağlantısı pazaryerine iletildi.', 180, { readAt: ist('2026-10-20 07:00') }),
  notification('n4', 'INFO', 'ORDER', 'Yeni Siparişler', 'Son bir saatte 4 yeni sipariş geldi.', 240, { readAt: ist('2026-10-20 06:00'), count: 4, href: '/orders' }),
  invoiceRunNotice(endedInvoiceRuns[0], 300),
]

// The bell's "Yeni Sipariş" notices (GET /notifications/new-orders, NewOrderNoticePolicy): invented stores and numbers.
const newOrderSubject = number => ({ kind: 'order', id: `o-${number}`, label: number, href: `/orders?search=${number}` })
const newOrderNotice = (id, connection, platformCode, storeName, message, minutes, href, actionLabel, card) => ({
  ...notification(id, 'INFO', 'ORDER', 'Yeni Sipariş', message, minutes, { clientKey: `new-orders:${connection}:${id}`, platformCode, storeName, href, actionLabel }),
  payload: JSON.stringify({ connectionId: connection, ...card }),
})
const newOrderNotices = [
  newOrderNotice('no1', 'c-ty', 'TRENDYOL', 'Ravencia Moda Trendyol', 'Trendyol: 3 yeni paket', 4, '/orders?status=NEW', 'Siparişlere Git', { items: ['10400000011', '10400000012', '10400000013'].map(newOrderSubject) }),
  newOrderNotice('no2', 'c-pz', 'PAZARAMA', 'Ravencia Moda Pazarama', 'Pazarama: 1 yeni paket, sipariş PZR-200001', 26, '/orders?search=PZR-200001', 'Siparişe Git', { subject: newOrderSubject('PZR-200001') }),
  // "Sipariş İptal Edildi" (CancelledOrderNoticePolicy): a warning row of the same list.
  {
    ...notification('co1', 'WARNING', 'ORDER', 'Sipariş İptal Edildi', 'Trendyol: 2 sipariş iptal edildi, 1 siparişte kısmi iptal. 1 siparişin kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor.', 9,
      { clientKey: 'cancelled-orders:c-ty:co1', platformCode: 'TRENDYOL', storeName: 'Ravencia Moda Trendyol', href: '/orders?status=CANCELLED', actionLabel: 'İptallere Git' }),
    payload: JSON.stringify({
      connectionId: 'c-ty', items: [newOrderSubject('10400000021'), newOrderSubject('10400000022'), { ...newOrderSubject('10400000023'), label: '10400000023 (Kısmi İptal)' }],
      outcome: { value: 'İptal işlendi · 2 adet stoğa eklendi · Fatura için işlem gerekiyor' },
      // The cancelled products by order (CancelledOrderNotice.StockReturnsAsync): a long name, a line that gave nothing back.
      stockReturns: [
        { orderNumber: '10400000021', lines: [{ quantity: 1, returned: 1, modelCode: 'MZ030DDEY', name: 'Kadın Hardal Damla Desenli Taşlı Yırtmaçlı Likralı Anne Penye Bluz', variant: 'Hardal / XL', barcode: 'MZ030DDEY32' }] },
        { orderNumber: '10400000022', lines: [{ quantity: 1, returned: 0, name: 'Saten Gömlek Elbise', barcode: '8690000000017', note: 'Ürün eşleşmemiş' }] },
        { orderNumber: '10400000023', lines: [{ quantity: 1, returned: 1, modelCode: 'MZ018HD', name: 'Kadın Yeşil Halka Şerit Desenli Viskon Bluz', variant: 'Yeşil / L', barcode: 'MZ018HD10' }] },
      ],
    }),
  },
  // "Fatura İletilemedi" (InvoiceProblemNoticePolicy): an invoice that went wrong in the background, an error row of the same list.
  {
    ...notification('ip1', 'ERROR', 'INVOICE', 'Fatura İletilemedi', 'N11 siparişi 221000002: fatura kesildi ama pazaryerine iletilemedi. Neden: Pazaryeri iletilen faturayı göstermedi; iletim yeniden denenecek. Faturalar sayfasında inceleyin; gerekirse Tekrar Gönder ile yeniden iletebilirsiniz. Yeni fatura kesilmez.', 2,
      { clientKey: 'invoice-problem:0190a1b2c3d4e5f60718293a4b5c6d7e:delivery-failed:1', platformCode: 'N11', storeName: 'Ravencia Moda N11', href: '/invoices?tab=ALL&q=221000002', actionLabel: 'Faturaya Git' }),
    payload: JSON.stringify({ operation: 'Fatura takibi', code: 'REMOTE_INVOICE_NOT_PRESENT', subject: { kind: 'invoice', id: 'inv-n11-2207', label: '#221000002', href: '/invoices?tab=ALL&q=221000002' } }),
  },
  {
    ...notification('ip2', 'WARNING', 'INVOICE', 'Fatura Sonucu Belirsiz', 'Hepsiburada siparişi 4570000001: E-Faturam\'a gönderilen faturanın sonucu otomatik okumada netleşmedi. E-Faturam bu faturanın kimliğiyle kayıt bulamadı; fatura kesilmemiş görünüyor. Yeniden göndermeden önce E-Faturam portalından kontrol edin; yeniden gönderim onayınızla yapılır. Faturalar sayfasında inceleyin.', 7,
      { clientKey: 'invoice-problem:0190a1b2c3d4e5f60718293a4b5c6d7f:result-unknown:1', platformCode: 'HEPSIBURADA', storeName: 'Ravencia Moda Hepsiburada', href: '/invoices?tab=ALL&q=4570000001', actionLabel: 'Faturaya Git' }),
    payload: JSON.stringify({ operation: 'Fatura takibi', code: 'EFATURAM_INVOICE_NOT_FOUND_BY_UUID', subject: { kind: 'invoice', id: 'inv-hb-3310', label: '#4570000001', href: '/invoices?tab=ALL&q=4570000001' } }),
  },
  // The end of two bulk invoice runs (InvoiceRunNoticeText): opened, each lists its 16 invoices (RunResults).
  ...endedInvoiceRuns.map((run, index) => invoiceRunNotice(run, 58 + index)),
]

const activity = (id, minutes, kind, type, extra) => ({
  id, occurredAt: minutesBefore(minutes), kind, type, productId: 'p1', productTitle: 'Kadın Kemerli Trençkot', imageUrl: null, variantId: 'v1', sku: 'RVK-TRC-0377-BEJ-38',
  barcode: '8684471203771', modelCode: 'RVK-TRC-0377', optionText: 'Renk: Bej | Beden: 38', source: 'ORDER', note: null, connectionId: 'c-ty', platformCode: 'TRENDYOL', storeName: 'Ravencia Moda Trendyol', ...extra,
})
const activityRows = [
  activity('a1', 9, 'STOCK', 'ORDER_SOLD', { quantityDelta: -1, stockBefore: 6, stockAfter: 5, orderId: 'o-1001', orderNumber: '10400000001' }),
  activity('a2', 47, 'PRICE', 'PRICE_CHANGED', { source: 'PRICE_EDIT', previousSalePrice: 1599.9, newSalePrice: 1499.9, currency: 'TRY', actorName: 'Ayşe Yılmaz' }),
  activity('a3', 130, 'STOCK', 'RETURN_RECEIVED', { source: 'RETURN', quantityDelta: 1, stockBefore: 4, stockAfter: 5, returnId: 'r-1', returnNumber: 'RV-IAD-0007' }),
  activity('a4', 300, 'STATUS', 'STATUS_CHANGED', { source: 'EDITOR', previousStatus: 'DRAFT', newStatus: 'ACTIVE', actorName: 'Ayşe Yılmaz' }),
]
const activityCounts = Object.entries(countBy(activityRows, 'kind')).map(([kind, count]) => ({ kind, count }))

const apiHealth = {
  generatedAt: ist('2026-10-20 09:29'),
  connections: Object.keys(names).map((code, index) => ({
    connectionId: connectionIds[code], platformCode: code, displayName: names[code],
    auth: code === 'PAZARAMA' ? { state: 'REJECTED', lastRejectedAt: ist('2026-10-20 09:10'), lastRejectedCode: 'AUTH_EXPIRED', lastOkAt: ist('2026-10-19 22:40') } : { state: 'OK', lastRejectedAt: null, lastRejectedCode: null, lastOkAt: ist('2026-10-20 09:28') },
    lag: { stream: 'ORDERS', lagSeconds: 40 + index * 30, expectedSeconds: 300, level: 'OK' },
    errorRate: { attempts: 288 - index * 40, failed: index === 4 ? 21 : index, remoteSide: index === 4 ? 21 : index, ourSide: 0, rateLimited: index === 1 ? 4 : 0, workflowWait: 0 },
    rateLimit: { refused24h: index === 1 ? 12 : 0, waitingJobs: index === 1 ? 2 : 0, pausedUntil: null, lastRunRefusals: 0 },
    queue: { ageSeconds: 20 + index * 15, jobType: 'ORDER_SYNC', pending: index === 1 ? 2 : 0 },
    webhook: { used: code === 'TRENDYOL' || code === 'SHOPIFY', lastReceivedAt: code === 'TRENDYOL' ? ist('2026-10-20 09:27') : null, healthy: true, lastOrderReadAt: ist('2026-10-20 09:28'), fallbackReadSeconds: 900 },
  })),
}

const monitorConnection = (code, extra = {}) => ({
  connectionId: connectionIds[code], platformCode: code, displayName: names[code], status: 'ACTIVE', masterSwitchOn: false, priceWriteEnabled: false, stockWriteEnabled: false, automaticWritesOpen: false,
  lastSuccessfulPushAt: ist('2026-10-20 08:40'), queuedJobs: 0, waitingForOrderRead: 0, failedPushes7d: 0, manualReviewPushes: 0, invalidOffers: 0, notFoundLinks: 0, rejectedLinks: 0, latestFailure: null,
  invalidOfferSamples: [], orderSource: 'POLLING', lastNotificationAt: null, orderReadIntervalSeconds: 300, lostListings: [], ...extra,
})
const priceStockMonitor = {
  generatedAt: ist('2026-10-20 09:29'),
  connections: [
    monitorConnection('TRENDYOL', { orderSource: 'WEBHOOK', lastNotificationAt: ist('2026-10-20 09:27') }),
    monitorConnection('HEPSIBURADA', { failedPushes7d: 3, latestFailure: { jobId: 'job-03', errorCode: 'RATE_LIMITED', errorSummary: 'Hız sınırına takıldı', status: 'RETRY_SCHEDULED', at: ist('2026-10-20 09:22') } }),
    monitorConnection('N11'),
    monitorConnection('PAZARAMA'),
  ],
}

// İşlem Takibi › Sorunlar (stage 4): the one problem count and one page of problems, every kind (a long product name and a
// long Turkish reason included, so a phone card must wrap them without spilling).
const problem = (id, code, kind, extra = {}) => ({
  id, connectionId: connectionIds[code], platformCode: code, connectionName: names[code], kind, subject: null, headline: '', status: 'Open',
  firstSeenAt: ist('2026-10-18 10:00'), lastSeenAt: ist('2026-10-20 08:10'), occurrenceCount: 1, reopenedAt: null, resolvedAt: null, resolutionKind: null,
  acknowledgedAt: null, acknowledgedByName: null, lastJobId: null, errorCode: null, productId: null, productTitle: null, variantLabel: null, sku: null, linkHealth: null, canResolve: false, ...extra,
})
// Three sizes of one colour with the same error: one row that opens (problem-groups.ts).
const missingSize = (id, size) => problem(id, 'HEPSIBURADA', 'LISTING_MISSING', { subject: `v-${size}`, productId: 'p-1', productTitle: 'Kışlık Yonca Çiçek Desenli Uzun Kollu Örme Elbise', variantLabel: `Bej / ${size}`, sku: `MZ050YNC-${size}`, linkHealth: 'NOT_FOUND', headline: 'Hepsiburada bu varyantın ilanını bulamıyor.' })
const problems = [
  missingSize('pb-1', '38'), missingSize('pb-1b', '40'), missingSize('pb-1c', '42'),
  problem('pb-2', 'HEPSIBURADA', 'JOB_FAILED', { subject: 'PRICE_INVENTORY_SYNC', occurrenceCount: 4, lastJobId: 'job-03', errorCode: 'PRICE_INVENTORY_REJECTED', headline: 'İş tamamlanamadı; pazaryerinin ya da panelin yanıtı İşi Aç’ta.' }),
  problem('pb-3', 'TRENDYOL', 'JOB_PARTIAL', { subject: 'PRICE_INVENTORY_SYNC', occurrenceCount: 2, lastJobId: 'job-04', canResolve: true, reopenedAt: ist('2026-10-19 12:00'), headline: 'İş kısmen tamamlandı; kararınızı bekliyor. Ayrıntı İşi Aç’ta.' }),
  problem('pb-4', 'N11', 'SYNC_FAILING', { subject: 'ORDERS_HOT', occurrenceCount: 5, headline: 'Sipariş okuma art arda 5 kez başarısız oldu.' }),
]
const problemCounts = { open: 6, seen: 1, history: 6, connections: [
  { connectionId: connectionIds.HEPSIBURADA, open: 4, seen: 1 }, { connectionId: connectionIds.TRENDYOL, open: 1, seen: 0 }, { connectionId: connectionIds.N11, open: 1, seen: 0 },
] }
const problemsPage = ({ url }) => {
  const connectionId = url.searchParams.get('connectionId')
  const items = url.searchParams.get('tab') === 'open' || !url.searchParams.get('tab') ? problems.filter(item => !connectionId || item.connectionId === connectionId) : []
  return { items, page: 1, pageSize: 50, totalCount: items.length, counts: problemCounts }
}

export const monitoring = [
  ['GET /dashboard/performance', performance],
  ['GET /dashboard/cancellations', cancellations],
  // Genel Bakış › Entegrasyon Durumu foot: the nightly stock check per connection (an array; no run yet in the fixtures).
  ['GET /connections/full-stock-reconcile/nightly', []],
  // Entegrasyonlar › bağlantı penceresi › Veri Eşitleme: the "Stok ve Fiyat Kontrolü" flow row and its window (no run yet).
  ['GET /connections/full-stock-reconcile', ({ url }) => [{ connectionId: url.searchParams.get('connectionId') ?? 'c-ty', platformCode: 'TRENDYOL', displayName: 'Ravencia Moda Trendyol', automaticWritesOpen: true, schedule: { frequency: 'DAILY', hour: 1, minute: 10, dayOfWeek: 1, lastStartedAt: null, version: 1, lastSkippedAt: null, lastSkipReason: null, mode: 'FULL', cycleMode: null }, run: null, lastCompletedAt: null, lastNightly: null, gate: null, openDiffProblem: 0 }]],
  ['^/connections/([^/]+)/panel-price-offers$', { connectionId: 'c-ty', platformCode: 'TRENDYOL', opensOffers: true, automaticWritesOpen: true, linkedWithoutOffer: 0, openable: 0, missingPanelPrice: 0, missingVat: 0, following: 12, followingAtOtherPrice: 0, followingWithoutPanelPrice: 0, customPrice: 0, differences: [], priceChangesOnFirstStockSend: 0 }],
  ['GET /jobs/attention', []],
  ['GET /auth/invitations', []],
  ['GET /settings/resend-reminder', { count: 0, version: 1 }],
  ['GET /manual-resends', { items: [] }],
  ['GET /orders/facets', orderFacets],
  ['GET /notifications/new-orders', newOrderNotices],
  // Bildirimler › Çalışanlar (GET /notifications/background-runs): a bulk return approval going on, and the returns it holds.
  ['GET /notifications/background-runs', backgroundRuns],
  ['GET /notifications/background-runs/subjects', []],
  ['^/notifications/background-runs/([^/]+)$', ({ match }) => endedInvoiceRuns.find(ended => ended.run.id === match[1]) ?? ({ run: backgroundRuns.find(run => run.id === match[1]) ?? backgroundRuns[0], items: backgroundRunItems })],
  // Çalışanlar's marketplace sends (GET /notifications/running-sends, ?jobIds= of the jobs this browser follows): none going on.
  ['GET /notifications/running-sends', []],
  ['POST /returns/bulk-actions', ({ body }) => ({ runId: 'run-fixture-2', queued: (JSON.parse(body ?? '{}').items ?? []).map((item, index) => ({ claimId: item.claimId, itemId: `item-${index}`, jobId: `job-${index}` })), refused: [] })],
  ['GET /notifications/summary', { total: notifications.length, unread: notifications.filter(item => !item.readAt).length, errors: 1 }],
  ['GET /notifications', { items: notifications, nextCursor: null, hasMore: false, totalCount: notifications.length, supportedFilters: null }],
  ['GET /product-activity/counts', activityCounts],
  ['GET /product-activity', { items: activityRows, nextCursor: null, hasMore: false, totalCount: activityRows.length, supportedFilters: null }],
  ['GET /api-health-signals', apiHealth],
  ['GET /price-stock-monitor', priceStockMonitor],
  // Ürünler › a mark's Eşleştirmeyi Dene / Bağlantıyı Kopar: the product's lost links (none here).
  ['^/price-stock-monitor/([^/]+)/lost-links$', { items: [], page: 1, pageSize: 200, totalCount: 0, unseenCount: 0 }],
  ['GET /operational-issues/counts', problemCounts],
  ['GET /operational-issues/elsewhere', [
    { kind: 'PRICE_STOCK_REJECTED', connectionId: 'fx-ty', platformCode: 'TRENDYOL', title: 'Trendyol: 2 Fiyat ve Stok Reddedildi', count: 2, since: '2026-12-10T06:24:00Z', href: '/jobs?sekme=loglar&kayit=gonderimler&ret=PRICE_STOCK_REJECTED&magaza=0192f0aa-1111-7000-8000-000000000001' },
    { kind: 'INVOICE_PROBLEM', connectionId: 'fx-hb', platformCode: 'HEPSIBURADA', title: 'Hepsiburada: 5 Fatura Düzeltme Bekliyor', count: 5, since: '2026-12-02T10:12:00Z', href: '/invoices?tab=REVIEW&platforms=HEPSIBURADA' }
  ]],
  ['GET /operational-issues', problemsPage],
  ['GET /order-quarantine/count', { openCount: 2, unseenCount: 1 }],
  ['GET /price-stock-send-log/counts', []],
  ['GET /settings/platform-update', { settings: null, version: 0 }],
  // İşlem Takibi › Pazaryeri Karşılaştırması: a finished Trendyol stock comparison, one still reading, and its rows.
  ['GET /marketplace-comparisons', () => comparisonRuns],
  ['GET /marketplace-comparisons/history', () => ({ items: comparisonHistory, page: 1, pageSize: 25, totalCount: 171 })],
  ['GET /marketplace-comparisons/options', () => comparisonOptions],
  ['^/marketplace-comparisons/[^/]+/rows$', () => comparisonRows],
  ['^/marketplace-comparisons/[^/]+/groups$', () => comparisonGroups],
]

// Pazaryeri Karşılaştırması: the stock and the fields beside it (a chip per differing field).
const comparisonRun = (id, platformCode, status, counts, extra = {}) => ({
  id, batchId: `batch-${id}`, connectionId: connectionIds[platformCode], connectionName: names[platformCode], platformCode, scope: 'ALL', scopeModelCount: 0, fields: ['STOCK', 'SALE_PRICE', 'TITLE'], status,
  statusLabel: { COMPLETED: 'Tamamlandı', RUNNING: 'Okunuyor', PENDING: 'Sırada', FAILED: 'Okunamadı', CANCELLED: 'Durduruldu' }[status], jobId: `job-${id}`, pagesRead: counts.pages, totalListings: counts.total ?? null,
  listingsRead: counts.read, same: counts.same ?? 0, different: counts.different ?? 0, unmatched: counts.unmatched ?? 0, missing: status === 'COMPLETED' ? counts.missing ?? 0 : null, unreadable: counts.unreadable ?? 0, skipped: counts.skipped ?? 0, passiveOffer: counts.passive ?? 0, secondListing: counts.second ?? 0, notApproved: counts.notApproved ?? 0,
  error: null, cancelRequested: false, createdAt: '2026-10-20T06:05:00Z', startedAt: '2026-10-20T06:05:04Z', completedAt: status === 'COMPLETED' ? '2026-10-20T06:07:41Z' : null,
  rowsPurged: false, previous: null, retentionRunsKept: 5, retentionRowsKept: 2, historyCount: id === 'cmp-ty' ? 171 : 0, ...extra
})
const previousOf = (id, createdAt, counts) => ({ id, createdAt, same: counts.same ?? 0, different: counts.different ?? 0, skipped: counts.skipped ?? 0, unmatched: counts.unmatched ?? 0, missing: counts.missing ?? 0, unreadable: counts.unreadable ?? 0, passiveOffer: counts.passive ?? 0, secondListing: counts.second ?? 0, notApproved: counts.notApproved ?? 0 })
const trendyolBefore = { pages: 11, read: 3104, same: 3626, different: 52, skipped: 1, unmatched: 204, missing: 2, passive: 49, second: 198 }
const comparisonRuns = [
  comparisonRun('cmp-ty', 'TRENDYOL', 'COMPLETED', { pages: 11, total: 1013, read: 3104, same: 3672, different: 6, skipped: 1, unmatched: 202, missing: 2, unreadable: 0, passive: 49, second: 198 }, { previous: previousOf('cmp-ty-1', '2026-10-19T06:05:00Z', trendyolBefore) }),
  comparisonRun('cmp-hb', 'HEPSIBURADA', 'COMPLETED', { pages: 255, read: 3432, same: 2869, different: 254, skipped: 46, unmatched: 254, missing: 3, unreadable: 0 }, { createdAt: '2026-10-20T06:04:00Z' }),
  comparisonRun('cmp-ptt', 'PTTAVM', 'COMPLETED', { pages: 16, read: 1598, same: 19, different: 1, unmatched: 1, missing: 3000, unreadable: 1577 }, { createdAt: '2026-10-20T06:03:00Z', error: 'Sonuç güvenilir değil: bağlı 3.020 varyantın yalnız 20 tanesi okumada bulundu (%1). Eşleştirme ya da okuma hatası olabilir; "Pazaryerinde Yok" satırlarını bu yüzden düzeltmeyin.' }),
  comparisonRun('cmp-n11', 'N11', 'RUNNING', { pages: 80, read: 800 }, { createdAt: '2026-10-20T06:06:00Z' })
]
// A page of the older results: hourly checks, and one whose detail rows are gone.
const comparisonHistory = [
  comparisonRun('cmp-ty-1', 'TRENDYOL', 'COMPLETED', trendyolBefore, { createdAt: '2026-10-19T06:05:00Z' }),
  comparisonRun('cmp-ty-2', 'TRENDYOL', 'COMPLETED', trendyolBefore, { createdAt: '2026-10-18T06:05:00Z', rowsPurged: true }),
  ...Array.from({ length: 23 }, (_, index) => comparisonRun(`cmp-ty-${index + 3}`, 'TRENDYOL', 'COMPLETED', trendyolBefore, { createdAt: new Date(Date.UTC(2026, 9, 18, 5 - index, 5)).toISOString(), rowsPurged: true }))
]
const comparisonOptions = Object.keys(names).map(code => ({ connectionId: connectionIds[code], connectionName: names[code], platformCode: code, running: false,
  fields: [{ field: 'STOCK', label: 'Stok', available: true, unavailableText: null }, { field: 'SALE_PRICE', label: 'Satış Fiyatı', available: true, unavailableText: null },
    { field: 'LIST_PRICE', label: 'Liste Fiyatı', available: code !== 'PTTAVM', unavailableText: code === 'PTTAVM' ? 'PTT AVM tek fiyat tutar; okumada liste fiyatı yok.' : null }, { field: 'TITLE', label: 'Ürün Adı', available: true, unavailableText: null },
    { field: 'DESI', label: 'Desi', available: code !== 'SHOPIFY', unavailableText: code === 'SHOPIFY' ? 'Shopify okumasında desi yok.' : null }] }))
const comparisonCell = (field, fieldLabel, outcome, panel, marketplace) => ({ field, fieldLabel, outcome, panel, marketplace, note: null })
const comparisonRow = (index, outcome, panel, marketplace, extra = {}) => {
  const difference = panel != null && marketplace != null ? marketplace - panel : null
  return {
    id: `row-${index}`, outcome, outcomeLabel: { DIFFERENT: 'Farklı', SAME: 'Aynı', UNREADABLE: 'Okunamadı', UNMATCHED: 'Pazaryerinde Var, Panelde Eşleşme Yok', MISSING: 'Panelde Var, Pazaryerinde Yok' }[outcome],
    field: outcome === 'UNMATCHED' || outcome === 'MISSING' ? null : 'STOCK', fieldLabel: outcome === 'UNMATCHED' || outcome === 'MISSING' ? null : 'Stok',
    direction: outcome === 'DIFFERENT' ? (difference > 0 ? 'MARKETPLACE_HIGHER' : 'MARKETPLACE_LOWER') : null, variantId: `v-${index}`, productId: `p-${index % 4}`,
    modelCode: `RVN-ELB-0${410 + index}`, sku: `RVN-ELB-0${410 + index}-SYH-${['S', 'M', 'L', 'XL'][index % 4]}`, barcode: `86900104${String(100 + index).padStart(5, '0')}`,
    title: ['Keten Gömlek Elbise', 'Saten Midi Etek', 'Örme Kazak', 'Kruvaze Ceket'][index % 4], panelValue: panel == null ? null : String(panel), marketplaceValue: marketplace == null ? null : String(marketplace),
    difference: outcome === 'DIFFERENT' ? difference : null, note: null, externalCode: `86900104${String(100 + index).padStart(5, '0')}`, ...extra
  }
}
const comparisonRows = {
  items: [
    comparisonRow(1, 'DIFFERENT', 0, 2), comparisonRow(2, 'DIFFERENT', 0, 1, { note: 'Okuma sırasında sipariş veya iptal var: fark geçici olabilir' }), comparisonRow(3, 'DIFFERENT', 4, 9, { cells: [comparisonCell('STOCK', 'Stok', 'DIFFERENT', '4', '9'), comparisonCell('SALE_PRICE', 'Satış Fiyatı', 'DIFFERENT', '749.90', '699.90'), comparisonCell('TITLE', 'Ürün Adı', 'SAME', 'Örme Kazak', 'Örme Kazak')], differingFields: ['STOCK', 'SALE_PRICE'] }),
    comparisonRow(4, 'DIFFERENT', 12, 5), comparisonRow(5, 'DIFFERENT', 8, 6), comparisonRow(6, 'UNREADABLE', 3, null, { note: 'Pazaryeri yanıtında stok yok' }),
    comparisonRow(7, 'UNMATCHED', null, 4, { note: 'Panelde eşleşen varyant yok', variantId: null, productId: null }), comparisonRow(8, 'MISSING', null, null, { note: 'Bağlı, ama okumada pazaryerinde görülmedi' })
  ],
  page: 1, pageSize: 25, totalCount: 8
}
// The same run grouped by model and colour (İşlem Takibi › Pazaryeri Karşılaştırması › sonuç).
const tally = rows => ({
  same: rows.filter(row => row.outcome === 'SAME').length, different: rows.filter(row => row.outcome === 'DIFFERENT').length, skipped: 0, unreadable: 0,
  passiveOffer: rows.filter(row => row.outcome === 'PASSIVE_OFFER').length, secondListing: rows.filter(row => row.outcome === 'SECOND_LISTING').length,
  unmatched: rows.filter(row => row.outcome === 'UNMATCHED').length, missing: rows.filter(row => row.outcome === 'MISSING').length,
  onSale: rows.filter(row => row.direction === 'MARKETPLACE_ON_SALE').length, notApproved: rows.filter(row => row.outcome === 'NOT_APPROVED').length
})
const sum = (rows, key) => rows.filter(row => ['SAME', 'DIFFERENT', 'UNMATCHED'].includes(row.outcome)).reduce((total, row) => total + Number(row[key] ?? 0), 0)
const gRow = (index, outcome, size, panel, marketplace, extra = {}) => ({
  ...comparisonRow(index, outcome, panel, marketplace, extra), size, colour: extra.colour ?? 'Siyah', brand: 'Ravencia', modelId: extra.modelId ?? 'model-1',
  sku: `RVN-ELB-0411-${(extra.colour ?? 'Siyah').slice(0, 3).toUpperCase()}-${size}`, modelCode: extra.modelCode ?? 'RVN-ELB-0411'
})
const colourGroup = (key, colour, title, rows) => ({ key, colour, title, counts: tally(rows), panelTotal: sum(rows, 'panelValue'), marketplaceTotal: sum(rows, 'marketplaceValue'), hasDifference: rows.some(row => ['DIFFERENT', 'MISSING'].includes(row.outcome) || row.direction === 'MARKETPLACE_ON_SALE'), rows })
const modelGroup = (key, modelCode, brand, colours) => {
  const rows = colours.flatMap(colour => colour.rows)
  return { key, modelCode, brand, counts: tally(rows), panelTotal: sum(rows, 'panelValue'), marketplaceTotal: sum(rows, 'marketplaceValue'), hasDifference: colours.some(colour => colour.hasDifference), colours }
}
const black = [gRow(11, 'SAME', 'S', 3, 3), gRow(12, 'DIFFERENT', 'M', 0, 2, { note: 'İlan pazaryerinde satışa kapalı: stok gönderimi satışı açmaz' }), gRow(13, 'SECOND_LISTING', 'M', null, 0, { note: 'Aynı varyantın ikinci ilanı; asıl ilan: 8690010400112' }), gRow(14, 'DIFFERENT', 'L', 5, 4, { cells: [comparisonCell('STOCK', 'Stok', 'DIFFERENT', '5', '4'), comparisonCell('SALE_PRICE', 'Satış Fiyatı', 'DIFFERENT', '749.90', '699.90'), comparisonCell('TITLE', 'Ürün Adı', 'SAME', 'Keten Gömlek Elbise', 'Keten Gömlek Elbise')], differingFields: ['STOCK', 'SALE_PRICE'] })]
const red = [gRow(21, 'SAME', 'S', 2, 2, { colour: 'Kırmızı' }), gRow(22, 'PASSIVE_OFFER', 'M', 4, 1, { colour: 'Kırmızı', note: 'Paneldeki teklif pasif: stok gönderilmiyor' })]
const calm = [gRow(31, 'SAME', 'S', 6, 6, { modelId: 'model-2', modelCode: 'RVN-ETK-0220', colour: 'Lacivert' }), gRow(32, 'SAME', 'M', 4, 4, { modelId: 'model-2', modelCode: 'RVN-ETK-0220', colour: 'Lacivert' })]
const strays = [gRow(41, 'UNMATCHED', 'M', null, 1, { modelCode: 'TY-55120', colour: 'Bej', direction: 'MARKETPLACE_ON_SALE', note: 'Panelde eşleşen varyant yok', productId: null, variantId: null })]
const comparisonGroups = {
  models: [
    modelGroup('m:model-1', 'RVN-ELB-0411', 'Ravencia', [colourGroup('p:black', 'Siyah', 'Keten Gömlek Elbise Siyah', black), colourGroup('p:red', 'Kırmızı', 'Keten Gömlek Elbise Kırmızı', red)]),
    modelGroup('m:model-2', 'RVN-ETK-0220', 'Ravencia', [colourGroup('p:navy', 'Lacivert', 'Saten Midi Etek Lacivert', calm)])
  ],
  unmatched: [modelGroup('c:TY-55120', 'TY-55120', null, [colourGroup('r:Bej', 'Bej', 'Örme Hırka', strays)])],
  rowCount: black.length + red.length + calm.length + strays.length,
  truncated: false
}
export { FIXTURE_SENTINEL } from './sentinel.mjs'
