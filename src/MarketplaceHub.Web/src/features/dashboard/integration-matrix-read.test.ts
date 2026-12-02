import { describe, expect, it } from 'vitest'
import { matrixCellTitle, readIntegrationMatrix, storesNeedingAttention } from './IntegrationStatusPanel'

describe('the Entegrasyon Durumu cell title', () => {
  it('names the state', () => {
    expect(matrixCellTitle('Ürün', { state: 'ok', lastSuccessAt: null, lastProblemAt: null })).toBe('Ürün · Güncel')
  })

  // A late flow says why: its last success and the retry's next try, or that it has not run for longer than expected.
  it('tells a late cell its last success and next try', () => {
    expect(matrixCellTitle('Stok', { state: 'warn', lastSuccessAt: '2026-12-01T07:00:00Z', lastProblemAt: null, nextAttemptAt: '2026-12-01T07:20:00Z' }))
      .toBe('Stok · Gecikiyor\nSon Başarılı: 01.12.2026 10:00 · Sıradaki Deneme: 01.12.2026 10:20')
    expect(matrixCellTitle('Sipariş', { state: 'warn', lastSuccessAt: '2026-12-01T07:00:00Z', lastProblemAt: null }))
      .toBe('Sipariş · Gecikiyor\nSon Başarılı: 01.12.2026 10:00 · Beklenen aralıktan uzun süredir çalışmadı')
  })
})

// Owner, 2 Dec 2026: API Sağlığı's Sorunlu Bağlantı left out the Sorun column while Genel Bakış's pill counted it.
describe('the stores that need a look', () => {
  it('counts a matrix signal and a price/stock send problem alike, each store once', () => {
    const item = (id: string, attention: boolean) => ({ row: { connectionId: id }, attention }) as Parameters<typeof storesNeedingAttention>[0][number]
    const extra = (attention: boolean) => ({ write: { label: 'Açık', tone: 'on' as const, title: '' }, problem: null, sourceHint: '', attention })
    const health = [item('matrix', true), item('sorun', false), item('both', true), item('fine', false)]
    const extras = { sorun: extra(true), both: extra(true), fine: extra(false) }
    expect(storesNeedingAttention(health, extras).map(entry => entry.row.connectionId)).toEqual(['matrix', 'sorun', 'both'])
    expect(storesNeedingAttention(health, undefined).map(entry => entry.row.connectionId)).toEqual(['matrix', 'both'])
  })
})

describe('the integration matrix as the panel reads it', () => {
  // The contract gives a cell's state as a string; the panel knows ok, warn, bad and off. A state it does not know is
  // left out (no data) rather than shown as one of those.
  it('keeps the known cell states and leaves out an unknown one', () => {
    const row = { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'T', externalStoreId: '1', status: 'ACTIVE', issue: null,
      cells: { orders: { state: 'ok', lastSuccessAt: '2026-11-16T00:00:00Z', lastProblemAt: null, nextAttemptAt: null }, returns: { state: 'later', lastSuccessAt: null, lastProblemAt: null, nextAttemptAt: null } } }
    const [read] = readIntegrationMatrix([row])
    expect(Object.keys(read.cells)).toEqual(['orders'])
    expect(read.cells.orders.state).toBe('ok')
    expect(read.displayName).toBe('T')
  })
})
