import { useState } from 'react'
import { decidable, productGapsHolding, productsFilter, valueGroupKey } from './collect-gaps'
import type {
  CategoryGap, CategoryRow, ConnectionGap, FailedCheck, FieldMappingGap, GapModel, ProductFieldGap, PublishGaps, ValueGap, VariantImageGap
} from './gap-types'
import { keptFor, waitsForCategory, type ChoiceItem, type GapChoice } from './save-choices'

// "Eksikleri Gider" step by step (owner, 18 Dec 2026, design A "Pazaryeri › Adım Adım"): on the left the selected stores and the
// products' own information, on the right the chosen one's steps in order. A store's steps: its categories, a step per field whose
// values it lacks (Beden Değerleri), what the products lack for it, the fields nothing is mapped to, the variant pictures, and what
// stands before all of it (the connection, a check that failed). What the products lack is the same for every store, so it is filled
// once, under "Ürün Bilgileri", a step per field.

// The left list: a store by its id, or the products' own information.
export const productsView = productsFilter

export type CategoryCellStep = { row: CategoryRow; gap: CategoryGap; lacking: boolean }
type Step<Kind extends string, Body> = { kind: Kind; key: string; title: string } & Body
export type CategoryStep = Step<'category', { cells: CategoryCellStep[] }>
// A field's values in the store's categories: one group per list (the categories whose lists differ are asked apart).
export type ValueStep = Step<'value', { name: string; fieldName: string; groups: ValueGap[][] }>
export type ProductStep = Step<'product', { gaps: ProductFieldGap[] }>
export type FieldStep = Step<'field', { gaps: FieldMappingGap[] }>
export type ImageStep = Step<'images', { gaps: VariantImageGap[] }>
export type BlockedStep = Step<'blocked', { connections: ConnectionGap[]; checks: FailedCheck[] }>
export type GapStep = CategoryStep | ValueStep | ProductStep | FieldStep | ImageStep | BlockedStep
export type StepKind = GapStep['kind']

const rank: Record<StepKind, number> = { category: 0, value: 1, product: 2, field: 3, images: 4, blocked: 5 }

// One store's steps as the gaps stand now.
export function storeSteps(gaps: PublishGaps, connectionId: string): GapStep[] {
  const steps: GapStep[] = []
  const cells = gaps.categories.flatMap(row => {
    const cell = row.cells.get(connectionId)
    return decidable(cell) ? [{ row, gap: cell.gap, lacking: cell.state === 'gap' }] : []
  })
  if (cells.length) steps.push({ kind: 'category', key: `category:${connectionId}`, title: 'Kategori', cells })
  const fields = new Map<string, Map<string, ValueGap[]>>()
  for (const gap of gaps.values) {
    if (gap.connectionId !== connectionId) continue
    const groups = fields.get(gap.name) ?? new Map<string, ValueGap[]>()
    groups.set(valueGroupKey(gap), [...(groups.get(valueGroupKey(gap)) ?? []), gap])
    fields.set(gap.name, groups)
  }
  for (const [name, groups] of fields) {
    const first = [...groups.values()][0][0]
    steps.push({ kind: 'value', key: `value:${connectionId}:${name}`, title: `${name} Değerleri`, name, fieldName: first.fieldName, groups: [...groups.values()] })
  }
  const holding = productGapsHolding(gaps, connectionId)
  if (holding.products.length) steps.push({ kind: 'product', key: `product:${connectionId}`, title: 'Ürün Bilgisi', gaps: holding.products })
  const own = gaps.fields.filter(gap => gap.connectionId === connectionId)
  if (own.length) steps.push({ kind: 'field', key: `field:${connectionId}`, title: 'Zorunlu Alanlar', gaps: own })
  if (holding.images.length) steps.push({ kind: 'images', key: `images:${connectionId}`, title: 'Varyant Görselleri', gaps: holding.images })
  const connections = gaps.connections.filter(gap => gap.connectionId === connectionId)
  const checks = gaps.checks.filter(check => check.connectionId === connectionId)
  const onlyBrands = connections.length > 0 && !checks.length && connections.every(gap => gap.brandId)
  // Refusals that hold back their own products only: nothing of the store's connection is in the way.
  const ofProducts = connections.length > 0 && !checks.length && connections.every(gap => gap.models)
  if (connections.length + checks.length) steps.push({ kind: 'blocked', key: `blocked:${connectionId}`, title: onlyBrands ? 'Marka Eşleme' : ofProducts ? 'Ürüne Özel Engeller' : 'Bağlantı ve Kontrol', connections, checks })
  return steps
}

// "Ürün Bilgileri": a step per field the products leave empty, then their variant pictures, then the records that could not be read.
export function productSteps(gaps: PublishGaps): GapStep[] {
  const steps = gaps.products.map((gap): GapStep => ({ kind: 'product', key: gap.key, title: gap.label, gaps: [gap] }))
  if (gaps.images.length) steps.push({ kind: 'images', key: 'images:all', title: 'Varyant Görselleri', gaps: gaps.images })
  const checks = gaps.checks.filter(check => check.connectionId === null)
  if (checks.length) steps.push({ kind: 'blocked', key: 'blocked:products', title: 'Okunamayan Kayıtlar', connections: [], checks })
  return steps
}

