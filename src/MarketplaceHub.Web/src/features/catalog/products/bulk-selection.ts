// Ürünler › what the selection bar's actions (bulk-actions.ts) read of the selection, built from what ProductsPage holds.
import type { BulkStatusPlan } from '../bulk-status-run'
import { isProductUpdateConnection } from '../platform-update-targets'
import type { MarketplaceConnection, Product } from '../shared'
import type { BulkContext, BulkHandlers } from './bulk-actions'
import { bulkPlatformUpdateMenuState } from './bulk-platform-update'

type SelectionFacts = {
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
