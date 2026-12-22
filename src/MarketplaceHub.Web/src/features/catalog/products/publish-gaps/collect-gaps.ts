import { attributeGapField, attributeIdOfField, type PublicationProductGap } from '../../product-editor/publication-product-gaps'
import { sortOptionValues } from '../../product-editor/option-value-order'
import type { PublicationAttributeIssue } from '../../publication-attribute-readiness'
import type { BulkConnectionReadiness, BulkProductReadiness } from '../bulk-publish-readiness'
import { isMissingProductField } from '../../missing-field/missing-fields'
import type {
  CategoryCell, CategoryGap, CategoryRow, ConnectionGap, FailedCheck, FieldMappingGap, GapModel, ProductFieldGap, PublishGaps, ValueGap, VariantImageGap, WaitingCategory
} from './gap-types'
import { mergeCategories } from './value-rows'
import { serverGapTitle, type PublicationGap } from '../../publication-server-readiness'

type Store = { id: string; platformCode: string; displayName: string }
type Readiness = ReadonlyMap<string, BulkConnectionReadiness>

// The same gap over many records is one decision: rows are kept by their key, the records of a model under the model.
type Rows<T> = { list: () => T[]; get: (key: string, make: () => T) => T }
function rows<T>(): Rows<T> {
  const byKey = new Map<string, T>()
  return { list: () => [...byKey.values()], get: (key, make) => { let row = byKey.get(key); if (!row) { row = make(); byKey.set(key, row) } return row } }
}

// Both by key: a selection of 1000 records is looked up, not searched.
function addModel<T extends GapModel>(found: Found, gap: { key: string; models: T[] }, entry: BulkProductReadiness, make: (model: GapModel) => T) {
  const key = `${gap.key}|${entry.model.key}`
  let model = found.models.get(key)
  if (!model) { const added = make({ key: entry.model.key, code: entry.model.code, productIds: [] }); gap.models.push(added); found.models.set(key, added); model = added }
  const member = `${gap.key}#${entry.productId}`
  if (!found.members.has(member)) { found.members.add(member); model.productIds.push(entry.productId) }
  return model as T
}
const plain = (model: GapModel) => model

export const categoryGapKey = (connectionId: string, categoryId: string) => `category:${connectionId}:${categoryId}`
export const valueGapKey = (connectionId: string, scope: string, attributeId: string, valueId: string) => `value:${connectionId}:${scope}:${attributeId}:${valueId}`

export const noGaps: PublishGaps = { categories: [], values: [], fields: [], products: [], images: [], connections: [], checks: [], waiting: [], total: 0, byStore: new Map(), productTotal: 0 }

// One pass over every store's checked records. What a store asks (a category, a value, a field) is its own row; what a product lacks is
// one row however many stores ask for it. Records already on a store are not asked anything there.
export function collectPublishGaps(readiness: Readiness, stores: readonly Store[]): PublishGaps {
  const found = {
    categories: rows<CategoryGap>(), values: rows<ValueGap>(), fields: rows<FieldMappingGap>(), products: rows<ProductFieldGap>(), images: rows<VariantImageGap>(),
    connections: rows<ConnectionGap>(), checks: rows<FailedCheck>(), waiting: rows<WaitingCategory>(),
    // Every checked record of a model with its variants, so "33 varyantın 20'sinde" counts the colours whose pictures are complete too.
    // A record is read with its whole family (GET /products/{id} answers every colour card's variants), so each record already counts
    // the model's variants: the model's numbers are one record's, not their sum (the largest, should one be read at another moment).
    variants: new Map<string, Map<string, { all: number; missing: number }>>(),
    // Whether each record's model holds no picture at all (the record's read says so; an older answer: the record itself has none,
    // "Ürün Görseli"). A model without one has nothing to assign from.
    bare: new Set<string>(),
    modelBare: new Map<string, boolean>(),
    // Where each category stands on each store, for the cells of a category row that are not gaps.
    standing: new Map<string, CategoryCell>(),
    // Each value row's list, as its category's check read it.
    lists: new Map<string, ValueList>(),
    models: new Map<string, GapModel>(),
    members: new Set<string>()
  }
  for (const store of stores) for (const entry of readiness.get(store.id)?.entries ?? []) collectEntry(found, store, entry)
  return withTotals({
    categories: categoryRows(found.standing, stores),
    values: sortValues(mergeCategories(found.values.list(), gap => found.lists.get(gap.key)), stores),
    fields: found.fields.list(),
    products: found.products.list(),
    images: found.images.list().map(row => {
      const records = [...found.variants.get(row.model.key)!.values()]
      const bare = row.model.productIds.every(id => found.modelBare.get(id) ?? found.bare.has(id))
      return { ...row, variantCount: Math.max(...records.map(record => record.all)), missingCount: Math.max(...records.map(record => record.missing)), ...(bare ? { noPicture: true } : {}) }
    }),
    connections: found.connections.list(),
    checks: found.checks.list(),
    waiting: found.waiting.list()
  })
}

