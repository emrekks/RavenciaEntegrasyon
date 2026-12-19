import { describe, expect, it } from 'vitest'
import { testProduct, testVariant, testVariantPlatformStatus } from '../../../test/product'
import { quickPriceColumns } from '../quick-price-edit'
import type { Variant } from '../shared'
import { failureDetails, planFilterPrices, planFilterStock, priceConfirmation, priceRuleText, stockConfirmation, type FilterVariantItem } from './filter-price-stock'

// Fiyat / Stok Düzenle over a whole filter (owner, 19 Dec 2026): one rule for every variant, the quick edit's arithmetic and checks.
const columns = quickPriceColumns([{ id: 'ty', displayName: 'Trendyol', platformCode: 'TRENDYOL' }, { id: 'hb', displayName: 'Hepsiburada', platformCode: 'HEPSIBURADA' }])
const offer = (connectionId: string, platformCode: string, prices: { list: number; sale: number }, follows: boolean) =>
  testVariantPlatformStatus({ platform: platformCode, platformCode, connectionId, offerId: `o-${connectionId}`, offerVersion: 5, listPrice: prices.list, salePrice: prices.sale, followsPanelPrice: follows })
const card = testProduct({ id: 'c1', defaultListPrice: null, defaultSalePrice: null })
function item(sku: string, overrides: Partial<Variant>): FilterVariantItem {
  return { card, variant: testVariant({ id: `v-${sku}`, sku, version: 3, productId: 'c1', platformStatuses: [], ...overrides }) }
}
const priced = (sku: string, sale: number, list: number, offers: Variant['platformStatuses'] = []) => item(sku, { defaultSalePrice: sale, defaultListPrice: list, platformStatuses: offers })
const key = (id: string) => `key-${id}`

