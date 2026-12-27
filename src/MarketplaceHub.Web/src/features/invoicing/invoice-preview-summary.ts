import { formatMoney } from '../../shared/format-money'

export type PreviewSummaryItem = { canConfirm: boolean; payableTotal: number; currency: string; nextAction?: string | null; removedUnits?: readonly unknown[] | null; vatRateConflicts?: readonly unknown[] | null }

// The whole selection at a glance before the approval (owner, 16 Nov 2026: the selection is kept across pages, so the
// window may hold orders the user no longer sees): every order the server read again, how many the approval will invoice,
// what those come to (per currency), how many it only delivers (already invoiced) and how many it refuses.
export function invoicePreviewSummary(previews: readonly PreviewSummaryItem[]) {
  const eligible = previews.filter(item => item.canConfirm)
  const totals = new Map<string, number>()
  const invoiced = eligible.filter(item => item.nextAction !== 'DELIVERY_ONLY')
  const deliveryOnly = eligible.length - invoiced.length
  for (const item of invoiced) totals.set(item.currency, (totals.get(item.currency) ?? 0) + Math.round(item.payableTotal * 100))
  const amounts = [...totals.entries()].map(([currency, kurus]) => formatMoney(kurus / 100, currency))
  // Only his answer to a question of the preview is missing: told apart from an order that cannot be invoiced.
  const waiting = previews.filter(item => !item.canConfirm && (item.removedUnits ?? item.vatRateConflicts)).length
  const refused = previews.length - eligible.length - waiting
  return [
    `${previews.length} sipariş okundu`,
    ...(invoiced.length || !deliveryOnly ? [`${invoiced.length} sipariş faturalanacak`] : []),
    ...(amounts.length ? [`Fatura Toplamı ${amounts.join(' + ')}`] : []),
    ...(deliveryOnly ? [`${deliveryOnly} siparişin mevcut faturası yalnız pazaryerine iletilecek`] : []),
    ...(waiting ? [`${waiting} sipariş seçimini bekliyor, bu onayla kesilmez`] : []),
    ...(refused ? [`${refused} sipariş faturalanamaz`] : [])
  ].join(', ')
}
