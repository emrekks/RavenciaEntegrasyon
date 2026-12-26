import { describe, expect, it } from 'vitest'
import { addBulkPublicationResult, bulkPublishChunks, bulkPublishFailureDetails, bulkPublishLeftOutDetails, bulkPublishMissingVat, bulkPublishRequestBody, bulkPublishResultMessage, type BulkPublicationFailure } from './bulk-publish-run'

const record = (id: string, modelCode: string | null, offerIds: Array<string | null> = ['offer']) => ({ id, title: `Bluz ${id}`, modelCode, variants: offerIds.map(offerId => ({ modelCode, offerId })) }) as never

describe('bulk publish slices', () => {
  it('keeps the colour cards of a model family in one slice', () => {
    const records = [record('a1', 'MZ036YNC'), record('b1', 'MZ050YNC'), record('a2', 'mz036ync'), record('b2', 'MZ050YNC'), record('c1', null)]
    expect(bulkPublishChunks(['a1', 'b1', 'a2', 'b2', 'c1'], records, 3)).toEqual([['a1', 'a2'], ['b1', 'b2', 'c1']])
  })

  it('gives a family larger than a slice a slice of its own and keeps every id once', () => {
    const records = ['x1', 'x2', 'x3', 'x4'].map(id => record(id, 'MZ053TCD'))
    const chunks = bulkPublishChunks(['y', 'x1', 'x2', 'x3', 'x4', 'z'], records, 2)
    expect(chunks).toEqual([['y'], ['x1', 'x2', 'x3', 'x4'], ['z']])
  })

  it('treats a record the list does not hold as a family of its own', () => {
    expect(bulkPublishChunks(['u1', 'u2', 'u3'], [], 2)).toEqual([['u1', 'u2'], ['u3']])
  })
})

describe('bulk publish VAT', () => {
  const withVat = (base: object, vatRate: number | null) => ({ ...base, vatRate }) as never

  it('counts records whose model has no KDV Oranı, whatever their marketplace offers hold', () => {
    expect(bulkPublishMissingVat([withVat(record('a', 'M', [null, null]), null), withVat(record('b', 'M', [null]), 10), withVat(record('c', 'M', ['o1', null]), null), null])).toBe(2)
    expect(bulkPublishMissingVat([withVat(record('a', 'M', [null]), 20)])).toBe(0)
    expect(bulkPublishMissingVat(null)).toBe(0)
  })

  it('never sends a VAT rate: the server takes it from the product card', () => {
    const body = JSON.parse(bulkPublishRequestBody(['p1', 'p2'], ['c1']))
    expect(body).toEqual({ productIds: ['p1', 'p2'], connectionIds: ['c1'] })
    expect(body).not.toHaveProperty('vatRate')
  })
})

describe('the variants a bulk send went without', () => {
  const stock = { sku: 'MZ1-3XL', code: 'INVENTORY_REQUIRED', message: 'MAIN stok kaydı yok.' }
  const leftOut = [{ productId: 'p1', productTitle: 'Penye Bluz', connectionId: 'ty', variants: [stock] }]
  const result = { queued: 1, skipped: 0, failed: [], leftOut }

  it('are counted in the result, over every slice', () => {
    expect(bulkPublishResultMessage(result)).toBe('1 kayıt için aktarım başladı, 1 varyant gönderilmedi.')
    expect(addBulkPublicationResult(result, result).leftOut).toHaveLength(2)
    expect(addBulkPublicationResult({ queued: 1, skipped: 0, failed: [] }, result).leftOut).toEqual(leftOut)
  })

  it('stand a row each, with the card, the store and the words of one product’s result', () => {
    expect(bulkPublishLeftOutDetails(leftOut, [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }], [{ id: 'p1', title: 'Penye Bluz', modelCode: 'MZ1' }]))
      .toEqual([{ label: 'MZ1 Penye Bluz (Trendyol)', value: '1 varyant gönderilmedi — MZ1-3XL: MAIN stok kaydı yok.' }])
  })
})

describe('bulk publish result', () => {
  const connections = [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }, { id: 'n11', platformCode: 'N11', displayName: '' }, { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada' }]
  const failure = (productId: string, connectionId: string, message: string, productTitle = 'Penye Bluz'): BulkPublicationFailure => ({ productId, productTitle, connectionId, code: 'CHANNEL_OFFER_REQUIRED', message })

  it('names each refused record once per reason with the stores that refused it', () => {
    const failed = [failure('p1', 'ty', 'KDV yok'), failure('p1', 'n11', 'KDV yok'), failure('p1', 'hb', 'Kategori eşleşmedi'), failure('p2', 'ty', 'KDV yok', 'Bluz p2')]
    expect(bulkPublishFailureDetails(failed, connections, [{ id: 'p1', title: 'Penye Bluz', modelCode: 'MZ036YNC' }])).toEqual([
      { label: 'MZ036YNC Penye Bluz (Trendyol, N11)', value: 'KDV yok', tone: 'error' },
      { label: 'MZ036YNC Penye Bluz (Hepsiburada)', value: 'Kategori eşleşmedi', tone: 'error' },
      { label: 'Bluz p2 (Trendyol)', value: 'KDV yok', tone: 'error' }
    ])
  })

  // Live 18 Dec 2026: the bell cut the label after 60 characters, "Kadın Roba Büzgülü Düğmeli Hakim Yaka Kristal Tunik Gömlek (".
  it('puts the model code first and shortens a long title so the stores stay in the label', () => {
    const title = 'Kadın Roba Büzgülü Düğmeli Hakim Yaka Kristal Tunik Gömlek (Beyaz)'
    const message = "'Ürün Detayı: Bağlama Detaylı' için doğrulanmış Hepsiburada değer eşlemesi yok."
    const [row] = bulkPublishFailureDetails([failure('p1', 'hb', message, title)], connections, [{ id: 'p1', title, modelCode: 'MZ067' }])
    expect(row.label).toBe('MZ067 Kadın Roba Büzgülü Düğmeli Hakim Yaka… (Hepsiburada)')
    expect(row.label.length).toBeLessThanOrEqual(60)
    expect(row.value).toBe(message)
  })

  it('names a deleted record and caps the rows', () => {
    const failed = Array.from({ length: 5 }, (_, index) => failure(`p${index}`, 'ty', 'Ürün kartı bulunamadı', ''))
    const rows = bulkPublishFailureDetails(failed, connections, [], 3)
    expect(rows).toHaveLength(3)
    expect(rows[0].label).toBe('Ürün Kartı (Trendyol)')
    expect(rows[2]).toEqual({ label: 'Diğerleri', value: '3 kayıt daha reddedildi.', tone: 'error' })
  })

  it('sums the slices and says what was queued, skipped and refused', () => {
    const total = addBulkPublicationResult({ queued: 2, skipped: 1, failed: [] }, { queued: 4, skipped: 0, failed: [failure('p1', 'ty', 'x'), failure('p1', 'n11', 'x')] })
    expect(total.queued).toBe(6)
    expect(bulkPublishResultMessage(total)).toBe('6 kayıt için aktarım başladı, 1 kayıt zaten yayında veya işlemde, 1 kayıt 2 gönderimde reddedildi.')
    expect(bulkPublishResultMessage({ queued: 0, skipped: 0, failed: [] }, true)).toBe('0 kayıt için aktarım başladı. Gönderim yarıda kesildi; kalanlar gönderilmedi.')
  })
})
