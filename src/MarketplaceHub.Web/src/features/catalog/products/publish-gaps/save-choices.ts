import type { QueryClient } from '@tanstack/react-query'
import { ApiRequestError } from '../../../../shared/api'
import { queryKeys } from '../../../../shared/api/query-keys'
import { isStaleMappingError, mappingSaveErrorMessage, refreshMappingConflicts } from '../../../marketplace/mappings/mapping-refresh'
import { saveAttributeValueMapping, saveCategoryMapping } from '../../mapping-saves'
import type { BulkConnectionReadiness } from '../bulk-publish-readiness'
import type { RecheckTarget } from '../bulk-publish-recheck'
import { categoryGapKey } from './collect-gaps'
import type { CategoryGap, PublishGaps, ValueGap } from './gap-types'

// The store's category or value picked for a gap, not saved yet; `snapshotId` is the list it was picked from.
export type GapChoice = { externalId: string; label: string; snapshotId: string }
export type ChoiceItem = { gap: CategoryGap | ValueGap; choice: GapChoice }
export type RefusedChoice = { item: ChoiceItem; message: string; changedMeanwhile: boolean }
export type SaveOutcome = { saved: ChoiceItem[]; refused: RefusedChoice[] }

const valueScope = (gap: ValueGap, scope = gap.scopes[0]) => `${scope}/${gap.externalAttributeId}`
export const choiceListKey = (gap: CategoryGap | ValueGap) => gap.kind === 'category' ? queryKeys.referenceCategories(gap.connectionId) : queryKeys.referenceAttributeValues(gap.connectionId, valueScope(gap))

export function categoryGapsOf(gaps: Pick<PublishGaps, 'categories'>): CategoryGap[] {
  return gaps.categories.flatMap(row => [...row.cells.values()].flatMap(cell => cell.state === 'gap' ? [cell.gap] : []))
}
// The gaps and the mapped categories the user may change.
export function categoryDecisionsOf(gaps: Pick<PublishGaps, 'categories'>): CategoryGap[] {
  return gaps.categories.flatMap(row => [...row.cells.values()].flatMap(cell => (cell.state === 'gap' || cell.state === 'mapped') && cell.gap ? [cell.gap] : []))
}

// What is kept about a row (its choice, a refusal) is kept under each of its keys: a value row goes on as the same row when one of its
// categories leaves it or another joins.
export const gapKeys = (gap: CategoryGap | ValueGap): readonly string[] => gap.kind === 'value' ? gap.keys : [gap.key]
export function keptFor<T>(kept: ReadonlyMap<string, T>, gap: CategoryGap | ValueGap): T | undefined {
  for (const key of gapKeys(gap)) { const item = kept.get(key); if (item !== undefined) return item }
  return undefined
}

// A value row of a store's category whose mapping is being changed (`changing`: the category rows' keys): its values belong to the old
// category, so it waits until the new one is saved; its choices are kept, but neither count nor are saved meanwhile.
export const waitsForCategory = (gap: ValueGap, changing: ReadonlySet<string>) => changing.size > 0 && gap.categoryIds.some(id => changing.has(categoryGapKey(gap.connectionId, id)))

// The choices still waiting, categories first. A choice whose gap is gone (mapped elsewhere meanwhile) counts no more, nor does a
// change to the category the store already has, nor a value of a category being changed.
export function waitingChoices(gaps: PublishGaps, choices: ReadonlyMap<string, GapChoice>, changing: ReadonlySet<string> = new Set()): ChoiceItem[] {
  return [...categoryDecisionsOf(gaps), ...gaps.values].flatMap(gap => {
    const choice = keptFor(choices, gap)
    if (!choice || (gap.kind === 'value' && waitsForCategory(gap, changing))) return []
    return gap.kind === 'category' && gap.current?.externalId === choice.externalId ? [] : [{ gap, choice }]
  })
}