type ValueList = NonNullable<BulkProductReadiness['valueLists']>[string]
type Found = {
  categories: Rows<CategoryGap>; values: Rows<ValueGap>; fields: Rows<FieldMappingGap>; products: Rows<ProductFieldGap>; images: Rows<VariantImageGap>
  connections: Rows<ConnectionGap>; checks: Rows<FailedCheck>; waiting: Rows<WaitingCategory>
  variants: Map<string, Map<string, { all: number; missing: number }>>
  bare: Set<string>
  modelBare: Map<string, boolean>
  standing: Map<string, CategoryCell>
  lists: Map<string, ValueList>
  models: Map<string, GapModel>
  members: Set<string>
}

function collectEntry(found: Found, store: Store, entry: BulkProductReadiness) {
  const categoryId = entry.categoryId ?? ''
  const category = { id: categoryId, name: entry.categoryName || 'Kategori' }
  const place = categoryGapKey(store.id, categoryId)
  if (entry.skipped) { if (!found.standing.has(place)) found.standing.set(place, { state: 'live' }); return }
  if (entry.unread) { failedCheck(found, 'check:products', null, entry.unread, entry); return }
  found.variants.set(entry.model.key, (found.variants.get(entry.model.key) ?? new Map()).set(entry.productId, { all: entry.variantCount ?? 0, missing: entry.variantsWithoutMedia ?? 0 }))
  if (entry.modelHasPicture !== undefined) found.modelBare.set(entry.productId, !entry.modelHasPicture)

  for (const { attribute: title, detail } of entry.connectionGaps ?? []) {
    const key = `connection:${store.id}:${title}`
    found.connections.get(key, () => ({ kind: 'connection', key, connectionId: store.id, title, detail }))
  }
  if (entry.categoryMapping) {
    const gap = found.categories.get(place, () => ({
      kind: 'category', key: place, connectionId: store.id, categoryId, categoryName: category.name, stale: entry.categoryMapping === 'stale', savedCategoryId: entry.savedCategoryId, models: []
    }))
    addModel(found, gap, entry, plain)
    found.standing.set(place, { state: 'gap', gap })
  } else if (categoryId && found.standing.get(place)?.state !== 'gap') {
    if (entry.checkError) found.standing.set(place, { state: 'unknown' })
    else if (entry.categoryScope) {
      // Mapped: kept as a decision the user may change, with the models it serves.
      const known = found.standing.get(place)
      const gap = known?.state === 'mapped' && known.gap ? known.gap : {
        kind: 'category' as const, key: place, connectionId: store.id, categoryId, categoryName: category.name, stale: false,
        current: { externalId: entry.categoryScope, name: entry.categoryScopeName || entry.categoryScope, ...(entry.categoryScopePath ? { path: entry.categoryScopePath } : {}) }, models: []
      }
      addModel(found, gap, entry, plain)
      found.standing.set(place, { state: 'mapped', gap })
    } else found.standing.set(place, { state: 'mapped' })
  }
  if (entry.checkError) failedCheck(found, `check:${store.id}:${entry.checkError}`, store.id, entry.checkError, entry, category)
  if (entry.fetchingList) found.waiting.get(place, () => ({ key: place, connectionId: store.id, categoryId, categoryName: category.name }))
  for (const gap of entry.productGaps ?? []) collectProductGap(found, store, entry, category, gap)
  for (const issue of entry.mappingIssues ?? []) collectMappingIssue(found, store, entry, category, issue)
  for (const gap of entry.serverGaps ?? []) collectServerGap(found, store, entry, category, gap)
}

