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

export type ComparisonOutcomeFilter = 'differences' | 'DIFFERENT' | 'SKIPPED' | 'SAME' | 'UNREADABLE' | 'UNMATCHED' | 'MISSING' | 'PASSIVE_OFFER' | 'SECOND_LISTING' | 'NOT_APPROVED'

export type ComparisonCell = NonNullable<ComparisonRow['cells']>[number]

/** field: only the rows where that field differs ('' every row). */
export type ComparisonFilters = { outcome: ComparisonOutcomeFilter; direction: '' | 'MARKETPLACE_HIGHER' | 'MARKETPLACE_LOWER' | 'MARKETPLACE_ON_SALE'; search: string; field: string }

export const emptyComparisonFilters: ComparisonFilters = { outcome: 'differences', direction: '', search: '', field: '' }

/** The fields' names (MarketplaceComparisonFields.Label), in the start window's order. */
export const comparisonFieldLabels: Record<string, string> = {
  STOCK: 'Stok', SALE_PRICE: 'Satış Fiyatı', LIST_PRICE: 'Liste Fiyatı', BARCODE: 'Barkod', STOCK_CODE: 'Stok Kodu', SALE_STATE: 'Satış Durumu', TITLE: 'Ürün Adı',
  VAT: 'KDV', BRAND: 'Marka', CATEGORY: 'Kategori', VARIANT_VALUES: 'Varyant Değerleri', IMAGE_COUNT: 'Görsel Sayısı', DESI: 'Desi', DESCRIPTION: 'Açıklama'
}

/** "Stok, Satış Fiyatı" for a run's fields. */
export function fieldsText(fields: ReadonlyArray<string>): string {
  return fields.map(field => comparisonFieldLabels[field] ?? field).join(', ')
}

/** The start window's field list for the chosen marketplaces: a field is offered when one of them can compare it; the ones
 *  that cannot are named with their reason. With none chosen, every field the options know is offered. */
export function startFields(options: ReadonlyArray<ComparisonOption>, chosen: ReadonlyArray<string>): Array<{ field: string; label: string; enabled: boolean; unavailable: Array<{ name: string; reason: string }> }> {
  const picked = options.filter(option => chosen.includes(option.connectionId))
  const all = options[0]?.fields ?? []
  return all.map(({ field, label }) => {
    const unavailable = picked.flatMap(option => {
      const entry = option.fields.find(item => item.field === field)
      return entry && !entry.available ? [{ name: option.connectionName, reason: entry.unavailableText ?? '' }] : []
    })
    const enabled = picked.length === 0 ? options.some(option => option.fields.some(item => item.field === field && item.available)) : unavailable.length < picked.length
    return { field, label, enabled, unavailable }
  })
}

/** The fields of a row that differ, with both values (the stock stays in its own columns when it was compared). */
export function differingCells(row: Pick<ComparisonRow, 'cells'>, withoutStock: boolean): ComparisonCell[] {
  return (row.cells ?? []).filter(cell => cell.outcome === 'DIFFERENT' && !(withoutStock && cell.field === 'STOCK'))
}

// The fields whose values are numbers; a barcode, a stock code or a name made of digits is text.
const numberFields: ReadonlySet<string> = new Set(['STOCK', 'SALE_PRICE', 'LIST_PRICE', 'VAT', 'IMAGE_COUNT', 'DESI'])

/** A number field's "120.00" → "120,00"; a text field as it is written ("0077"); "—" when unknown. */
export function cellText(field: string, value: string | null | undefined): string {
  if (value == null || value === '') return '—'
  return numberFields.has(field) && /^-?\d+(\.\d+)?$/.test(value) ? Number(value).toLocaleString('tr-TR', { minimumFractionDigits: value.includes('.') ? 2 : 0, maximumFractionDigits: 2 }) : value
}

const count = (value: number) => value.toLocaleString('tr-TR')

/** The result chips: each outcome with its count, the same ones last. */
/** missing is null when the run did not read every page: what the marketplace lacks is then not known. A read that kept no
 * "same" rows (sameRowsDropped) counts them on the Aynı chip, which lists nothing and stays off. */
