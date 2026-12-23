import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  pairStateText, previewAnswersChoice, previewSummary, priceChangeParts, priceChangeSummary, priceText, priceWithStockText, rideAlongVariantsText, rowChanges, rowPriceChange, rowStockChange,
  readingBasis, rowVerdict, sendButtonText, sendChangeParts, sendSummary, stockChangeParts, stockChangeSummary, stockResendJobResult, stockResendKind, stockResendOutcomeLines, stockResendRows,
  type StockResendConnection, type StockResendPreview, type StockResendRow
} from './stock-resend'

// Made-up codes, quantities and prices; nothing reaches a marketplace. The marketplace's known values ("Pazaryerinde Şu An")
// come with their time: 06.12.2026 21:23 UTC is 07.12.2026 00:23 in Istanbul.
const readAt = '2026-12-06T21:23:00Z'
const row = (variantId: string, sku: string, values: Partial<StockResendRow> = {}): StockResendRow => ({
  variantId, sku, modelCode: 'MZ040RCY', available: 0, quantity: null, lastSentQuantity: null, lastSentAt: null, state: 'SEND', reason: null,
  salePrice: null, listPrice: null, lastSentSalePrice: null, lastSentListPrice: null, cardStatus: null, priceNote: null,
  marketQuantity: null, marketQuantityAt: null, marketQuantitySource: null, marketSalePrice: null, marketPriceAt: null, marketPriceSource: null, ...values
})
const known = (quantity: number | null, price: number | null = null): Partial<StockResendRow> => ({
  marketQuantity: quantity, marketQuantityAt: quantity == null ? null : readAt, marketQuantitySource: quantity == null ? null : 'READ',
  marketSalePrice: price, marketPriceAt: price == null ? null : readAt, marketPriceSource: price == null ? null : 'COMPARISON'
})
const store = (connectionId: string, platformCode: string, displayName: string, variants: StockResendRow[], values: Partial<StockResendConnection> = {}): StockResendConnection => ({
  connectionId, platformCode, displayName, eligible: true, skipReason: null, priceNote: null, sendCount: variants.filter(item => item.state === 'SEND').length,
  priceCount: variants.filter(item => item.salePrice != null).length, variants, rideAlong: [], writesStock: true, writesPrice: false, ...values
})
const closed = store('c-hb', 'HEPSIBURADA', 'Hepsiburada', [], { eligible: false, skipReason: 'Otomatik fiyat-stok yazması kapalı; atlandı.', sendCount: 0 })
const rideAlong = [{ productId: 'pd', title: 'Kazak D', brandName: 'Başka Marka', otherBrand: true, cardStatus: null, variants: [row('vd', 'MZ040RCY-DS', { available: 6, quantity: 6, salePrice: 450, listPrice: 450 })] }]

