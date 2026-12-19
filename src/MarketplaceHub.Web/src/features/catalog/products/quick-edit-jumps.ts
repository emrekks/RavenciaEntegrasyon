import { panelPrices, PANEL_PRICE_CHOICE } from '../quick-price-edit'
import { priceJumps } from '../price-jump'
import { parseTrEntry, parseTrMeasure } from '../../../shared/tr-number'
import type { Product, Variant } from '../shared'

// A price falling below half or rising above three times its value is named in Kaydet's confirmation (priceJumps).
// A first offer on a marketplace (no price before) is set against the variant's panel price; without one, no warning.
type PriceTexts = { list: string; sale: string }
export function quickEditJumpLines<E>(entries: Iterable<[string, E]>, live: (key: string, entry: E) => { value: PriceTexts; loaded: PriceTexts }, items: ReadonlyMap<string, { variant: Variant; product: Product }>) {
  return priceJumps([...entries].flatMap(([key, entry]) => {
    const current = live(key, entry)
    return (['sale', 'list'] as const).flatMap(field => {
      const after = current.value[field] === current.loaded[field] ? null : parseTrEntry(current.value[field])
      const [variantId, columnId] = key.split('|')
      const item = items.get(variantId)
      const panel = item && columnId !== PANEL_PRICE_CHOICE ? panelPrices(item.variant, item.product) : null
      // The loaded text was written from the stored number (any decimals): read back as that number, not by the typed rule.
      const before = current.loaded[field].trim() === '' ? (field === 'list' ? panel?.listPrice : panel?.salePrice) : parseTrMeasure(current.loaded[field])
      return after == null ? [] : [{ key: variantId, before, after }]
    })
  })).lines
}
