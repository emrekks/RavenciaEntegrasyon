export const dashboardOperationalLinks = {
  // The order list's pending (warehouse queue) and late views; the dashboard counts the same orders.
  pendingOrders: '/orders?status=PENDING',
  lateOrders: '/orders?status=LATE',
  // The low-stock list opens with its window (missing variants by model) already open.
  lowStock: '/products?stock=LOW&details=low-stock',
  // The Yeniden Gönderimler tab: the resends waiting for the carrier.
  resentOrders: '/orders?status=RESENT',
  pendingReturns: '/returns?status=ACTION_REQUIRED',
  pendingInvoices: '/invoices?tab=UNINVOICED',
  dueInvoices: '/invoices?tab=DUE_SOON'
} as const

// The day's cancellations open the tab that lists them, İptal (whole) or Kısmi İptal (partial), on the orders cancelled
// that Istanbul day (the list's cancel-date filter); a store's own row on its platform alone.
export const dayCancellationsLink = (day: string, partial = false, platform = '') => `/orders?${new URLSearchParams({ status: partial ? 'PARTIALLY_CANCELLED' : 'CANCELLED', cancelFrom: day, cancelTo: day, ...(platform && { platforms: platform }) })}`

const returnStatusValues = ['ALL', 'REQUESTED', 'SHIPPING', 'ACTION_REQUIRED', 'APPROVED', 'REJECTED', 'REVIEW', 'DISPUTED', 'SUSPENDED'] as const
const invoiceTabValues = ['ALL', 'REVIEW', 'UNINVOICED', 'INVOICED', 'DUE_SOON', 'CANCELLED', 'RETURNS'] as const

export function resolveReturnStatus(value: string | null) {
  return returnStatusValues.find(status => status === value) ?? 'ALL'
}

export function resolveInvoiceTab(value: string | null) {
  // İncelenecekler's first name ("Sorunlular", tab=PROBLEM) still opens it; the afternoon's single "İptal ve İade" opens
  // İptaller and the removed Gizlenenler opens Tümü (owner, 1 Dec 2026).
  const requested = value === 'PROBLEM' ? 'REVIEW' : value === 'CANCELLED_RETURNED' ? 'CANCELLED' : value === 'HIDDEN' ? 'ALL' : value
  return invoiceTabValues.find(tab => tab === requested) ?? 'UNINVOICED'
}
