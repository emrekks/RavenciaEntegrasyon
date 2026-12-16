import { attributeGapField } from '../../product-editor/publication-product-gaps'
import { sortOptionValues } from '../../product-editor/option-value-order'
import type { BulkConnectionReadiness, BulkProductReadiness } from '../bulk-publish-readiness'
import type {
  CategoryCell, CategoryGap, CategoryRow, ConnectionGap, FailedCheck, FieldMappingGap, GapModel, ProductFieldGap, PublishGaps, ValueGap, VariantImageGap, WaitingCategory
} from './gap-types'

type Store = { id: string; platformCode: string; displayName: string }
type Readiness = ReadonlyMap<string, BulkConnectionReadiness>

// The same gap over many records is one decision: rows are kept by their key, the records of a model under the model.
function rows<T extends { key: string }>() {
  const byKey = new Map<string, T>()
  return { list: () => [...byKey.values()], get: (key: string, make: () => T) => { let row = byKey.get(key); if (!row) { row = make(); byKey.set(key, row) } return row } }
}

function addModel<T extends GapModel>(models: T[], entry: BulkProductReadiness, make: (model: GapModel) => T) {
  let model = models.find(item => item.key === entry.model.key)
  if (!model) { model = make({ key: entry.model.key, code: entry.model.code, productIds: [] }); models.push(model) }
  if (!model.productIds.includes(entry.productId)) model.productIds.push(entry.productId)
}
const plain = (model: GapModel) => model

export const categoryGapKey = (connectionId: string, categoryId: string) => `category:${connectionId}:${categoryId}`
export const valueGapKey = (connectionId: string, scope: string, attributeId: string, valueId: string) => `value:${connectionId}:${scope}:${attributeId}:${valueId}`

export const noGaps: PublishGaps = { categories: [], values: [], fields: [], products: [], images: [], connections: [], checks: [], waiting: [], total: 0, byStore: new Map(), productTotal: 0 }