export function outcomeChips(run: Pick<ComparisonRun,
'same' | 'different' | 'skipped' | 'unmatched' | 'missing' | 'unreadable' | 'passiveOffer' | 'secondListing' | 'notApproved'> & {
  sameRowsDropped?: boolean
}): Array<{
  value: ComparisonOutcomeFilter;
  label: string;
  title: string;
  count: number | null;
  tone: 'danger' | 'warning' | 'muted' | 'success';
  disabled: boolean
}> {
  const chips: Array<{ value: ComparisonOutcomeFilter; label: string; title: string; count: number | null; tone: 'danger' | 'warning' | 'muted' | 'success' }> = [
    { value: 'DIFFERENT', label: 'Farklı', title: 'Farklı', count: run.different, tone: 'danger' },
    { value: 'SKIPPED', label: 'Gönderim Atlıyor', title: 'Farklı, Gönderim Atlıyor', count: run.skipped, tone: 'muted' },
    { value: 'UNMATCHED', label: 'Eşleşmeyen', title: 'Pazaryerinde Var, Panelde Eşleşme Yok', count: run.unmatched, tone: 'warning' },
    { value: 'MISSING', label: 'Pazaryerinde Yok', title: 'Panelde Var, Pazaryerinde Yok', count: run.missing ?? null, tone: 'warning' },
    { value: 'PASSIVE_OFFER', label: 'Pasif Teklif', title: 'Pasif Teklif', count: run.passiveOffer, tone: 'muted' },
    { value: 'SECOND_LISTING', label: 'İkinci İlan', title: 'İkinci İlan', count: run.secondListing, tone: 'muted' },
    // A linked variant whose only listing awaits approval or was rejected: named by that state, never missing (scan O-4).
    { value: 'NOT_APPROVED', label: 'Onaylanmamış', title: 'Pazaryerinde Onaylanmamış', count: run.notApproved, tone: 'warning' },
    { value: 'UNREADABLE', label: 'Okunamadı', title: 'Okunamadı', count: run.unreadable, tone: 'muted' },
    { value: 'SAME', label: 'Aynı', title: run.sameRowsDropped ? 'Aynı: yalnız sayısı saklanır' : 'Aynı', count: run.same, tone: 'success' }
  ]
  return chips.map(chip => ({ ...chip, disabled: chip.value === 'SAME' && run.sameRowsDropped === true }))
}

