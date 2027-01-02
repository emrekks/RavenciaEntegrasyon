import { onPhoneScreen } from '../../../shared/focus'
import { parseTrNumber } from '../../../shared/tr-number'
import type { Product, Variant } from '../shared'
import { shownPriceTexts, type valueKindOf } from './quick-edit-price-parts'
import { drawnWholeUpTo } from './QuickEditCards'
import { PANEL_PRICE_CHOICE, panelPrices, quickInlinePrices } from '../quick-price-edit'

/** What the shown value's columns hold as saved, over every variant, for a phone list that is not drawn whole (its columns are as wide as their longest text):
 * a marketplace's column shows its own prices or the panel's. */
export function savedColumnTexts(variants: ReadonlyArray<{ variant: Variant; product: Product }>, kind: ReturnType<typeof valueKindOf>, columnId: string | undefined): string[][] | undefined {
  if (variants.length <= drawnWholeUpTo || !onPhoneScreen()) return undefined
  if (kind === 'stock') return [[...new Set(variants.map(item => String(item.variant.onHand)))]]
  if (kind === 'cost') return [shownPriceTexts(variants.map(item => item.variant.costPrice))]
  const sides = variants.flatMap(({ variant, product }) => [panelPrices(variant, product), ...(columnId && columnId !== PANEL_PRICE_CHOICE ? [quickInlinePrices(columnId, variant, product)] : [])])
  const sale = shownPriceTexts(sides.map(side => side.salePrice)); const list = shownPriceTexts(sides.map(side => side.listPrice))
  return kind === 'both' ? [sale, list] : [kind === 'list' ? list : sale]
}

type Texts<Value> = ReadonlyMap<string, { value: Value }>
/** The same with the drafts: a longer value applied to a row not drawn yet widens its column at once, not when the row comes into view. */
export function longListTexts(saved: string[][] | undefined, kind: ReturnType<typeof valueKindOf>, columnId: string, drafts: { stock: Texts<string>; cost: Texts<string>; price: Texts<{ sale: string; list: string }> }) {
  return saved?.map((texts, column) => {
    if (kind === 'stock' || kind === 'cost') { const typed = new Set([...drafts[kind].values()].map(draft => draft.value)); return [...texts, ...kind === 'stock' ? typed : priced(typed)] }
    const side = kind === 'list' || column ? 'list' : 'sale'
    return [...texts, ...priced(new Set([...drafts.price].flatMap(([key, { value }]) => key.endsWith(`|${columnId}`) ? [value[side]] : [])))]
  })
}
const priced = (typed: ReadonlySet<string>) => shownPriceTexts([...typed].map(parseTrNumber))
