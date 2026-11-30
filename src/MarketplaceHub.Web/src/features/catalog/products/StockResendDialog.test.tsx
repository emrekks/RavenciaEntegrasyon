import { act } from 'react'
import { createRoot, type Root } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { lastSentText, rowStateText, sendButtonText, stockResendJobResult, stockResendOutcomeLines, stockResendRows, type StockResendPreview } from './stock-resend'

// Made-up codes and quantities; nothing reaches a marketplace.
const preview: StockResendPreview = {
  modelCount: 1, cardCount: 2, variantCount: 3, maxModels: 50,
  warning: 'Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.',
  priceNote: 'Fiyatlar değişmez; yalnız stok gönderilir.',
  connections: [
    { connectionId: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', eligible: true, skipReason: null, priceNote: null, sendCount: 2, variants: [
      { variantId: 'v1', sku: 'MZ040RCY-AS', modelCode: 'MZ040RCY', available: 0, quantity: 0, lastSentQuantity: null, lastSentAt: null, state: 'SEND', reason: null },
      { variantId: 'v2', sku: 'MZ040RCY-AM', modelCode: 'MZ040RCY', available: 3, quantity: 3, lastSentQuantity: 2, lastSentAt: '2026-11-30T11:05:00Z', state: 'SEND', reason: null },
      { variantId: 'v3', sku: 'MZ040RCY-BS', modelCode: 'MZ040RCY', available: 2, quantity: null, lastSentQuantity: null, lastSentAt: null, state: 'NOT_LINKED', reason: 'Bağlı değil' }
    ] },
    { connectionId: 'c-ptt', platformCode: 'PTTAVM', displayName: 'PttAVM', eligible: true, skipReason: null, priceNote: 'PttAVM stoğu fiyatsız almaz: stokla birlikte normal gönderimin göndereceği geçerli fiyat gider.', sendCount: 1, variants: [
      { variantId: 'v1', sku: 'MZ040RCY-AS', modelCode: 'MZ040RCY', available: 0, quantity: 0, lastSentQuantity: null, lastSentAt: null, state: 'SEND', reason: null }
    ] },
    { connectionId: 'c-hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', eligible: false, skipReason: 'Otomatik fiyat-stok yazması kapalı; atlandı.', priceNote: null, sendCount: 0, variants: [] }
  ]
}

const apiState = vi.hoisted(() => ({ calls: [] as Array<{ path: string; key: string | null; body: unknown }>, jobStatus: 'PENDING' }))

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const answer = async (path: string, init?: RequestInit) => {
    apiState.calls.push({ path, key: new Headers(init?.headers).get('Idempotency-Key'), body: init?.body ? JSON.parse(String(init.body)) : null })
    if (path === '/products/stock-resend/preview') return preview
    if (path === '/products/stock-resend') return { modelCount: 1, replayed: false, skipped: [{ connectionId: 'c-hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada', reason: 'Otomatik fiyat-stok yazması kapalı; atlandı.' }], jobs: [{ connectionId: 'c-ty', platformCode: 'TRENDYOL', displayName: 'Trendyol', jobId: 'job-ty', lineCount: 2 }] }
    if (path === '/jobs/job-ty') return { job: { status: apiState.jobStatus, lastErrorCode: null, lastErrorSummary: null } }
    if (path === '/jobs/job-ty/changes/summary') return { counts: { applied: apiState.jobStatus === 'SUCCEEDED' ? 2 : null, unchanged: 0, rejected: 0, uncertain: 0 } }
    throw new Error(`Test API fixture does not handle ${path}`)
  }
  return { ...original, hubApi: vi.fn(answer), hubPoll: vi.fn(answer) }
})

import { StockResendDialog } from './StockResendDialog'

describe('stock resend window text', () => {
  it('filters to the zero-stock lines and says when a variant was never sent', () => {
    expect(stockResendRows(preview.connections[0], true).map(row => row.sku)).toEqual(['MZ040RCY-AS'])
    expect(stockResendRows(preview.connections[0], false)).toHaveLength(3)
    expect(lastSentText(preview.connections[0].variants[0])).toBe('hiç gönderilmedi')
    expect(lastSentText(preview.connections[0].variants[1])).toMatch(/^2 adet · 30\.11\.2026 14:05$/)
    expect(rowStateText(preview.connections[0].variants[0])).toBe('0 adet gönderilecek')
    expect(rowStateText(preview.connections[0].variants[2])).toBe('Bağlı değil')
    expect(sendButtonText(preview)).toBe('Stoğu Gönder (2 pazaryeri, 3 satır)')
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
    await act(async () => { await new Promise(resolve => setTimeout(resolve, ms)) })
  }

  it('shows the per-marketplace preview before anything is sent, then sends once with one key and reports the result', async () => {
    const onDone = vi.fn()
    root = createRoot(container)
    await act(async () => { root.render(<QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}><StockResendDialog productIds={['p1', 'p2']} onClose={vi.fn()} onDone={onDone} /></QueryClientProvider>) })
    await settle()

    expect(apiState.calls.map(call => call.path)).toEqual(['/products/stock-resend/preview'])
    const text = document.body.textContent ?? ''
    expect(text).toContain('Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.')
    expect(text).toContain('Fiyatlar değişmez; yalnız stok gönderilir.')
    expect(text).toContain('Hepsiburada')
    expect(text).toContain('Otomatik fiyat-stok yazması kapalı; atlandı.')
    expect(text).toContain('hiç gönderilmedi')
    expect(document.querySelectorAll('.srs-tbl tbody tr')).toHaveLength(3)

    const zero = document.querySelector<HTMLInputElement>('.srs-zero input')!
    await act(async () => { zero.click() })
    expect(document.querySelectorAll('.srs-tbl tbody tr')).toHaveLength(1)

    const send = [...document.querySelectorAll<HTMLButtonElement>('button')].find(button => button.textContent?.startsWith('Stoğu Gönder'))!
    await act(async () => { send.click() })
    await settle()
    const sends = apiState.calls.filter(call => call.path === '/products/stock-resend')
    expect(sends).toHaveLength(1)
    expect(sends[0].key).toMatch(/\S/)
    expect(sends[0].body).toEqual({ productIds: ['p1', 'p2'] })

    apiState.jobStatus = 'SUCCEEDED'
    await settle(1_100)
    expect(document.body.textContent).toContain('Uygulandı 2')
    expect(onDone).toHaveBeenCalledWith(expect.objectContaining({ kind: 'success', lines: ['Trendyol: Uygulandı · uygulandı 2, reddedildi 0, belirsiz 0.'] }))
  })
})
