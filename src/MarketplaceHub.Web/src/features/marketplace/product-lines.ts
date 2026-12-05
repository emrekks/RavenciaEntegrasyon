import { useState } from 'react'
import { useMediaQuery } from '../../shared/hooks/useMediaQuery'
import './product-lines.css'

// Many products in one row of the order / return table (owner, 5 Dec 2026): desktop shows every product line at full
// height and the row grows with them, no inner scroll. A phone card shows three and "N ürün daha" opens the rest.
export const PHONE_LINES = 3

export type ProductLinesView = {
  // How many lines to draw (all of them except on a phone card that is not opened).
  limit: number
  phone: boolean
  hiddenOnPhone: number
  expanded: boolean
  toggleExpanded: () => void
}

export function useProductLines(total: number): ProductLinesView {
  const phone = useMediaQuery('(max-width: 760px)')
  const [expanded, setExpanded] = useState(false)
  return {
    limit: phone && !expanded ? PHONE_LINES : total,
    phone,
    hiddenOnPhone: phone ? Math.max(0, total - PHONE_LINES) : 0,
    expanded,
    toggleExpanded: () => setExpanded(value => !value)
  }
}
