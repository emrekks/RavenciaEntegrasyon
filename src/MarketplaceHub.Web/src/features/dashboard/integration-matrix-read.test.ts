import { describe, expect, it } from 'vitest'
import { matrixCellTitle, readIntegrationMatrix } from './IntegrationStatusPanel'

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
