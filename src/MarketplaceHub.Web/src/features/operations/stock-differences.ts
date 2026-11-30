// İşlem Takibi › Stok Farkları (phase A, read only): what the stock checks found per marketplace. Text, filters and query
// strings only; the view (StockDifferences) reads its data through these.
import type { ApiAnswer } from '../../shared/api/api-answer'

export type StockDifferenceCard = ApiAnswer<'getStockDifferencesSummary'>[number]
export type StockDifferencePage = ApiAnswer<'getStockDifferences'>
export type StockDifferenceRow = StockDifferencePage['items'][number]
export type StockUnmatchedPage = ApiAnswer<'getStockDifferencesUnmatched'>
export type StockUnmatchedRow = StockUnmatchedPage['items'][number]

export type StockDifferenceView = 'differences' | 'held' | 'not-comparable' | 'unmatched'

export type StockDifferenceFilters = {
  view: StockDifferenceView
  connectionId: string
  direction: '' | 'MARKETPLACE_HIGHER' | 'MARKETPLACE_LOWER' | 'PASSIVE'
  search: string
}

export const emptyStockDifferenceFilters: StockDifferenceFilters = { view: 'differences', connectionId: '', direction: '', search: '' }

export const stockDifferenceViews: ReadonlyArray<{ value: StockDifferenceView; label: string }> = [
  { value: 'differences', label: 'Farklar' },
  { value: 'held', label: 'Bekletilenler' },
  { value: 'not-comparable', label: 'Karşılaştırılamayanlar' },
  { value: 'unmatched', label: 'Eşleşmeyen İlanlar' }
]

export const stockDirectionOptions: ReadonlyArray<{ value: StockDifferenceFilters['direction']; label: string }> = [
  { value: '', label: 'Tüm Yönler' },
  { value: 'MARKETPLACE_HIGHER', label: 'Pazaryeri Fazla' },
  { value: 'MARKETPLACE_LOWER', label: 'Pazaryeri Az' },
  { value: 'PASSIVE', label: 'Pasif İlan' }
]

const viewStates: Record<Exclude<StockDifferenceView, 'unmatched'>, string> = {
  differences: 'DIFFERENT,PENDING',
  held: 'HELD',
  'not-comparable': 'NOT_COMPARABLE'
}

/** The list's query: the view's states, the marketplace, the direction (differences only) and the search. */
export function stockDifferenceQuery(filters: StockDifferenceFilters, page?: number, pageSize?: number): Record<string, string> {
  if (filters.view === 'unmatched') {
    return { ...(page ? { page: String(page), pageSize: String(pageSize ?? 25) } : {}), connectionId: filters.connectionId }
  }
  return {
    ...(page ? { page: String(page), pageSize: String(pageSize ?? 25) } : {}),
    states: viewStates[filters.view],
    connectionId: filters.connectionId,
    directions: filters.view === 'differences' ? filters.direction : '',
    search: filters.search.trim()
  }
}

export function queryString(query: Record<string, string>): string {
  const params = new URLSearchParams(Object.entries(query).filter(([, value]) => value !== ''))
  return params.size ? `?${params}` : ''
}

export function stockDifferenceFilterCount(filters: StockDifferenceFilters): number {
  return [filters.connectionId, filters.direction, filters.search.trim()].filter(Boolean).length
}

const count = (value: number) => value.toLocaleString('tr-TR')

/** "+2", "−7", "0"; "—" when the row has no difference to show. */
export function differenceText(value: number | null | undefined): string {
  if (value == null) return '—'
  if (value === 0) return '0'
  return value > 0 ? `+${count(value)}` : `−${count(Math.abs(value))}`
}

export function quantityText(value: number | null | undefined): string {
  return value == null ? '—' : count(value)
}

/** The tone of a row: the marketplace selling more than the panel holds is the dangerous one. */
export function directionTone(direction: string | null | undefined): 'danger' | 'warning' | 'muted' {
  if (direction === 'MARKETPLACE_HIGHER') return 'danger'
  if (direction === 'MARKETPLACE_LOWER') return 'warning'
  return 'muted'
}

export function unmatchedReasonLabel(reason: string): string {
  if (reason === 'AMBIGUOUS') return 'Birden çok panel varyantına uyuyor'
  if (reason === 'DUPLICATE') return 'Aynı varyantın ikinci ilanı'
  return 'Panelde eşleşen varyant yok'
}

/** Every card added up, for the line above the cards. */
export function stockDifferenceTotals(cards: ReadonlyArray<StockDifferenceCard>) {
  return cards.reduce((total, card) => ({
    compared: total.compared + card.compared,
    different: total.different + card.different,
    higher: total.higher + card.marketplaceHigher,
    lower: total.lower + card.marketplaceLower,
    pending: total.pending + card.pending,
    notComparable: total.notComparable + card.notComparable + card.held,
    unmatched: total.unmatched + card.unmatched
  }), { compared: 0, different: 0, higher: 0, lower: 0, pending: 0, notComparable: 0, unmatched: 0 })
}

/** A card's read line: "Son okuma 30.11.2026 14:05", "Okunuyor…" or "Henüz okunmadı". */
export function lastReadText(card: Pick<StockDifferenceCard, 'lastReadAt' | 'running'>): string {
  if (card.running) return 'Okunuyor…'
  if (!card.lastReadAt) return 'Henüz okunmadı'
  return `Son okuma ${new Date(card.lastReadAt).toLocaleString('tr-TR', { timeZone: 'Europe/Istanbul', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })}`
}
