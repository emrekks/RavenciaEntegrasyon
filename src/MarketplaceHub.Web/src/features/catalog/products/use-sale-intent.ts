import { useEffect, useState } from 'react'
import { leftLinkSearch } from './link-wait'
import type { SaleIntent } from './ProductSaleFlow'

/**
 * What was pressed on the sale or link actions of the products page. Every press is a run of its own (press: its key), also while an
 * earlier one still works: the earlier one's end closes only itself.
 */
export function useSaleIntent() {
  const [saleIntent, setSaleIntent] = useState<(SaleIntent & { press: number }) | null>(null)
  const openSale = (intent: SaleIntent) => setSaleIntent(now => ({ ...intent, press: (now?.press ?? 0) + 1 }))
  const closeSale = (ended: typeof saleIntent) => setSaleIntent(now => now === ended ? null : now)
  // The searches a reload cut off are followed again, one after the other: their result and its Geri Al still come.
  useEffect(() => {
    const left = saleIntent ? undefined : leftLinkSearch()
    if (left) openSale({ productIds: left.productIds, link: 'follow', mark: left })
  }, [saleIntent])
  return { saleIntent, openSale, closeSale }
}