export function collectPublishGaps(readiness: Readiness, stores: readonly Store[]): PublishGaps {
  const categoryGaps = rows<CategoryGap>()
  const values = rows<ValueGap>()
  const fields = rows<FieldMappingGap>()
  const products = rows<ProductFieldGap>()
  const images = rows<VariantImageGap & { counted: Set<string> }>()
  const connections = rows<ConnectionGap>()
  const checks = rows<FailedCheck>()
  const waiting = rows<WaitingCategory>()
  // Where each category stands on each store, for the cells of a category row that are not gaps.
  const standing = new Map<string, CategoryCell>()

  for (const store of stores) for (const entry of readiness.get(store.id)?.entries ?? []) {
    const categoryId = entry.categoryId ?? ''
    const categoryName = entry.categoryName || 'Kategori'
    const place = categoryGapKey(store.id, categoryId)
    if (entry.skipped) { if (!standing.has(place)) standing.set(place, { state: 'live' }); continue }
    if (entry.unread) {
      const check = checks.get('check:products', () => ({ kind: 'check', key: 'check:products', connectionId: null, detail: entry.unread!, productIds: [] }))
      if (!check.productIds.includes(entry.productId)) check.productIds.push(entry.productId)
      continue
    }
    for (const gap of entry.connectionGaps ?? []) connections.get(`connection:${store.id}:${gap.attribute}`, () => ({ kind: 'connection', key: `connection:${store.id}:${gap.attribute}`, connectionId: store.id, title: gap.attribute, detail: gap.detail }))

    if (entry.categoryMapping) {
      const gap = categoryGaps.get(place, () => ({ kind: 'category', key: place, connectionId: store.id, categoryId, categoryName, stale: entry.categoryMapping === 'stale', savedCategoryId: entry.savedCategoryId, models: [] }))
      addModel(gap.models, entry, plain)
      standing.set(place, { state: 'gap', gap })
    } else if (categoryId && standing.get(place)?.state !== 'gap') standing.set(place, { state: entry.checkError ? 'unknown' : 'mapped' })
    if (entry.checkError) {
      const key = `check:${store.id}:${categoryId}`
      checks.get(key, () => ({ kind: 'check', key, connectionId: store.id, detail: entry.checkError!, productIds: [] })).productIds.push(entry.productId)
    }
    if (entry.fetchingList) waiting.get(place, () => ({ key: place, connectionId: store.id, categoryId, categoryName }))

    const productField = (field: string, label: string, problem: ProductFieldGap['problem'], detail: string) => {
      const gap = products.get(`product:${field}`, () => ({ kind: 'product', key: `product:${field}`, field, label, problem, models: [], connectionIds: [], ...(field.startsWith('attribute:') ? { attributeId: field.slice('attribute:'.length) } : {}) }))
      addModel(gap.models, entry, model => ({ ...model, detail }))
      if (!gap.connectionIds.includes(store.id)) gap.connectionIds.push(store.id)
    }
    const fieldMapping = (fieldName: string, detail: string, stale: boolean, externalAttributeId?: string) => {
      const key = `field:${store.id}:${categoryId}:${externalAttributeId ?? fieldName}`
      const gap = fields.get(key, () => ({ kind: 'field', key, connectionId: store.id, categoryId, categoryName: entry.categoryScopeName || categoryName, externalAttributeId, fieldName, stale, detail, models: [], issues: [] }))
      addModel(gap.models, entry, plain)
      return gap
    }

    for (const gap of entry.productGaps ?? []) {
      if (gap.problem === 'unread') {
        const key = `check:category:${categoryId}`
        const check = checks.get(key, () => ({ kind: 'check', key, connectionId: null, detail: `${categoryName}: ${gap.detail}`, productIds: [] }))
        if (!check.productIds.includes(entry.productId)) check.productIds.push(entry.productId)
      } else if (gap.field === 'images' || gap.field === 'variantImages') {
        const row = images.get(`images:${entry.model.key}`, () => ({ kind: 'images', key: `images:${entry.model.key}`, model: { key: entry.model.key, code: entry.model.code, productIds: [] }, variantCount: 0, missingCount: 0, connectionIds: [], counted: new Set() }))
        if (!row.counted.has(entry.productId)) {
          row.counted.add(entry.productId)
          row.model.productIds.push(entry.productId)
          row.variantCount += entry.variantCount ?? 0
          row.missingCount += entry.variantsWithoutMedia ?? 0
        }
        if (!row.connectionIds.includes(store.id)) row.connectionIds.push(store.id)
      } else if (gap.field === 'webColor' && gap.problem === 'setup') {
        // Trendyol's Web Color is mapped in its category; with no category mapped (or its fields still on the way) that comes first.
        if (!entry.categoryMapping && !entry.fetchingList) fieldMapping(gap.label, gap.detail, false)
      } else productField(gap.field, gap.label, gap.problem, gap.detail)
    }

    for (const issue of entry.mappingIssues ?? []) {
      // A value whose list the store is still being asked for: the template may map it the moment the list is here.
      if (issue.fix && entry.fetchingList && entry.missingValueLists?.includes(issue.fix.externalAttributeId)) continue
      if (issue.fix && entry.categoryScope) {
        const { externalAttributeId, attributeName, localValueId, valueLabel } = issue.fix
        const key = valueGapKey(store.id, entry.categoryScope, externalAttributeId, localValueId)
        const gap = values.get(key, () => ({
          kind: 'value', key, connectionId: store.id, categoryScope: entry.categoryScope!, categoryName: entry.categoryScopeName || categoryName, categoryIds: [],
          externalAttributeId, fieldName: attributeName, localValueId, valueLabel, stale: issue.state === 'stale', models: []
        }))
        if (!gap.categoryIds.includes(categoryId)) gap.categoryIds.push(categoryId)
        addModel(gap.models, entry, plain)
      } else if (issue.state === 'no-value' || issue.state === 'custom') {
        productField(issue.productAttribute ? attributeGapField(issue.productAttribute.id) : `external:${store.id}:${issue.externalAttributeId}`, issue.productAttribute?.name ?? issue.attribute, issue.state === 'custom' ? 'custom' : 'empty', issue.detail)
      } else if (issue.externalAttributeId) {
        const gap = fieldMapping(issue.fieldName ?? issue.attribute, issue.detail, issue.state === 'stale', issue.externalAttributeId)
        if (!gap.issues.some(item => item.detail === issue.detail)) gap.issues.push(issue)
      }
    }
  }

  return withTotals({
    categories: categoryRows(categoryGaps.list(), standing, stores),
    values: sortValues(values.list(), stores),
    fields: fields.list(),
    products: products.list(),
    images: images.list().map(({ counted: _counted, ...row }) => row),
    connections: connections.list(),
    checks: checks.list(),
    waiting: waiting.list()
  })
}

