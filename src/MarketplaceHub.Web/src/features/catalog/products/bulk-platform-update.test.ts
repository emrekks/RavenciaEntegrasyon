import { describe, expect, it } from 'vitest'
import type { Product, Variant } from '../shared'
import { bulkPlatformUpdateMenuState, bulkPlatformUpdateRequests, bulkUpdateCardsOn, bulkUpdateConfirmation, bulkUpdateGroupSize, picturesGoTo, productRequiredGaps, type BulkUpdateRecord } from './bulk-platform-update'

const trendyol = { id: 'ty', platformCode: 'TRENDYOL', displayName: 'Ravencia Trendyol' }
const hepsiburada = { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Ravencia HB' }
const live = (platform: string, platformCode: string) => ({ platform, platformCode, status: 'ACTIVE', matchedVariantCount: 3, variantCount: 3 })
const unlinked = (platform: string, platformCode: string) => ({ platform, platformCode, status: 'UNLINKED' })

function record(id: string, statuses: BulkUpdateRecord['platformStatuses'], extra: Partial<BulkUpdateRecord> = {}): BulkUpdateRecord {
  return { id, title: `Ürün ${id}`, status: 'ACTIVE', platformStatuses: statuses, gaps: [], ...extra }
}

describe('Platformlara Güncelle menu item', () => {
  it('is off with its reason while none of the selected products is on a store', () => {
    expect(bulkPlatformUpdateMenuState([{ platformStatuses: [unlinked('Ravencia Trendyol', 'TRENDYOL')] }, { platformStatuses: [] }], [trendyol])).toEqual({ disabled: true, detail: 'Seçili ürünlerin hiçbiri pazaryerinde yayında değil' })
  })
  it('is on when one selected product is live on one store', () => {
    expect(bulkPlatformUpdateMenuState([{ platformStatuses: [] }, { platformStatuses: [live('Ravencia HB', 'HEPSIBURADA')] }], [trendyol, hepsiburada])).toEqual({ disabled: false, detail: 'Seçili ürünlerin güncellemesini gönder' })
  })
  it('is off when nothing is selected or no store takes an update', () => {
    expect(bulkPlatformUpdateMenuState([], [trendyol]).disabled).toBe(true)
    expect(bulkPlatformUpdateMenuState([{ platformStatuses: [live('Ravencia Trendyol', 'TRENDYOL')] }], []).disabled).toBe(true)
  })
})

describe('bulkPlatformUpdateRequests', () => {
  let groups = 0
  const newGroupId = () => `group-${++groups}`

  it('sends only the picked parts, only to stores the product is on, and holds back gaps and drafts', () => {
    groups = 0
    const records = [
      record('a', [live('Ravencia Trendyol', 'TRENDYOL'), live('Ravencia HB', 'HEPSIBURADA')]),
      record('b', [live('Ravencia Trendyol', 'TRENDYOL'), unlinked('Ravencia HB', 'HEPSIBURADA')]),
      record('c', [live('Ravencia Trendyol', 'TRENDYOL')], { gaps: ['desi'] }),
      record('d', [live('Ravencia Trendyol', 'TRENDYOL')], { status: 'DRAFT' })
    ]
    const requests = bulkPlatformUpdateRequests(records, [trendyol, hepsiburada], ['ty', 'hb'], ['IMAGES', 'PRICE'], newGroupId)
    expect(requests).toEqual([
      { kind: 'product', productId: 'a', connectionId: 'ty', fields: ['IMAGES'], sendGroupId: 'group-1' },
      { kind: 'product', productId: 'b', connectionId: 'ty', fields: ['IMAGES'], sendGroupId: 'group-1' },
      { kind: 'priceInventory', productId: 'a', connectionId: 'ty', price: true, stock: false },
      { kind: 'priceInventory', productId: 'b', connectionId: 'ty', price: true, stock: false },
      // Hepsiburada takes the pictures in its product package; only product a is on it. Its price goes with the panel stock.
      { kind: 'product', productId: 'a', connectionId: 'hb', fields: ['IMAGES'] },
      { kind: 'priceInventory', productId: 'a', connectionId: 'hb', price: true, stock: true }
    ])
  })

  // The "Pazaryerinde Değişecekler" summary asks per store for the cards the product information goes to there: the same
  // list the requests above are made of.
  it('names per store the cards the product information goes to, as the requests do', () => {
    const records = [
      record('a', [live('Ravencia Trendyol', 'TRENDYOL'), live('Ravencia HB', 'HEPSIBURADA')]),
      record('b', [live('Ravencia Trendyol', 'TRENDYOL'), unlinked('Ravencia HB', 'HEPSIBURADA')]),
      record('c', [live('Ravencia Trendyol', 'TRENDYOL')], { gaps: ['desi'] })
    ]
    expect(bulkUpdateCardsOn(records, trendyol).map(item => item.id)).toEqual(['a', 'b'])
    expect(bulkUpdateCardsOn(records, hepsiburada).map(item => item.id)).toEqual(['a'])
    const sent = bulkPlatformUpdateRequests(records, [trendyol, hepsiburada], ['ty', 'hb'], ['TITLE'], () => 'g')
    expect(sent.filter(request => request.connectionId === 'hb').map(request => request.productId)).toEqual(['a'])
  })

  it('sends nothing to a store that was not picked, and price and stock alone make no product job', () => {
    const requests = bulkPlatformUpdateRequests([record('a', [live('Ravencia Trendyol', 'TRENDYOL'), live('Ravencia HB', 'HEPSIBURADA')])], [trendyol, hepsiburada], ['hb'], ['PRICE', 'STOCK'], newGroupId)
    expect(requests).toEqual([{ kind: 'priceInventory', productId: 'a', connectionId: 'hb', price: true, stock: true }])
  })

  // Owner, 15 Nov 2026 (MZ056): a product Trendyol rejected or still reviews is on its unapproved list; the product
  // information goes there (unapproved-bulk-update), the price and stock do not (Trendyol has no offer for it yet).
  it('sends the product information to a product Trendyol still reviews or refused, never its price and stock', () => {
    groups = 0
    const held = (status: string) => ({ platform: 'Ravencia Trendyol', platformCode: 'TRENDYOL', status, matchedVariantCount: 0, variantCount: 6 })
    const records = [record('rejected', [held('REJECTED')]), record('waiting', [held('APPROVAL_PENDING')]), record('hbRejected', [{ ...held('REJECTED'), platform: 'Ravencia HB', platformCode: 'HEPSIBURADA' }])]
    expect(bulkPlatformUpdateMenuState(records.slice(0, 1), [trendyol]).disabled).toBe(false)
    const requests = bulkPlatformUpdateRequests(records, [trendyol, hepsiburada], ['ty', 'hb'], ['IMAGES', 'PRICE', 'STOCK'], newGroupId)
    expect(requests).toEqual([
      { kind: 'product', productId: 'rejected', connectionId: 'ty', fields: ['IMAGES'], sendGroupId: 'group-1' },
      { kind: 'product', productId: 'waiting', connectionId: 'ty', fields: ['IMAGES'], sendGroupId: 'group-1' }
    ])
  })

  it('keeps a Trendyol send group small', () => {
    groups = 0
    const records = Array.from({ length: bulkUpdateGroupSize + 1 }, (_, index) => record(`p${index}`, [live('Ravencia Trendyol', 'TRENDYOL')]))
    const requests = bulkPlatformUpdateRequests(records, [trendyol], ['ty'], ['TITLE'], newGroupId)
    expect(requests.filter(request => request.kind === 'product' && request.sendGroupId === 'group-1')).toHaveLength(bulkUpdateGroupSize)
    // The one card left over goes alone, with no group to wait for.
    expect(requests.at(-1)).toEqual({ kind: 'product', productId: `p${bulkUpdateGroupSize}`, connectionId: 'ty', fields: ['TITLE'] })
  })
})

// The editor's picture rule over many cards (owner, 19 Dec 2026): where the pick sends the pictures, a card with a variant without
// a picture of its colour waits; elsewhere (price and stock, a store that keeps its pictures) it goes.
describe('the pictures of a bulk update', () => {
  it('says where the pick sends the pictures', () => {
    const onBoth = record('a', [live('Ravencia Trendyol', 'TRENDYOL'), live('Ravencia HB', 'HEPSIBURADA')])
    expect(picturesGoTo(onBoth, trendyol, ['IMAGES'])).toBe(true)
    expect(picturesGoTo(onBoth, trendyol, ['TITLE', 'PRICE'])).toBe(false)
    // Hepsiburada's package carries the pictures with any product field.
    expect(picturesGoTo(onBoth, hepsiburada, ['TITLE'])).toBe(true)
    expect(picturesGoTo(onBoth, hepsiburada, ['PRICE', 'STOCK'])).toBe(false)
    // A card Trendyol still reviews takes its whole card with any product field.
    const held = record('b', [{ platform: 'Ravencia Trendyol', platformCode: 'TRENDYOL', status: 'APPROVAL_PENDING', matchedVariantCount: 0, variantCount: 2 }])
    expect(picturesGoTo(held, trendyol, ['TITLE'])).toBe(true)
  })

  it('holds a waiting card back on the stores the pictures go to, both its jobs, and sends the rest', () => {
    const records = [record('a', [live('Ravencia Trendyol', 'TRENDYOL'), live('Ravencia HB', 'HEPSIBURADA')]), record('b', [live('Ravencia Trendyol', 'TRENDYOL')])]
    const waits = (item: BulkUpdateRecord, connection: { platformCode: string }) => item.id === 'a' && connection.platformCode === 'HEPSIBURADA'
    const requests = bulkPlatformUpdateRequests(records, [trendyol, hepsiburada], ['ty', 'hb'], ['TITLE', 'PRICE'], () => 'g', waits)
    expect(requests.filter(request => request.connectionId === 'hb')).toEqual([])
    expect(requests.filter(request => request.productId === 'a').map(request => request.connectionId)).toEqual(['ty', 'ty'])
  })

  it('asks over a filter with the products, the stores and what waits', () => {
    expect(bulkUpdateConfirmation({ products: 223, stores: 6, pictureCodes: ['MZ1', 'MZ2', 'MZ3', 'MZ4', 'MZ5', 'MZ6', 'MZ7'], heldBack: 3 })).toEqual({
      title: 'Filtredeki Ürünleri Güncelle', confirmLabel: '223 Modeli Gönder',
      lines: [
        'Filtredeki 223 modelin seçili bilgileri 6 mağazaya gönderilecek.',
        '7 modelin görseli eşlenmemiş; görsel giden mağazalara gönderilmeyecek: MZ1, MZ2, MZ3, MZ4, MZ5 ve 2 model daha.',
        '3 model zorunlu eksik ya da taslak olduğu için gönderilmeyecek.'
      ]
    })
    expect(bulkUpdateConfirmation({ products: 1250, stores: 1, pictureCodes: [], heldBack: 0 }).lines).toEqual(['Filtredeki 1.250 modelin seçili bilgileri 1 mağazaya gönderilecek.'])
  })
})

describe('productRequiredGaps', () => {
  const variant = (overrides: Partial<Variant> = {}) => ({ sku: 'RYP-1', barcode: '869000', modelCode: 'RYP', desi: 2, listPrice: 500, salePrice: 400, ...overrides }) as Variant
  const product = (overrides: Partial<Product> = {
    }) => (
    { title: 'Bluz', brandId: 'b', categoryId: 'c', modelCode: 'RYP', variants: [variant()], defaultListPrice: 500, defaultSalePrice: 400, warrantyMonths: 0, deliveryDays: 2, ...overrides }
  ) as Product

  it('reads the editor required fields from a saved product', () => {
    expect(productRequiredGaps(product())).toEqual([])
    expect(productRequiredGaps(product({ brandId: null, variants: [variant({ desi: null })] }))).toEqual(['brandId', 'desi'])
    expect(productRequiredGaps(product({ defaultSalePrice: 0 }))).toEqual(['salePrice'])
    // 15 Nov 2026: Garanti Süresi 0 is "no warranty" (given); an empty one is missing and held back.
    expect(productRequiredGaps(product({ warrantyMonths: null }))).toEqual(['warrantyMonths'])
  })
  // ORTA-2 (review 23 Nov): String(0.5) and String(99.9) were read by the Turkish rule ("0.5" refused), so a product
  // with desi 0,5 or a price of 99,90 was held back as missing Desi / Liste Fiyatı. Stored numbers are compared as they are.
  it('holds back no product for a fractional desi or price', () => {
    for (const desi of [0.5, 1.5, 12.25]) expect(productRequiredGaps(product({ variants: [variant({ desi })] })), String(desi)).toEqual([])
    expect(productRequiredGaps(product({ defaultListPrice: 99.9, defaultSalePrice: 89.9 }))).toEqual([])
    expect(productRequiredGaps(product({ defaultListPrice: 631.104, defaultSalePrice: 12.5 }))).toEqual([])
  })
  it('asks no card codes of a product with variants (each row holds its own)', () => {
    expect(productRequiredGaps(product({ variants: [variant({ sku: '', barcode: null }), variant({ sku: 'RYP-2' })] }))).toEqual([])
  })
})
