// A missing product field filled where the gap is shown (owner, 17 Dec 2026): one value for every model or one per model,
// for a category attribute (POST /products/bulk-attribute) and for KDV Oranı, desi, garanti, teslimat süresi and marka
// (POST /products/bulk-field, Toplu Değer Ata's write). Both reach every colour card of the model, change nothing else and
// send nothing to a marketplace. The checks are the product editor's; the API checks the same again.
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { BulkProductAttributeValue } from '../../../shared/api/generated/api-types'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { bulkFieldIssue, bulkFieldPayloadValue } from '../bulk-field-run'
import { productAttributePayload } from '../product-editor/editor-helpers'
import { attributeNumberHelp, attributeNumberUnreadable } from '../product-editor/editor-number'
import { isOptionRequirement, type CategoryRequirement } from '../product-editor/publication-readiness'
import { attributeIdOfField } from '../product-editor/publication-product-gaps'

// A model the field is missing on. `productIds`: its selected records; any colour card stands for the whole model.
export type MissingFieldModel = { key: string; code: string; title?: string; productIds: readonly string[] }
export type MissingFieldEntry = { model: MissingFieldModel; value: string }
// What a save did: the models that hold the value now, those left with their reason, and the request that failed, if one did
// (the models after it were not tried).
export type MissingFieldOutcome = { saved: MissingFieldModel[]; failures: Array<{ model: MissingFieldModel; message: string }>; error: unknown }

export const missingProductFields = ['brandId', 'vatRate', 'desi', 'warrantyMonths', 'deliveryDays'] as const
export type MissingProductField = (typeof missingProductFields)[number]
export const isMissingProductField = (field: string): field is MissingProductField => (missingProductFields as readonly string[]).includes(field)

// A category attribute the window can fill: not an option (the variants' own) and one that takes a value at all.
export function isFillableRequirement(requirement: CategoryRequirement | undefined): requirement is CategoryRequirement {
  return Boolean(requirement && !isOptionRequirement(requirement) && (requirement.attribute.values.length > 0 || requirement.allowsCustomValue))
}

// Why the value cannot be saved, or null when it can.
export function missingFieldIssue(field: string, value: string, requirement?: CategoryRequirement): string | null {
  if (isMissingProductField(field)) return bulkFieldIssue(field, value)
  if (!value.trim()) return requirement?.attribute.values.length ? 'Değer seçin.' : 'Değer girin.'
  return requirement?.attribute.dataType === 'NUMBER' && !requirement.attribute.values.length && attributeNumberUnreadable(value) ? `Sayı okunamadı; ${attributeNumberHelp}` : null
}

// The attribute's value as the editor's save sends it: a chosen value's id, or the typed text, number or yes/no.
function attributeValues(requirement: CategoryRequirement, value: string): BulkProductAttributeValue[] {
  const chosen = requirement.attribute.values.length > 0
  return productAttributePayload(requirement, chosen ? [value] : [], chosen ? '' : value, 0)
    .map(({ valueId, textValue, numberValue, booleanValue }) => ({ valueId, textValue, numberValue, booleanValue }))
}

const requestLimit = 500

// The entries in requests of whole models (at most 500 records each); a larger model goes alone.
function requests(entries: readonly MissingFieldEntry[]): MissingFieldEntry[][] {
  const chunks: MissingFieldEntry[][] = []
  let current: MissingFieldEntry[] = []
  let size = 0
  for (const entry of entries) {
    if (current.length && size + entry.model.productIds.length > requestLimit) { chunks.push(current); current = []; size = 0 }
    current.push(entry)
    size += entry.model.productIds.length
  }
  return current.length ? [...chunks, current] : chunks
}

function byValue(entries: readonly MissingFieldEntry[]) {
  const groups = new Map<string, MissingFieldEntry[]>()
  for (const entry of entries) groups.set(entry.value, [...(groups.get(entry.value) ?? []), entry])
  return [...groups.entries()]
}

const productIdsOf = (entries: readonly MissingFieldEntry[]) => entries.flatMap(entry => entry.model.productIds)
const post = <T,>(path: string, body: unknown) => hubApi<T>(path, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify(body) })

export async function saveMissingField(field: string, entries: readonly MissingFieldEntry[], requirement?: CategoryRequirement): Promise<MissingFieldOutcome> {
  const outcome: MissingFieldOutcome = { saved: [], failures: [], error: null }
  const settle = (sent: readonly MissingFieldEntry[], reasonOf: (model: MissingFieldModel) => string | undefined) => {
    for (const { model } of sent) {
      const message = reasonOf(model)
      if (message) outcome.failures.push({ model, message })
      else outcome.saved.push(model)
    }
  }
  const attributeId = attributeIdOfField(field)
  try {
    if (attributeId && requirement) {
      // Every value of the request in one write: an item per value, each with its models.
      for (const part of requests(entries)) {
        const items = byValue(part).map(([value, own]) => ({ productIds: productIdsOf(own), values: attributeValues(requirement, value) }))
        const answer = await post<ApiAnswer<'postProductsBulkAttribute'>>('/products/bulk-attribute', { attributeId, items })
        settle(part, model => answer.failures.find(failure => failure.productIds.some(id => model.productIds.includes(id)))?.message)
      }
    } else if (isMissingProductField(field)) {
      // Toplu Değer Ata takes one value a request.
      for (const [value, own] of byValue(entries)) for (const part of requests(own)) {
        const answer = await post<ApiAnswer<'postProductsBulkField'>>('/products/bulk-field', { productIds: productIdsOf(part), field, value: bulkFieldPayloadValue(field, value) })
        const about = (failure: { model: string }, model: MissingFieldModel) => part.length === 1 || failure.model === model.code || failure.model === model.title
        settle(part, model => answer.failures.find(failure => about(failure, model))?.message)
        // A refusal that names none of the models is still said.
        const unnamed = answer.failures.find(failure => !part.some(({ model }) => about(failure, model)))
        if (unnamed) throw new Error(`${unnamed.model}: ${unnamed.message}`)
      }
    } else throw new Error('Bu alan buradan kaydedilemez.')
  } catch (reason) {
    outcome.error = reason
  }
  return outcome
}