function categoryRows(gaps: CategoryGap[], standing: ReadonlyMap<string, CategoryCell>, stores: readonly Store[]): CategoryRow[] {
  const byCategory = new Map<string, CategoryGap[]>()
  for (const gap of gaps) byCategory.set(gap.categoryId, [...(byCategory.get(gap.categoryId) ?? []), gap])
  return [...byCategory.entries()].map(([categoryId, own]) => ({
    categoryId,
    name: own[0].categoryName,
    models: new Set(own.flatMap(gap => gap.models.map(model => model.key))).size,
    cells: new Map(stores.map(store => [store.id, standing.get(categoryGapKey(store.id, categoryId)) ?? { state: 'unknown' as const }]))
  })).sort((left, right) => right.models - left.models || left.name.localeCompare(right.name, 'tr-TR'))
}

// Store by store, a field's values together and in their own order (XS S M L XL 2XL).
function sortValues(gaps: ValueGap[], stores: readonly Store[]) {
  const groups = new Map<string, ValueGap[]>()
  for (const gap of gaps) { const key = `${gap.connectionId}:${gap.categoryScope}:${gap.externalAttributeId}`; groups.set(key, [...(groups.get(key) ?? []), gap]) }
  const order = new Map(stores.map((store, index) => [store.id, index]))
  return [...groups.values()]
    .sort(([left], [right]) => order.get(left.connectionId)! - order.get(right.connectionId)! || left.categoryName.localeCompare(right.categoryName, 'tr-TR') || left.fieldName.localeCompare(right.fieldName, 'tr-TR'))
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
    categories: ofProducts ? [] : gaps.categories.filter(row => row.cells.get(filter)?.state === 'gap').map(row => ({ ...row, cells: new Map([[filter, row.cells.get(filter)!]]) })),
    values: own(gaps.values), fields: own(gaps.fields), connections: own(gaps.connections), checks: own(gaps.checks), waiting: own(gaps.waiting),
    products: ofProducts ? gaps.products : [],
    images: ofProducts ? gaps.images : []
  })
}

// The product gaps that hold a store back, for the line under that store's own list.
export function productGapsHolding(gaps: PublishGaps, connectionId: string) {
  return [...gaps.products, ...gaps.images].filter(gap => gap.connectionIds.includes(connectionId)).length
}

// "x / y kayıt yayına hazır": of the records some store still waits for, those no store misses anything on. A store whose
// own connection is in the way is left out: no record can be made ready for it.
export function readyRecords(readiness: Readiness, gaps: Pick<PublishGaps, 'connections'>, stores: readonly Store[]) {
  const closed = new Set(gaps.connections.map(gap => gap.connectionId))
  const states = new Map<string, boolean>()
  for (const store of stores) {
    if (closed.has(store.id)) continue
    for (const entry of readiness.get(store.id)?.entries ?? []) if (!entry.skipped) states.set(entry.productId, (states.get(entry.productId) ?? true) && entry.issues.length === 0)
  }
  return { ready: [...states.values()].filter(Boolean).length, records: states.size }
}
