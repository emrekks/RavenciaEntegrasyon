import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  lastSentText, previewAnswersChoice, priceChangeSummary, priceChangeText, priceText, rideAlongVariantsText, rowPriceChange, rowStateText, sendButtonText, stockResendJobResult, stockResendOutcomeLines,
  stockResendRows, type StockResendPreview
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
    expect(priceChangeText(calm)).toBe('2 fiyat değişiyor · en büyük artış %12 · en büyük düşüş %10 · 1 ilk fiyat')
    // Exactly half down and exactly double up are not "big"; a kuruş beyond is.
    expect(priceChangeSummary([connection([row(50, 100), row(200, 100)])]).big).toBe(false)
    expect(priceChangeSummary([connection([row(49.99, 100)])]).big).toBe(true)
    expect(priceChangeSummary([connection([row(200.01, 100)])]).big).toBe(true)
    expect(priceChangeText(priceChangeSummary([connection([row(10, 100)])]))).toBe('1 fiyat değişiyor · en büyük düşüş %90')
    expect(priceChangeText(priceChangeSummary([connection([row(100, 100), row(5, null)])]))).toBe('Değişen fiyat yok · 1 ilk fiyat')
    expect(priceChangeText(priceChangeSummary([connection([row(null, 100)])]))).toBe('Fiyat gönderilecek satır yok.')
    // The cards a PTT AVM product carries beyond the selection are counted too (450 ₺, never sent: a first price).
    expect(priceChangeSummary([preview.connections[1]])).toMatchObject({ priced: 2, changed: 1, first: 1 })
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
    expect(document.querySelector('.srs-prices')).toBeNull()
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    const summary = () => document.querySelector('.srs-prices')!
    expect(summary().querySelector('p')!.textContent).toBe('2 fiyat değişiyor · en büyük artış %12 · en büyük düşüş %10 · 1 ilk fiyat')
    expect(summary().querySelector('.rr-callout')).toBeNull()
    expect([...document.querySelectorAll('.srs-tbl tbody tr')].map(row => row.classList.contains('srs-price-changed'))).toEqual([true, false, true, false])
    expect(button('Stok ve Fiyatı Gönder').disabled).toBe(false)
    act(() => root.unmount())

    apiState.priced = priced([line('v1', 'K-1', 10, 100), line('v2', 'K-2', 100, 100)])
    await open()
    await act(async () => { document.querySelectorAll<HTMLButtonElement>('[role=radio]')[1].click() })
    await settle()
    expect(summary().querySelector('p')!.textContent).toBe('1 fiyat değişiyor · en büyük düşüş %90')
    expect(summary().querySelector('.rr-callout.rr-warn')!.textContent).toBe('Büyük fiyat değişikliği var: göndermeden önce satırları kontrol edin.')
    expect(button('Stok ve Fiyatı Gönder').disabled).toBe(false)
    // Unticking the only marketplace with a price leaves nothing to sum up.
    await act(async () => { market('Trendyol').click() })
    expect(summary().textContent).toBe('Fiyat gönderilecek satır yok.')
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