// Saves one after another. A refusal stays with its own choice and reason and stops nothing; a list that is no longer the store's
// current one is read again, so the same choice can be saved with it.
export async function saveChoices(client: QueryClient, items: readonly ChoiceItem[], onProgress: (done: number) => void = () => undefined): Promise<SaveOutcome> {
  const outcome: SaveOutcome = { saved: [], refused: [] }
  for (const item of items) {
    const { gap, choice } = item
    const snapshotId = client.getQueryData<{ snapshotId: string }>(choiceListKey(gap))?.snapshotId ?? choice.snapshotId
    try {
      if (gap.kind === 'category') await saveCategoryMapping({ connectionId: gap.connectionId, categoryId: gap.categoryId, snapshotId, externalId: choice.externalId })
      else await saveAttributeValueMapping({ connectionId: gap.connectionId, scope: valueScope(gap), snapshotId, localValueId: gap.localValueId, externalId: choice.externalId })
      outcome.saved.push(item)
    } catch (error) {
      outcome.refused.push({ item, message: mappingSaveErrorMessage(error, 'Eşleme kaydedilemedi.'), changedMeanwhile: isStaleMappingError(error) })
      if (error instanceof ApiRequestError && error.status === 422) void client.invalidateQueries({ queryKey: choiceListKey(gap) })
    }
    onProgress(outcome.saved.length + outcome.refused.length)
  }
  await refreshMappingScreens(client, [...outcome.saved, ...outcome.refused.map(refused => refused.item)])
  return outcome
}

// The other screens' copies of these mappings are out of date; none of them is read again before it is opened.
async function refreshMappingScreens(client: QueryClient, items: readonly ChoiceItem[]) {
  for (const { gap } of items) {
    if (gap.kind === 'value') { for (const scope of gap.scopes) await client.invalidateQueries({ queryKey: queryKeys.attributeValueMappings(gap.connectionId, valueScope(gap, scope)) }); continue }
    await client.invalidateQueries({ queryKey: queryKeys.categoryMapping(gap.categoryId, gap.connectionId) })
    await client.invalidateQueries({ queryKey: queryKeys.categoryMappings(gap.connectionId) })
  }
  for (const connectionId of new Set(items.map(item => item.gap.connectionId))) await refreshMappingConflicts(client, connectionId)
}

// What the saves touched, to be checked again: a mapped category on its store; a value in every category of the store whose products use
// it for the same field (the server fills those from the template); a refused one only when another save changed it meanwhile.
// `mapped`: the categories whose fields the store is asked for now.
export function recheckAfterSaves({ saved, refused }: SaveOutcome, readiness: ReadonlyMap<string, BulkConnectionReadiness>): { targets: RecheckTarget[]; mapped: RecheckTarget[] } {
  const touched = new Map<string, Set<string>>()
  const add = (connectionId: string, categoryId: string) => { touched.set(connectionId, (touched.get(connectionId) ?? new Set()).add(categoryId)) }
  for (const { gap } of [...saved, ...refused.filter(item => item.changedMeanwhile).map(item => item.item)]) {
    if (gap.kind === 'category') { add(gap.connectionId, gap.categoryId); continue }
    for (const categoryId of gap.categoryIds) add(gap.connectionId, categoryId)
    for (const entry of readiness.get(gap.connectionId)?.entries ?? []) {
      if (entry.categoryId && !touched.get(gap.connectionId)?.has(entry.categoryId) && entry.fixes.some(fix => fix.externalAttributeId === gap.externalAttributeId && fix.localValueId === gap.localValueId)) add(gap.connectionId, entry.categoryId)
    }
  }
  return {
    targets: [...touched].map(([connectionId, categoryIds]) => ({ connectionId, categoryIds: [...categoryIds] })),
    mapped: saved.flatMap(({ gap }) => gap.kind === 'category' ? [{ connectionId: gap.connectionId, categoryIds: [gap.categoryId] }] : [])
  }
}