describe('the filter-wide price change', () => {
  it('moves each variant’s panel price by the rule, its followers with it, and names what it leaves out', () => {
    const items = [
      priced('A', 100, 120, [offer('ty', 'TRENDYOL', { list: 120, sale: 100 }, true), offer('hb', 'HEPSIBURADA', { list: 95, sale: 95 }, false)]),
      item('B', { defaultSalePrice: null, defaultListPrice: null }),
      // A copy without its version (as the list's card is) cannot be written.
      item('C', { defaultSalePrice: 50, defaultListPrice: 50, version: null as unknown as number })
    ]
    const result = planFilterPrices(items, columns, { columnId: 'PANEL', operation: 'PERCENT_UP', sale: '10', list: '' }, key)
    if (!result.ok) throw new Error(result.message)
    const { cells, skipped, unchanged } = result.plan
    expect(cells.map(cell => [cell.sku, cell.after])).toEqual([['A', { listPrice: 120, salePrice: 110 }]])
    expect(cells[0].draft.list).toBe('120')
    expect(cells[0].draft.sale).toBe('110')
    // The panel price takes the marketplaces that follow it along (the quick edit's rule): every store column goes with it.
    expect(cells[0].draft.channels.map(column => column.id)).toEqual(['ty', 'hb'])
    expect(skipped).toEqual([
      { reason: 'Satış fiyatı yok; önce bir satış fiyatı yazın', skus: ['B'] },
      { reason: 'Varyant sürümü okunamadı; listeyi yenileyip tekrar deneyin', skus: ['C'] }
    ])
    expect(unchanged).toBe(0)
  })

  it('never takes a price to zero or below, and keeps a list price no lower than the sale price', () => {
    const down = planFilterPrices([priced('A', 100, 120), priced('B', 300, 320)], columns, { columnId: 'PANEL', operation: 'AMOUNT_DOWN', sale: '150', list: '' }, key)
    if (!down.ok) throw new Error(down.message)
    expect(down.plan.cells.map(cell => cell.sku)).toEqual(['B'])
    expect(down.plan.skipped).toEqual([{ reason: 'Yeni satış fiyatı sıfırdan büyük olmalıdır', skus: ['A'] }])
    const set = planFilterPrices([priced('A', 100, 120), priced('B', 100, 200)], columns, { columnId: 'PANEL', operation: 'SET', sale: '150', list: '' }, key)
    if (!set.ok) throw new Error(set.message)
    expect(set.plan.cells.map(cell => [cell.sku, cell.after])).toEqual([['B', { listPrice: 200, salePrice: 150 }]])
    expect(set.plan.skipped).toEqual([{ reason: 'Liste fiyatı satış fiyatından küçük kalır', skus: ['A'] }])
  })

  it('writes a store’s price only where the variant has one there, and counts what stays as it is', () => {
    const items = [priced('A', 100, 120, [offer('ty', 'TRENDYOL', { list: 130, sale: 110 }, false)]), priced('B', 100, 120), priced('C', 100, 120, [offer('ty', 'TRENDYOL', { list: 100, sale: 100 }, true)])]
    const result = planFilterPrices(items, columns, { columnId: 'ty', operation: 'SET', sale: '100', list: '100' }, key)
    if (!result.ok) throw new Error(result.message)
    expect(result.plan.cells.map(cell => [cell.sku, cell.before, cell.after])).toEqual([['A', { listPrice: 130, salePrice: 110 }, { listPrice: 100, salePrice: 100 }]])
    expect(result.plan.cells[0].draft.channels).toEqual([])
    expect(result.plan.skipped).toEqual([{ reason: 'Trendyol için fiyatı yok', skus: ['B'] }])
    expect(result.plan.unchanged).toBe(1)
  })

  it('refuses a rule it cannot read, and names a change of more than 30 %', () => {
    expect(planFilterPrices([priced('A', 100, 120)], columns, { columnId: 'PANEL', operation: 'PERCENT_UP', sale: '', list: '' }, key)).toEqual({ ok: false, message: 'Değişikliği yazın.' })
    expect(planFilterPrices([priced('A', 100, 120)], columns, { columnId: 'PANEL', operation: 'SET', sale: '120', list: '100' }, key)).toEqual({ ok: false, message: 'Liste fiyatı satış fiyatından küçük olamaz.' })
    const jump = planFilterPrices([priced('A', 100, 100), priced('B', 100, 300)], columns, { columnId: 'PANEL', operation: 'PERCENT_UP', sale: '50', list: '50' }, key)
    if (!jump.ok) throw new Error(jump.message)
    expect(jump.plan.jumps.map(cell => cell.sku)).toEqual(['A', 'B'])
    expect(priceConfirmation({ products: 223, plan: jump.plan, column: columns[0], operation: 'PERCENT_UP' }).lines).toEqual([
      'Filtredeki 223 ürünün 2 varyantında satış ve liste fiyatı %50 artırılacak.',
      '2 varyantın fiyatı %30\'dan fazla değişecek (ör. A: 100,00 ₺ → 150,00 ₺).',
      'Özel Fiyat işaretli olmayan mağazalardaki fiyat da aynı değere güncellenir; yazma anahtarı açık mağazalara anlık gönderim gider.'
    ])
  })

  // Liste Fiyatına da Uygula (ticked at first): the empty list box takes the sale box, so "%10 artır" moves a 999 / 999 variant's
  // both prices; unticked, the list price stays and a variant whose sale price would pass it is left out. A list price typed wins.
  it('Liste Fiyatına da Uygula moves the list price by the sale price’s rule unless a list price is typed', () => {
    const items = [priced('A', 999, 999), priced('B', 100, 150)]
    const plan = (edit: { operation: 'SET' | 'PERCENT_UP'; sale: string; list: string; mirrorList: boolean }) => {
      const result = planFilterPrices(items, columns, { columnId: 'PANEL', ...edit }, key)
      if (!result.ok) throw new Error(result.message)
      return result.plan
    }
    const off = plan({ operation: 'PERCENT_UP', sale: '10', list: '', mirrorList: false })
    expect(off.cells.map(cell => [cell.sku, cell.after])).toEqual([['B', { listPrice: 150, salePrice: 110 }]])
    expect(off.skipped).toEqual([{ reason: 'Liste fiyatı satış fiyatından küçük kalır', skus: ['A'] }])
    const on = plan({ operation: 'PERCENT_UP', sale: '10', list: '', mirrorList: true })
    expect(on.cells.map(cell => [cell.sku, cell.after])).toEqual([['A', { listPrice: 1098.9, salePrice: 1098.9 }], ['B', { listPrice: 165, salePrice: 110 }]])
    expect(on.by).toEqual({ sale: 10, list: 10 })
    expect(priceConfirmation({ products: 223, plan: on, column: columns[0], operation: 'PERCENT_UP' }).lines[0]).toBe('Filtredeki 223 ürünün 2 varyantında satış ve liste fiyatı %10 artırılacak.')
    const typed = plan({ operation: 'PERCENT_UP', sale: '10', list: '20', mirrorList: true })
    expect(typed.cells.map(cell => cell.after)).toEqual([{ listPrice: 1198.8, salePrice: 1098.9 }, { listPrice: 180, salePrice: 110 }])
    const set = plan({ operation: 'SET', sale: '1200', list: '', mirrorList: true })
    expect(set.cells.map(cell => cell.after)).toEqual([{ listPrice: 1200, salePrice: 1200 }, { listPrice: 1200, salePrice: 1200 }])
    expect(priceRuleText('SET', set.by)).toBe('satış ve liste fiyatı 1.200,00 ₺ yapılacak')
  })

  it('says the rule in plain words', () => {
    expect(priceRuleText('PERCENT_UP', { sale: 10, list: null })).toBe('satış fiyatı %10 artırılacak')
    expect(priceRuleText('PERCENT_DOWN', { sale: 7.5, list: 5 })).toBe('satış fiyatı %7,5, liste fiyatı %5 azaltılacak')
    expect(priceRuleText('AMOUNT_DOWN', { sale: 50, list: 50 })).toBe('satış ve liste fiyatı 50,00 ₺ azaltılacak')
    expect(priceRuleText('SET', { sale: 799.9, list: 999 })).toBe('satış fiyatı 799,90 ₺, liste fiyatı 999,00 ₺ yapılacak')
  })
})

