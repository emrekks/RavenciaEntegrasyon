import { beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../shared/api')>()
  return { ...original, hubApi: vi.fn() }
})

import { ApiRequestError, hubApi } from '../../shared/api'
import { sendVariantBulkRows, variantBulkChunks, variantBulkRowLimit, variantBulkWriteLimit, variantBulkWritesPath, type VariantBulkRow } from './variant-bulk-write'
import { saveVariantStockSets } from './variant-stock-set'

// POST /variants/bulk-writes (owner report 19 Dec 2026: 511 panel prices took 70 s in 11 requests): the rows go in as few
// requests as the limits allow, each answered row by row; a request that fails as a whole fails each of its rows.
const stockRow = (index: number): VariantBulkRow => ({ variantId: `v${index}`, stock: { onHand: 7, expectedOnHand: 5 } })
const sent: Array<{ key?: string; rows: VariantBulkRow[]; reason: string }> = []

beforeEach(() => {
  sent.length = 0
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
    expect(path).toBe(variantBulkWritesPath)
    const body = JSON.parse(String(init?.body)) as { rows: VariantBulkRow[]; reason: string }
    sent.push({ key: (init?.headers as Record<string, string> | undefined)?.['Idempotency-Key'], ...body })
    const moved = { id: 'v1', status: 409, code: 'STOCK_CHANGED', message: 'Stok başka bir işlemle değişti; güncel stok 4.' }
    return { rows: body.rows.map(row => ({ variantId: row.variantId, stock: row.variantId === 'v1' ? moved : { id: row.variantId, status: 200 }, offers: [] })) } as never
  })
})

describe('variantBulkChunks', () => {
  it('cuts by rows and by writes, keeping the order', () => {
    expect(variantBulkChunks(Array.from({ length: variantBulkRowLimit + 1 }, (_, index) => stockRow(index))).map(chunk => chunk.length)).toEqual([variantBulkRowLimit, 1])
    const wide: VariantBulkRow = { variantId: 'w', panelPrice: { expectedVersion: 1, listPrice: 2, salePrice: 1 }, offers: Array.from({ length: 15 }, (_, index) => ({ offerId: `o${index}`, expectedVersion: 1, command: {} })) }
    // Sixteen writes a row: the write limit cuts before the row limit.
    const perRequest = Math.floor(variantBulkWriteLimit / 16)
    expect(perRequest).toBeLessThan(variantBulkRowLimit)
    expect(variantBulkChunks(Array.from({ length: perRequest + 1 }, () => wide)).map(chunk => chunk.length)).toEqual([perRequest, 1])
  })
})

describe('sendVariantBulkRows', () => {
  it('sends 1.000 rows in one request with a key of its own, and a second save under a new key', async () => {
    const rows = Array.from({ length: 1000 }, (_, index) => stockRow(index))
    const outcomes = await sendVariantBulkRows(rows, 'Hızlı varyant stok düzenleme')
    expect(sent.map(request => request.rows.length)).toEqual([1000])
    expect(sent[0].reason).toBe('Hızlı varyant stok düzenleme')
    expect(sent[0].key).toMatch(/^variant-bulk-writes:/)
    expect(outcomes).toHaveLength(1000)
    await sendVariantBulkRows(rows.slice(0, 1), 'Hızlı varyant stok düzenleme')
    expect(sent[1].key).not.toBe(sent[0].key)
  })

  it('a request that fails as a whole, or an answer without its rows, fails each row', async () => {
    const timeout = new ApiRequestError('Sunucu zamanında yanıt vermedi.', 0, 'CLIENT_TIMEOUT')
    vi.mocked(hubApi).mockRejectedValueOnce(timeout)
    expect(await sendVariantBulkRows([stockRow(0), stockRow(2)], 'x')).toEqual([{ ok: false, error: timeout }, { ok: false, error: timeout }])
    vi.mocked(hubApi).mockResolvedValueOnce({ rows: [{ variantId: 'v0', stock: { id: 'v0', status: 200 } }] } as never)
    const [first, second] = await sendVariantBulkRows([stockRow(0), stockRow(2)], 'x')
    expect(first).toEqual({ ok: true, result: { variantId: 'v0', stock: { id: 'v0', status: 200 } } })
    expect(second).toEqual({ ok: false, error: undefined })
  })
})

describe('saveVariantStockSets', () => {
  it('writes the changed stocks in one request; a stock that moved meanwhile is refused alone, as stale, with the server’s words', async () => {
    const updates = [0, 1, 2, 3].map(index => ({ variantId: `v${index}`, sku: `SKU-${index}`, onHand: index === 3 ? 5 : 7, expectedOnHand: 5 }))
    const result = await saveVariantStockSets(updates, 'Hızlı varyant stok düzenleme')
    expect(sent.map(request => request.rows.map(row => row.variantId))).toEqual([['v0', 'v1', 'v2']])
    expect(result.saved.map(update => update.variantId)).toEqual(['v0', 'v2'])
    expect(result.failed).toEqual([{ variantId: 'v1', sku: 'SKU-1', message: 'Stok başka bir işlemle değişti; güncel stok 4.', stale: true }])
  })
})
