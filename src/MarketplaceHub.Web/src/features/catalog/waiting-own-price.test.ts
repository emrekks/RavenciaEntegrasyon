import { describe, expect, it } from 'vitest'
import { testVariantPlatformStatus } from '../../test/product'
import { keptPricesNote, rowsWithoutStagedPrice } from './product-editor/kept-prices-note'
import { openedOwnPrices, waitingOwnPrice, waitingOwnPriceTexts } from './own-price-amount'
import { editorDataStamp } from './product-editor-state'

const row = (key: string, own: { ownListPrice?: number | null; ownSalePrice?: number | null }, follows: boolean | null = true) =>
  ({ key, platformStatuses: [testVariantPlatformStatus({ platform: 'Trendyol', platformCode: 'TRENDYOL', connectionId: 'c1', offerId: `o-${key}`, listPrice: 210, salePrice: 200, followsPanelPrice: follows, ...own })] })

// Owner, 24 Dec 2026: the store price a product file named while Özel Fiyat was off waits, and turning it on offers it.
describe('the own price a product file left waiting', () => {
  it('is offered only while Özel Fiyat is off', () => {
    expect(waitingOwnPrice(row('s', { ownListPrice: 799, ownSalePrice: 749.5 }), 'c1')).toEqual({ listPrice: 799, salePrice: 749.5 })
    expect(waitingOwnPriceTexts(row('s', { ownListPrice: 799, ownSalePrice: 749.5 }, null), 'c1')).toEqual({ list: '799', sale: '749,5' })
    expect(waitingOwnPrice(row('s', { ownListPrice: 799, ownSalePrice: 749 }, false), 'c1')).toBeNull()
    expect(waitingOwnPrice(row('s', {}), 'c1')).toBeNull()
    expect(waitingOwnPrice(row('s', { ownListPrice: 799, ownSalePrice: 749 }), 'c2')).toBeNull()
  })

  it('opens as the card price when every variant sold there has the same, else per variant', () => {
    const same = { ownListPrice: 799, ownSalePrice: 749 }
    const unsold = { key: 'x', platformStatuses: [] }
    expect(openedOwnPrices([row('s', same), row('m', same), unsold], 'c1')).toEqual({ card: { listPrice: '799', salePrice: '749' }, variants: {} })
    expect(openedOwnPrices([row('s', same), row('m', {})], 'c1')).toEqual({ card: null, variants: { 's:c1': { listPrice: 799, salePrice: 749 } } })
    expect(openedOwnPrices([row('s', same), row('m', { ownListPrice: 699, ownSalePrice: 649 })], 'c1').variants).toEqual({ 's:c1': { listPrice: 799, salePrice: 749 }, 'm:c1': { listPrice: 699, salePrice: 649 } })
    expect(openedOwnPrices([row('s', {})], 'c1')).toEqual({ card: null, variants: {} })
  })

  it('are named under the boxes, the first few and a count of the rest; one typed over is not', () => {
    const sized = (size: string, sale: number | null) => ({ ...row(size, { ownListPrice: sale, ownSalePrice: sale }), sku: `SKU-${size}`, options: { Renk: 'Bej', Beden: size } })
    const rows = ['XS', 'S', 'M', 'L', 'XL', '2XL'].map((size, index) => sized(size, 700 + index))
    const { variants } = openedOwnPrices(rows, 'c1')
    const text = (staged: typeof variants) => keptPricesNote(rows, staged, 'c1')?.replaceAll('\u00a0', ' ')
    expect(text(variants)).toBe('6 varyantın hepsinde ürün dosyasına yazdığın fiyat duruyor: XS ₺700,00; S ₺701,00; M ₺702,00; L ₺703,00 +2. Kaydedince bu varyantlarda o fiyatlar geçerli olur; değiştirmek için Toplu Düzenle’yi aç.')
    const typed = { ...variants, 'XS:c1': { listPrice: 500, salePrice: 500 } }
    expect(text(typed)).toContain('6 varyanttan 5 tanesinde ürün dosyasına yazdığın fiyat duruyor: S ₺701,00;')
    expect(rowsWithoutStagedPrice(rows, typed, 'c1')).toEqual([])
    expect(text({})).toBeUndefined()
    expect(keptPricesNote([{ ...sized('S', 749), options: {} }], { 'S:c1': { listPrice: 749, salePrice: 749 } }, 'c1')).toContain('SKU-S')
  })

  it('refreshes an open form when it changes', () => {
    const stamp = (own: object) => editorDataStamp([{ id: 'v', platformStatuses: row('s', own).platformStatuses }])
    expect(stamp({ ownListPrice: 799, ownSalePrice: 749 })).not.toBe(stamp({}))
  })
})
