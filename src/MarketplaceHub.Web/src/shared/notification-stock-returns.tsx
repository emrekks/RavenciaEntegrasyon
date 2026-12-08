import './notification-stock-returns.css'
import { stockReturnLines } from './notification-describe'
import type { StockReturnOrder } from './notifications'

/**
 * The "Stoğa Dönen" row of a cancellation's Ayrıntı (the bell and the notification center): one line per cancelled variant,
 * "1 × MZ030 · Hardal / XL · Bluz", cut with an ellipsis where the box ends (the whole text on hover), led by the order
 * number when the notice has several; a line that gave back fewer units says so under it.
 */
export function NotificationStockReturns({ orders }: { orders: StockReturnOrder[] }) {
  return <ul className="rv-stock-returns">
    {stockReturnLines(orders).map(line => line.kind === 'order'
      ? <li key={line.key} className="rv-stock-returns-order">{line.text}</li>
      : <li key={line.key} className="rv-stock-returns-line" title={line.title}>
        <span className="rv-stock-returns-main"><b>{line.quantity}</b><span>{line.text}</span></span>
        {line.note && <span className="rv-stock-returns-note">{line.note}</span>}
      </li>)}
  </ul>
}