// What only the send refuses: the store's own setting, a brand with no counterpart there, a field of the category, or something on the
// product, whose form fixes it.
function collectServerGap(found: Found, store: Store, entry: BulkProductReadiness, category: { id: string; name: string }, gap: PublicationGap) {
  if (gap.fix === 'PRODUCT_FIELD' || gap.fix === 'VARIANT_IMAGE') {
    // A field of the store's category is a row of its own, under its name; the form opens where such fields are.
    addProductField(found, store, entry, { field: gap.externalAttributeId ? `${gap.field}:${gap.externalAttributeId}` : gap.field, label: serverGapTitle(gap), problem: 'variants', opens: gap.field, sent: gap.message }, gap.message, null)
    return
  }
  if (gap.fix === 'VALUE_MAPPING' && gap.externalAttributeId && gap.localValueId && entry.categoryScope && !entry.categoryMapping) {
    addValue(found, store, entry, category, { attribute: serverGapTitle(gap), fieldName: serverGapTitle(gap), externalAttributeId: gap.externalAttributeId, localValueId: gap.localValueId, valueLabel: gap.valueName ?? '', stale: false })
    return
  }
  if ((gap.fix === 'ATTRIBUTE_MAPPING' || gap.fix === 'VALUE_MAPPING') && !entry.categoryMapping) {
    addFieldMapping(found, store, entry, category, {
      fieldName: serverGapTitle(gap), detail: gap.message, stale: false, ...(gap.externalAttributeId ? { externalAttributeId: gap.externalAttributeId } : { unnamed: true }), ...(gap.valueName ? { value: gap.valueName } : {})
    })
    return
  }
  const ofStore = gap.scope === 'CONNECTION'
  const brandId = gap.fix === 'BRAND_MAPPING' ? gap.brandId ?? undefined : undefined
  const key = ofStore ? `connection:${store.id}:${gap.title}` : `refusal:${store.id}:${brandId ?? gap.message}`
  const row = found.connections.get(key, () => ({ kind: 'connection', key, connectionId: store.id, title: gap.title, detail: gap.message, ...(brandId ? { brandId } : {}), ...(ofStore ? {} : { models: [] }) }))
  if (row.models) addModel(found, row as ConnectionGap & { models: GapModel[] }, entry, plain)
}

function failedCheck(found: Found, key: string, connectionId: string | null, detail: string, entry: BulkProductReadiness, category?: { id: string; name: string }) {
  const check = found.checks.get(key, () => ({ kind: 'check', key, connectionId, detail, productIds: [], categories: [] }))
  if (!check.productIds.includes(entry.productId)) check.productIds.push(entry.productId)
  if (category && !check.categories.some(item => item.id === category.id)) check.categories.push(category)
}

