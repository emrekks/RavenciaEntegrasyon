import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  lastSentText, previewAnswersChoice, priceChangeSummary, priceChangeParts, priceText, rideAlongVariantsText, rowPriceChange, rowShowsListPrice, rowStateText, rowStockChange, sendButtonText,
  sendChangeParts, stockChangeSummary, stockChangeParts, stockResendJobResult, stockResendOutcomeLines, stockResendRows, type StockResendPreview
} from './stock-resend'

// Made-up codes and quantities; nothing reaches a marketplace.
const noPrice = { salePrice: null, listPrice: null, lastSentSalePrice: null, lastSentListPrice: null, cardStatus: null, priceNote: null }
const preview: StockResendPreview = {
  modelCount: 1, cardCount: 2, variantCount: 3, maxModels: 50,
  warning: 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.',
  priceNote: 'Trendyol fiyatları değişmez, yalnız stok gönderilir. PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM’ye yazılır.',
  requiresRideAlongAcknowledgement: true,
  includePrice: false,
  connections: [
    { connectionId: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', eligible: true, skipReason: null, priceNote: null, sendCount: 2, priceCount: 0, rideAlong: [], variants: [
      { variantId: 'v1', sku: 'MZ040RCY-AS', modelCode: 'MZ040RCY', available: 0, quantity: 0, lastSentQuantity: null, lastSentAt: null, state: 'SEND', reason: null, ...noPrice },
      { variantId: 'v2', sku: 'MZ040RCY-AM', modelCode: 'MZ040RCY', available: 3, quantity: 3, lastSentQuantity: 2, lastSentAt: '2026-11-30T11:05:00Z', state: 'SEND', reason: null, ...noPrice },
      { variantId: 'v3', sku: 'MZ040RCY-BS', modelCode: 'MZ040RCY', available: 2, quantity: null, lastSentQuantity: null, lastSentAt: null, state: 'NOT_LINKED', reason: 'Bağlı değil', ...noPrice }
    ] },
    { connectionId: 'c-ptt', platformCode: 'PTTAVM', displayName: 'PttAVM', eligible: true, skipReason: null,
      priceNote: 'PttAVM stoğu fiyatsız almaz: stokla birlikte normal gönderimin göndereceği geçerli fiyat gider.', sendCount: 1, priceCount: 1, variants: [
      {
        variantId: 'v1',
        sku: 'MZ040RCY-AS',
        modelCode: 'MZ040RCY',
        available: 0,
        quantity: 0,
        lastSentQuantity: null,
        lastSentAt: null,
        state: 'SEND',
        reason: null,
        salePrice: 500,
        listPrice: 500,
        lastSentSalePrice: 480,
        lastSentListPrice: 480,
        cardStatus: null,
        priceNote: null
      }
    ],
    rideAlong: [
      {
        productId: 'pd',
        title: 'Kazak D',
        brandName: 'Başka Marka',
        otherBrand: true,
        cardStatus: null,
        variants: [
          {
            variantId: 'vd',
            sku: 'MZ040RCY-DS',
            modelCode: 'MZ040RCY',
            available: 6,
            quantity: 6,
            lastSentQuantity: null,
            lastSentAt: null,
            state: 'SEND',
            reason: null,
            salePrice: 450,
            listPrice: 450,
            lastSentSalePrice: null,
            lastSentListPrice: null,
            cardStatus: null,
            priceNote: null
          }
        ]
      }
    ]
    },
    { connectionId: 'c-hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', eligible: false, skipReason: 'Otomatik fiyat-stok yazması kapalı; atlandı.', priceNote: null, sendCount: 0, priceCount: 0, variants: [], rideAlong: null }
  ]
}