describe('the filter-wide stock change', () => {
  const stocked = (sku: string, onHand: number) => item(sku, { onHand })

  it('sets, adds or subtracts against the on-hand read, never below zero', () => {
    const set = planFilterStock([stocked('A', 4), stocked('B', 0)], 'SET', '0')
    if (!set.ok) throw new Error(set.message)
    expect(set.plan.cells.map(cell => cell.update)).toEqual([{ variantId: 'v-A', sku: 'A', onHand: 0, expectedOnHand: 4 }])
    expect(set.plan.unchanged).toBe(1)
    expect(stockConfirmation({ products: 223, plan: set.plan, action: 'SET' }).lines[0]).toBe('Filtredeki 223 ürünün 1 varyantının stoğu 0 yapılacak.')
    const down = planFilterStock([stocked('A', 4), stocked('B', 12)], 'SUBTRACT', '10')
    if (!down.ok) throw new Error(down.message)
    expect(down.plan.cells.map(cell => cell.update.onHand)).toEqual([2])
    expect(down.plan.skipped).toEqual([{ reason: 'Stoğu yetmiyor, sıfırın altına inemez', skus: ['A'] }])
    expect(stockConfirmation({ products: 3, plan: down.plan, action: 'SUBTRACT' }).lines).toEqual([
      'Filtredeki 3 ürünün 1 varyantının stoğundan 10 adet düşülecek.', 'Değişiklik stok hareketlerine yazılır; yazma anahtarı açık mağazalara anlık stok gönderimi gider.', '1 varyant atlanacak.'
    ])
    const up = planFilterStock([stocked('A', 4)], 'ADD', '5')
    if (!up.ok) throw new Error(up.message)
    expect(stockConfirmation({ products: 1, plan: up.plan, action: 'ADD' }).lines[0]).toBe('Filtredeki 1 ürünün 1 varyantının stoğuna 5 adet eklenecek.')
    expect(planFilterStock([stocked('A', 4)], 'ADD', '2,5')).toEqual({ ok: false, message: 'Miktar sıfır veya pozitif bir tam sayı olmalıdır.' })
  })

  it('lists the variants a send could not write, by reason', () => {
    const many = Array.from({ length: 10 }, (_, index) => ({ sku: `S${index}`, message: 'Stok başka bir işlemle değişti.' }))
    expect(failureDetails([...many, { sku: 'P1', message: 'kaydedilmedi: Ürün başka biri tarafından değiştirildi.' }])).toEqual([
      { label: 'Stok başka bir işlemle değişti.', value: 'S0, S1, S2, S3, S4, S5, S6, S7 ve 2 varyant daha', tone: 'error' },
      { label: 'kaydedilmedi: Ürün başka biri tarafından değiştirildi.', value: 'P1', tone: 'error' }
    ])
  })
})
