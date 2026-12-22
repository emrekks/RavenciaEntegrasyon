import { describe, expect, it } from 'vitest'
import { settleTrackedProductSyncJobs, trackProductSyncJobs } from '../product-sync-tracking'
import { productDeleteListing, productDeleteMoreText } from './product-delete-text'
import { loadProductsByIds, loadQuickEditProducts, quickEditVariantItems, quickStockCellValue } from './quick-edit-products'

describe('quick edit products', () => {
  it('reads every product by id and keeps the page copy of one that cannot be read', async () => {
    const page = { a: { id: 'a', version: 1 }, b: { id: 'b', version: 1 } } as Record<string, { id: string; version: number }>
    const read = async (id: string) => { if (id === 'b') throw new Error('404'); return { id, version: 5 } }
    expect(await loadProductsByIds(['a', 'b', 'c'], read, id => page[id])).toEqual([{ id: 'a', version: 5 }, { id: 'b', version: 1 }, { id: 'c', version: 5 }])
  })

  it('reads a model once for all its cards, and by its own id only a card that read cannot stand for', async () => {
    const own = (id: string, price: number | null) => ({ id: `v-${id}`, productId: id, defaultListPrice: price, defaultSalePrice: price })
    // Two models: a1-a3 (a3's variant has no panel price of its own, so its card's counts) and b1-b2; c left model A meanwhile.
    const families = [[own('a1', 10), own('a2', 20), own('a3', null)], [own('b1', 30), own('b2', 40)], [own('c', 50)]]
    const asked: string[] = []
    const read = async (id: string) => {
      asked.push(id)
      const variants = families.find(family => family.some(variant => variant.productId === id))!
      const familyProductIds = variants.map(variant => variant.productId)
      return { id, version: 1, defaultListPrice: 99, defaultSalePrice: 99, familyProductIds, familyVersions: Object.fromEntries(familyProductIds.map((card, index) => [card, index + 1])), variants }
    }
    const loaded = await loadQuickEditProducts(['a1', 'a2', 'b1', 'a3', 'b2', 'c'], read, () => undefined, id => id === 'c' ? 'a' : id[0])
    expect(asked).toEqual(['a1', 'b1', 'a3', 'c'])
    expect(loaded.map(product => product.id)).toEqual(['a1', 'a2', 'b1', 'a3', 'b2', 'c'])
    expect(quickEditVariantItems(loaded).map(item => `${item.product.id}:${item.variant.id}`)).toEqual(['a1:v-a1', 'a2:v-a2', 'b1:v-b1', 'a3:v-a3', 'b2:v-b2', 'c:v-c'])
    // A card taken from the model's read has its own version and never the opened card's price; one read itself has its own.
    expect(loaded.map(product => [product.version, product.defaultSalePrice])).toEqual([[1, 99], [2, null], [1, 99], [1, 99], [2, null], [1, 99]])
  })

  it('reads each card itself when the model could not be read, keeping the page copy of the one that failed', async () => {
    const asked: string[] = []
    const copy = (id: string) => ({ id, version: 1, familyProductIds: null, variants: [{ productId: id, defaultListPrice: 1, defaultSalePrice: 1 }] })
    const read = async (id: string) => { asked.push(id); if (id === 'a1') throw new Error('503'); return { ...copy(id), version: 5 } }
    expect((await loadQuickEditProducts(['a1', 'a2'], read, copy, () => 'a')).map(product => product.version)).toEqual([1, 5])
    expect(asked).toEqual(['a1', 'a2'])
  })

  it('lists each family variant once, beside its own card, and leaves out cards not in the window', () => {
    // GET /products/{id} lists the whole family's variants on every card it returns.
    const family = [{ id: 'v1', productId: 'c1' }, { id: 'v2', productId: 'c2' }, { id: 'v3', productId: 'c3' }]
    const cards = ['c1', 'c2'].map(id => ({ id, variants: family }))
    expect(quickEditVariantItems(cards).map(item => `${item.product.id}:${item.variant.id}`)).toEqual(['c1:v1', 'c2:v2'])
    // A variant without a card id (an older answer) belongs to the card it came with; a repeated id keeps its first row.
    const legacy = [{ id: 'a', variants: [{ id: 'x' }, { id: 'x' }] }, { id: 'b', variants: [{ id: 'x' }] }]
    expect(quickEditVariantItems(legacy).map(item => `${item.product.id}:${item.variant.id}`)).toEqual(['a:x'])
  })

  it('holds a saved stock until the product read again carries a new one', () => {
    const saved = { value: 8, previousOnHand: 3 }
    // The variant still holds the stock from before the save: the cell keeps 8 (and saves against 8 next time).
    expect(quickStockCellValue(3, saved)).toEqual({ value: 8, saved })
    // The refetch arrived.
    expect(quickStockCellValue(8, saved)).toEqual({ value: 8, saved: null })
    // Someone else changed it meanwhile: the server value wins.
    expect(quickStockCellValue(5, saved)).toEqual({ value: 5, saved: null })
    expect(quickStockCellValue(4, null)).toEqual({ value: 4, saved: null })
  })
})

describe('delete confirmation listing', () => {
  it('names the first ten records with their model codes and counts the rest', () => {
    const ids = Array.from({ length: 13 }, (_, index) => `p${index}`)
    const listing = productDeleteListing(ids, id => id === 'p1' ? { title: 'Keten Gömlek', modelCode: null, variants: [{ modelCode: 'KG-01' }] } : id === 'p2' ? undefined : { title: `Ürün ${id}`, modelCode: `MC-${id}` })
    expect(listing.shown).toHaveLength(10)
    expect(listing.moreCount).toBe(3)
    expect(listing.shown[0]).toEqual({ id: 'p0', title: 'Ürün p0', modelCode: 'MC-p0' })
    expect(listing.shown[1]).toEqual({ id: 'p1', title: 'Keten Gömlek', modelCode: 'KG-01' })
    expect(listing.shown[2]).toEqual({ id: 'p2', title: 'Adı okunamayan kayıt', modelCode: null })
    expect(productDeleteMoreText(listing.moreCount)).toBe('ve 3 ürün daha')
    expect(productDeleteMoreText(0)).toBeNull()
  })
})

describe('product import tracking', () => {
  it('adds a second import to the first instead of replacing it, and refreshes as each job ends', () => {
    const tracked = trackProductSyncJobs(trackProductSyncJobs([], ['j1']), ['j2', 'j1'])
    expect(tracked).toEqual(['j1', 'j2'])
    const jobs = [{ id: 'j1', jobType: 'PRODUCT_SYNC', status: 'SUCCEEDED' }, { id: 'j2', jobType: 'PRODUCT_SYNC', status: 'RUNNING' }]
    expect(settleTrackedProductSyncJobs(tracked, jobs)).toEqual({ finished: ['j1'], remaining: ['j2'] })
    expect(settleTrackedProductSyncJobs(['j2'], jobs)).toEqual({ finished: [], remaining: ['j2'] })
  })
})
