import type { Order, OrderLine } from '../shared'

// How an order line was cancelled. A line cancelled whole is struck through and marked İptal; a line cancelled in
// part keeps its look and says how many are left ("2 → 1 adet · 1 iptal").
export type LineCancel = { ordered: number; cancelled: number; active: number; whole: boolean; partial: boolean }

export function lineCancel(line: Pick<OrderLine, 'orderedQuantity' | 'cancelledQuantity'>): LineCancel {
  const ordered = Math.max(0, line.orderedQuantity ?? 0)
  const cancelled = Math.min(ordered, Math.max(0, line.cancelledQuantity ?? 0))
  const active = ordered - cancelled
  return { ordered, cancelled, active, whole: cancelled > 0 && active === 0, partial: cancelled > 0 && active > 0 }
}

// The text under a partly cancelled line's price; null for any other line.
export function partialQuantityText(line: Pick<OrderLine, 'orderedQuantity' | 'cancelledQuantity'>) {
  const state = lineCancel(line)
  return state.partial ? `${state.ordered} → ${state.active} adet, ${state.cancelled} iptal` : null
}

// An order whose delivery is done: what was cancelled of it no longer concerns the warehouse.
const deliveredStatuses = ['DELIVERED', 'RETURN_IN_TRANSIT', 'RETURNED']

// The lines a list row shows. In the Kısmi İptal tab (and under the Ürün İptali filter) the whole order, what is left
// first and the cancelled products struck through after it. A delivered order shows only what was delivered. An open order shows every line, the
// cancelled ones struck through so the warehouse does not pack them.
export function rowLines(order: Pick<Order, 'derivedStatus' | 'lines'>, tab: string, showCancelled = false) {
  const lines = order.lines ?? []
  if (tab === 'PARTIALLY_CANCELLED' || showCancelled) return [...lines].sort((left, right) => Number(lineCancel(left).whole) - Number(lineCancel(right).whole))
  if (!deliveredStatuses.includes(order.derivedStatus.toUpperCase())) return lines
  const delivered = lines.filter(line => lineCancel(line).active > 0)
  return delivered.length ? delivered : lines
}
