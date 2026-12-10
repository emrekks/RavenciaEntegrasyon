import { RrAnchor, RrIcon } from '../../shared/ui/rr-components'
import { returnsTab } from './invoice-review-copy'

type SortOption = { value: string; label: string }

// One list, the direction inside each choice (as Siparişler's "En Yeni / En Eski Siparişler"): no field picked
// twice and no separate arrow button. The values are the server's sort keys.
export const invoiceSortOptions: SortOption[] = [
  { value: 'INVOICE_DESC', label: 'En Yeni Faturalar' },
  { value: 'INVOICE_ASC', label: 'En Eski Faturalar' },
  { value: 'ORDER_DESC', label: 'En Yeni Siparişler' },
  { value: 'ORDER_ASC', label: 'En Eski Siparişler' },
  { value: 'DELIVERY_DESC', label: 'Son Kargoya Verilenler' },
  { value: 'DELIVERY_ASC', label: 'İlk Kargoya Verilenler' },
  { value: 'DUE_ASC', label: 'Fatura Süresi Yaklaşanlar' },
  { value: 'AMOUNT_DESC', label: 'En Yüksek Tutar' },
  { value: 'AMOUNT_ASC', label: 'En Düşük Tutar' }
]

// Owner, 9 Dec 2026 ("İade onay tarihine göre diye de seçenek olsun"): İadeler alone also sorts by the order's latest
// return approval (InvoicingBillingService.OrderWorkspacePoolAsync); rows without an approval come last either way.
export const returnApprovalSortOptions: SortOption[] = [
  { value: 'RETURN_APPROVED_DESC', label: 'En Yeni İade Onayları' },
  { value: 'RETURN_APPROVED_ASC', label: 'En Eski İade Onayları' }
]

/** Every sort a stored or remembered choice may name. */
export const allInvoiceSortValues = [...invoiceSortOptions, ...returnApprovalSortOptions].map(option => option.value)

/** The choices of a tab: İadeler adds the return approval sorts after the others. */
export function invoiceSortOptionsFor(tab: string): SortOption[] {
  return tab === returnsTab ? [...invoiceSortOptions, ...returnApprovalSortOptions] : invoiceSortOptions
}

/** The sort a tab reads: a return approval sort picked on İadeler is the default (En Yeni Faturalar) on any other tab. */
export function invoiceSortForTab(tab: string, sort: string): string {
  return invoiceSortOptionsFor(tab).some(option => option.value === sort) ? sort : invoiceSortOptions[0].value
}

/** The filter card's Sıralama field (inside an "rr" scope): an rr-trigger and a radio list under it. */
export function InvoiceSortSelect({ value, onChange, tab = '' }: { value: string; onChange: (value: string) => void; tab?: string }) {
  const options = invoiceSortOptionsFor(tab)
  const current = options.find(option => option.value === value) ?? options[0]
  return <div className="rr-fld invoice-reference-sort">
    <small>Sıralama</small>
    <RrAnchor trigger={
      (
        open,
        toggle
      ) => <button type="button"
        className={
        `rr-trigger${open ? ' rr-on' : ''}`
      }
        aria-haspopup="listbox"
        aria-expanded={
        open
      }
        aria-label={
        `Sıralama: ${current.label}`
      }
        onClick={
        toggle
      }>
        <span>{current.label}</span>
        <RrIcon name="chev" />
      </button>
    }>
      {
        close => <div className="rr-pop"
          role="listbox"
          aria-label="Sıralama">
          {
            options.map(option => {
              const on = option.value === current.value;
              return <button key={
                option.value
              }
                type="button"
                role="option"
                aria-selected={
                on
              }
                className={
                `rr-opt${on ? ' rr-on' : ''}`
              }
                onClick={
                () => { onChange(option.value); close() }
              }>
                <span className="rr-radio" aria-hidden="true" />
                <span className="rr-grow">{option.label}</span>
              </button>
            })
          }
        </div>
      }
    </RrAnchor>
  </div>
}