// The steps a view showed since the window opened, in the order they came. A step whose gaps are gone stays, ticked, so "3 adımın 1'i
// tamam" stays true after the check that follows a save; a step that comes later (a category's values) joins them.
export type SeenStep = { key: string; kind: StepKind; title: string; order: number }
export type SeenSteps = ReadonlyMap<string, readonly SeenStep[]>

export function mergeSeen(seen: SeenSteps, views: ReadonlyMap<string, readonly GapStep[]>): SeenSteps {
  let next: Map<string, readonly SeenStep[]> | null = null
  for (const [view, steps] of views) {
    const known = next?.get(view) ?? seen.get(view) ?? []
    const added = steps.filter(step => !known.some(item => item.key === step.key))
    if (!added.length) continue
    next ??= new Map(seen)
    next.set(view, [...known, ...added.map((step, index) => ({ key: step.key, kind: step.kind, title: step.title, order: known.length + index }))])
  }
  return next ?? seen
}

// Kept from render to render: what was seen is merged in while drawing (React's "state from the previous render"), once the first check
// is done; nothing is kept before it.
export function useSeenSteps(views: ReadonlyMap<string, readonly GapStep[]>, ready: boolean): SeenSteps {
  const [seen, setSeen] = useState<SeenSteps>(new Map())
  const merged = ready ? mergeSeen(seen, views) : seen
  if (merged !== seen) setSeen(merged)
  return merged
}

// Where a step stands. `locked`: a value step whose category is being changed or chosen and not saved yet; `reading`: its store is being
// checked again (right after a save), so its values may still change.
export type StepState = 'done' | 'open' | 'locked' | 'reading'
export type ShownStep = SeenStep & { live?: GapStep; state: StepState; unsaved: boolean }
type StepContext = { choices: ReadonlyMap<string, GapChoice>; changing: ReadonlySet<string>; reading: boolean }

export function shownSteps(seen: readonly SeenStep[] | undefined, live: readonly GapStep[], context: StepContext): ShownStep[] {
  const byKey = new Map(live.map(step => [step.key, step]))
  const category = live.find((step): step is CategoryStep => step.kind === 'category')
  return [...seen ?? []].sort((left, right) => rank[left.kind] - rank[right.kind] || left.order - right.order).map(step => {
    const current = byKey.get(step.key)
    return { ...step, live: current, state: stepState(current, category, context), unsaved: current ? hasUnsaved(current, context) : false }
  })
}

function stepState(step: GapStep | undefined, category: CategoryStep | undefined, { choices, changing, reading }: StepContext): StepState {
  if (!step) return 'done'
  if (step.kind === 'category') return step.cells.some(cell => cell.lacking || changing.has(cell.gap.key)) ? 'open' : 'done'
  if (step.kind !== 'value') return 'open'
  const chosen = new Set((category?.cells ?? []).filter(cell => keptFor(choices, cell.gap)).map(cell => cell.gap.categoryId))
  const values = step.groups.flat()
  if (values.some(gap => waitsForCategory(gap, changing) || gap.categoryIds.some(id => chosen.has(id)))) return 'locked'
  return reading ? 'reading' : 'open'
}

function hasUnsaved(step: GapStep, { choices }: StepContext) {
  if (step.kind === 'category') return step.cells.some(cell => Boolean(keptFor(choices, cell.gap)))
  if (step.kind === 'value') return step.groups.some(group => group.some(gap => Boolean(keptFor(choices, gap))))
  return false
}

// The choices a step's "Kaydet" saves: its own, of what is still waiting.
export function stepChoices(step: GapStep | undefined, waiting: readonly ChoiceItem[]): ChoiceItem[] {
  if (step?.kind === 'category') { const keys = new Set(step.cells.map(cell => cell.gap.key)); return waiting.filter(item => keys.has(item.gap.key)) }
  if (step?.kind === 'value') { const keys = new Set(step.groups.flat().map(gap => gap.key)); return waiting.filter(item => keys.has(item.gap.key)) }
  return []
}

// What a view's steps hold back: "2 ürün eksik", the models that lack something; with none, the records that could not be read (nothing
// is known about them, so they are not called lacking).
export function modelsHeld(steps: readonly GapStep[]) {
  const models = new Set<string>()
  const unread = new Set<string>()
  const add = (model: GapModel) => models.add(model.key)
  for (const step of steps) {
    if (step.kind === 'product') for (const gap of step.gaps) gap.models.forEach(add)
    if (step.kind === 'images') for (const gap of step.gaps) add(gap.model)
    if (step.kind === 'blocked') for (const check of step.checks) for (const id of check.productIds) unread.add(id)
  }
  return { models: models.size, unread: unread.size }
}
