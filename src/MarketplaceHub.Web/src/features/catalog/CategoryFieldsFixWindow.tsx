import { Suspense } from 'react'
import { lazyPage } from '../../shared/lazy-page'
import { attributeMappingPlatform, type MappingFocusItem } from '../marketplace/mappings/mapping-focus'

// The Eşleştirmeler page's "Kategori Alanları ve Değerleri" window, loaded with that page's code when a gap opens it.
const ProductCategoryFieldsDialog = lazyPage(() => import('../marketplace/mappings/MappingPages').then(module => ({ default: module.ProductCategoryFieldsDialog })))

// The one way a publish window opens a store category's fields: over itself, on the pressed gap's field, with the category's other
// gaps marked. Closing it leaves the publish window as it was; the opener reads its check again.
export function CategoryFieldsFixWindow({ platformCode, connectionId, categoryId, items, gap, onClose }: {
  platformCode: string
  connectionId: string
  categoryId: string
  items: MappingFocusItem[]
  gap: { externalAttributeId?: string; fieldName?: string; title: string; detail: string }
  onClose: () => void
}) {
  const platform = attributeMappingPlatform(platformCode)
  if (!platform || !categoryId) return null
  return <Suspense fallback={null}><ProductCategoryFieldsDialog platformCode={platform} connectionId={connectionId} localCategoryId={categoryId} onClose={onClose}
    focus={{ items, initialExternalAttributeId: gap.externalAttributeId, initialFieldName: gap.fieldName, missing: { title: gap.title, detail: gap.detail } }} /></Suspense>
}