// Stok: Trendyol 3 → 1 (changes), 3 → 3 (same), never read → 0 (unknown), one variant not linked; PttAVM takes its price with
// the stock and carries a card of another brand.
const stockPreview: StockResendPreview = {
  modelCount: 1, cardCount: 2, variantCount: 4, maxModels: 50, kind: 'STOCK', includePrice: false, requiresRideAlongAcknowledgement: true,
  warning: 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.',
  priceNote: 'Trendyol fiyatları değişmez, yalnız stok gönderilir. PttAVM stoğu fiyatsız almaz.',
  connections: [
    store('c-ty', 'TRENDYOL', 'Trendyol', [
      row('v1', 'MZ040RCY-AS', { available: 1, quantity: 1, ...known(3) }),
      row('v2', 'MZ040RCY-AM', { available: 3, quantity: 3, ...known(3) }),
      row('v4', 'MZ040RCY-BM', { available: 0, quantity: 0 }),
      row('v3', 'MZ040RCY-BS', { available: 2, state: 'NOT_LINKED', reason: 'Bağlı değil' })
    ]),
    store('c-ptt', 'PTTAVM', 'PttAVM', [row('v1', 'MZ040RCY-AS', { available: 1, quantity: 1, salePrice: 500, listPrice: 500, ...known(1, 480) })],
      { writesPrice: true, priceNote: 'PttAVM stoğu fiyatsız almaz.', rideAlong }),
    closed
  ]
}
// Fiyat: Trendyol takes the price alone (no quantity); PttAVM takes it only with the panel stock and says so.
const pricePreview: StockResendPreview = {
  ...stockPreview, kind: 'PRICE', includePrice: true, warning: 'Paneldeki geçerli fiyat pazaryerine yazılır; fiyatı stokla birlikte alan mağazaya paneldeki stok da yazılır, panelde 0 olan varyant orada 0 olur.',
  priceNote: 'Geçerli fiyat gönderilir (Özel Fiyat varsa o, yoksa panel fiyatı).',
  connections: [
    store('c-ty', 'TRENDYOL', 'Trendyol', [
      row('v1', 'MZ040RCY-AS', { available: 1, salePrice: 500, listPrice: 600, ...known(3, 480) }),
      row('v2', 'MZ040RCY-AM', { available: 3, salePrice: 500, listPrice: 500, ...known(3, 500) }),
      row('v4', 'MZ040RCY-BM', { available: 0, salePrice: 500, listPrice: 500 }),
      row('v3', 'MZ040RCY-BS', { available: 2, state: 'NOT_LINKED', reason: 'Bağlı değil' })
    ], { writesStock: false, writesPrice: true, priceNote: 'Yalnız fiyat gönderilir; bu mağazadaki stok değişmez.' }),
    store('c-ptt', 'PTTAVM', 'PttAVM', [row('v1', 'MZ040RCY-AS', { available: 1, quantity: 1, salePrice: 500, listPrice: 500, ...known(1, 480) })],
      { writesPrice: true, priceNote: 'PttAVM fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.', rideAlong }),
    closed
  ]
}
// Stok ve Fiyat: both pairs on every store.
const bothPreview: StockResendPreview = {
  ...stockPreview, kind: 'STOCK_AND_PRICE', includePrice: true, priceNote: 'Stokla birlikte geçerli fiyat da gönderilir.',
  connections: [
    store('c-ty', 'TRENDYOL', 'Trendyol', [
      row('v1', 'MZ040RCY-AS', { available: 1, quantity: 1, salePrice: 500, listPrice: 500, ...known(3, 500) }),
      row('v2', 'MZ040RCY-AM', { available: 3, quantity: 3, salePrice: 500, listPrice: 500, ...known(3, 1200) })
    ], { writesPrice: true }),
    closed
  ]
}

