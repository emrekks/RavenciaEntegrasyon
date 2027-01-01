import { beforeEach, describe, expect, it, vi } from 'vitest'

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return { ...original, hubApi: vi.fn() }
})

import { ApiRequestError, hubApi } from '../../../shared/api'
import { testVariant, testVariantPlatformStatus } from '../../../test/product'
import { answerBulkWrites, bulkWritesPath } from '../../../test/bulk-writes'
import { PANEL_PRICE_CHOICE, type QuickPriceColumn } from '../quick-price-edit'
import { variantBulkRowLimit, variantBulkWriteLimit } from '../variant-bulk-write'
import { savePriceCells, type PriceCellDraft } from './quick-edit-price-save'

// Toplu Düzenleme's Kaydet (owner report 15 Dec 2026): every price draft in one request instead of one request per write,
// each draft still answered on its own with the message it had.
const panel: QuickPriceColumn = { id: PANEL_PRICE_CHOICE, label: 'Panel Fiyatı', platformCode: null, takesListPrice: true }
const markets: QuickPriceColumn[] = ['ty', 'hb', 'n11'].map(id => ({ id, label: id.toUpperCase(), platformCode: id.toUpperCase(), takesListPrice: true }))
const variant = (index: number, offerVersion: number | null = 3) => testVariant({
  id: `v${index}`, sku: `SKU-${index}`, version: 1, currency: 'TRY', defaultListPrice: 900, defaultSalePrice: 800,
  platformStatuses: markets.map(market => testVariantPlatformStatus({
    platform: market.label, platformCode: market.label, connectionId: market.id, offerId: `${market.id}-v${index}`, offerVersion, listPrice: 900, salePrice: 800, currency: 'TRY', followsPanelPrice: true
  }))
})
const panelDraft = (index: number, sale = '725', offerVersion: number | null = 3): PriceCellDraft => ({
  column: panel, channels: markets, switched: {}, variant: variant(index, offerVersion), connectionCount: 3, list: '900', sale, loaded: { list: '900', sale: '800' }, offerCreateKey: `create-${index}`
})

const singles: Array<{ path: string; method?: string; ifMatch?: string; body: Record<string, unknown> }> = []
const requests: Array<{ path: string; key?: string; cells?: number }> = []
let refuse: (path: string) => ApiRequestError | null = () => null

beforeEach(() => {
  singles.length = 0; requests.length = 0; refuse = () => null
  const single = async (path: string, init?: RequestInit) => {
    singles.push({ path, method: init?.method, ifMatch: (init?.headers as Record<string, string> | undefined)?.['If-Match'], body: init?.body ? JSON.parse(String(init.body)) : {} })
    const error = refuse(path)
    if (error) throw error
    return {}
  }
  vi.mocked(hubApi).mockImplementation(async (path: string, init?: RequestInit) => {
    const headers = init?.headers as Record<string, string> | undefined
    requests.push({ path, key: headers?.['Idempotency-Key'], cells: path === bulkWritesPath ? JSON.parse(String(init?.body)).rows.length : undefined })
    return (path === bulkWritesPath ? answerBulkWrites(init, single) : single(path, init)) as never
  })
})

