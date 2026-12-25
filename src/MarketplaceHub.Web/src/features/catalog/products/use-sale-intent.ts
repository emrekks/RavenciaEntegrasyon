import { useState } from 'react'
import type { SaleIntent } from './ProductSaleFlow'

/**
 * What was pressed on the sale or link actions of the products page. Every press is a run of its own (press: its key), also while an
 * earlier one still works: the earlier one's end closes only itself.
 */
export function useSaleIntent() {
  const [saleIntent, setSaleIntent] = useState<(SaleIntent & { press: number }) | null>(null)
  const openSale = (intent: SaleIntent) => setSaleIntent(now => ({ ...intent, press: (now?.press ?? 0) + 1 }))
  const closeSale = (ended: typeof saleIntent) => setSaleIntent(now => now === ended ? null : now)
  return { saleIntent, openSale, closeSale }
}
