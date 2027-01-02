// Ürünler › what the bulk actions (bulk-actions.ts) read of what they reach, built from what ProductsPage holds: the
// selection bar's picked cards, or every product of the list's filter (the list head's Toplu İşlemler).
import type { BulkStatusPlan } from '../bulk-status-run'
import { isProductUpdateConnection } from '../platform-update-targets'
import type { MarketplaceConnection, Product } from '../shared'
import type { BulkContext, BulkHandlers, BulkScope } from './bulk-actions'
import { bulkPlatformUpdateMenuState } from './bulk-platform-update'
import { groupByFamily } from './product-family-key'

type SelectionFacts = {
  scope?: BulkScope
  ids: readonly string[]
  cardCount: number
  elevatedDenied: boolean
  deleteDenied: boolean
  // The selected records the list holds.
  records: readonly Product[]
  updateMenu: BulkContext['updateMenu']
  activate: BulkStatusPlan
  archive: BulkStatusPlan
}

// What a bulk window works on, fixed when it opens: the bar's picked cards or every product of the filter. records: the cards
// the page holds of them (each window reads what it needs beyond).
export type BulkTarget = { scope: BulkScope; ids: string[]; cardCount: number; records: Product[] }
// The page's own filter, which the list head's panel shows and sets (one filter: a pick there filters the list too).
export type FilterBulkFilters = {
  status: string; setStatus: (value: string) => void
  stock: string; setStock: (value: string) => void
  tags: string; setTags: (value: string) => void
  platform: string; setPlatform: (value: string) => void
  search: string; setSearch: (value: string) => void
  // The extra platform names the list's Platform Durumu filter offers (ProductPlatformFilterPop).
  platforms: string[]
}
// What the list head's panel (FilterBulkPanel.tsx) takes from the page: the role, the connections, the page's windows opened on
// the filter's products, its toasts and its filter.
export type FilterBulkOptions = {
  elevatedDenied: boolean
  connections: readonly MarketplaceConnection[]
  open: (target: BulkTarget) => BulkHandlers
  notify: (title: string, message: string, kind: 'error' | 'info') => void
  filters: FilterBulkFilters
}

const counts = (plan: BulkStatusPlan) => ({ targets: plan.targetIds.length, already: plan.alreadyIds.length, drafts: plan.draftIds.length })

// "Güncelle" stays off, saying why, while none of the selected products is on a store that takes an update. Worked out once a selection, not at
// every render: a selection on no store is read to its last card.
export const bulkUpdateMenu = (records: readonly Product[], connections: readonly MarketplaceConnection[]) => bulkPlatformUpdateMenuState(records, connections.filter(isProductUpdateConnection))

export function bulkSelectionContext(facts: SelectionFacts, open: BulkHandlers): BulkContext {
  return {
    scope: facts.scope ?? 'selection',
    ids: facts.ids,
    cardCount: facts.cardCount,
    elevatedDenied: facts.elevatedDenied,
    updateMenu: facts.updateMenu,
    activate: counts(facts.activate),
    archive: counts(facts.archive),
    deleteDenied: facts.deleteDenied,
    tagCards: facts.records,
    open
  }
}

// Toplu Değer Ata: the records grouped by model (a record the list has not loaded is a model of its own; the API adds
// each model's other colour cards itself) and the variants they hold.
export function selectionModelGroups(ids: readonly string[], recordOf: (id: string) => Product | undefined): { groups: string[][]; variantCount: number } {
  const known = ids.map(recordOf).filter((product): product is Product => Boolean(product))
  const knownIds = new Set(known.map(product => product.id))
  const groups = [...groupByFamily(known).map(group => group.members.map(product => product.id)), ...ids.filter(id => !knownIds.has(id)).map(id => [id])]
  return { groups, variantCount: known.reduce((sum, product) => sum + product.variants.length, 0) }
}
