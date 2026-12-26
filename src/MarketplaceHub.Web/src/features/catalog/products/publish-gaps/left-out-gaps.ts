import { leftOutCount, leftOutReasons, type LeftOutReason } from '../../publication-left-out-variants'
import { serverGapTitle } from '../../publication-server-readiness'
import type { BulkConnectionReadiness, BulkProductReadiness } from '../bulk-publish-readiness'
import type { FieldMappingGap, GapModel } from './gap-types'

// The variants a store's send goes without (publication-left-out-variants.ts), a row per model and reason. Not gaps: nothing waits for
// them, the card goes. So they stand under the steps, apart, and are in no count of what is left to do.
export type LeftOutRow = {
  key: string; model: GapModel; title: string; text: string
  // The product form's field that puts it right, or the store category's field to map; none for a reason nothing here fixes.
  field?: string; mapping?: FieldMappingGap
}

export function leftOutRows(readiness: BulkConnectionReadiness | undefined, connectionId: string): LeftOutRow[] {
  const byModel = new Map<string, BulkProductReadiness[]>()
  for (const entry of readiness?.entries ?? []) if (entry.leftOutVariants?.length) byModel.set(entry.model.key, [...(byModel.get(entry.model.key) ?? []), entry])
  return [...byModel.values()].flatMap(entries => leftOutReasons(entries.flatMap(entry => entry.leftOutVariants!)).map(reason => rowOf(reason, connectionId, entries)))
}

export const leftOutOf = (readiness: BulkConnectionReadiness | undefined) => leftOutCount((readiness?.entries ?? []).flatMap(entry => entry.leftOutVariants ?? []))

function rowOf({ key, gap, text, skus }: LeftOutReason, connectionId: string, entries: readonly BulkProductReadiness[]): LeftOutRow {
  // The form opens on a card that has such a variant.
  const own = entries.filter(entry => entry.leftOutVariants!.some(item => item.code === gap.code && skus.includes(item.variantSku!)))
  const model: GapModel = { ...own[0].model, productIds: own.map(entry => entry.productId) }
  const title = serverGapTitle(gap)
  const row = { key: `left-out:${connectionId}:${model.key}:${key}`, model, title, text }
  if (gap.fix === 'PRODUCT_FIELD' || gap.fix === 'VARIANT_IMAGE') return { ...row, field: gap.field }
  if (gap.fix !== 'ATTRIBUTE_MAPPING' && gap.fix !== 'VALUE_MAPPING') return row
  return {
    ...row,
    mapping: {
      kind: 'field', key: row.key, connectionId, categoryId: own[0].categoryId ?? '', categoryName: own[0].categoryScopeName || own[0].categoryName || 'Kategori', fieldName: title, stale: false, detail: text,
      ...(gap.externalAttributeId ? { externalAttributeId: gap.externalAttributeId } : { unnamed: true }), ...(gap.valueName ? { value: gap.valueName } : {}), models: [model], issues: []
    }
  }
}
