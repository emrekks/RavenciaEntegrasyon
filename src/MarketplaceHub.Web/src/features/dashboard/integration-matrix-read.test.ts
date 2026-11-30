import { describe, expect, it } from 'vitest'
import { acknowledgeableFlows, matrixCellTitle, readIntegrationMatrix, type MatrixRow } from './IntegrationStatusPanel'

describe('"Görüldü Olarak İşaretle" on Entegrasyon Durumu', () => {
  const row = (cells: MatrixRow['cells']): MatrixRow => ({ connectionId: 'hb', platformCode: 'HEPSIBURADA', displayName: 'HB', externalStoreId: '1', status: 'ACTIVE', issue: 'Bazı işlemler tamamlanamadı.', cells })
  // Only a flow red because of a failure is offered, each with its newest failure time; a late flow or a retry still
  // running (no failure time) is a live state the mark never covers.
  it('offers the flows in error by a failure, with the newest failure time shown', () => {
    const flows = acknowledgeableFlows(row({
      products: { state: 'bad', lastSuccessAt: null, lastProblemAt: '2026-11-30T10:00:00Z', lastFailureAt: '2026-11-30T10:05:00Z', acknowledged: null },
      orders: { state: 'bad', lastSuccessAt: '2026-11-20T10:00:00Z', lastProblemAt: null, lastFailureAt: null, acknowledged: null },
      stock: { state: 'warn', lastSuccessAt: null, lastProblemAt: '2026-11-30T11:00:00Z', lastFailureAt: null, acknowledged: null },
    }))
    expect(flows).toEqual([{ flow: 'products', upTo: '2026-11-30T10:05:00Z' }])
  })

  it('names the last failure and who saw it, when, in the cell title', () => {
    const title = matrixCellTitle('Ürün', { state: 'off', lastSuccessAt: null, lastProblemAt: null, acknowledged: { upTo: '2026-11-30T10:05:00Z', at: '2026-12-01T07:00:00Z', by: 'Emre' } })
    expect(title).toBe('Ürün · Son 7 günde işlem yok\nSon Hata: 30.11.2026 13:05 · Görüldü: Emre, 01.12.2026 10:00')
    expect(matrixCellTitle('Ürün', { state: 'ok', lastSuccessAt: null, lastProblemAt: null })).toBe('Ürün · Güncel')
  })
})

describe('the integration matrix as the panel reads it', () => {
  // The contract gives a cell's state as a string; the panel knows ok, warn, bad and off. A state it does not know is
  // left out (no data) rather than shown as one of those.
  it('keeps the known cell states and leaves out an unknown one', () => {
    const row = { connectionId: 'c1', platformCode: 'TRENDYOL', displayName: 'T', externalStoreId: '1', status: 'ACTIVE', issue: null,
      cells: { orders: { state: 'ok', lastSuccessAt: '2026-11-16T00:00:00Z', lastProblemAt: null, lastFailureAt: null, acknowledged: null }, returns: { state: 'later', lastSuccessAt: null, lastProblemAt: null, lastFailureAt: null, acknowledged: null } } }
    const [read] = readIntegrationMatrix([row])
    expect(Object.keys(read.cells)).toEqual(['orders'])
    expect(read.cells.orders.state).toBe('ok')
    expect(read.displayName).toBe('T')
  })
})
