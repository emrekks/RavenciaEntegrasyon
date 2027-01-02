import { onPhoneScreen } from '../../../shared/focus'
import type { Product, Variant } from '../shared'
import { shownPriceTexts, type valueKindOf } from './quick-edit-price-parts'
import { drawnWholeUpTo } from './QuickEditCards'
import { PANEL_PRICE_CHOICE, panelPrices, quickInlinePrices } from '../quick-price-edit'

/** What the shown value's columns hold over every variant, for a phone list that is not drawn whole (its columns are as wide as their longest text):
 * a marketplace's column shows its own prices or the panel's. */
export function longListTexts(variants: ReadonlyArray<{ variant: Variant; product: Product }>, kind: ReturnType<typeof valueKindOf>, columnId: string | undefined): string[][] | undefined {
  if (variants.length <= drawnWholeUpTo || !onPhoneScreen()) return undefined
  if (kind === 'stock') return [[...new Set(variants.map(item => String(item.variant.onHand)))]]
  if (kind === 'cost') return [shownPriceTexts(variants.map(item => item.variant.costPrice))]
  const sides = variants.flatMap(({ variant, product }) => [panelPrices(variant, product), ...(columnId && columnId !== PANEL_PRICE_CHOICE ? [quickInlinePrices(columnId, variant, product)] : [])])
  const sale = shownPriceTexts(sides.map(side => side.salePrice)); const list = shownPriceTexts(sides.map(side => side.listPrice))
  return kind === 'both' ? [sale, list] : [kind === 'list' ? list : sale]
}
