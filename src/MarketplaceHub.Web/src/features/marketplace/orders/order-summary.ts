// /orders/summary: each counter is the number of orders its tab lists for the same filters; newUnitsByConnection is the
// products of the Yeni tab's orders per store, processingUnitsByConnection those of İşleme Alınanlar (null when that tab
// was not counted); lateByConnection and resentByConnection the Geciken and (under resentNotShipped) Yeniden Gönderim
// orders per store.
export type OrderSummary = {
  all: number;
  new: number;
  processing: number;
  shipped: number;
  delivered: number;
  resent: number;
  onHold: number;
  cancelled: number;
  returned: number;
  returnInTransit: number;
  partiallyCancelled: number;
  manualReview: number;
  pending: number;
  unverified: number;
  paymentPending: number;
  undelivered?: number;
  late?: number;
  microExport?: number;
  microExportCountries?: Record<string,
  number> | null;
  newUnitsByConnection?: Record<string,
  number> | null;
  processingUnitsByConnection?: Record<string,
  number> | null;
  newByConnection?: Record<string,
  number> | null;
  processingByConnection?: Record<string,
  number> | null;
  lateByConnection?: Record<string,
  number> | null;
  resentByConnection?: Record<string,
  number> | null;
  newByCargo?: OrderCargoCount[] | null;
  processingByCargo?: OrderCargoCount[] | null
}
export type OrderCargoCount = { cargo: string; orders: number; units: number }
// /orders/facets: orders per platform code and per cargo provider under the other filters and the status tab.
export type OrderFacets = { platforms: Record<string, number>; cargos: Record<string, number> }

const summaryKeys: Record<string,
keyof OrderSummary | undefined> = {
  ALL: 'all',
  NEW: 'new',
  UNVERIFIED: 'unverified',
  PROCESSING: 'processing',
  SHIPPED: 'shipped',
  DELIVERED: 'delivered',
  RESENT: 'resent',
  ON_HOLD: 'onHold',
  CANCELLED: 'cancelled',
  RETURNED: 'returned',
  RETURN_IN_TRANSIT: 'returnInTransit',
  PARTIALLY_CANCELLED: 'partiallyCancelled',
  MANUAL_REVIEW: 'manualReview',
  PAYMENT_PENDING: 'paymentPending',
  UNDELIVERED: 'undelivered',
  PENDING: 'pending',
  LATE: 'late'
}

// A tab's counter under the list's filters, or undefined when the summary does not say it (no summary, a tab it has no
// counter for): shown as "—", never as 0 and never as an unfiltered count from elsewhere (the dashboard's late total).
export function orderTabCount(tab: string, summary: OrderSummary | undefined): number | undefined {
  const key = summaryKeys[tab]
  const value = summary && key ? summary[key] : undefined
  return typeof value === 'number' ? value : undefined
}

// What a tab or card shows for a counter: "…" while the first answer is on its way, "—" when the summary could not be
// read or does not say it, the number otherwise.
export function orderCountText(value: number | undefined, state: { loading: boolean; error: boolean }) {
  if (state.error) return '—'
  if (state.loading) return '…'
  // A summary that was read and leaves a counter out counts nothing there: "0" (shared rule, shared/metric-value.ts).
  return (value ?? 0).toLocaleString('tr-TR')
}

// A summary card's state from its query: an error wins over anything shown before (with keepPreviousData that would be
// another filter's number); loading only while no answer has come yet, so a failed request never spins forever.
export function summaryMetric<T>(query: { data?: T; isError: boolean; isPending: boolean }, pick: (summary: T) => number | undefined) {
  if (query.isError) return { value: undefined, loading: false, error: true }
  if (!query.data) return { value: undefined, loading: query.isPending, error: !query.isPending }
  return { value: pick(query.data), loading: false, error: false }
}

// The Siparişler page reads its tab counters, its cards and the Yeniden Gönderim and Mikro İhracat cards in one request
// (cards=true, PRF-002: three summary requests a minute became one). Those two cards count without the list's filters,
// each exactly as its own request did (tabs=RESENT&resentNotShipped=true, tabs=PENDING&micro=true).
export function withSummaryCards(summaryParams: string) {
  const params = new URLSearchParams(summaryParams)
  params.set('cards', 'true')
  return params.toString()
}

export type OrderSummaryCards = { resent: number; resentByConnection?: Record<string, number> | null; resentExchangeByConnection?: Record<string, number> | null; microExport: number; microExportCountries?: Record<string, number> | null }

// The two cards' state from the page's summary query: an answer without them (a server from before cards=true) is not
// known ("—"), never 0.
export function summaryCards(query: { data?: { cards?: OrderSummaryCards | null }; isError: boolean; isPending: boolean }) {
  const cards = query.data?.cards ?? undefined
  return { data: cards, isError: query.isError || (query.data !== undefined && cards === undefined), isPending: query.isPending }
}
