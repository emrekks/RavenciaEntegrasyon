// İşlem Takibi › Pazaryeri Karşılaştırması: text, filters and query strings for the view (MarketplaceComparison). The
// owner starts a comparison by hand; nothing here sends or changes anything.
import type { ApiAnswer } from '../../shared/api/api-answer'

export type ComparisonOption = ApiAnswer<'getMarketplaceComparisonsOptions'>[number]
export type ComparisonRun = ApiAnswer<'getMarketplaceComparisons'>[number]
export type ComparisonRowPage = ApiAnswer<'getMarketplaceComparisonsByRunIdRows'>
export type ComparisonRow = ComparisonRowPage['items'][number]
export type ComparisonStarted = ApiAnswer<'postMarketplaceComparisons'>
export type ComparisonGroups = ApiAnswer<'getMarketplaceComparisonsByRunIdGroups'>
export type ComparisonModelGroup = ComparisonGroups['models'][number]
export type ComparisonColourGroup = ComparisonModelGroup['colours'][number]
export type ComparisonCounts = ComparisonModelGroup['counts']

export type ComparisonOutcomeFilter = 'differences' | 'DIFFERENT' | 'SKIPPED' | 'SAME' | 'UNREADABLE' | 'UNMATCHED' | 'MISSING' | 'PASSIVE_OFFER' | 'SECOND_LISTING'

export type ComparisonFilters = { outcome: ComparisonOutcomeFilter; direction: '' | 'MARKETPLACE_HIGHER' | 'MARKETPLACE_LOWER' | 'MARKETPLACE_ON_SALE'; search: string }

export const emptyComparisonFilters: ComparisonFilters = { outcome: 'differences', direction: '', search: '' }

const count = (value: number) => value.toLocaleString('tr-TR')

/** The result chips: each outcome with its count, the same ones last. */
/** missing is null when the run did not read every page: what the marketplace lacks is then not known. */
export function outcomeChips(run: Pick<ComparisonRun, 'same' | 'different' | 'skipped' | 'unmatched' | 'missing' | 'unreadable' | 'passiveOffer' | 'secondListing'>): Array<{ value: ComparisonOutcomeFilter; label: string; count: number | null; tone: 'danger' | 'warning' | 'muted' | 'success' }> {
  return [
    { value: 'DIFFERENT', label: 'Farklı', count: run.different, tone: 'danger' },
    { value: 'SKIPPED', label: 'Farklı, Gönderim Atlıyor', count: run.skipped, tone: 'muted' },
    { value: 'UNMATCHED', label: 'Pazaryerinde Var, Panelde Eşleşme Yok', count: run.unmatched, tone: 'warning' },
    { value: 'MISSING', label: 'Panelde Var, Pazaryerinde Yok', count: run.missing ?? null, tone: 'warning' },
    { value: 'PASSIVE_OFFER', label: 'Pasif Teklif', count: run.passiveOffer, tone: 'muted' },
    { value: 'SECOND_LISTING', label: 'İkinci İlan', count: run.secondListing, tone: 'muted' },
    { value: 'UNREADABLE', label: 'Okunamadı', count: run.unreadable, tone: 'muted' },
    { value: 'SAME', label: 'Aynı', count: run.same, tone: 'success' }
  ]
}

/** The rows' query: the outcome (the default is every outcome but the same ones), the stock direction and the search. */
export function comparisonRowQuery(filters: ComparisonFilters, page?: number, pageSize = 25): Record<string, string> {
  return {
    ...(page ? { page: String(page), pageSize: String(pageSize) } : {}),
    outcomes: filters.outcome === 'differences' ? '' : filters.outcome,
    direction: filters.outcome === 'DIFFERENT' || filters.outcome === 'differences' || filters.outcome === 'UNMATCHED' ? filters.direction : '',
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
  // The marketplace's own total counts its items (Trendyol: contents, each with several variants), not the listings read:
  // it is not shown beside them.
  return `${count(run.pagesRead)} sayfa · ${count(run.listingsRead)} ilan`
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
  if (outcome === 'UNMATCHED' && direction === 'MARKETPLACE_ON_SALE') return 'Pazaryerinde Satışta, Panelde Yok'
  if (outcome === 'DIFFERENT') return direction === 'MARKETPLACE_HIGHER' ? 'Pazaryeri Fazla' : direction === 'MARKETPLACE_LOWER' ? 'Pazaryeri Az' : 'Farklı'
  return ({ SAME: 'Aynı', UNREADABLE: 'Okunamadı', UNMATCHED: 'Panelde Eşleşme Yok', MISSING: 'Pazaryerinde Yok', PASSIVE_OFFER: 'Pasif Teklif', SECOND_LISTING: 'İkinci İlan' } as Record<string, string>)[outcome] ?? outcome
}

/** A count, or "—" when it was not computed. */
export function countText(value: number | null | undefined): string {
  return value == null ? '—' : count(value)
}

export function quantityText(value: number | null | undefined): string {
  return value == null ? '—' : count(value)
}

/** The colour of a row: the marketplace selling more (or selling what the panel lacks) is the dangerous one. */
export function rowTone(row: Pick<ComparisonRow, 'outcome' | 'direction'>): 'danger' | 'warning' | 'muted' | 'success' {
  if (row.direction === 'MARKETPLACE_ON_SALE') return 'danger'
  if (row.outcome === 'DIFFERENT') return directionTone(row.direction)
  if (row.outcome === 'MISSING') return 'warning'
  if (row.outcome === 'SAME') return 'success'
  return 'muted'
}

/** A group's counts, the ones present only, the difference kinds first. */
export function countParts(counts: ComparisonCounts): Array<{ label: string; count: number; tone: 'danger' | 'warning' | 'muted' | 'success' }> {
  const parts: Array<{ label: string; count: number; tone: 'danger' | 'warning' | 'muted' | 'success' }> = [
    { label: 'Satışta, Panelde Yok', count: counts.onSale, tone: 'danger' },
    { label: 'Farklı', count: counts.different, tone: 'danger' },
    { label: 'Gönderim Atlıyor', count: counts.skipped, tone: 'muted' },
    { label: 'Pazaryerinde Yok', count: counts.missing, tone: 'warning' },
    { label: 'Eşleşmeyen', count: counts.unmatched - counts.onSale, tone: 'muted' },
    { label: 'Pasif Teklif', count: counts.passiveOffer, tone: 'muted' },
    { label: 'İkinci İlan', count: counts.secondListing, tone: 'muted' },
    { label: 'Okunamadı', count: counts.unreadable, tone: 'muted' },
    { label: 'Aynı', count: counts.same, tone: 'success' }
  ]
  return parts.filter(part => part.count > 0)
}

/** The sections in the order they are read: unmatched listings that sell first, then the models, then the other unmatched. */
export function orderedSections(groups: Pick<ComparisonGroups, 'models' | 'unmatched'>): Array<{ group: ComparisonModelGroup; unmatched: boolean }> {
  return [
    ...groups.unmatched.filter(group => group.hasDifference).map(group => ({ group, unmatched: true })),
    ...groups.models.map(group => ({ group, unmatched: false })),
    ...groups.unmatched.filter(group => !group.hasDifference).map(group => ({ group, unmatched: true }))
  ]
}