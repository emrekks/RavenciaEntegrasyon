import type { PublicationProductGap } from '../../product-editor/publication-product-gaps'
import type { PublicationAttributeIssue } from '../../publication-attribute-readiness'

// The gaps of the bulk publish window by CAUSE: one row per decision, however many products and colours wait for it.
// "Eksikleri Gider" makes its steps of them (gap-steps.ts): a store's categories, its values field by field, what the products lack.

// A product model the gap holds back, with the selected records (colour cards) of it that have the gap.
export type GapModel = { key: string; code: string; productIds: string[] }

// The panel category has no mapping on the store, or one that no longer counts (stale). With `current` it is no gap but a mapped
// category the user may change (owner, 18 Dec: a wrong choice must be correctable here): the same decision, saved the same way.
export type CategoryGap = {
  kind: 'category'; key: string; connectionId: string; categoryId: string; categoryName: string
  stale: boolean; savedCategoryId?: string; current?: MappedCategory; models: GapModel[]
}
// The store's category a panel category is mapped to now: its id, its name and its path, so a look-alike (Bebek Giyim / Kız Bebek /
// Gömlek & Bluz for a women's blouse) shows where it is.
export type MappedCategory = { externalId: string; name: string; path?: string }
// A panel value (XL) without a value of the store, in one of its categories or in several that can take the same one (value-rows.ts).
// The value is read from and saved to the first of `scopes`; `keys` are the row's keys category by category, so a choice stays with
// it when a category joins or leaves; `offered`, the values all of them take, when their lists differ.
export type ValueGap = {
  kind: 'value'; key: string; keys: string[]; connectionId: string; scopes: string[]; categoryNames: string[]; categoryIds: string[]
  // `name`: the gap's name, as the publish card's chip has it; `fieldName`: the store's field.
  name: string; externalAttributeId: string; fieldName: string; localValueId: string; valueLabel: string; stale: boolean; offered?: ReadonlySet<string>; models: GapModel[]
}
// A required field of the store's category no panel attribute is mapped to: the category fields window maps it. `absent`: it is mapped,
// to an attribute the panel category does not have. `value`: the field is mapped, this panel value of it is what the store does not take.
// `unnamed`: the send does not say which field it is about, so the window opens on none and claims nothing of it.
export type FieldMappingGap = {
  kind: 'field'; key: string; connectionId: string; categoryId: string; categoryName: string
  externalAttributeId?: string; fieldName: string; stale: boolean; absent?: boolean; value?: string; unnamed?: boolean; detail: string; models: GapModel[]
  // The products' gaps in that category, as the window marks them.
  issues: PublicationAttributeIssue[]
}
// A product field the selected models leave empty (Materyal, Açıklama): one row however many models, stores and categories. The missing
// field window fills it with one value for every model (the union of their `productIds`) or with a value per model.
export type ProductFieldGap = {
  kind: 'product'; key: string; field: string; label: string; attributeId?: string
  problem: PublicationProductGap['problem'] | 'custom'
  models: FieldGapModel[]
  // The stores it holds back (Shopify asks fewer fields than the others).
  connectionIds: string[]
  // The send's own sentence, when only it refuses the field (a barcode another product holds): nobody asks for it, it is refused.
  sent?: string
  // The field of the product's form that fills it (as the chip of a publish card opens it).
  opens: string
  // Who needs it: the panel's own check, and the stores whose mapped field asks for it (`fieldName`: what the store calls it).
  panel: boolean
  asking: Array<{ connectionId: string; fieldName: string }>
}
// `here`: the missing field window can write it on this model; another is filled in the product's own form. `categoryId`: the panel
// category its attribute is read from. An attribute's values and type are its own, the same in every category that has it
// (CatalogTaxonomyService.GetRequirementsAsync), and one request writes models of several categories (ProductBulkAttributeService),
// so the models of one row are filled together whatever their categories are.
// `problem`: this model's own (one leaves the field empty, another holds a value the store refuses).
export type FieldGapModel = GapModel & { detail: string; problem: ProductFieldGap['problem']; here: boolean; categoryId: string }
// A model with variants that have no picture of their own.
export type VariantImageGap = {
  kind: 'images'; key: string; model: GapModel; variantCount: number; missingCount: number; connectionIds: string[]
  // The record its link opens has no picture at all, not only variants without one.
  noPicture?: boolean
}
// The store itself (a Shopify permission), not a product, is in the way. With `models` it holds back only those: a brand the store has
// no counterpart for (`brandId`: mapped in a window over this one), or another refusal of the send with no step of its own.
export type ConnectionGap = { kind: 'connection'; key: string; connectionId: string; title: string; detail: string; brandId?: string; models?: GapModel[] }
// What could not be read; nothing is known about the gaps behind it until it is. No store: the panel's own data.
// `storeIds`: the stores whose check it stopped.
export type FailedCheck = { kind: 'check'; key: string; connectionId: string | null; storeIds: string[]; detail: string; productIds: string[]; categories: Array<{ id: string; name: string }> }
// A category mapped a moment ago whose fields the store is still being asked for: not a gap, its values may follow.
export type WaitingCategory = { key: string; connectionId: string; categoryId: string; categoryName: string }

// A mapped cell carries the change decision when the check named the mapped category.
export type CategoryCell = { state: 'gap'; gap: CategoryGap } | { state: 'mapped'; gap?: CategoryGap } | { state: 'live' | 'unknown' }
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

// What the tab tells the window: the number of steps left, the choices not saved yet, and whether a save is running.
export type GapSummary = { total: number; unsaved: number; saving: boolean }