describe('savePriceCells', () => {
  it('writes a panel price kept without VAT to the following offers as such, so the VAT is added when it is sent', async () => {
    await savePriceCells([{ ...panelDraft(0), panelVatInclusion: 'EXCLUDED' }, panelDraft(1)])
    const offers = singles.filter(call => call.path.startsWith('/channel-offers/'))
    expect(offers.map(call => call.body.vatInclusion)).toEqual(['EXCLUDED', 'EXCLUDED', 'EXCLUDED', 'INCLUDED', 'INCLUDED', 'INCLUDED'])
  })

  it('sends 24 panel prices with their 72 following offers in one request, in the window’s order', async () => {
    const drafts = Array.from({ length: 24 }, (_, index) => panelDraft(index))
    const results = await savePriceCells(drafts)
    expect(results.every(result => result.ok)).toBe(true)
    expect(requests).toEqual([{ path: bulkWritesPath, key: expect.stringMatching(/^variant-bulk-writes:/), cells: 24 }])
    expect(singles).toHaveLength(24 * 4)
    expect(singles.slice(0, 4).map(call => [call.path, call.ifMatch, call.body.listPrice, call.body.salePrice, call.body.followsPanelPrice, call.body.reason])).toEqual([
      ['/variants/v0/default-prices', '"v1"', 900, 725, undefined, 'Hızlı varyant fiyat düzenleme'],
      ['/channel-offers/ty-v0', '"v3"', 900, 725, true, 'Hızlı varyant fiyat düzenleme'],
      ['/channel-offers/hb-v0', '"v3"', 900, 725, true, 'Hızlı varyant fiyat düzenleme'],
      ['/channel-offers/n11-v0', '"v3"', 900, 725, true, 'Hızlı varyant fiyat düzenleme'],
    ])
  })

  // Review 15 Dec 2026: an answer holding an unexpected 500 was replayed for the same body; every Kaydet is a request of its own.
  it('saving again after a write failed unexpectedly sends a new request that really writes it', async () => {
    let fail = true
    refuse = path => path === '/variants/v1/default-prices' && fail ? new ApiRequestError('Beklenmeyen bir hata oluştu; yeniden deneyin.', 500, 'INTERNAL_ERROR') : null
    expect(await savePriceCells([panelDraft(1)])).toEqual([{ ok: false, message: 'kaydedilmedi: Beklenmeyen bir hata oluştu; yeniden deneyin.', stale: false }])
    fail = false
    expect(await savePriceCells([panelDraft(1)])).toEqual([{ ok: true }])
    expect(requests).toHaveLength(2)
    expect(requests[1].key).not.toBe(requests[0].key)
    expect(singles.filter(call => call.path === '/variants/v1/default-prices')).toHaveLength(2)
  })

  // Owner report 19 Dec 2026: 511 panel prices were 11 requests of 50 cells and 70 s; they now go in one.
  it('sends 511 panel prices with their following offers in one request', async () => {
    await savePriceCells(Array.from({ length: 511 }, (_, index) => panelDraft(index)))
    expect(requests.map(request => request.cells)).toEqual([511])
  })

  it(`splits a larger save into requests of at most ${variantBulkRowLimit} rows and ${variantBulkWriteLimit} writes`, async () => {
    // Four writes a cell (the panel price and three followers): the write limit cuts first.
    const perRequest = Math.min(variantBulkRowLimit, Math.floor(variantBulkWriteLimit / 4))
    await savePriceCells(Array.from({ length: perRequest + 2 }, (_, index) => panelDraft(index)))
    expect(requests.map(request => request.cells)).toEqual([perRequest, 2])
  })

  it('answers each cell as before: a refused panel price skips its offers, a refused offer leaves the rest saved', async () => {
    refuse = path => path === '/variants/v1/default-prices' ? new ApiRequestError('Kayıt siz düzenlerken değişti.', 412, 'PRECONDITION_FAILED')
      : path === '/channel-offers/hb-v2' ? new ApiRequestError('Fiyat başka bir işlemle değişti.', 412, 'CONCURRENCY_CONFLICT')
        : path === '/channel-offers/n11-v2' ? new ApiRequestError('Fiyatlar negatif olamaz.', 422, 'VALIDATION_FAILED') : null
    const results = await savePriceCells([panelDraft(0), panelDraft(1), panelDraft(2)])
    expect(results).toEqual([
      { ok: true },
      { ok: false, message: 'kaydedilmedi: Kayıt siz düzenlerken değişti.', stale: true },
      { ok: false, message: 'panel fiyatı kaydedildi; HB fiyatı: Fiyat başka bir işlemle değişti.; N11 fiyatı: Fiyatlar negatif olamaz.', stale: true },
    ])
    expect(singles.filter(call => call.path.endsWith('-v1'))).toEqual([])
  })

  it('a follower whose version was not read is refused here and named in its place; nothing is sent for a blocked or invalid cell', async () => {
    const results = await savePriceCells([panelDraft(0, '725', null), panelDraft(1, '0'), { ...panelDraft(2), variant: { ...variant(2), version: null as unknown as number } }])
    const unread = 'Fiyat sürümü okunamadı; listeyi yenileyip tekrar deneyin.'
    expect(results[0]).toEqual({ ok: false, message: `panel fiyatı kaydedildi; TY fiyatı: ${unread}; HB fiyatı: ${unread}; N11 fiyatı: ${unread}`, stale: false })
    expect(results[1]).toEqual({ ok: false, message: 'Satış fiyatı sıfırdan büyük olmalıdır.', stale: false })
    expect(results[2]).toEqual({ ok: false, message: 'Varyant sürümü okunamadı; listeyi yenileyip tekrar deneyin.', stale: false })
    expect(singles.map(call => call.path)).toEqual(['/variants/v0/default-prices'])
  })

  it('a new offer is still created by its own request, in its place in the order', async () => {
    const noOffer = { ...variant(5), platformStatuses: [] }
    const create: PriceCellDraft = { column: markets[0], channels: [], switched: {}, variant: noOffer, connectionCount: 3, list: '900', sale: '725', offerCreateKey: 'create-5' }
    await savePriceCells([panelDraft(0), create, panelDraft(1)])
    expect(requests.map(request => request.path)).toEqual([bulkWritesPath, '/channel-offers', bulkWritesPath])
  })

  it('an answer without the expected cells fails those cells in plain words, never with the browser’s own error text', async () => {
    const unknown = { ok: false, message: 'kaydedilmedi: beklenmeyen hata.', stale: false }
    for (const body of [undefined, null, {}, { rows: null }, { rows: 'x' }, { rows: [] }, { rows: [null, 7] }]) {
      vi.mocked(hubApi).mockResolvedValueOnce(body as never)
      expect(await savePriceCells([panelDraft(0), panelDraft(1)])).toEqual([unknown, unknown])
    }
    // A shorter list: the cells it answers keep their answer, the rest fail; an answered cell without its lists is read as far as it goes.
    vi.mocked(hubApi).mockResolvedValueOnce({ rows: [{ variantId: 'v0', panelPrice: { id: 'v0', status: 200 } }] } as never)
    const [first, second] = await savePriceCells([panelDraft(0), panelDraft(1)])
    expect(first).toEqual({ ok: false, message: expect.stringMatching(/^panel fiyatı kaydedildi; .*kaydedilmedi/), stale: false })
    expect(second).toEqual(unknown)
    expect(JSON.stringify([first, second])).not.toMatch(/undefined|Cannot read|TypeError/)
  })

  it('a request that fails as a whole fails each of its cells with its message', async () => {
    vi.mocked(hubApi).mockRejectedValueOnce(new ApiRequestError('Sunucu zamanında yanıt vermedi.', 0, 'CLIENT_TIMEOUT'))
    expect(await savePriceCells([panelDraft(0), panelDraft(1)])).toEqual([
      { ok: false, message: 'kaydedilmedi: Sunucu zamanında yanıt vermedi.', stale: false },
      { ok: false, message: 'kaydedilmedi: Sunucu zamanında yanıt vermedi.', stale: false },
    ])
  })
})
