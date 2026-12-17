import type { PublicationProductGap } from '../../product-editor/publication-product-gaps'
import type { PublicationAttributeIssue } from '../../publication-attribute-readiness'

// The gaps of the bulk publish window by CAUSE: one row per decision, however many products and colours wait for it.
// "Eksikleri Gider" lists them; the counts everywhere (the tab, the store chips) count these rows, never products.

// A product model the gap holds back, with the selected records (colour cards) of it that have the gap.
export type GapModel = { key: string; code: string; productIds: string[] }

// The panel category has no mapping on the store, or one that no longer counts (stale).
export type CategoryGap = {
  kind: 'category'; key: string; connectionId: string; categoryId: string; categoryName: string
  stale: boolean; savedCategoryId?: string; models: GapModel[]
}
// A panel value (XL) without a value of the store in one of its categories.
export type ValueGap = {
  kind: 'value'; key: string; connectionId: string; categoryScope: string; categoryName: string; categoryIds: string[]
  externalAttributeId: string; fieldName: string; localValueId: string; valueLabel: string; stale: boolean; models: GapModel[]
}
// A required field of the store's category no panel attribute is mapped to: the category fields window maps it.
export type FieldMappingGap = {
  kind: 'field'; key: string; connectionId: string; categoryId: string; categoryName: string
  externalAttributeId?: string; fieldName: string; stale: boolean; detail: string; models: GapModel[]
  // The products' gaps in that category, as the window marks them.
  issues: PublicationAttributeIssue[]
}
// A product field the selected models leave empty (Materyal, Açıklama). It is filled with one value for every model
// (the union of their `productIds`) or with a value per model: both write by these lists.
export type ProductFieldGap = {
  kind: 'product'; key: string; field: string; label: string; attributeId?: string
  problem: PublicationProductGap['problem'] | 'custom'
  models: Array<GapModel & { detail: string }>
  // The stores it holds back (Shopify asks fewer fields than the others).
  connectionIds: string[]
}
// A model with variants that have no picture of their own.
export type VariantImageGap = {
  kind: 'images'; key: string; model: GapModel; variantCount: number; missingCount: number; connectionIds: string[]
}
// The store itself (a Shopify permission), not a product, is in the way.
export type ConnectionGap = { kind: 'connection'; key: string; connectionId: string; title: string; detail: string }
// What could not be read; nothing is known about the gaps behind it until it is. No store: the panel's own data.
export type FailedCheck = { kind: 'check'; key: string; connectionId: string | null; detail: string; productIds: string[]; categories: Array<{ id: string; name: string }> }
// A category mapped a moment ago whose fields the store is still being asked for: not a gap, its values may follow.
export type WaitingCategory = { key: string; connectionId: string; categoryId: string; categoryName: string }

export type CategoryCell = { state: 'gap'; gap: CategoryGap } | { state: 'mapped' | 'live' | 'unknown' }
export type CategoryRow = { categoryId: string; name: string; models: number; cells: Map<string, CategoryCell> }

export type PublishGaps = {
  categories: CategoryRow[]
  values: ValueGap[]
  fields: FieldMappingGap[]
  products: ProductFieldGap[]
  images: VariantImageGap[]
  connections: ConnectionGap[]
  checks: FailedCheck[]
  waiting: WaitingCategory[]
  total: number
  // A store's own decisions; what it lacks on the products is counted once, under "Ürün Bilgisi".
  byStore: Map<string, number>
  productTotal: number
}

// What the tab tells the window: the number of decisions, the choices not saved yet, and whether a save is running.
export type GapSummary = { total: number; unsaved: number; saving: boolean }
