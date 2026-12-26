import { vatRateChoice, type VatRateChoice, type VatRateConflict } from './invoice-vat-conflict'
import './invoice-vat-conflict.css'

// Loaded only when a preview asks about a rate (InvoiceWorkspacePreviewModal), so the preview's own chunk stays small.
/** One option per offered rate, naming where it comes from; the rate stored on the order is named only when neither of the others is the same. */
export const vatRateOptions = ({ reportedRate, cardRate, offeredRates }: VatRateConflict) => (offeredRates ?? []).map(rate => ({
  rate,
  source: rate !== reportedRate ? rate === cardRate ? 'Ürün Kartındaki' : 'Siparişte Kayıtlı'
    : rate === cardRate ? 'Pazaryerinin Bildirdiği ve Ürün Kartındaki' : 'Pazaryerinin Bildirdiği'
}))

// The radios show what the server took of the picks; while the preview is worked out again (loading), the picks themselves. When that
// failed, a pick it never answered for is not taken, and the earlier one of its line, which he left, is not shown as his either.
export default function InvoiceVatRateConflicts({ conflicts, picks = [], loading, failed, onPick }: {
  conflicts: readonly VatRateConflict[]; picks?: readonly VatRateChoice[]; loading: boolean; failed: boolean; onPick: (picks: VatRateChoice[]) => void
}) {
  const chosen = (conflict: VatRateConflict) => {
    const picked = picks.find(pick => pick.orderLineId === conflict.orderLineId)?.vatRate
    return loading ? picked : failed && picked !== conflict.chosenRate ? null : conflict.chosenRate
  }
  return <section className="invoice-vat-conflict">
    <strong>KDV Oranı Uyuşmuyor</strong>
    {conflicts.map(conflict => <div className="invoice-vat-conflict-line" key={conflict.orderLineId}>
      <div>{conflict.description}{conflict.sku && <small>Stok Kodu: {conflict.sku}</small>}</div>
      <div className="invoice-vat-conflict-rates" role="radiogroup" aria-label={`${conflict.description}${conflict.sku ? `, Stok Kodu ${conflict.sku}` : ''} için KDV Oranı`}>
        {vatRateOptions(conflict).map(({ rate, source }) => <label key={rate}>
          <input type="radio" name={`vat-rate-${conflict.orderLineId}`} value={rate} checked={chosen(conflict) === rate} onChange={() => onPick([...picks.filter(pick => pick.orderLineId !== conflict.orderLineId), vatRateChoice(conflict, rate)])} />
          <span>{source}: <b>%{rate.toLocaleString('tr-TR', { maximumFractionDigits: 4 })}</b></span>
        </label>)}
      </div>
    </div>)}
  </section>
}
