import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { lastSentText, priceText, rideAlongVariantsText, rowStateText, sendButtonText, stockResendJobResult, stockResendOutcomeLines, stockResendRows, type StockResendPreview } from './stock-resend'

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

const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null; body: unknown }>, jobStatus: 'PENDING' }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    apiState.calls.push({ path, key: new Headers(init?.headers).get('Idempotency-Key'), body: init?.body ? JSON.parse(String(init.body)) : null })
    if (path === '/products/stock-resend/preview') return preview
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

  // "Ne Gönderilsin?": Stok or Stok ve Fiyat (no price alone), remembered for the next opening; the preview is read again
  // with the price; the summary line says what goes where; nothing is sent before Gönder.
  it('asks what goes, remembers the choice and sends the price with the stock only after Gönder', async () => {
    await open()
    const radios = [...document.querySelectorAll<HTMLButtonElement>('[role=radio]')]
    expect(radios.map(radio => [radio.textContent, radio.getAttribute('aria-checked')])).toEqual([['Stok', 'true'], ['Stok ve Fiyat', 'false']])
    expect(document.body.textContent).toContain('Yalnız fiyat gönderilemez')
    await act(async () => { radios[1].click() })
    await settle()
    expect(localStorage.getItem('ravencia.stockResend.mode')).toBe('price')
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
    expect([...document.querySelectorAll<HTMLButtonElement>('[role=radio]')].find(radio => radio.getAttribute('aria-checked') === 'true')!.textContent).toBe('Stok ve Fiyat')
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
