// İşlem Takibi › Pazaryeri Karşılaştırması: text, filters and query strings for the view (MarketplaceComparison). The
// owner starts a comparison by hand; nothing here sends or changes anything.
import type { ApiAnswer } from '../../shared/api/api-answer'

export type ComparisonOption = ApiAnswer<'getMarketplaceComparisonsOptions'>[number]
export type ComparisonRun = ApiAnswer<'getMarketplaceComparisons'>[number]
export type ComparisonRowPage = ApiAnswer<'getMarketplaceComparisonsByRunIdRows'>
export type ComparisonRow = ComparisonRowPage['items'][number]
export type ComparisonStarted = ApiAnswer<'postMarketplaceComparisons'>

export type ComparisonOutcomeFilter = 'differences' | 'DIFFERENT' | 'SKIPPED' | 'SAME' | 'UNREADABLE' | 'UNMATCHED' | 'MISSING'

export type ComparisonFilters = { outcome: ComparisonOutcomeFilter; direction: '' | 'MARKETPLACE_HIGHER' | 'MARKETPLACE_LOWER'; search: string }

export const emptyComparisonFilters: ComparisonFilters = { outcome: 'differences', direction: '', search: '' }

const count = (value: number) => value.toLocaleString('tr-TR')

/** The result chips: each outcome with its count, the same ones last. */
/** missing is null when the run did not read every page: what the marketplace lacks is then not known. */
export function outcomeChips(run: Pick<ComparisonRun, 'same' | 'different' | 'skipped' | 'unmatched' | 'missing' | 'unreadable'>): Array<{ value: ComparisonOutcomeFilter; label: string; count: number | null; tone: 'danger' | 'warning' | 'muted' | 'success' }> {
  return [
    { value: 'DIFFERENT', label: 'Farklı', count: run.different, tone: 'danger' },
    { value: 'SKIPPED', label: 'Farklı, Gönderim Atlıyor', count: run.skipped, tone: 'muted' },
    { value: 'UNMATCHED', label: 'Pazaryerinde Var, Panelde Eşleşme Yok', count: run.unmatched, tone: 'warning' },
    { value: 'MISSING', label: 'Panelde Var, Pazaryerinde Yok', count: run.missing ?? null, tone: 'warning' },
    { value: 'UNREADABLE', label: 'Okunamadı', count: run.unreadable, tone: 'muted' },
    { value: 'SAME', label: 'Aynı', count: run.same, tone: 'success' }
  ]
}

/** The rows' query: the outcome (the default is every outcome but the same ones), the stock direction and the search. */
export function comparisonRowQuery(filters: ComparisonFilters, page?: number, pageSize = 25): Record<string, string> {
  return {
    ...(page ? { page: String(page), pageSize: String(pageSize) } : {}),
    outcomes: filters.outcome === 'differences' ? '' : filters.outcome,
    direction: filters.outcome === 'DIFFERENT' || filters.outcome === 'differences' ? filters.direction : '',
    search: filters.search.trim()
  }
}

export function queryString(query: Record<string, string>): string {
  const params = new URLSearchParams(Object.entries(query).filter(([, value]) => value !== ''))
  return params.size ? `?${params}` : ''
}

/** "+2", "−7", "0"; "—" when there is no difference to show. */
export function differenceText(value: number | null | undefined): string {
  if (value == null) return '—'
  if (value === 0) return '0'
  return value > 0 ? `+${count(value)}` : `−${count(Math.abs(value))}`
}

export function valueText(value: string | null | undefined): string {
  if (value == null || value === '') return '—'
  const number = Number(value)
  return Number.isFinite(number) && /^-?\d+(\.\d+)?$/.test(value) ? count(number) : value
}

export function directionTone(direction: string | null | undefined): 'danger' | 'warning' | 'muted' {
  if (direction === 'MARKETPLACE_HIGHER') return 'danger'
  if (direction === 'MARKETPLACE_LOWER') return 'warning'
  return 'muted'
}

/** "3 / 31 sayfa · 290 ilan" while reading; the totals line once done. */
export function progressText(run: Pick<ComparisonRun, 'status' | 'pagesRead' | 'listingsRead' | 'totalListings'>): string {
  if (run.status === 'PENDING') return 'Sırada bekliyor'
  const listings = run.totalListings ? `${count(run.listingsRead)} / ${count(run.totalListings)} kayıt` : `${count(run.listingsRead)} ilan`
  return `${count(run.pagesRead)} sayfa · ${listings}`
}

export function isOpen(run: Pick<ComparisonRun, 'status'>): boolean {
  return run.status === 'PENDING' || run.status === 'RUNNING'
}

export function runTime(value: string | null | undefined): string {
  if (!value) return '—'
  return new Date(value).toLocaleString('tr-TR', { timeZone: 'Europe/Istanbul', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
}

/** The models (cards) of the chosen rows, for "Stoğu Pazaryerlerine Yeniden Gönder" (only stock differences carry one). */
export function resendProductIds(rows: ReadonlyArray<Pick<ComparisonRow, 'productId' | 'field' | 'outcome'>>): string[] {
  return [...new Set(rows.filter(row => row.outcome === 'DIFFERENT' && row.field === 'STOCK' && row.productId).map(row => row.productId!))]
}

/** The connections the start window may pick: active, with an available field, none running. */
export function startableConnections(options: ReadonlyArray<ComparisonOption>): ComparisonOption[] {
  return options.filter(option => !option.running && option.fields.some(field => field.available))
}

/** A row's outcome in the table, short: the direction for a stock difference, the group for the rest. */
export function outcomeShortLabel(outcome: string, direction: string | null | undefined): string {
  if (outcome === 'SKIPPED') return 'Gönderim Atlıyor'
  if (outcome === 'DIFFERENT') return direction === 'MARKETPLACE_HIGHER' ? 'Pazaryeri Fazla' : direction === 'MARKETPLACE_LOWER' ? 'Pazaryeri Az' : 'Farklı'
  return ({ SAME: 'Aynı', UNREADABLE: 'Okunamadı', UNMATCHED: 'Panelde Eşleşme Yok', MISSING: 'Pazaryerinde Yok' } as Record<string, string>)[outcome] ?? outcome
}

/** A count, or "—" when it was not computed. */
export function countText(value: number | null | undefined): string {
  return value == null ? '—' : count(value)
}