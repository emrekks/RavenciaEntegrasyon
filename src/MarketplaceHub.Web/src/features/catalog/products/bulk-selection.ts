// Ürünler › what the bulk actions (bulk-actions.ts) read of what they reach, built from what ProductsPage holds: the
// selection bar's picked cards, or every product of the list's filter (the list head's Toplu İşlemler).
import type { BulkStatusPlan } from '../bulk-status-run'
import { isProductUpdateConnection } from '../platform-update-targets'
import type { MarketplaceConnection, Product } from '../shared'
import type { BulkContext, BulkHandlers, BulkScope } from './bulk-actions'
import { bulkPlatformUpdateMenuState } from './bulk-platform-update'

type SelectionFacts = {
  scope?: BulkScope
  ids: readonly string[]
  cardCount: number
  elevatedDenied: boolean
  deleteDenied: boolean
  // The selected records the list holds, and every connection: "Güncelle" stays off, saying why, while none of the
  // selected products is on a store that takes an update (bulkPlatformUpdateMenuState).
  records: readonly Product[]
  connections: readonly MarketplaceConnection[]
  activate: BulkStatusPlan
  archive: BulkStatusPlan
}

const counts = (plan: BulkStatusPlan) => ({ targets: plan.targetIds.length, already: plan.alreadyIds.length, drafts: plan.draftIds.length })

export function bulkSelectionContext(facts: SelectionFacts, open: BulkHandlers): BulkContext {
  return {
    scope: facts.scope ?? 'selection',
    ids: facts.ids,
    cardCount: facts.cardCount,
    elevatedDenied: facts.elevatedDenied,
    updateMenu: bulkPlatformUpdateMenuState(facts.records, facts.connections.filter(isProductUpdateConnection)),
    activate: counts(facts.activate),
    archive: counts(facts.archive),
    deleteDenied: facts.deleteDenied,
    tagCards: facts.records,
    open
  }
}
