import { attributeValueMappingNeedsSave, planReferencePanelMappings, type ReferencePanelSelections } from '../attribute-value-mapping'

export type SavedValueMapping = { localId: string; externalId: string; version: number; snapshotId: string }

// A field's value choices not yet saved. The window keeps one per field (valueScope) until Kaydet or until it is
// closed, so moving to another field no longer drops them.
export type ValueDraft = {
  valueScope: string
  fieldName: string
  selections: ReferencePanelSelections
  saved: readonly SavedValueMapping[]
  snapshotId: string
  knownExternalIds: readonly string[]
  /** The pairs the last Kaydet sent and the server refused; their rows are marked until the user changes them. */
  failed?: readonly FailedValuePair[]
}

/** A value pair the server refused on Kaydet: the panel value (the table's row) and the marketplace value it was sent with. */
export type FailedValuePair = { localId: string; externalId: string }

export type ValueDraftOperation =
  | { kind: 'DELETE'; valueScope: string; localId: string; externalId: string; version: number }
  | { kind: 'PUT'; valueScope: string; localId: string; externalId: string; snapshotId: string; version: number | null }

export function groupSavedSelections(items: readonly { localId: string; externalId: string }[]): ReferencePanelSelections {
  const grouped: ReferencePanelSelections = {}
  for (const item of items) grouped[item.externalId] = [...(grouped[item.externalId] ?? []), item.localId]
  return grouped
}

const sameIds = (left: readonly string[], right: readonly string[]) => left.length === right.length && left.every(id => right.includes(id))

export function selectionsDiffer(selections: ReferencePanelSelections, saved: ReferencePanelSelections) {
  return [...new Set([...Object.keys(saved), ...Object.keys(selections)])].some(externalId => !sameIds(selections[externalId] ?? [], saved[externalId] ?? []))
}

// The server's pairs changed under an open value table (Tüm Değerleri Eşle saved some, or another window did): the
// panel values the user has not touched since the table was filled follow the server, the ones they changed keep their
// choice. Without this the table kept its first copy, showed the saved values as "Değer Seçin" and its Kaydet removed them
// again (2 Nov 2026, N11 Tunik Beden).
export function rebaseSelections(selections: ReferencePanelSelections, baseline: ReferencePanelSelections, next: ReferencePanelSelections): ReferencePanelSelections {
  const targetsOf = (grouped: ReferencePanelSelections, localId: string) => Object.keys(grouped).filter(externalId => grouped[externalId].includes(localId))
  const localIds = new Set([selections, baseline, next].flatMap(grouped => Object.values(grouped).flat()))
  const result: ReferencePanelSelections = {}
  for (const localId of localIds) {
    const chosen = targetsOf(selections, localId)
    const kept = sameIds(chosen, targetsOf(baseline, localId)) ? targetsOf(next, localId) : chosen
    for (const externalId of kept) result[externalId] = [...(result[externalId] ?? []), localId]
  }
  return result
}

// What saving a draft sends: removals of saved pairs no longer chosen, then the chosen pairs that are new or were
// saved against an older reference snapshot. Values the marketplace list no longer has are skipped.
export function valueDraftOperations(draft: ValueDraft): ValueDraftOperation[] {
  const operations: ValueDraftOperation[] = []
  for (const existing of draft.saved) {
    if ((draft.selections[existing.externalId] ?? []).includes(existing.localId)) continue
    operations.push({ kind: 'DELETE', valueScope: draft.valueScope, localId: existing.localId, externalId: existing.externalId, version: existing.version })
  }
  const known = new Set(draft.knownExternalIds)
  for (const planned of planReferencePanelMappings(draft.selections)) {
    if (!known.has(planned.externalId)) continue
    const existing = draft.saved.find(item => item.externalId === planned.externalId && item.localId === planned.localId)
    if (!attributeValueMappingNeedsSave(existing, planned.localId, planned.externalId, draft.snapshotId)) continue
    operations.push({ kind: 'PUT', valueScope: draft.valueScope, localId: planned.localId, externalId: planned.externalId, snapshotId: draft.snapshotId, version: existing?.version ?? null })
  }
  return operations
}

// The drafts left after Kaydet (WEB-SAYFALAR-6): a field with a refused request keeps its choices, so what was not
// saved stays chosen and Kaydet can try it again; a field whose requests all went through starts from the server.
// A kept draft names the refused pairs (`failed`), so the table marks the rows that were not saved.
export function draftsKeptAfterSave(pending: readonly ValueDraft[], failed: readonly Pick<ValueDraftOperation, 'valueScope' | 'localId' | 'externalId'>[]): Map<string, ValueDraft> {
  const failedByScope = new Map<string, FailedValuePair[]>()
  for (const { valueScope, localId, externalId } of failed) failedByScope.set(valueScope, [...(failedByScope.get(valueScope) ?? []), { localId, externalId }])
  return new Map(pending.flatMap(draft => {
    const refused = failedByScope.get(draft.valueScope)
    return refused ? [[draft.valueScope, { ...draft, failed: refused }] as const] : []
  }))
}

// The rows to mark as not saved: the panel values of the refused pairs.
export function failedLocalIds(failed: readonly FailedValuePair[] | undefined): ReadonlySet<string> {
  return new Set((failed ?? []).map(pair => pair.localId))
}

// A row the user changed after a refused Kaydet is theirs again: its refused pairs no longer mark it.
export function withoutFailedRow(failed: readonly FailedValuePair[], localId: string): readonly FailedValuePair[] {
  return failed.some(pair => pair.localId === localId) ? failed.filter(pair => pair.localId !== localId) : failed
}

// Runs the requests a few at a time; every one is attempted and the refused ones are reported.
export async function runInBatches<T>(items: readonly T[], size: number, run: (item: T) => Promise<unknown>) {
  let saved = 0
  const failures: Array<{ item: T; error: unknown }> = []
  for (let index = 0; index < items.length; index += size) {
    const results = await Promise.allSettled(items.slice(index, index + size).map(run))
    results.forEach((result, offset) => { if (result.status === 'fulfilled') saved++; else failures.push({ item: items[index + offset], error: result.reason }) })
  }
  return { saved, failures }
}

// Web Color pairs one panel colour with one Web Color: the editor's {localId: externalId} and the draft's
// {externalId: [localId…]}, so its choices ride the window's draft and its Kaydet like every other field's.
export function webColorSelectionsFromDraft(grouped: Readonly<Record<string, readonly string[]>> | undefined): Record<string, string> {
  return Object.fromEntries(Object.entries(grouped ?? {}).flatMap(([externalId, localIds]) => localIds.map(localId => [localId, externalId])))
}
export function webColorDraftSelections(selections: Readonly<Record<string, string>>): Record<string, string[]> {
  const grouped: Record<string, string[]> = {}
  for (const [localId, externalId] of Object.entries(selections)) if (externalId) grouped[externalId] = [...(grouped[externalId] ?? []), localId]
  return grouped
}
