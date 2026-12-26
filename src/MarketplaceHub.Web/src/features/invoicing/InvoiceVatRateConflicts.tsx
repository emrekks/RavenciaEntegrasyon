import { vatRateChoice, type VatRateChoice, type VatRateConflict } from './invoice-vat-conflict'
import './invoice-vat-conflict.css'

// Loaded only when a preview asks about a rate (InvoiceWorkspacePreviewModal), so the preview's own chunk stays small.
/** One option per rate; the rate stored on the order is named only when neither of the others is the same. */
export function vatRateOptions({ reportedRate, storedRate, cardRate }: VatRateConflict) {
  const options = cardRate === reportedRate ? [{ rate: reportedRate, source: 'Pazaryerinin Bildirdiği ve Ürün Kartındaki' }]
    : [{ rate: reportedRate, source: 'Pazaryerinin Bildirdiği' }, ...(cardRate === null ? [] : [{ rate: cardRate, source: 'Ürün Kartındaki' }])]
  return options.some(option => option.rate === storedRate) ? options : [...options, { rate: storedRate, source: 'Siparişte Kayıtlı' }]
}

// The radios show what the server took of the picks; while the preview is worked out again (loading), the picks themselves.
export function InvoiceVatRateConflicts({ conflicts, picks = [], loading, onPick }: { conflicts: readonly VatRateConflict[]; picks?: readonly VatRateChoice[]; loading: boolean; onPick: (picks: VatRateChoice[]) => void }) {
  const chosen = (conflict: VatRateConflict) => loading ? picks.find(pick => pick.orderLineId === conflict.orderLineId)?.vatRate : conflict.chosenRate
  return <section className="invoice-vat-conflict">
    <strong>KDV Oranı Uyuşmuyor</strong>
    {conflicts.map(conflict => <div className="invoice-vat-conflict-line" key={conflict.orderLineId}>
      <div>{conflict.description}{conflict.sku && <small>Stok Kodu: {conflict.sku}</small>}</div>
      <div className="invoice-vat-conflict-rates" role="radiogroup" aria-label={`${conflict.description} için KDV Oranı`}>
        {vatRateOptions(conflict).map(({ rate, source }) => <label key={rate}>
          <input type="radio" name={`vat-rate-${conflict.orderLineId}`} value={rate} checked={chosen(conflict) === rate} onChange={() => onPick([...picks.filter(pick => pick.orderLineId !== conflict.orderLineId), vatRateChoice(conflict, rate)])} />
          <span>{source}: <b>%{rate.toLocaleString('tr-TR', { maximumFractionDigits: 4 })}</b></span>
        </label>)}
      </div>
    </div>)}
  </section>
}
