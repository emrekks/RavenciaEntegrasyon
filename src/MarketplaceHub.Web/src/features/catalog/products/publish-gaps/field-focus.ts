import { mappingFocusItems } from '../../../marketplace/mappings/mapping-focus'
import type { FieldMappingGap, PublishGaps } from './gap-types'

// The category fields window marks every field of the category the selected products wait for, not only the one that was pressed.
export function fieldFocus(gaps: PublishGaps, pressed: FieldMappingGap) {
  const inPlace = (gap: { connectionId: string }, categories: readonly string[]) => gap.connectionId === pressed.connectionId && categories.includes(pressed.categoryId)
  return mappingFocusItems([
    ...gaps.fields.filter(gap => inPlace(gap, [gap.categoryId])).flatMap(gap => gap.issues),
    ...gaps.values.filter(gap => inPlace(gap, gap.categoryIds)).map(gap => ({
      attribute: gap.fieldName, detail: `“${gap.valueLabel}” için değer eşlemesi yok.`, externalAttributeId: gap.externalAttributeId, localValueId: gap.localValueId
    }))
  ], [])
}