// `asked`: the store's own field asks for it; without it the panel's check does.
function addProductField(found: Found, store: Store, entry: BulkProductReadiness, field: Pick<ProductFieldGap, 'field' | 'label' | 'problem'> & { opens?: string; sent?: string }, detail: string, asked?: string | null) {
  const key = `product:${field.field}`
  const gap = found.products.get(key, () => ({ kind: 'product', key, ...field, attributeId: attributeIdOfField(field.field) ?? undefined, opens: field.opens ?? field.field, models: [], connectionIds: [], panel: false, asking: [] }))
  const here = isFilledHere(entry, field)
  const model = addModel(found, gap, entry, own => ({ ...own, detail, here, categoryId: entry.categoryId ?? '' }))
  model.here &&= here
  if (!gap.connectionIds.includes(store.id)) gap.connectionIds.push(store.id)
  if (asked === undefined) gap.panel = true
  else if (asked !== null && !gap.asking.some(item => item.connectionId === store.id)) gap.asking.push({ connectionId: store.id, fieldName: asked })
}

// As a publish card's chip (usePublishGapFixes): a value the variants carry, or one that is set up elsewhere, is not the window's. A
// typed value the store does not take is replaced only where the attribute has values to choose.
function isFilledHere(entry: BulkProductReadiness, { field, problem }: Pick<ProductFieldGap, 'field' | 'problem'>) {
  if (problem !== 'empty' && problem !== 'custom') return false
  const value = entry.fillable?.get(attributeIdOfField(field) ?? '')
  return isMissingProductField(field) || value === 'list' || (value === 'typed' && problem === 'empty')
}

function addFieldMapping(found: Found, store: Store, entry: BulkProductReadiness, category: { id: string; name: string }, field: Pick<FieldMappingGap, 'fieldName' | 'detail' | 'stale' | 'absent' | 'value' | 'unnamed' | 'externalAttributeId'>) {
  const key = `field:${store.id}:${category.id}:${field.externalAttributeId ?? field.fieldName}${field.value ? `:${field.value}` : ''}`
  const gap = found.fields.get(key, () => ({ kind: 'field', key, connectionId: store.id, categoryId: category.id, categoryName: entry.categoryScopeName || category.name, ...field, models: [], issues: [] }))
  addModel(found, gap, entry, plain)
  return gap
}

// A panel value the store's field lacks: one row for every record that carries it, whether the window's check or the send found it.
function addValue(found: Found, store: Store, entry: BulkProductReadiness, category: { id: string; name: string }, value: Pick<ValueGap, 'externalAttributeId' | 'fieldName' | 'localValueId' | 'valueLabel' | 'stale'> & { attribute: string }) {
  const { externalAttributeId, localValueId } = value
  // A value whose list the store is still being asked for: the template may map it the moment the list is here.
  if (entry.fetchingList && entry.missingValueLists?.includes(externalAttributeId)) return
  const scope = entry.categoryScope!
  const key = valueGapKey(store.id, scope, externalAttributeId, localValueId)
  const gap = found.values.get(key, () => ({
    kind: 'value', key, keys: [key], connectionId: store.id, scopes: [scope], categoryNames: [entry.categoryScopeName || category.name], categoryIds: [],
    name: value.attribute, externalAttributeId, fieldName: value.fieldName, localValueId, valueLabel: value.valueLabel, stale: value.stale, models: []
  }))
  const list = entry.valueLists?.[externalAttributeId]
  if (list) found.lists.set(key, list)
  if (!gap.categoryIds.includes(category.id)) gap.categoryIds.push(category.id)
  addModel(found, gap, entry, plain)
}