// oldApi: the preview of an API from before the three choices (no kind in its answer). answers: the preview per kind.
// sendFailures: what the next presses of Gönder meet, in order: a refusal the server wrote, or 'network' (no answer at all).
const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null; body: unknown }>, jobStatus: 'PENDING', oldApi: false, answers: {} as Record<string, unknown>,
  sendFailures: [] as Array<'network' | { status: number; code: string; message: string }> }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    apiState.calls.push({ path, key: new Headers(init?.headers).get('Idempotency-Key'), body: init?.body ? JSON.parse(String(init.body)) : null })
    if (path === '/products/stock-resend/preview') {
      const kind = (JSON.parse(String(init?.body)) as { kind?: string }).kind ?? 'STOCK'
      const answered = apiState.answers[kind] as StockResendPreview
      if (apiState.oldApi) { const { kind: _kind, ...old } = answered; return old }
      return answered
    }
    if (path === '/products/stock-resend' && apiState.sendFailures.length) {
      const failure = apiState.sendFailures.shift()!
      throw failure === 'network' ? new TypeError('Failed to fetch') : new original.ApiRequestError(failure.message, failure.status, failure.code)
    }
    if (path === '/products/stock-resend') return {
      modelCount: 1,
      replayed: false,
      skipped: [{ connectionId: 'c-hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', reason: 'Otomatik fiyat-stok yazması kapalı; atlandı.' }],
      jobs: [{ connectionId: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', jobId: 'job-ty', lineCount: 3 }]
    }
    if (path === '/jobs/job-ty') return { job: { status: apiState.jobStatus, lastErrorCode: null, lastErrorSummary: null } }
    if (path === '/jobs/job-ty/changes/summary') return { counts: { applied: apiState.jobStatus === 'SUCCEEDED' ? 3 : null, unchanged: 0, rejected: 0, uncertain: 0 } }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { StockResendDialog } from './StockResendDialog'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null
const lira = (value: number) => value.toLocaleString('tr-TR', { style: 'currency', currency: 'TRY' })

describe('stock resend window text', () => {
  // Owner, 18 Dec 2026: the table is a change view, what the marketplace is last known to hold against what goes.
  it('says per pair whether the marketplace value changes, stays or is unknown', () => {
    const [changes, same, unknown, notLinked] = stockPreview.connections[0].variants
    expect(rowStockChange(changes)).toMatchObject({ kind: 'changed', known: 3, next: 1 })
    expect(pairStateText(rowStockChange(changes))).toBe('Değişecek: 3 → 1')
    expect(pairStateText(rowStockChange(same))).toBe('Aynı (3)')
    expect(pairStateText(rowStockChange(unknown))).toBe('Bilinmiyor → 0')
    expect(rowStockChange(notLinked).kind).toBe('none')
    // Unknown is never read as 0 or as the panel's own send marks.
    expect(rowStockChange({ ...unknown, lastSentQuantity: 0 } as StockResendRow).kind).toBe('unknown')
    const [up, equal, first] = pricePreview.connections[0].variants
    expect(pairStateText(rowPriceChange(up), priceText)).toBe(`Değişecek: ${lira(480)} → ${lira(500)}`)
    expect(pairStateText(rowPriceChange(equal), priceText)).toBe(`Aynı (${lira(500)})`)
    expect(pairStateText(rowPriceChange(first), priceText)).toBe(`Bilinmiyor → ${lira(500)}`)
    // A line that goes without its stock (Fiyat on Trendyol) has no stock pair.
    expect(rowStockChange(up).kind).toBe('none')
  })

  it('filters to the rows that change (unknown included) and to the zero-stock rows', () => {
    const trendyol = stockPreview.connections[0]
    expect(stockResendRows(trendyol).map(item => item.sku)).toEqual(['MZ040RCY-AS', 'MZ040RCY-BM', 'MZ040RCY-AM', 'MZ040RCY-BS'])
    expect(stockResendRows(trendyol, { changesOnly: true }).map(item => item.sku)).toEqual(['MZ040RCY-AS', 'MZ040RCY-BM'])
    expect(stockResendRows(trendyol, { zeroOnly: true }).map(item => item.sku)).toEqual(['MZ040RCY-BM'])
    expect(rowChanges(pricePreview.connections[0].variants[1], { stock: false, price: true })).toBe(false)
    expect(rowChanges(pricePreview.connections[0].variants[0], { stock: false, price: true })).toBe(true)
  })

  // Owner, 18 Dec 2026: changing rows first, then unknown, then same, then the ones that do not go; SKU order inside each group.
  it('orders the rows changing, unknown, same, not sent and gives each one short badge', () => {
    const sku = (name: string, values: Partial<StockResendRow>) => row(`v-${name}`, name, { available: 1, quantity: 1, ...values })
    const connection = store('c', 'TRENDYOL', 'Trendyol', [
      sku('Z-OFF', { state: 'NOT_SENT', reason: 'Kapalı' }), sku('B-SAME', known(1)), sku('A-SAME', known(1)), sku('C-UNKNOWN', {}), sku('D-CHANGE', known(5)), sku('A-CHANGE', known(7))
    ])
    const rows = stockResendRows(connection)
    expect(rows.map(item => item.sku)).toEqual(['A-CHANGE', 'D-CHANGE', 'C-UNKNOWN', 'A-SAME', 'B-SAME', 'Z-OFF'])
    const pairs = { stock: true, price: false }
    expect(rows.map(item => rowVerdict(item, pairs).label)).toEqual(['Stok Değişecek', 'Stok Değişecek', 'Bilinmiyor', 'Aynı', 'Aynı', 'Gönderilmez'])
    const both = { stock: true, price: true }
    expect(rowVerdict(row('x', 'X', { quantity: 1, salePrice: 5, ...known(2, 4) }), both).label).toBe('Stok ve Fiyat Değişecek')
    expect(rowVerdict(row('x', 'X', { quantity: 1, salePrice: 5, ...known(1, 4) }), both).label).toBe('Fiyat Değişecek')
  })

  it('states the reading time once, from the time most known values share', () => {
    const at = (iso: string) => ({ marketQuantity: 1, marketQuantityAt: iso, marketQuantitySource: 'READ' })
    const rows = [row('a', 'A', at(readAt)), row('b', 'B', at(readAt)), row('c', 'C', at('2026-12-05T10:00:00Z')), row('d', 'D', {})]
    expect(readingBasis(rows, { stock: true, price: false })).toEqual({ key: '07.12.2026 00:23', text: 'Gece okuması, 07.12.2026 00:23' })
    expect(readingBasis([row('d', 'D', {})], { stock: true, price: false })).toBeNull()
  })

  it('opens Gönder only for a preview that echoes the kind and holds every ticked marketplace', () => {
    const { kind: _none, ...old } = stockPreview
    expect([stockResendKind('stock'), stockResendKind('price'), stockResendKind('both')]).toEqual(['STOCK', 'PRICE', 'STOCK_AND_PRICE'])
    expect(previewAnswersChoice(stockPreview, 'stock', ['c-ty', 'c-ptt'])).toBe(true)
    expect(previewAnswersChoice(stockPreview, 'price', ['c-ty'])).toBe(false)
    expect(previewAnswersChoice(pricePreview, 'price', ['c-ty'])).toBe(true)
    expect(previewAnswersChoice(pricePreview, 'both', ['c-ty'])).toBe(false)
    expect(previewAnswersChoice(bothPreview, 'both', ['c-ty'])).toBe(true)
    expect(previewAnswersChoice(old as StockResendPreview, 'stock', ['c-ty'])).toBe(false)
    expect(previewAnswersChoice(stockPreview, 'stock', ['c-ty', 'c-hb'])).toBe(false)
    expect(previewAnswersChoice(stockPreview, 'stock', ['c-ty', 'c-unknown'])).toBe(false)
  })

  // The line above Gönder counts the rows that actually change, per pair the stores write.
  it('counts the rows that change, the unknown ones and the largest price moves', () => {
    expect(stockChangeSummary(stockPreview.connections)).toMatchObject({ sent: 5, changed: 1, unknown: 2 })
    expect(stockChangeParts(stockChangeSummary([stockPreview.connections[0]]))).toEqual(['1 satırda stok değişecek', '1 satırın stoğu bilinmiyor'])
    // Fiyat: Trendyol writes no stock, so only PttAVM's stock (with its ride-along card) is counted.
    expect(stockChangeSummary(pricePreview.connections)).toMatchObject({ sent: 2, changed: 0, unknown: 1 })
    const prices = priceChangeSummary(pricePreview.connections)
    expect(prices).toMatchObject({ sent: 5, changed: 2, unknown: 2, big: false })
    expect(priceChangeParts(prices)).toEqual(['2 satırda fiyat değişecek', 'en büyük artış %4,2', '2 satırın fiyatı bilinmiyor'])
    expect(priceChangeSummary(bothPreview.connections)).toMatchObject({ changed: 1, big: true })
    expect(priceChangeParts(priceChangeSummary(bothPreview.connections))).toEqual(['1 satırda fiyat değişecek', 'en büyük düşüş %58'])
    expect(sendChangeParts(stockChangeSummary([]), null)).toEqual([])
    expect(sendChangeParts(stockChangeSummary([bothPreview.connections[0]]), priceChangeSummary([]))).toEqual(['1 satırda stok değişecek', 'Fiyat gönderilecek satır yok.'])
    expect(stockChangeParts(stockChangeSummary([store('x', 'N11', 'n11', [row('a', 'A', { quantity: 2, ...known(2) })])]))).toEqual(['Değişecek stok yok'])
  })

  it('names what goes on the button, the stores that take the price with the stock, and uses no middle dot', () => {
    expect(sendButtonText(stockPreview)).toBe('Stoğu Gönder (2 pazaryeri, 4 satır)')
    expect(sendButtonText(pricePreview, new Set(['c-ptt']), 'price')).toBe('Fiyatı Gönder (1 pazaryeri, 3 satır)')
    expect(sendButtonText(bothPreview, new Set(), 'both')).toBe('Stok ve Fiyatı Gönder (1 pazaryeri, 2 satır)')
    expect(priceWithStockText(pricePreview.connections.slice(0, 2))).toBe('PttAVM fiyatı stokla birlikte alır; bu mağazaya paneldeki güncel stok da gider.')
    expect(priceWithStockText([pricePreview.connections[0]])).toBe('')
    expect(priceWithStockText([store('a', 'HEPSIBURADA', 'HB', []), store('b', 'N11', 'n11', []), store('c', 'PTTAVM', 'P', [])]))
      .toBe('Hepsiburada, N11 ve PttAVM fiyatı stokla birlikte alır; bu mağazalara paneldeki güncel stok da gider.')
    expect(sendSummary(stockPreview, 'price', 2)).toBe('2 ürün, 4 varyant, Fiyat, 2 pazaryeri')
    expect(previewSummary({ modelCount: 1, cardCount: 8, variantCount: 24 })).toBe('1 model, 8 renk kartı, 24 varyant')
    expect(rideAlongVariantsText([{ sku: 'X-1', quantity: 2, salePrice: null }, { sku: 'X-2', quantity: 6, salePrice: 450 }])).toBe(`X-1: 2 adet; X-2: 6 adet, ${lira(450)}`)
    expect(stockResendOutcomeLines([{ name: 'Trendyol', result: stockResendJobResult('SUCCEEDED', null, null, { applied: 2 }) }])).toEqual(['Trendyol: Uygulandı; uygulandı 2, reddedildi 0, belirsiz 0.'])
  })

  it('reads a job as applied, refused or unknown per marketplace', () => {
    expect(stockResendJobResult('SUCCEEDED', null, null, { applied: 3, unchanged: 1, rejected: 0, uncertain: 0 })).toMatchObject({ state: 'done', applied: 4, settled: true })
    // A line a newer value replaced, or one still without its answer, was not applied.
    expect(stockResendJobResult('SUCCEEDED', null, null, { superseded: 2 })).toMatchObject({ state: 'done', label: 'Gönderildi; 2 satırda değer yeniden değişti, yenisi ayrıca gönderilir', applied: 0, settled: true })
    expect(stockResendJobResult('SUCCEEDED', null, null, { applied: 3, pending: 1 })).toMatchObject({ state: 'partial', label: 'Kısmen uygulandı; 1 satırın cevabı bekleniyor', applied: 3, settled: true })
    expect(stockResendJobResult('SUCCEEDED', null, null, { applied: 1, pending: 0, superseded: 0 }).label).toBe('Uygulandı')
    expect(stockResendJobResult('MANUAL_REVIEW', 'PRICE_INVENTORY_LINES_UNCONFIRMED', 'Satır adlandırılmadı.', { applied: 1, uncertain: 2 })).toMatchObject({ state: 'review', unknown: 2, settled: true })
    expect(stockResendJobResult('RETRY_SCHEDULED', 'ORDER_READ_PENDING', null, null)).toMatchObject({ state: 'waiting', settled: false })
    expect(stockResendJobResult('BLOCKED', 'PRICE_INVENTORY_REJECTED', 'Tüm satırlar reddedildi.', { rejected: 2 })).toMatchObject({ state: 'failed', label: 'Gönderilemedi — Tüm satırlar reddedildi', rejected: 2 })
  })
})

describe('StockResendDialog', () => {
  let container: HTMLDivElement
  let root: Root

  beforeEach(() => {
    localStorage.clear()
    apiState.calls.length = 0
    apiState.jobStatus = 'PENDING'
    apiState.oldApi = false
    apiState.sendFailures = []
    apiState.answers = { STOCK: stockPreview, PRICE: pricePreview, STOCK_AND_PRICE: bothPreview }
    container = document.createElement('div')
    document.body.appendChild(container)
  })

  afterEach(() => {
    act(() => root.unmount())
    container.remove()
    document.body.innerHTML = ''
  })

  async function settle(ms = 20) {
    await settleWhileBusy(busyClient, 1, ms)
  }
  async function open(onDone = vi.fn()) {
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={(busyClient = new QueryClient({ defaultOptions: { queries: { retry: false } } }))}><StockResendDialog productIds={['p1', 'p2']} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>)
    })
    await settle()
  }
  const button = (start: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith(start))!
  const radio = (name: string) => [...document.querySelectorAll<HTMLButtonElement>('[role=radio]')].find(item => item.textContent === name)!
  const tabOf = (name: string) => [...document.querySelectorAll<HTMLButtonElement>('[role=tab]')].find(item => item.textContent?.includes(name))!
  const market = (name: string) => [...document.querySelectorAll<HTMLElement>('.srs-markets .srs-tab')].find(item => item.textContent?.includes(name))!.querySelector('input')!
  const filter = (name: string) => [...document.querySelectorAll<HTMLLabelElement>('.srs-zero')].find(label => label.textContent === name)!.querySelector('input')!
  const note = () => document.querySelector('.rr-m-foot .rr-note')!.textContent
  const heads = () => [...document.querySelectorAll('.srs-tbl thead th')].map(cell => cell.textContent)
  const bodyRows = () => [...document.querySelectorAll('.srs-tbl tbody tr')].map(item => [...item.querySelectorAll('td')].map(cell => cell.textContent))
  const summary = () => [...(document.querySelector('.srs-prices')?.querySelectorAll('li') ?? [])].map(item => item.textContent)

  it('shows per marketplace what changes there before anything is sent, then sends once with one key and reports the result', async () => {
    const onDone = vi.fn()
    await open(onDone)

    expect(apiState.calls.map(call => call.path)).toEqual(['/products/stock-resend/preview'])
    expect(apiState.calls[0].body).toMatchObject({ kind: 'STOCK' })
    const text = document.body.textContent ?? ''
    expect(document.querySelector('.rr-m-head, .rr-modal')?.textContent).toContain('Stok ve Fiyatı Gönder')
    expect(text).toContain('1 model, 2 renk kartı, 4 varyant')
    expect(market('Hepsiburada').closest('.srs-tab')!.getAttribute('title')).toBe('Otomatik fiyat-stok yazması kapalı; atlandı.')
    // No warning box; what is specific to a marketplace sits in its tab's title.
    expect(document.querySelector('.srs-warn')).toBeNull()
    expect(market('PttAVM').closest('.srs-tab')!.getAttribute('title')).toContain('PttAVM stoğu fiyatsız almaz.')
    expect(market('Trendyol').closest('.srs-tab')!.getAttribute('title')).toContain('Trendyol fiyatları değişmez, yalnız stok gönderilir.')
    // One scroll: the table sits in the flow, its tools row (filters, reading time) right above it.
    expect(document.querySelector('.srs-tools + .srs-tblwrap')).toBeTruthy()
    expect(document.querySelector('.srs-tools')!.textContent).toContain('Pazaryerindeki değerler:')
    expect(text).not.toContain(' · ')
    // The change view: Varyant, the marketplace's last known value with its date, what goes, and a plain Durum.
    expect(heads()).toEqual(['Varyant', 'Pazaryerinde', 'Gönderilecek', 'Durum'])
    // Rows in order: changing, unknown, same, not sent. The date is written once above the table, never in a cell.
    expect(bodyRows()).toEqual([
      ['MZ040RCY-AS', '3 adet', '1 adet', 'Stok Değişecek'],
      ['MZ040RCY-BM', 'Bilinmiyor', '0 adet', 'Bilinmiyor'],
      ['MZ040RCY-AM', '3 adet', '3 adet', 'Aynı'],
      ['MZ040RCY-BS', 'Bilinmiyor', '—', 'Bağlı Değil']
    ])
    expect(document.querySelector('.srs-basis')!.textContent).toBe('Pazaryerindeki değerler: Gece okuması, 07.12.2026 00:23')
    expect(document.querySelector('.srs-tbl tbody')!.textContent).not.toContain('07.12.2026')
    expect(document.querySelectorAll('.srs-tbl tbody .srs-badge')).toHaveLength(4)
    expect(document.querySelector('.srs-tbl tbody tr')!.classList.contains('srs-changed')).toBe(true)
    // PttAVM takes its price with the stock even on Stok, so the price part is there too (its own line and the ride-along card's).
    expect(summary()).toEqual(['1 satırda stok değişecek', '2 satırın stoğu bilinmiyor', '1 satırda fiyat değişecek', 'en büyük artış %4,2', '1 satırın fiyatı bilinmiyor'])

    await act(async () => { filter('Yalnız Değişecekler').click() })
    expect(bodyRows().map(cells => cells[0])).toEqual(['MZ040RCY-AS', 'MZ040RCY-BM'])
    await act(async () => { filter('Yalnız Stoğu 0 Olanlar').click() })
    expect(bodyRows().map(cells => cells[0])).toEqual(['MZ040RCY-BM'])

    const send = button('Stoğu Gönder')
    // The PttAVM tab names the card of another brand that rides along, with its price, and the button waits for the tick.
    expect(send.disabled).toBe(true)
    await act(async () => { tabOf('PttAVM').click() })
    const ride = document.querySelector('.srs-ride')!
    expect(ride.textContent).toContain('Seçmediğiniz şu kartlar da aynı PttAVM ürününde olduğu için gönderilecek:')
    expect(ride.textContent).toContain('Farklı marka: Başka Marka')
    expect(ride.textContent).toContain(`MZ040RCY-DS: 6 adet, ${lira(450)}`)
    // PttAVM takes its price with the stock even on Stok: both pairs, a two-row head.
    expect(heads()).toEqual(['Varyant', 'Stok', 'Fiyat', 'Durum', 'Pazaryerinde', 'Gönderilecek', 'Pazaryerinde', 'Gönderilecek'])
    await act(async () => { document.querySelector<HTMLInputElement>('.srs-ack input')!.click() })
    expect(send.disabled).toBe(false)
    await act(async () => { send.click() })
    await settle()
    const sends = apiState.calls.filter(call => call.path === '/products/stock-resend')
    expect(sends).toHaveLength(1)
    expect(sends[0].key).toMatch(/\S/)
    expect(sends[0].body).toEqual({ productIds: ['p1', 'p2'], acknowledgeRideAlong: true, kind: 'STOCK', includePrice: false, connectionIds: ['c-ty', 'c-ptt'] })

    apiState.jobStatus = 'SUCCEEDED'
    await settle(1_100)
    expect(document.body.textContent).toContain('Uygulandı 3')
    expect(document.querySelector('.srs-result')!.textContent).not.toContain(' · ')
    expect(onDone).toHaveBeenCalledWith(expect.objectContaining({ kind: 'success', title: 'Stok Pazaryerine Gönderildi', lines: ['Trendyol: Uygulandı; uygulandı 3, reddedildi 0, belirsiz 0.'] }))
  })

  // "Ne Gönderilsin?" (owner, 18 Dec 2026): Stok, Fiyat or Stok ve Fiyat; every opening starts on Stok, nothing is remembered.
  it('offers three kinds and opens on Stok every time', async () => {
    await open()
    expect([...document.querySelectorAll<HTMLButtonElement>('[role=radio]')].map(item => [item.textContent, item.getAttribute('aria-checked')]))
      .toEqual([['Stok', 'true'], ['Fiyat', 'false'], ['Stok ve Fiyat', 'false']])
    expect(document.body.textContent).not.toContain('Yalnız fiyat gönderilemez')
    await act(async () => { radio('Stok ve Fiyat').click() })
    await settle()
    expect(localStorage.length + sessionStorage.length).toBe(0)
    act(() => root.unmount())
    await open()
    expect(radio('Stok').getAttribute('aria-checked')).toBe('true')
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend/preview').map(call => (call.body as { kind?: string }).kind)).toEqual(['STOCK', 'STOCK_AND_PRICE', 'STOCK'])
  })

  // "Fiyat": Trendyol gets the price alone (the price pair only); PttAVM takes it only with the panel stock and the window says
  // so in one line, under the choice and on the store, never silently.
  it('sends the price alone where it can and says plainly where the stock goes with it', async () => {
    await open()
    await act(async () => { radio('Fiyat').click() })
    await settle()
    expect(document.querySelector('.srs-with-stock')!.textContent).toBe('PttAVM fiyatı stokla birlikte alır; bu mağazaya paneldeki güncel stok da gider.')
    expect(market('PttAVM').closest('.srs-tab')!.getAttribute('title')).toContain('stokla birlikte')
    expect(market('Trendyol').closest('.srs-tab')!.getAttribute('title')).not.toContain('stokla birlikte')
    expect(heads()).toEqual(['Varyant', 'Pazaryerinde', 'Gönderilecek', 'Durum'])
    expect(bodyRows()[0]).toEqual(['MZ040RCY-AS', lira(480), `${lira(500)}Liste ${lira(600)}`, 'Fiyat Değişecek'])
    expect(document.querySelector('.srs-tbl tbody tr td:nth-child(3)')!.getAttribute('title')).toBe(`Liste fiyatı ${lira(600)}`)
    expect(bodyRows()[1][3]).toBe('Bilinmiyor')
    expect(document.querySelector('.srs-price')!.textContent).toBe('Yalnız fiyat gönderilir; bu mağazadaki stok değişmez.')
    expect(filter('Yalnız Değişecekler')).toBeTruthy()
    expect([...document.querySelectorAll('.srs-zero')].map(label => label.textContent)).toEqual(['Yalnız Değişecekler'])
    await act(async () => { tabOf('PttAVM').click() })
    expect(document.querySelector('.srs-price')!.textContent).toBe('PttAVM fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.')
    expect(heads()).toContain('Stok')
    // PttAVM unticked: only Trendyol goes, the price alone; the with-stock line is gone.
    await act(async () => { market('PttAVM').click() })
    expect(document.querySelector('.srs-with-stock')).toBeNull()
    expect(summary()).toEqual(['1 satırda fiyat değişecek', 'en büyük artış %4,2', '1 satırın fiyatı bilinmiyor'])
    expect(note()).toBe('2 ürün, 4 varyant, Fiyat, 1 pazaryeri')
    await act(async () => { button('Fiyatı Gönder').click() })
    await settle()
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend').map(call => call.body))
      .toEqual([{ productIds: ['p1', 'p2'], acknowledgeRideAlong: false, kind: 'PRICE', includePrice: true, connectionIds: ['c-ty'] }])
  })

  // "Stok ve Fiyat": two pairs under Stok and Fiyat, the Durum one line each; a big price move adds the warning, Gönder stays open.
  it('shows both pairs on Stok ve Fiyat and warns of a big price change', async () => {
    await open()
    await act(async () => { radio('Stok ve Fiyat').click() })
    await settle()
    expect(heads()).toEqual(['Varyant', 'Stok', 'Fiyat', 'Durum', 'Pazaryerinde', 'Gönderilecek', 'Pazaryerinde', 'Gönderilecek'])
    expect(bodyRows().map(cells => cells[5])).toEqual(['Fiyat Değişecek', 'Stok Değişecek'])
    expect(document.querySelectorAll('.srs-tbl tbody tr td:last-child')[1].getAttribute('title')).toBe(`Stok: Değişecek: 3 → 1; Fiyat: Aynı (${lira(500)})`)
    expect(summary()).toEqual(['1 satırda stok değişecek', '1 satırda fiyat değişecek', 'en büyük düşüş %58'])
    expect(document.querySelector('.srs-prices .rr-callout.rr-warn')!.textContent).toBe('Büyük fiyat değişikliği var: göndermeden önce satırları kontrol edin.')
    expect(button('Stok ve Fiyatı Gönder').disabled).toBe(false)
  })

  // Deploy overlap: an API from before the three choices ignores the kind and would send the stock everywhere. Its preview does not
  // echo the kind, so Gönder stays closed in every mode.
  it('keeps Gönder closed while the server does not echo the kind (new web, old API)', async () => {
    apiState.oldApi = true
    await open()
    await act(async () => { market('PttAVM').click() })
    expect(button('Stoğu Gönder').disabled).toBe(true)
    expect(note()).toBe('Sunucu güncelleniyor, birazdan yeniden deneyin.')
    await act(async () => { radio('Fiyat').click() })
    await settle()
    expect(button('Fiyatı Gönder').disabled).toBe(true)
    expect(document.querySelector('.srs-prices')).toBeNull()
    expect(apiState.calls.some(call => call.path === '/products/stock-resend')).toBe(false)
  })

  // "Hangi Pazaryerleri?": every eligible one ticked, a closed one off with its reason; with none ticked nothing can go.
  it('needs at least one marketplace and shows a closed one off with its reason', async () => {
    await open()
    const off = market('Hepsiburada')
    expect(off.disabled).toBe(true)
    expect(off.closest('.srs-tab')!.getAttribute('title')).toBe('Otomatik fiyat-stok yazması kapalı; atlandı.')
    expect(market('Trendyol').checked && market('PttAVM').checked).toBe(true)
    // The tab turns the table, the tick only includes or leaves out: tabbing to a store never changes what goes.
    expect(tabOf('Trendyol').getAttribute('aria-selected')).toBe('true')
    await act(async () => { tabOf('PttAVM').click() })
    expect(tabOf('PttAVM').getAttribute('aria-selected')).toBe('true')
    expect(market('PttAVM').checked).toBe(true)
    expect(market('Trendyol').getAttribute('aria-label')).toBe('Trendyol gönderime dahil')
    await act(async () => { market('Trendyol').click() })
    await act(async () => { market('PttAVM').click() })
    expect(button('Pazaryeri Seçin').disabled).toBe(true)
    expect(note()).toBe('En az bir pazaryeri seçin.')
    // One bar: every eligible marketplace stays a tab (the tick and the tab are separate controls), the closed one is a disabled tab.
    expect([...document.querySelectorAll<HTMLButtonElement>('[role=tab]')].map(item => [item.textContent, item.disabled])).toEqual([['Trendyol3', false], ['PttAVM1', false], ['HepsiburadaKapalı', true]])
    expect(document.querySelectorAll('.srs-markets input[type=checkbox]')).toHaveLength(3)
  })

  // Write-flow review (20 Dec 2026): the quick edit saved twice on a double click (95b9b7596); Gönder writes on live marketplaces.
  async function readyToSend() {
    await open()
    await act(async () => { tabOf('PttAVM').click() })
    await act(async () => { document.querySelector<HTMLInputElement>('.srs-ack input')!.click() })
    return () => apiState.calls.filter(call => call.path === '/products/stock-resend')
  }

  it('a double click on Gönder sends one request', async () => {
    const sends = await readyToSend()
    const send = button('Stoğu Gönder')
    await act(async () => { send.click(); send.click() })
    await settle()
    expect(sends()).toHaveLength(1)
  })

  it('a press after a refusal is a new request; a press after a lost answer sends the same request again', async () => {
    const sends = await readyToSend()
    apiState.sendFailures.push({ status: 409, code: 'STOCK_RESEND_IN_PROGRESS', message: 'Önceki pazaryerine gönderim sürüyor.' }, 'network')
    await act(async () => { button('Stoğu Gönder').click() })
    await settle()
    expect(note()).toBe('Önceki pazaryerine gönderim sürüyor.')
    await act(async () => { button('Stoğu Gönder').click() })
    await settle()
    await act(async () => { button('Stoğu Gönder').click() })
    await settle()
    const keys = sends().map(call => call.key)
    expect(keys).toHaveLength(3)
    // The refusal was answered and is kept under its key: the next press gets a key of its own, so it really runs.
    expect(keys[1]).not.toBe(keys[0])
    // No answer came: the same request goes again under its key, so a first attempt that did arrive is not started twice.
    expect(keys[2]).toBe(keys[1])
    expect(document.querySelector('.srs-result')).not.toBeNull()
  })
})