// oldApi: the preview of an API from before "Stok ve Fiyat" (no includePrice in its answer). priced: the rows the preview
// answers with "Stok ve Fiyat" (null: the stock rows above).
const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null; body: unknown }>, jobStatus: 'PENDING', oldApi: false, priced: null as unknown }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    apiState.calls.push({ path, key: new Headers(init?.headers).get('Idempotency-Key'), body: init?.body ? JSON.parse(String(init.body)) : null })
    if (path === '/products/stock-resend/preview') {
      const includePrice = (JSON.parse(String(init?.body)) as { includePrice?: boolean }).includePrice === true
      const { includePrice: _echo, ...old } = preview
      if (apiState.oldApi) return old
      return includePrice && apiState.priced ? apiState.priced : { ...preview, includePrice }
    }
    if (
      path === '/products/stock-resend'
    ) return {
      modelCount: 1,
      replayed: false,
      skipped: [{ connectionId: 'c-hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', reason: 'Otomatik fiyat-stok yazması kapalı; atlandı.' }],
      jobs: [{ connectionId: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', jobId: 'job-ty', lineCount: 2 }]
    }
    if (path === '/jobs/job-ty') return { job: { status: apiState.jobStatus, lastErrorCode: null, lastErrorSummary: null } }
    if (path === '/jobs/job-ty/changes/summary') return { counts: { applied: apiState.jobStatus === 'SUCCEEDED' ? 2 : null, unchanged: 0, rejected: 0, uncertain: 0 } }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { StockResendDialog } from './StockResendDialog'
import { settleWhileBusy } from '../../../test/render'

let busyClient: QueryClient | null = null

describe('stock resend window text', () => {
  it('filters to the zero-stock lines and says when a variant was never sent', () => {
    expect(stockResendRows(preview.connections[0], true).map(row => row.sku)).toEqual(['MZ040RCY-AS'])
    expect(stockResendRows(preview.connections[0], false)).toHaveLength(3)
    expect(lastSentText(preview.connections[0].variants[0])).toBe('hiç gönderilmedi')
    expect(lastSentText(preview.connections[0].variants[1])).toMatch(/^2 adet · 30\.11\.2026 14:05$/)
    expect(rowStateText(preview.connections[0].variants[0])).toBe('0 adet gönderilecek')
    expect(rowStateText(preview.connections[0].variants[2])).toBe('Bağlı değil')
    expect(sendButtonText(preview)).toBe('Stoğu Gönder (2 pazaryeri, 3 satır)')
    expect(rideAlongVariantsText([{ sku: 'X-1', quantity: 2, salePrice: null }])).toBe('X-1 2 adet')
    expect(priceText(null)).toBe('—')
    // A sent line without a quantity (n11depom with Stok ve Fiyat): the price alone goes.
    expect(rowStateText({ state: 'SEND', reason: null, quantity: null })).toBe('Yalnız fiyat gönderilecek')
  })

  it('opens Gönder only for a preview that echoes the choice and holds every ticked marketplace', () => {
    const { includePrice: _none, ...old } = preview
    expect(previewAnswersChoice(preview, 'stock', ['c-ty', 'c-ptt'])).toBe(true)
    expect(previewAnswersChoice(preview, 'price', ['c-ty'])).toBe(false)
    expect(previewAnswersChoice({ ...preview, includePrice: true }, 'price', ['c-ty'])).toBe(true)
    expect(previewAnswersChoice(old as StockResendPreview, 'stock', ['c-ty'])).toBe(false)
    // A ticked marketplace the answer does not hold as open (closed, or not in it at all).
    expect(previewAnswersChoice(preview, 'stock', ['c-ty', 'c-hb'])).toBe(false)
    expect(previewAnswersChoice(preview, 'stock', ['c-ty', 'c-unknown'])).toBe(false)
  })

  it('counts the prices that change against the last confirmed ones, the largest rise and drop, and the first prices', () => {
    const row = (salePrice: number | null, lastSentSalePrice: number | null, state = 'SEND') => ({ ...preview.connections[0].variants[0], state, salePrice, lastSentSalePrice })
    expect(rowPriceChange(row(110, 100))).toMatchObject({ kind: 'changed' })
    expect(rowPriceChange(row(100, 100)).kind).toBe('same')
    expect(rowPriceChange(row(100, null)).kind).toBe('first')
    expect(rowPriceChange(row(null, 100)).kind).toBe('none')
    expect(rowPriceChange(row(100, 90, 'NOT_SENT')).kind).toBe('none')
    const connection = (variants: ReturnType<typeof row>[]) => ({ ...preview.connections[0], variants, rideAlong: [] })
    const calm = priceChangeSummary([connection([row(112, 100), row(100, 100), row(90, 100), row(50, null), row(null, 70)])])
    expect(calm).toMatchObject({ priced: 4, changed: 2, first: 1, big: false })
    expect(priceChangeParts(calm)).toEqual(['2 fiyat değişiyor', 'en büyük artış %12', 'en büyük düşüş %10', '1 ilk fiyat'])
    // Exactly half down and exactly double up are not "big"; a kuruş beyond is.
    expect(priceChangeSummary([connection([row(50, 100), row(200, 100)])]).big).toBe(false)
    expect(priceChangeSummary([connection([row(49.99, 100)])]).big).toBe(true)
    expect(priceChangeSummary([connection([row(200.01, 100)])]).big).toBe(true)
    expect(priceChangeParts(priceChangeSummary([connection([row(10, 100)])]))).toEqual(['1 fiyat değişiyor', 'en büyük düşüş %90'])
    expect(priceChangeParts(priceChangeSummary([connection([row(100, 100), row(5, null)])]))).toEqual(['Değişen fiyat yok', '1 ilk fiyat'])
    expect(priceChangeParts(priceChangeSummary([connection([row(null, 100)])]))).toEqual(['Fiyat gönderilecek satır yok.'])
    // The cards a PTT AVM product carries beyond the selection are counted too (450 ₺, never sent: a first price).
    expect(priceChangeSummary([preview.connections[1]])).toMatchObject({ priced: 2, changed: 1, first: 1 })
  })

  // A line writes its sale and its list price together, so the summary compares both with the confirmed ones
  // (the send's own comparison: PriceInventorySendPolicy.MatchesLastSent).
  describe('a line whose list price goes with its sale price', () => {
    const row = (salePrice: number, listPrice: number, lastSentSalePrice: number | null, lastSentListPrice: number | null) =>
      ({ ...preview.connections[0].variants[0], salePrice, listPrice, lastSentSalePrice, lastSentListPrice })
    const summed = (...rows: ReturnType<typeof row>[]) => priceChangeSummary([{ ...preview.connections[0], variants: rows, rideAlong: [] }])

    it('changes when only the list price differs', () => {
      const line = row(450, 660, 450, 600)
      expect(rowPriceChange(line)).toMatchObject({ kind: 'changed', sale: { kind: 'same' }, list: { kind: 'changed' } })
      expect(summed(line)).toMatchObject({ priced: 1, changed: 1, first: 0, maxUp: 10, maxDown: 0 })
      expect(priceChangeParts(summed(line))).toEqual(['1 fiyat değişiyor', 'en büyük artış %10'])
      expect(rowShowsListPrice(line)).toBe(true)
    })

    it('changes when only the sale price differs', () => {
      const line = row(405, 600, 450, 600)
      expect(rowPriceChange(line)).toMatchObject({ kind: 'changed', sale: { kind: 'changed' }, list: { kind: 'same' } })
      expect(priceChangeParts(summed(line))).toEqual(['1 fiyat değişiyor', 'en büyük düşüş %10'])
    })

    it('is one changed line when both differ, each with its own rise or drop', () => {
      const line = row(495, 300, 450, 600)
      expect(rowPriceChange(line)).toMatchObject({ kind: 'changed', sale: { kind: 'changed' }, list: { kind: 'changed' } })
      expect(summed(line)).toMatchObject({ priced: 1, changed: 1, maxUp: 10, maxDown: 50, big: false })
      expect(priceChangeParts(summed(line))).toEqual(['1 fiyat değişiyor', 'en büyük artış %10', 'en büyük düşüş %50'])
      // A list price falling by more than half is a big change too, with the sale price untouched.
      expect(summed(row(450, 299.99, 450, 600)).big).toBe(true)
    })

    it('does not change when neither differs', () => {
      const line = row(450, 600, 450, 600)
      expect(rowPriceChange(line)).toMatchObject({ kind: 'same', sale: { kind: 'same' }, list: { kind: 'same' } })
      expect(priceChangeParts(summed(line))).toEqual(['Değişen fiyat yok'])
      // The list price is another amount than the sale price: the row names it; equal ones stay one figure.
      expect(rowShowsListPrice(line)).toBe(true)
      expect(rowShowsListPrice(row(450, 450, 450, 450))).toBe(false)
    })

    it('counts a line once per marketplace and leaves an unconfirmed list price uncounted', () => {
      expect(summed(row(450, 660, 450, 600), row(405, 600, 450, 600), row(450, 600, 450, 600), row(450, 600, null, null))).toMatchObject({ priced: 4, changed: 2, first: 1 })
      // The sale price is confirmed and equal; no list price was ever confirmed beside it: not known to differ.
      expect(rowPriceChange(row(450, 600, 450, null))).toMatchObject({ kind: 'same', list: { kind: 'first' } })
      // A line that does not go, or goes without a price, has no price to compare.
      expect(rowPriceChange({ ...row(450, 660, 450, 600), state: 'NOT_SENT' }).kind).toBe('none')
      expect(rowShowsListPrice({ ...row(450, 660, 450, 600), salePrice: null })).toBe(false)
    })
  })

  // Owner, 16 Dec 2026: the summary above Gönder counts the stock too, "Gönderilecek" against "Son Gönderilen". A stock
  // the marketplace never confirmed is a first stock, not a change; a last stock that is not known is not counted at all.
  describe('the stock part of the summary above Gönder', () => {
    const at = '2026-11-30T11:05:00Z'
    const row = (quantity: number | null, lastSentQuantity: number | null, salePrice: number | null = null, lastSentSalePrice: number | null = null, lastSentAt: string | null = lastSentQuantity == null ? null : at) =>
      ({ ...preview.connections[0].variants[0], state: 'SEND', quantity, lastSentQuantity, lastSentAt, salePrice, listPrice: salePrice, lastSentSalePrice, lastSentListPrice: lastSentSalePrice })
    const on = (...variants: ReturnType<typeof row>[]) => [{ ...preview.connections[0], variants, rideAlong: [] }]
    const both = (...variants: ReturnType<typeof row>[]) => sendChangeParts(stockChangeSummary(on(...variants)), priceChangeSummary(on(...variants)))

    it('counts the rows whose stock differs from the last sent one', () => {
      expect(rowStockChange(row(5, 3))).toBe('changed')
      expect(rowStockChange(row(0, 3))).toBe('changed')
      expect(rowStockChange(row(3, 3))).toBe('same')
      expect(stockChangeSummary(on(row(5, 3), row(3, 3), row(0, 0)))).toEqual({ stocked: 3, changed: 1, first: 0 })
      expect(stockChangeParts(stockChangeSummary(on(row(5, 3))))).toEqual(['1 satırda stok değişiyor'])
      expect(stockChangeParts(stockChangeSummary(on(...Array.from({ length: 1200 }, (_, index) => row(index + 1, 0)))))).toEqual(['1.200 satırda stok değişiyor'])
    })

    it('stock only differs: the price part says nothing changes', () => {
      expect(both(row(5, 3, 100, 100), row(2, 2, 100, 100))).toEqual(['1 satırda stok değişiyor', 'Değişen fiyat yok'])
    })

    it('price only differs: the stock part says nothing changes', () => {
      expect(both(row(3, 3, 110, 100), row(2, 2, 100, 100))).toEqual(['Değişen stok yok', '1 fiyat değişiyor', 'en büyük artış %10'])
    })

    it('both differ', () => {
      expect(both(row(5, 3, 90, 100), row(1, 2, 100, 100), row(4, 4, 100, 100))).toEqual(['2 satırda stok değişiyor', '1 fiyat değişiyor', 'en büyük düşüş %10'])
    })

    it('neither differs', () => {
      expect(both(row(3, 3, 100, 100))).toEqual(['Değişen stok yok', 'Değişen fiyat yok'])
    })

    it('only Stok selected: the stock part alone, no price part', () => {
      const rows = on(row(5, 3, 110, 100), row(3, 3, 110, 100))
      expect(sendChangeParts(stockChangeSummary(rows), null)).toEqual(['1 satırda stok değişiyor'])
      expect(sendChangeParts(stockChangeSummary(on(row(3, 3))), null)).toEqual(['Değişen stok yok'])
      // Nothing with a stock goes: no line at all on Stok, the price text alone on Stok ve Fiyat.
      expect(sendChangeParts(stockChangeSummary([]), null)).toEqual([])
      expect(sendChangeParts(stockChangeSummary([]), priceChangeSummary([]))).toEqual(['Fiyat gönderilecek satır yok.'])
    })

    it('does not count an unknown last sent stock as a change', () => {
      // Never sent ("hiç gönderilmedi"): a first stock, as a price never confirmed is a first price.
      expect(rowStockChange(row(5, null))).toBe('first')
      expect(rowStockChange(row(0, null))).toBe('first')
      // Sent once, the quantity not on record: unknown stays unknown, neither a change nor a first stock.
      expect(rowStockChange(row(5, null, null, null, at))).toBe('unknown')
      const summary = stockChangeSummary(on(row(5, null), row(0, null), row(5, null, null, null, at), row(4, 2), row(2, 2)))
      expect(summary).toEqual({ stocked: 5, changed: 1, first: 2 })
      expect(stockChangeParts(summary)).toEqual(['1 satırda stok değişiyor', '2 ilk stok'])
      expect(stockChangeParts(stockChangeSummary(on(row(5, null))))).toEqual(['Değişen stok yok', '1 ilk stok'])
      expect(stockChangeParts(stockChangeSummary(on(row(5, null, null, null, at))))).toEqual(['Değişen stok yok'])
    })

    it('leaves out a line that does not go or goes with its price alone, and counts the cards that ride along', () => {
      expect(rowStockChange({ ...row(5, 3), state: 'NOT_SENT' })).toBe('none')
      expect(rowStockChange({ ...row(5, 3), state: 'NOT_LINKED' })).toBe('none')
      // n11depom with Stok ve Fiyat: the marketplace keeps the stock itself, the price alone goes.
      expect(rowStockChange(row(null, 3, 100, 90))).toBe('none')
      expect(both(row(null, 3, 100, 90))).toEqual(['1 fiyat değişiyor', 'en büyük artış %11'])
      // PttAVM in the fixture: its own line (0, never sent) and the ride-along card's line (6, never sent).
      expect(stockChangeSummary([preview.connections[1]])).toEqual({ stocked: 2, changed: 0, first: 2 })
      // Trendyol in the fixture: 0 never sent, 3 against 2, one line not linked.
      expect(stockChangeSummary([preview.connections[0]])).toEqual({ stocked: 2, changed: 1, first: 1 })
    })
  })

  it('reads a job as applied, refused or unknown per marketplace', () => {
    expect(stockResendJobResult('SUCCEEDED', null, null, { applied: 3, unchanged: 1, rejected: 0, uncertain: 0 })).toMatchObject({ state: 'done', applied: 4, settled: true })
    expect(stockResendJobResult('MANUAL_REVIEW', 'PRICE_INVENTORY_LINES_UNCONFIRMED', 'Satır adlandırılmadı.', { applied: 1, uncertain: 2 })).toMatchObject({ state: 'review', unknown: 2, settled: true })
    expect(stockResendJobResult('RETRY_SCHEDULED', 'ORDER_READ_PENDING', null, null)).toMatchObject({ state: 'waiting', settled: false })
    expect(stockResendJobResult('BLOCKED', 'PRICE_INVENTORY_REJECTED', 'Tüm satırlar reddedildi.', { rejected: 2 })).toMatchObject({ state: 'failed', label: 'Gönderilemedi — Tüm satırlar reddedildi', rejected: 2 })
    expect(stockResendOutcomeLines([{ name: 'Trendyol', result: stockResendJobResult('SUCCEEDED', null, null, { applied: 2 }) }])).toEqual(['Trendyol: Uygulandı · uygulandı 2, reddedildi 0, belirsiz 0.'])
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
    apiState.priced = null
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

  it('shows the per-marketplace preview before anything is sent, then sends once with one key and reports the result', async () => {
    const onDone = vi.fn()
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={(busyClient = new QueryClient({ defaultOptions: { queries: { retry: false } } }))}><StockResendDialog productIds={['p1', 'p2']} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>)
    })
    await settle()

    expect(apiState.calls.map(call => call.path)).toEqual(['/products/stock-resend/preview'])
    const text = document.body.textContent ?? ''
    expect(text).toContain('Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.')
    expect(text).toContain('Trendyol fiyatları değişmez, yalnız stok gönderilir. PttAVM stoğu fiyatsız almaz')
    expect(text).toContain('Hepsiburada')
    expect(text).toContain('Otomatik fiyat-stok yazması kapalı; atlandı.')
    expect(text).toContain('hiç gönderilmedi')
    expect(document.querySelectorAll('.srs-tbl tbody tr')).toHaveLength(3)

    const zero = document.querySelector<HTMLInputElement>('.srs-zero input')!
    await act(async () => { zero.click() })
    expect(document.querySelectorAll('.srs-tbl tbody tr')).toHaveLength(1)

    const send = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.startsWith('Stoğu Gönder'))!
    // The PTT AVM tab names the card of another brand that rides along, with its price, and the button waits for the tick.
    expect(send.disabled).toBe(true)
    const pttTab = [...document.querySelectorAll<HTMLButtonElement>('[role=tab]')].find(button => button.textContent?.includes('PttAVM'))!
    await act(async () => { pttTab.click() })
    const ride = document.querySelector('.srs-ride')!
    expect(ride.textContent).toContain('Seçmediğiniz şu kartlar da aynı PttAVM ürününde olduğu için gönderilecek:')
    expect(ride.textContent).toContain('Farklı marka: Başka Marka')
    expect(ride.textContent).toContain(`MZ040RCY-DS 6 adet · ${(450).toLocaleString('tr-TR', { style: 'currency', currency: 'TRY' })}`)
    expect(document.querySelector('.srs-tbl thead')!.textContent).toContain('Gönderilecek Fiyat')
    expect(document.querySelector('.srs-tbl tbody')!.textContent).toMatch(/500,00.*480,00/)
    await act(async () => { document.querySelector<HTMLInputElement>('.srs-ack input')!.click() })
    expect(send.disabled).toBe(false)
    await act(async () => { send.click() })
    await settle()
    const sends = apiState.calls.filter(call => call.path === '/products/stock-resend')
    expect(sends).toHaveLength(1)
    expect(sends[0].key).toMatch(/\S/)
    expect(sends[0].body).toEqual({ productIds: ['p1', 'p2'], acknowledgeRideAlong: true, includePrice: false, connectionIds: ['c-ty', 'c-ptt'] })

    apiState.jobStatus = 'SUCCEEDED'
    await settle(1_100)
    expect(document.body.textContent).toContain('Uygulandı 2')
    expect(onDone).toHaveBeenCalledWith(expect.objectContaining({ kind: 'success', title: 'Stok Pazaryerine Gönderildi', lines: ['Trendyol: Uygulandı · uygulandı 2, reddedildi 0, belirsiz 0.'] }))
  })

  async function open() {
    root = createRoot(container)
    await act(async () => {
      root.render(<QueryClientProvider client={(busyClient = new QueryClient({ defaultOptions: { queries: { retry: false } } }))}><StockResendDialog productIds={['p1', 'p2']} onClose={vi.fn()} onDone={vi.fn()} /></QueryClientProvider>)
    })
    await settle()
  }
  const button = (start: string) => [...document.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.startsWith(start))!
  const market = (name: string) => [...document.querySelectorAll<HTMLLabelElement>('.srs-markets label')].find(label => label.textContent?.includes(name))!.querySelector('input')!
  const note = () => document.querySelector('.rr-m-foot .rr-note')!.textContent

  // "Ne Gönderilsin?": Stok or Stok ve Fiyat (no price alone); the preview is read again with the price; the summary line
  // says what goes where; nothing is sent before Gönder. Review of 15 Dec 2026: the choice is never remembered, every
  // opening starts on Stok (a price send must be chosen each time).
  it('asks what goes, sends the price with the stock only after Gönder and opens on Stok again', async () => {
    await open()
    const radios = [...document.querySelectorAll<HTMLButtonElement>('[role=radio]')]
    expect(radios.map(radio => [radio.textContent, radio.getAttribute('aria-checked')])).toEqual([['Stok', 'true'], ['Stok ve Fiyat', 'false']])
    expect(document.body.textContent).toContain('Yalnız fiyat gönderilemez')
    await act(async () => { radios[1].click() })
    await settle()
    expect(localStorage.length + sessionStorage.length).toBe(0)
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend/preview').map(call => (call.body as { includePrice?: boolean }).includePrice)).toEqual([false, true])
    expect(document.querySelector('.srs-tbl thead')!.textContent).toContain('Gönderilecek Fiyat')
    // PttAVM carries a card outside the selection: the window waits for that tick while PttAVM is ticked.
    expect(note()).toBe('Seçmediğiniz kartların da gönderileceğini onaylayın.')
    expect(apiState.calls.some(call => call.path === '/products/stock-resend')).toBe(false)
    // PttAVM unticked: the ride-along tick is no longer needed, only Trendyol goes.
    await act(async () => { market('PttAVM').click() })
    expect(note()).toBe('2 ürün · 3 varyant · Stok ve Fiyat · 1 pazaryeri')
    const send = button('Stok ve Fiyatı Gönder')
    expect(send.textContent).toBe('Stok ve Fiyatı Gönder (1 pazaryeri, 2 satır)')
    await act(async () => { send.click() })
    await settle()
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend').map(call => call.body)).toEqual([{ productIds: ['p1', 'p2'], acknowledgeRideAlong: false, includePrice: true, connectionIds: ['c-ty'] }])
    act(() => root.unmount())
    await open()
    expect([...document.querySelectorAll<HTMLButtonElement>('[role=radio]')].find(radio => radio.getAttribute('aria-checked') === 'true')!.textContent).toBe('Stok')
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend/preview').map(call => (call.body as { includePrice?: boolean }).includePrice)).toEqual([false, true, false])
    expect(button('Stoğu Gönder')).toBeTruthy()
  })

  // Deploy overlap (review of 15 Dec 2026): an API from before the choices ignores includePrice and connectionIds and would
  // send the stock to every eligible marketplace. Its preview does not echo the choice, so Gönder stays closed in both modes.
  it('keeps Gönder closed while the server does not echo the choice (new web, old API)', async () => {
    apiState.oldApi = true
    await open()
    await act(async () => { market('PttAVM').click() })
    expect(button('Stoğu Gönder').disabled).toBe(true)
    expect(note()).toBe('Sunucu güncelleniyor, birazdan yeniden deneyin.')
    await act(async () => { button('Stoğu Gönder').click() })
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    expect(button('Stok ve Fiyatı Gönder').disabled).toBe(true)
    expect(note()).toBe('Sunucu güncelleniyor, birazdan yeniden deneyin.')
    expect(document.querySelector('.srs-prices')).toBeNull()
    expect(apiState.calls.some(call => call.path === '/products/stock-resend')).toBe(false)
  })

  // The same window against the API that knows the choices: the echo opens Gönder for exactly the ticked marketplaces.
  it('opens Gönder once the preview echoes the choice, for the ticked marketplaces only', async () => {
    await open()
    await act(async () => { market('PttAVM').click() })
    expect(note()).toBe('2 ürün · 3 varyant · Stok · 1 pazaryeri')
    const send = button('Stoğu Gönder')
    expect(send.disabled).toBe(false)
    await act(async () => { send.click() })
    await settle()
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend').map(call => call.body)).toEqual([{ productIds: ['p1', 'p2'], acknowledgeRideAlong: false, includePrice: false, connectionIds: ['c-ty'] }])
  })

  // "Stok ve Fiyat" (review of 15 Dec 2026): above Gönder the window says how many prices change against the last confirmed
  // ones, the largest rise and drop and the first prices; a changed line is toned; a drop of more than half (or a rise of
  // more than double) adds the warning line and leaves Gönder open. Stok shows no such line.
  it('sums up the price changes above Gönder, marks the changed lines and warns of a big change', async () => {
    const line = (variantId: string, sku: string, salePrice: number | null, lastSentSalePrice: number | null) =>
      ({ ...preview.connections[0].variants[1], variantId, sku, salePrice, listPrice: salePrice, lastSentSalePrice, lastSentListPrice: lastSentSalePrice })
    const priced = (variants: ReturnType<typeof line>[]) => ({
      ...preview, includePrice: true, connections: [{ ...preview.connections[0], priceCount: variants.filter(row => row.salePrice != null).length, sendCount: variants.length, variants }]
    })
    apiState.priced = priced([line('v1', 'K-1', 112, 100), line('v2', 'K-2', 100, 100), line('v3', 'K-3', 45, 50), line('v4', 'K-4', 80, null)])
    await open()
    // On Stok the line holds the stock part alone (the fixture's Trendyol and PttAVM rows), no price part.
    expect([...document.querySelector('.srs-prices')!.querySelectorAll('li')].map(item => item.textContent)).toEqual(['1 satırda stok değişiyor', '3 ilk stok'])
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    const summary = () => document.querySelector('.srs-prices')!
    expect([...summary().querySelectorAll('li')].map(item => item.textContent)).toEqual(['4 satırda stok değişiyor', '2 fiyat değişiyor', 'en büyük artış %12', 'en büyük düşüş %10', '1 ilk fiyat'])
    expect(summary().querySelector('.rr-callout')).toBeNull()
    expect([...document.querySelectorAll('.srs-tbl tbody tr')].map(row => row.classList.contains('srs-price-changed'))).toEqual([true, false, true, false])
    expect(button('Stok ve Fiyatı Gönder').disabled).toBe(false)
    act(() => root.unmount())

    apiState.priced = priced([line('v1', 'K-1', 10, 100), line('v2', 'K-2', 100, 100)])
    await open()
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    expect([...summary().querySelectorAll('li')].map(item => item.textContent)).toEqual(['2 satırda stok değişiyor', '1 fiyat değişiyor', 'en büyük düşüş %90'])
    expect(summary().querySelector('.rr-callout.rr-warn')!.textContent).toBe('Büyük fiyat değişikliği var: göndermeden önce satırları kontrol edin.')
    expect(button('Stok ve Fiyatı Gönder').disabled).toBe(false)
    // Unticking the only marketplace with a price leaves nothing to sum up.
    await act(async () => { market('Trendyol').click() })
    expect(summary().textContent).toBe('Fiyat gönderilecek satır yok.')
  })

  // Owner, 16 Dec 2026: the line above Gönder counts the stock too. On Stok it is the stock part alone; on Stok ve Fiyat
  // the stock part comes before the price part; it follows the ticked marketplaces; what is sent does not change.
  it('says above Gönder in how many rows the stock changes, on Stok alone and before the price part on Stok ve Fiyat', async () => {
    const line = (variantId: string, quantity: number | null, lastSentQuantity: number | null, lastSentAt: string | null, salePrice: number, lastSentSalePrice: number) =>
      ({ ...preview.connections[0].variants[1], variantId, sku: variantId, available: quantity ?? 0, quantity, lastSentQuantity, lastSentAt, salePrice, listPrice: salePrice, lastSentSalePrice, lastSentListPrice: lastSentSalePrice })
    const at = '2026-11-30T11:05:00Z'
    const variants = [line('K-1', 5, 3, at, 110, 100), line('K-2', 0, 4, at, 100, 100), line('K-3', 7, 7, at, 100, 100), line('K-4', 2, null, null, 100, 100), line('K-5', 9, null, at, 100, 100)]
    apiState.priced = { ...preview, includePrice: true, connections: [{ ...preview.connections[0], priceCount: 5, sendCount: 5, variants }, preview.connections[2]] }
    await open()
    const summary = () => document.querySelector('.srs-prices')
    expect(summary()!.getAttribute('aria-label')).toBe('Değişiklik Özeti')
    expect([...summary()!.querySelectorAll('li')].map(item => item.textContent)).toEqual(['1 satırda stok değişiyor', '3 ilk stok'])
    // PttAVM unticked: Trendyol's rows alone (3 against 2; one never sent).
    await act(async () => { market('PttAVM').click() })
    expect([...summary()!.querySelectorAll('li')].map(item => item.textContent)).toEqual(['1 satırda stok değişiyor', '1 ilk stok'])
    expect(summary()!.textContent).not.toContain('fiyat')
    await act(async () => { market('Trendyol').click() })
    expect(summary()).toBeNull()
    await act(async () => { market('Trendyol').click() })
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    // K-5 was sent once without a quantity on record: not a change, not a first stock.
    expect(summary()!.querySelectorAll('.rr-callout')).toHaveLength(0)
    expect([...summary()!.querySelectorAll('li')].map(item => item.textContent)).toEqual(['2 satırda stok değişiyor', '1 ilk stok', '1 fiyat değişiyor', 'en büyük artış %10'])
    await act(async () => { button('Stok ve Fiyatı Gönder').click() })
    await settle()
    expect(apiState.calls.filter(call => call.path === '/products/stock-resend').map(call => call.body)).toEqual([{ productIds: ['p1', 'p2'], acknowledgeRideAlong: false, includePrice: true, connectionIds: ['c-ty'] }])
  })

  // The list price is sent with the sale price: a line whose list price alone differs is a changed line in the summary and
  // in the table, and the row names both list prices; a line with nothing changed stays plain.
  it('counts and marks a line whose list price alone changes, and names the list price in its row', async () => {
    const line = (variantId: string, sku: string, salePrice: number, listPrice: number, lastSentSalePrice: number, lastSentListPrice: number) =>
      ({ ...preview.connections[0].variants[1], variantId, sku, salePrice, listPrice, lastSentSalePrice, lastSentListPrice })
    const variants = [line('v1', 'K-1', 450, 660, 450, 600), line('v2', 'K-2', 405, 600, 450, 600), line('v3', 'K-3', 495, 300, 450, 600), line('v4', 'K-4', 450, 600, 450, 600), line('v5', 'K-5', 450, 450, 450, 450)]
    apiState.priced = { ...preview, includePrice: true, connections: [{ ...preview.connections[0], priceCount: 5, sendCount: 5, variants }] }
    await open()
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    expect([...document.querySelector('.srs-prices')!.querySelectorAll('li')].map(item => item.textContent)).toEqual(['5 satırda stok değişiyor', '3 fiyat değişiyor', 'en büyük artış %10', 'en büyük düşüş %50'])
    const rows = [...document.querySelectorAll('.srs-tbl tbody tr')]
    expect(rows.map(row => row.classList.contains('srs-price-changed'))).toEqual([true, true, true, false, false])
    const lira = (value: number) => value.toLocaleString('tr-TR', { style: 'currency', currency: 'TRY' })
    const listLines = (row: Element) => [...row.querySelectorAll('td.srs-num small')].map(small => small.textContent)
    expect(listLines(rows[0])).toEqual([`Liste ${lira(660)}`, `Liste ${lira(600)}`])
    expect(listLines(rows[3])).toEqual([`Liste ${lira(600)}`, `Liste ${lira(600)}`])
    expect(listLines(rows[4])).toEqual([])
  })

  // "Hangi Pazaryerleri?": every eligible one ticked, a closed one off with its reason; with none ticked nothing can go.
  it('needs at least one marketplace and shows a closed one off with its reason', async () => {
    await open()
    const closed = market('Hepsiburada')
    expect(closed.disabled).toBe(true)
    expect(closed.closest('label')!.textContent).toContain('Otomatik fiyat-stok yazması kapalı; atlandı.')
    expect(market('Trendyol').checked && market('PttAVM').checked).toBe(true)
    await act(async () => { market('Trendyol').click() })
    await act(async () => { market('PttAVM').click() })
    expect(button('Pazaryeri Seçin').disabled).toBe(true)
    expect(note()).toBe('En az bir pazaryeri seçin.')
    expect(document.querySelectorAll('[role=tab]')).toHaveLength(0)
  })
})