// What the product checks found on the record itself.
function collectProductGap(found: Found, store: Store, entry: BulkProductReadiness, category: { id: string; name: string }, gap: PublicationProductGap) {
  if (gap.problem === 'unread') { failedCheck(found, `check:category:${gap.detail}`, null, gap.detail, entry, category); return }
  if (gap.field === 'images' || gap.field === 'variantImages') {
    const key = `images:${entry.model.key}`
    const row = found.images.get(key, () => ({ kind: 'images', key, model: { ...entry.model, productIds: [] }, variantCount: 0, missingCount: 0, connectionIds: [] }))
    if (gap.field === 'images') found.bare.add(entry.productId)
    if (!row.model.productIds.includes(entry.productId)) row.model.productIds.push(entry.productId)
    if (!row.connectionIds.includes(store.id)) row.connectionIds.push(store.id)
    return
  }
  if (gap.field === 'webColor' && gap.problem === 'setup') {
    // Trendyol's Web Color is mapped in its category; with no category mapped (or its fields still on the way) that comes first.
    if (!entry.categoryMapping && !entry.fetchingList) addFieldMapping(found, store, entry, category, { fieldName: gap.label, detail: gap.detail, stale: false })
    return
  }
  addProductField(found, store, entry, { field: gap.field, label: gap.label, problem: gap.problem, opens: gap.opens }, gap.detail)
}

// What the mapping check found: a value or a field the store's category lacks a mapping for, or a mapped field the product leaves empty.
function collectMappingIssue(found: Found, store: Store, entry: BulkProductReadiness, category: { id: string; name: string }, issue: PublicationAttributeIssue) {
  if (issue.fix && entry.categoryScope) {
    const { externalAttributeId, attributeName, localValueId, valueLabel } = issue.fix
    addValue(found, store, entry, category, { attribute: issue.attribute, fieldName: attributeName, externalAttributeId, localValueId, valueLabel, stale: issue.state === 'stale' })
  } else if (issue.productAttribute && (issue.state === 'no-value' || issue.state === 'custom')) {
    const { id, name } = issue.productAttribute
    addProductField(found, store, entry, { field: attributeGapField(id), label: name, problem: issue.state === 'custom' ? 'custom' : 'empty' }, issue.detail, issue.attribute)
  } else if (issue.externalAttributeId) {
    // Mapped, but to an attribute the product's category does not have: no form holds it, so the mapping is what changes (as on the card).
    const absent = issue.state === 'no-value'
    const gap = addFieldMapping(found, store, entry, category, {
      fieldName: issue.fieldName ?? issue.attribute, detail: issue.detail, stale: issue.state === 'stale', ...(absent ? { absent } : {}), externalAttributeId: issue.externalAttributeId
    })
    if (!gap.issues.some(item => item.detail === issue.detail)) gap.issues.push(issue)
  }
}

// A row per panel category of the selection that a store lacks or has mapped (the mapped ones can be changed); the ones still
// lacking a store come first.
function categoryRows(standing: ReadonlyMap<string, CategoryCell>, stores: readonly Store[]): CategoryRow[] {
  const byCategory = new Map<string, CategoryGap[]>()
  for (const cell of standing.values()) if ((cell.state === 'gap' || cell.state === 'mapped') && cell.gap) byCategory.set(cell.gap.categoryId, [...(byCategory.get(cell.gap.categoryId) ?? []), cell.gap])
  const lacking = (row: CategoryRow) => [...row.cells.values()].some(cell => cell.state === 'gap') ? 0 : 1
  return [...byCategory.entries()].map(([categoryId, own]) => ({
    categoryId,
    name: own[0].categoryName,
    models: new Set(own.flatMap(gap => gap.models.map(model => model.key))).size,
    cells: new Map(stores.map(store => [store.id, standing.get(categoryGapKey(store.id, categoryId)) ?? { state: 'unknown' as const }]))
  })).sort((left, right) => lacking(left) - lacking(right) || right.models - left.models || left.name.localeCompare(right.name, 'tr-TR'))
}

// The categories that can be decided on a store: a gap, or a mapped category to change.
export const decidable = (cell: CategoryCell | undefined): cell is { state: 'gap' | 'mapped'; gap: CategoryGap } => (cell?.state === 'gap' || cell?.state === 'mapped') && Boolean(cell.gap)

// The values of one field that share their categories: drawn under one name, from one list.
export const valueGroupKey = (gap: ValueGap) => `${gap.connectionId}:${gap.externalAttributeId}:${gap.scopes.join(',')}`

