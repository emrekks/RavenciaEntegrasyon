import { ProductCategoryFieldsDialog } from '../../../marketplace/mappings/MappingPages'
import { attributeMappingPlatform, mappingFocusItems } from '../../../marketplace/mappings/mapping-focus'
import type { FieldMappingGap, PublishGaps } from './gap-types'

// The category fields window over "Eksikleri Gider", on the field that has no mapping.
export default function FieldGapWindow({ gap, gaps, platformCode, onClose }: { gap: FieldMappingGap; gaps: PublishGaps; platformCode: string; onClose: () => void }) {
  const platform = attributeMappingPlatform(platformCode)
  return platform && <ProductCategoryFieldsDialog platformCode={platform} connectionId={gap.connectionId} localCategoryId={gap.categoryId} onClose={onClose} focus={{
    items: fieldFocus(gaps, gap), initialExternalAttributeId: gap.externalAttributeId, initialFieldName: gap.fieldName, missing: { title: gap.fieldName, detail: gap.detail }
  }} />
}

// The window marks every field of the category the selected products wait for, not only the one that was pressed.
function fieldFocus(gaps: PublishGaps, pressed: FieldMappingGap) {
  const inPlace = (gap: { connectionId: string }, categories: readonly string[]) => gap.connectionId === pressed.connectionId && categories.includes(pressed.categoryId)
  return mappingFocusItems([
    ...gaps.fields.filter(gap => inPlace(gap, [gap.categoryId])).flatMap(gap => gap.issues),
    ...gaps.values.filter(gap => inPlace(gap, gap.categoryIds)).map(gap => ({
      attribute: gap.fieldName, detail: `“${gap.valueLabel}” için değer eşlemesi yok.`, externalAttributeId: gap.externalAttributeId, localValueId: gap.localValueId
    }))
  ], [])
}
