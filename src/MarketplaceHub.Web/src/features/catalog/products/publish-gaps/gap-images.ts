import { displayVariantOptionSignature, rowMatchesVariantMediaValue } from '../../product-editor/editor-helpers'
import { pinSizeChartLast } from '../../product-editor/size-chart-order'
import { bulkVariantMediaAssignments, type SavedVariantMediaPicker } from '../../product-editor/variant-media-choices'
import type { VariantMediaGroup } from '../../product-editor/editor-types'
import { variantMediaAssignmentKey, variantMediaReconcileRequests, type VariantMediaAssignmentDrafts } from '../../variant-media-assignments'

// "Görsel Ata" of "Eksikleri Gider" (VariantImageWindow): the editor's "Seçeneklere Görsel Ata" over a saved model. Only the values
// whose pictures the user changes here are written, each to every variant of it as the edit page does; a value left as the window
// opened it writes nothing, so a variant that has pictures changes only when its value's pictures are picked. "Without a picture" is
// variant-pictures.ts's rule (no picture of its own and none on its colour card), the one the gap row counts.

type Picker = Pick<SavedVariantMediaPicker, 'rows' | 'groups' | 'chartKey'>
export type GapImageOutcome = { written: number; failures: Array<{ label: string; message: string }> }

const sameRefs = (left: readonly string[], right: readonly string[]) => left.length === right.length && left.every((ref, index) => ref === right[index])
export const variantLabel = (row: Picker['rows'][number]) => displayVariantOptionSignature(row.optionSignature, row.options)

// The writes a save sends, one per variant whose pictures change (PUT /files/product-media-reconcile). As on the edit page only the
// window's group counts, a variant takes the first of its values, and the size chart stays last in a list that is written.
export function gapImageWrites(picker: Picker, groupId: string, drafts: VariantMediaAssignmentDrafts, opened: VariantMediaAssignmentDrafts) {
  const group = picker.groups.find(item => item.id === groupId)
  if (!group) return []
  const assignments = bulkVariantMediaAssignments(group, picker.rows, drafts)
  const next = new Map<string, string[]>()
  for (const row of picker.rows) {
    const assignment = assignments.find(item => item.matchingRows.includes(row))
    if (!assignment) continue
    const changed = !sameRefs(assignment.refs, opened[variantMediaAssignmentKey(group.id, assignment.value.id)] ?? [])
    if (changed) next.set(row.key, pinSizeChartLast(assignment.refs, picker.chartKey))
  }
  const rows = picker.rows.map(row => ({ ...row, mediaRefs: next.get(row.key) ?? row.mediaRefs }))
  const requests = variantMediaReconcileRequests(rows, Object.fromEntries(picker.rows.map(row => [row.key, row.mediaRefs]))) ?? []
  return requests.map(request => ({ request, row: picker.rows.find(row => row.key === request.variantId)! }))
}

// The value the window opens on: the first one with a variant without a picture (`missing`, by variant id).
export function firstValueToFill(group: VariantMediaGroup | undefined, rows: Picker['rows'], missing: ReadonlySet<string>) {
  return group?.values.find(value => rows.some(row => missing.has(row.key) && rowMatchesVariantMediaValue(row, group, value))) ?? group?.values[0]
}

// The variants of a value, and those of them without a picture.
export function valueRows(group: VariantMediaGroup | undefined, valueId: string, rows: Picker['rows'], missing: ReadonlySet<string>) {
  const value = group?.values.find(item => item.id === valueId)
  const matching = group && value ? rows.filter(row => rowMatchesVariantMediaValue(row, group, value)) : []
  return { matching: matching.length, empty: matching.filter(row => missing.has(row.key)).length }
}

// A refusal under the row: the variants that share a reason, three named.
export function refusalNotes(failures: GapImageOutcome['failures']) {
  const byMessage = new Map<string, string[]>()
  for (const { label, message } of failures) byMessage.set(message, [...(byMessage.get(message) ?? []), label])
  return [...byMessage].map(([message, labels]) => ({
    labels: labels.length > 3 ? `${labels.slice(0, 3).join(', ')} ve ${(labels.length - 3).toLocaleString('tr-TR')} varyant daha` : labels.join(', '),
    message
  }))
}