// Store by store, a field's values together and in their own order (XS S M L XL 2XL).
function sortValues(gaps: ValueGap[], stores: readonly Store[]) {
  const groups = new Map<string, ValueGap[]>()
  for (const gap of gaps) { const key = valueGroupKey(gap); groups.set(key, [...(groups.get(key) ?? []), gap]) }
  const order = new Map(stores.map((store, index) => [store.id, index]))
  return [...groups.values()]
    .sort(([left], [right]) => order.get(left.connectionId)! - order.get(right.connectionId)! || left.categoryNames[0].localeCompare(right.categoryNames[0], 'tr-TR') || left.fieldName.localeCompare(right.fieldName, 'tr-TR'))
    .flatMap(group => sortOptionValues(group[0].fieldName, group.map(gap => ({ id: gap.key, value: gap.valueLabel, gap }))).map(item => item.gap))
}

const gapsOf = (row: CategoryRow) => [...row.cells.values()].flatMap(cell => cell.state === 'gap' ? [cell.gap] : [])

function withTotals(lists: Omit<PublishGaps, 'total' | 'byStore' | 'productTotal'>): PublishGaps {
  const own = [...lists.categories.flatMap(gapsOf), ...lists.values, ...lists.fields, ...lists.connections, ...lists.checks]
  const byStore = new Map<string, number>()
  for (const gap of own) if (gap.connectionId) byStore.set(gap.connectionId, (byStore.get(gap.connectionId) ?? 0) + 1)
  const productTotal = lists.products.length + lists.images.length + lists.checks.filter(check => check.connectionId === null).length
  return { ...lists, byStore, productTotal, total: own.filter(gap => gap.connectionId).length + productTotal }
}

// The store chips: '' lists everything, 'products' what is missing on the products, else one store's own decisions.
export type GapFilter = string
export const productsFilter = 'products'

export function filterPublishGaps(gaps: PublishGaps, filter: GapFilter): PublishGaps {
  if (!filter) return gaps
  const own = <T extends { connectionId: string | null }>(list: T[]) => filter === productsFilter ? list.filter(item => item.connectionId === null) : list.filter(item => item.connectionId === filter)
  const ofProducts = filter === productsFilter
  return withTotals({
    categories: ofProducts ? [] : gaps.categories.filter(row => decidable(row.cells.get(filter))).map(row => ({ ...row, cells: new Map([[filter, row.cells.get(filter)!]]) })),
    values: own(gaps.values), fields: own(gaps.fields), connections: own(gaps.connections), checks: own(gaps.checks), waiting: own(gaps.waiting),
    products: ofProducts ? gaps.products : [],
    images: ofProducts ? gaps.images : []
  })
}

// The product gaps that hold a store back: named under its own list, listed when it has none of its own left.
export function productGapsHolding(gaps: PublishGaps, connectionId: string): Pick<PublishGaps, 'products' | 'images'> {
  const holds = (gap: { connectionIds: string[] }) => gap.connectionIds.includes(connectionId)
  return { products: gaps.products.filter(holds), images: gaps.images.filter(holds) }
}

// "x / y kayıt yayına hazır": of the records some store still waits for, those no store misses anything on. A store whose
// own connection is in the way is left out: no record can be made ready for it.
export function readyRecords(readiness: Readiness, gaps: Pick<PublishGaps, 'connections'>, stores: readonly Store[]) {
  const closed = new Set(gaps.connections.filter(gap => !gap.models).map(gap => gap.connectionId))
  const states = new Map<string, boolean>()
  for (const store of stores) {
    if (closed.has(store.id)) continue
    for (const entry of readiness.get(store.id)?.entries ?? []) if (!entry.skipped) states.set(entry.productId, (states.get(entry.productId) ?? true) && entry.issues.length === 0)
  }
  return { ready: [...states.values()].filter(Boolean).length, records: states.size }
}
