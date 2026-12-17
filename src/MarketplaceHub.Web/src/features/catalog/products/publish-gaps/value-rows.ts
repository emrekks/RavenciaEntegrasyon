import { rankValueCandidates } from '../../value-mapping-suggestions'
import type { PublicationValueReferenceSet } from '../../publication-attribute-readiness'
import type { GapModel, ValueGap } from './gap-types'

// One field's value list in one category of a store, as the check read it.
type ValueList = PublicationValueReferenceSet['items']

const idsOfList = new WeakMap<ValueList, ReadonlySet<string>>()
function offeredIds(list: ValueList) {
  let ids = idsOfList.get(list)
  if (!ids) { ids = new Set(list.filter(item => item.isActive).map(item => item.externalId)); idsOfList.set(list, ids) }
  return ids
}
const sameList = (left: ReadonlySet<string>, right: ReadonlySet<string>) => left === right || (left.size === right.size && [...left].every(id => right.has(id)))
const nearestOfList = new WeakMap<ValueList, Map<string, string | undefined>>()
function nearestId(label: string, list: ValueList) {
  const known = nearestOfList.get(list) ?? new Map<string, string | undefined>()
  if (!known.has(label)) known.set(label, rankValueCandidates(label, list.filter(item => item.isActive).map(item => ({ externalId: item.externalId, name: item.name ?? '' })), 1)[0]?.externalId)
  nearestOfList.set(list, known)
  return known.get(label)
}

// Whether one value of the store can be the answer in both categories: they offer the same values, or the value closest to the panel's
// is the same one in both (Trendyol keeps its value ids, but not every category lists every size). Where one of them would need
// another value, or a list is not here to compare, the two stay apart. This only decides which rows are one; nothing is chosen.
function oneAnswer(label: string, left: ValueList | undefined, right: ValueList | undefined) {
  if (!left || !right) return false
  const [first, second] = [offeredIds(left), offeredIds(right)]
  if (sameList(first, second)) return true
  const [near, other] = [nearestId(label, left), nearestId(label, right)]
  return Boolean(near && other && second.has(near) && first.has(other))
}

// A panel value several categories of a store wait for is one decision: the save gives it to the store's other categories from the
// template (MappingTemplateFiller.FillValueInOtherCategoriesAsync). A category whose own mapping of the value went out of date keeps
// it there, so it is asked for by itself.
export function mergeCategories(gaps: readonly ValueGap[], listOf: (gap: ValueGap) => ValueList | undefined): ValueGap[] {
  const rows = new Map<string, ValueGap[][]>()
  for (const gap of gaps) {
    const key = gap.stale ? gap.key : `${gap.connectionId}:${gap.externalAttributeId}:${gap.localValueId}`
    const own = rows.get(key) ?? []
    const row = own.find(members => members.every(member => oneAnswer(gap.valueLabel, listOf(member), listOf(gap))))
    if (row) row.push(gap)
    else own.push([gap])
    rows.set(key, own)
  }
  return [...rows.values()].flat().map(members => members.length > 1 ? joined(members, listOf) : members[0])
}

function joined(found: ValueGap[], listOf: (gap: ValueGap) => ValueList | undefined): ValueGap {
  // In the categories' own order, so the values that share their categories stand together whichever product came first.
  const members = [...found].sort((left, right) => left.categoryNames[0].localeCompare(right.categoryNames[0], 'tr-TR') || left.scopes[0].localeCompare(right.scopes[0]))
  const models = new Map<string, GapModel>()
  for (const model of members.flatMap(member => member.models)) {
    const known = models.get(model.key)
    models.set(model.key, known ? { ...known, productIds: [...new Set([...known.productIds, ...model.productIds])] } : model)
  }
  const lists = members.map(member => offeredIds(listOf(member)!))
  return {
    ...members[0],
    keys: members.flatMap(member => member.keys),
    scopes: members.flatMap(member => member.scopes),
    categoryNames: [...new Set(members.flatMap(member => member.categoryNames))],
    categoryIds: [...new Set(members.flatMap(member => member.categoryIds))],
    models: [...models.values()],
    // Only what every one of them takes is offered, so the choice fills them all.
    offered: lists.every(list => sameList(list, lists[0])) ? undefined : new Set([...lists[0]].filter(id => lists.every(list => list.has(id))))
  }
}
