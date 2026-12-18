import { quickInlinePrices } from '../quick-price-edit'
import type { Product, Variant } from '../shared'
import { adjustmentWarnings, readPriceAdjustment, type PriceOperation } from './quick-price-adjust'
import { draftedPrices, type PriceTexts } from './quick-edit-price-parts'

// An adjustment that would more than double a selected price or cut it by more than half is named before Uygula, from each
// variant's price now (its cell's draft when it has one). A warning only; Uygula still runs.
export function AdjustNotes({ operation, sale, list, takesListPrice, columnId, items, draftOf }: {
  operation: PriceOperation; sale: string; list: string; takesListPrice: boolean; columnId: string
  items: ReadonlyArray<{ product: Product; variant: Variant }>; draftOf: (variantId: string) => PriceTexts | undefined
}) {
  const adjust = readPriceAdjustment(operation, sale, list, takesListPrice)
  if (!adjust?.ok || (adjust.by.sale == null && adjust.by.list == null)) return null
  const prices = items.flatMap(item => {
    const shown = quickInlinePrices(columnId, item.variant, item.product)
    const drafted = draftOf(item.variant.id)
    const current = drafted ? draftedPrices(drafted, shown) : shown
    return current ? [{ key: item.variant.id, ...current }] : []
  })
  return <>{adjustmentWarnings(adjust.operation, adjust.by, prices).map(text => <div key={text} className="rv-draftbar-warn" role="alert">{text}</div>)}</>
}
