import { formatMoney, formatMoneyRange, spokenMoneyRange } from '../../../shared/format-money'
import type { Product, Variant } from '../shared'

// The price cell of a products list row: the model's lowest to the highest sale price of its variants (one value when they
// agree), "—" when none has a price; beside a single price the list price shows struck through when the cheapest variant
// sells below it (not beside a range: it belongs to one variant).
export function ProductPriceCell({ products, variants, title, currency, onQuickEdit }: { products: Product[]; variants: Variant[]; title: string; currency: string; onQuickEdit: () => void }) {
  const lows = products.map(item => item.startingPrice).filter((price): price is number => price != null)
  const startingPrice = lows.length ? Math.min(...lows) : null
  const highs = products.map(item => item.highestPrice).filter((price): price is number => price != null)
  const highestPrice = startingPrice != null && highs.length ? Math.max(startingPrice, ...highs) : null
  const range = startingPrice != null && highestPrice != null && highestPrice > startingPrice
  const cheapest = variants.find(variant => variant.salePrice != null && variant.salePrice === startingPrice)
  const listPrice = !range && cheapest?.listPrice != null && cheapest.listPrice > (cheapest.salePrice ?? 0) ? cheapest.listPrice : null
  const spoken = range ? `, ${spokenMoneyRange(startingPrice, highestPrice)}` : ''
  const shown = startingPrice == null ? '—' : range ? formatMoneyRange(startingPrice, highestPrice, currency) : formatMoney(startingPrice, currency)
  return <td className="rr-mid" data-l="Fiyat">
    <button type="button" className="rr-qbtn" title="Fiyatı hızlı düzenle" aria-label={`${title}: fiyatı düzenle${spoken}`} onClick={onQuickEdit}>
      <b className={range ? 'rr-num rr-price-range' : 'rr-num'}>{shown}</b>
      {listPrice != null && <small className="rr-num">{formatMoney(listPrice, currency)}</small>}
    </button>
  </td>
}