/** The rows' query: the outcome (the default is every outcome but the same ones), the stock direction and the search. */
export function comparisonRowQuery(filters: ComparisonFilters, page?: number, pageSize = 25): Record<string, string> {
  return {
    ...(page ? { page: String(page), pageSize: String(pageSize) } : {}),
    outcomes: filters.outcome === 'differences' ? '' : filters.outcome,
    direction: filters.outcome === 'DIFFERENT' || filters.outcome === 'differences' || filters.outcome === 'UNMATCHED' ? filters.direction : '',
    search: filters.search.trim(),
    field: filters.field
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
  return `${count(run.pagesRead)} sayfa, ${count(run.listingsRead)} ilan`
}

export function isOpen(run: Pick<ComparisonRun, 'status'>): boolean {
  return run.status === 'PENDING' || run.status === 'RUNNING'
}

export function runTime(value: string | null | undefined): string {
  if (!value) return '—'
  return new Date(value).toLocaleString('tr-TR', { timeZone: 'Europe/Istanbul', day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
}

/** The models (cards) of the chosen rows, for "Stok ve Fiyatı Yeniden Gönder": rows whose stock differs (a run
 *  before the other fields names no differing fields; its stock rows are stock differences). */
export function resendProductIds(rows: ReadonlyArray<Pick<ComparisonRow, 'productId' | 'field' | 'outcome' | 'differingFields'>>): string[] {
  const stockDiffers = (row: Pick<ComparisonRow, 'field' | 'differingFields'>) => row.differingFields ? row.differingFields.includes('STOCK') : row.field === 'STOCK'
  return [...new Set(rows.filter(row => row.outcome === 'DIFFERENT' && stockDiffers(row) && row.productId).map(row => row.productId!))]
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
  return (
    { SAME: 'Aynı', UNREADABLE: 'Okunamadı', UNMATCHED: 'Panelde Eşleşme Yok', MISSING: 'Pazaryerinde Yok', PASSIVE_OFFER: 'Pasif Teklif', SECOND_LISTING: 'İkinci İlan', NOT_APPROVED: 'Onaylanmamış' } as Record<string,
    string>
  )[
    outcome
  ] ?? outcome
}

const priceFields = new Set(['SALE_PRICE', 'LIST_PRICE'])

/** The badge of a row: a row that differs only in its prices reads "Fiyat Farkı" instead of "Farklı" (presentation only:
 *  the filters, the counts and the Excel text keep the outcome's own words). */
export function rowResultLabel(row: Pick<ComparisonRow, 'outcome' | 'direction' | 'cells'>): string {
  if (row.outcome === 'DIFFERENT' && !row.direction) {
    const differing = (row.cells ?? []).filter(cell => cell.outcome === 'DIFFERENT')
    if (differing.length > 0 && differing.every(cell => priceFields.has(cell.field))) return 'Fiyat Farkı'
  }
  return outcomeShortLabel(row.outcome, row.direction)
}

/** The product name that belongs to the model header: the one name its colours share (null when they differ or none). */
export function sharedProductTitle(colours: ReadonlyArray<Pick<ComparisonColourGroup, 'title'>>): string | null {
  const first = colours[0]?.title
  return first && colours.every(colour => colour.title === first) ? first : null
}

/** The stock code under a size only when it says something the Barkod column does not. */
export function secondaryVariantCode(row: Pick<ComparisonRow, 'sku' | 'externalCode' | 'barcode'>): string | null {
  const code = row.sku ?? row.externalCode ?? null
  return code && code !== row.barcode ? code : null
}

/** A header row's net stock difference (marketplace minus panel) for its Fark column; null when the panel side is unknown. */
export function netDifference(panelTotal: number | null | undefined, marketplaceTotal: number | null | undefined): number | null {
  return panelTotal == null || marketplaceTotal == null ? null : marketplaceTotal - panelTotal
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
    { label: 'Onaylanmamış', count: counts.notApproved, tone: 'warning' },
    { label: 'Okunamadı', count: counts.unreadable, tone: 'muted' },
    { label: 'Aynı', count: counts.same, tone: 'success' }
  ]
  return parts.filter(part => part.count > 0)
}

/** The list's cards: one per marketplace connection, its newest run, the older ones as its history (newest first). */
export function latestPerConnection(runs: ReadonlyArray<ComparisonRun>): Array<{ run: ComparisonRun; history: ComparisonRun[] }> {
  const byConnection = new Map<string, ComparisonRun[]>()
  for (const run of [...runs].sort((left, right) => right.createdAt.localeCompare(left.createdAt))) {
    const list = byConnection.get(run.connectionId) ?? []
    list.push(run)
    byConnection.set(run.connectionId, list)
  }
  return [...byConnection.values()].map(([run, ...history]) => ({ run, history }))
}

export type FigureSlot = { key: string; label: string; value: number | null; delta: number | null; tone: 'danger' | 'success' | 'muted' | 'plain'; deltaTone: 'success' | 'danger' | null }

type Figures = Pick<ComparisonRun, 'same' | 'different' | 'skipped' | 'unmatched' | 'missing' | 'unreadable' | 'notApproved' | 'passiveOffer' | 'secondListing'>

// The card's fixed slots, the same on every card: the difference kinds and the matches, then the side groups. A
// "better" change is fewer of every kind but Aynı.
const slots: Array<{ key: keyof Figures; label: string; moreIsBetter?: boolean; tone?: 'danger' | 'success' }> = [
  { key: 'different', label: 'Farklı', tone: 'danger' }, { key: 'same', label: 'Aynı', moreIsBetter: true, tone: 'success' }, { key: 'skipped', label: 'Gönderim Atlıyor' },
  { key: 'unmatched', label: 'Eşleşmeyen' }, { key: 'missing', label: 'Pazaryerinde Yok' }, { key: 'unreadable', label: 'Okunamadı' },
  { key: 'notApproved', label: 'Onaylanmamış' }, { key: 'passiveOffer', label: 'Pasif Teklif' }, { key: 'secondListing', label: 'İkinci İlan' }
]

/** The card's figures with the change against the previous comparable run (only for a completed run that has one). */
export function figureSlots(run: Figures & Pick<ComparisonRun, 'status' | 'previous'>): FigureSlot[] {
  const previous = run.status === 'COMPLETED' ? run.previous : null
  return slots.map(slot => {
    const value = run[slot.key] ?? null
    const before = previous ? previous[slot.key] ?? null : null
    const delta = value != null && before != null && value !== before ? value - before : null
    const better = delta == null ? null : (delta > 0) === Boolean(slot.moreIsBetter)
    return { key: slot.key, label: slot.label, value, delta, tone: !value ? 'muted' : slot.tone ?? 'plain', deltaTone: better == null ? null : better ? 'success' : 'danger' }
  })
}

/** "▲46" / "▼46"; empty without a change. */
export function deltaText(delta: number | null): string {
  if (delta == null || delta === 0) return ''
  return `${delta > 0 ? '▲' : '▼'}${count(Math.abs(delta))}`
}

/** The thin bar under a card's header: the shares of the compared listings that are the same, different, or neither. */
export function shareBar(run: Figures): { same: number; different: number; other: number } {
  const different = run.different + run.skipped
  const other = run.unreadable + run.unmatched + (run.missing ?? 0) + run.notApproved + run.passiveOffer
  const total = run.same + different + other
  if (total === 0) return { same: 0, different: 0, other: 0 }
  return { same: (100 * run.same) / total, different: (100 * different) / total, other: (100 * other) / total }
}

/** The muted line under the list: what the history keeps. */
export function retentionText(run: Pick<ComparisonRun, 'retentionRunsKept' | 'retentionRowsKept'> | undefined): string {
  if (!run?.retentionRunsKept) return ''
  return `Her pazaryeri için son ${run.retentionRunsKept} sonuç saklanır, ayrıntılar son ${run.retentionRowsKept} sonuçta tutulur.`
}

/** An older history entry whose detail rows the retention removed (MarketplaceComparisonRetention). */
export const rowsPurgedText = 'Ayrıntı satırları saklama süresi nedeniyle silindi; özet duruyor.'

/** An hourly check's read (PRF-011): its "same" rows are not kept (every other result is), so no stock totals. */
export const sameRowsDroppedText = 'Aynı çıkan satırlar saklanmaz; yalnız sayısı tutulur. Model ve renk stok toplamları bu yüzden gösterilmez.'

/** A colour's key in the opened set: the colour keys repeat across models, so the model key leads. */
export function colourOpenKey(groupKey: string, colourKey: string): string {
  return `${groupKey}\u0000${colourKey}`
}

/** A model with a single colour shows its sizes straight under the model: no extra level to open. */
export function colourIsLevel(group: Pick<ComparisonModelGroup, 'colours'>): boolean {
  return group.colours.length > 1
}

/** Whether every listed model and every colour level inside them is open (the "Tümünü Aç / Tümünü Kapat" control). */
export function everythingOpen(sections: ReadonlyArray<{ group: Pick<ComparisonModelGroup, 'key' | 'colours'> }>, opened: ReadonlySet<string>): boolean {
  return sections.length > 0 && sections.every(({ group }) => opened.has(group.key) && (!colourIsLevel(group) || group.colours.every(colour => opened.has(colourOpenKey(group.key, colour.key)))))
}

/** The sections in the order they are read: unmatched listings that sell first, then the models, then the other unmatched. */
export function orderedSections(groups: Pick<ComparisonGroups, 'models' | 'unmatched'>): Array<{ group: ComparisonModelGroup; unmatched: boolean }> {
  return [
    ...groups.unmatched.filter(group => group.hasDifference).map(group => ({ group, unmatched: true })),
    ...groups.models.map(group => ({ group, unmatched: false })),
    ...groups.unmatched.filter(group => !group.hasDifference).map(group => ({ group, unmatched: true }))
  ]
}
export const scopeText = (run: Pick<ComparisonRun, 'scope' | 'scopeModelCount'>) => run.scope === 'MODELS' ? `${run.scopeModelCount.toLocaleString('tr-TR')} Model` : 'Tüm Ürünler'
