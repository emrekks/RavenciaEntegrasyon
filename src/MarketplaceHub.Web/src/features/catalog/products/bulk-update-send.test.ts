import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { BulkUpdateRequest } from './bulk-platform-update'

const hubApi = vi.hoisted(() => vi.fn())
vi.mock('../../../shared/api', async importOriginal => ({ ...await importOriginal<typeof import('../../../shared/api')>(), hubApi }))

import { bulkUpdateChunkSize, bulkUpdatePath, sendBulkUpdates } from './bulk-update-send'

const product = (index: number): BulkUpdateRequest => ({ kind: 'product', productId: `p${index}`, connectionId: 'ty', fields: ['TITLE'], sendGroupId: 'g1' })
const price = (index: number): BulkUpdateRequest => ({ kind: 'priceInventory', productId: `p${index}`, connectionId: 'hb', price: true, stock: false })

beforeEach(() => { hubApi.mockReset() })

// Ürün Bilgilerini Güncelle over a whole filter (owner, 19 Dec 2026): the jobs go in bulk requests, not one request a card and store.
describe('the bulk update send', () => {
  it('sends the jobs in chunks with the send’s correlation id, each item as its single request named it', async () => {
    const requests = [...Array.from({ length: bulkUpdateChunkSize }, (_, index) => product(index)), price(0)]
    hubApi.mockImplementation(async (path: string, init?: RequestInit) => {
      if (!init) throw new Error(`unexpected ${path}`)
      return { items: (JSON.parse(String(init.body)).items as unknown[]).map((_, index) => ({ status: 202, jobId: `job-${index}` })) }
    })
    const progress: number[] = []
    const outcomes = await sendBulkUpdates(requests, { 'X-Correlation-ID': 'send-1' }, done => progress.push(done))
    expect(hubApi).toHaveBeenCalledTimes(2)
    for (const [path, init] of hubApi.mock.calls as Array<[string, RequestInit]>) {
      expect(path).toBe(bulkUpdatePath)
      expect((init.headers as Record<string, string>)['X-Correlation-ID']).toBe('send-1')
      expect((init.headers as Record<string, string>)['Idempotency-Key']).toBeTruthy()
    }
    const bodies = (hubApi.mock.calls as Array<[string, RequestInit]>).map(([, init]) => JSON.parse(String(init.body)).items)
    expect(bodies.map(items => items.length).sort((a, b) => a - b)).toEqual([1, bulkUpdateChunkSize])
    expect(bodies.flat()).toContainEqual({ productId: 'p0', connectionId: 'ty', kind: 'PRODUCT', fields: ['TITLE'], sendGroupId: 'g1' })
    expect(bodies.flat()).toContainEqual({ productId: 'p0', connectionId: 'hb', kind: 'PRICE_INVENTORY', price: true, stock: false })
    expect(outcomes).toHaveLength(requests.length)
    expect(outcomes.every(outcome => outcome.ok)).toBe(true)
    expect(outcomes.map(outcome => outcome.request)).toEqual(requests)
    expect(progress.at(-1)).toBe(requests.length)
  })

  it('answers each item as its single request did, and fails a whole chunk or an item left unanswered in plain words', async () => {
    hubApi.mockResolvedValueOnce({ items: [
      { status: 202, jobId: 'job-1', skippedVariants: [{ sku: 'S', options: null, code: 'NOT_LISTED', message: 'yok' }], leftOutValues: ['Ürün Detayı: Yıkamalı'] },
      { status: 422, code: 'ATTRIBUTE_WOULD_DELETE', message: 'Trendyol’da kayıtlı olabilir ve bu gönderimle silinirdi.' }
    ] })
    const answered = await sendBulkUpdates([product(1), product(2), product(3)], {})
    expect(answered[0]).toEqual({ request: product(1), ok: true, jobId: 'job-1', skippedVariants: [{ sku: 'S', options: null, code: 'NOT_LISTED', message: 'yok' }], leftOutValues: ['Ürün Detayı: Yıkamalı'] })
    expect(answered[1]).toEqual({ request: product(2), ok: false, message: 'Trendyol’da kayıtlı olabilir ve bu gönderimle silinirdi.' })
    expect(answered[2]).toEqual({ request: product(3), ok: false, message: 'Güncelleme işi oluşturulamadı.' })
    const held = { message: 'Kategori Özellikleri gönderilmedi, Menşei zorunlu ve boş.', fields: ['ATTRIBUTES'] }
    hubApi.mockResolvedValueOnce({ items: [{ status: 202, jobId: 'job-9', held }] })
    expect(await sendBulkUpdates([product(9)], {})).toMatchObject([{ ok: true, held }])
    hubApi.mockRejectedValueOnce(new Error('Sunucuya ulaşılamadı.'))
    const failed = await sendBulkUpdates([product(1), price(1)], {})
    expect(failed.map(outcome => outcome.ok ? 'ok' : outcome.message)).toEqual(['Sunucuya ulaşılamadı.', 'Sunucuya ulaşılamadı.'])
  })
})
