import { Suspense, lazy, useMemo, useState } from 'react'
import { UiIcon } from '../../../../shared/components'
import { attributeMappingPlatform, mappingFocusItems } from '../../../marketplace/mappings/mapping-focus'
import { useCanSaveMappings } from '../../../elevated-role'
import { filterPublishGaps, productGapsHolding, productsFilter, type GapFilter } from './collect-gaps'
import { CategoryGaps } from './CategoryGaps'
import { ConnectionGaps } from './ConnectionGaps'
import { GapChips } from './GapChips'
import { GapFooter } from './GapFooter'
import type { GapStore } from './GapParts'
import { ProductGaps } from './ProductGaps'
import { ValueGaps } from './ValueGaps'
import { count } from './gap-texts'
import type { FieldMappingGap, PublishGaps } from './gap-types'
import type { GapWork } from './use-gap-choices'
import './publish-gaps.css'

const ProductCategoryFieldsDialog = lazy(() => import('../../../marketplace/mappings/MappingPages').then(module => ({ default: module.ProductCategoryFieldsDialog })))

// "Eksikleri Gider" of the bulk publish window (owner, 17 Dec 2026): what keeps the selected products off the stores, listed by cause
// for every store at once instead of product by product. Category and value mappings are chosen here and saved together; nothing is
// chosen for the user. A field with no mapping opens the category fields window over this one; what a product lacks opens the product
// in a tab of its own.
export default function PublishGapsTab({ gaps, stores, work, filter, onFilter, ready, checking, busy, onBack, onClose }: {
  gaps: PublishGaps
  stores: readonly GapStore[]
  work: GapWork
  filter: GapFilter
  onFilter: (filter: GapFilter) => void
  ready: { ready: number; records: number }
  // The first check of the selection is still running.
  checking: { checked: number; total: number } | null
  // A save or a check asked for here is running: the choices hold still.
  busy: boolean
  onBack: () => void
  onClose: () => void
}) {
  const canSave = useCanSaveMappings()
  const [fieldGap, setFieldGap] = useState<FieldMappingGap | null>(null)
  const view = useMemo(() => filterPublishGaps(gaps, filter), [filter, gaps])
  const store = stores.find(item => item.id === filter)
  const heldByProducts = store ? productGapsHolding(gaps, store.id) : 0
  const allReady = !checking && gaps.total === 0 && gaps.waiting.length === 0
  const platform = fieldGap ? attributeMappingPlatform(stores.find(item => item.id === fieldGap.connectionId)?.platformCode ?? '') : null

  return <div className="publish-gaps">
    {checking ? <p className="pg-waiting is-alone" role="status"><UiIcon name="loader" size={14} />Yayın hazırlığı kontrol ediliyor: {count(checking.checked)} / {count(checking.total)} ürün</p>
      : allReady ? <div className="pg-ready" role="status"><UiIcon name="circleCheck" size={28} /><strong>Hepsi hazır</strong><p>Eksik kalmadı; mağazaları Platformlar sekmesinde seçip yayınlayın.</p></div>
        : <>
          <GapChips gaps={gaps} stores={stores} filter={filter} onFilter={onFilter} />
          {view.categories.length > 0 && <CategoryGaps rows={view.categories} stores={stores} work={work} canSave={canSave} busy={busy} />}
          {view.values.length + view.fields.length + view.waiting.length > 0 && <ValueGaps gaps={view} stores={stores} work={work} canSave={canSave} busy={busy} onMapField={setFieldGap} />}
          <ProductGaps gaps={view} stores={stores} onOpened={work.productOpened} />
          {view.connections.length + view.checks.length > 0 && <ConnectionGaps gaps={view} stores={stores} busy={busy} onRetryStore={id => void work.recheckStore(id)}
            onRetryCheck={check => void work.recheckListed({ ...view, categories: [], values: [], fields: [], products: [], images: [], connections: [], checks: [check] })} />}
          {filter && view.total === 0 && !view.waiting.length && <p className="pg-waiting is-alone" role="status"><UiIcon name="check" size={14} />{store ? `${store.name} için eşleme eksiği kalmadı.` : 'Ürün bilgisi eksiği kalmadı.'}</p>}
          {store && heldByProducts > 0 && <p className="pg-also">{store.name} ayrıca {count(heldByProducts)} ürün bilgisi eksiğini bekliyor. <button type="button" onClick={() => onFilter(productsFilter)}>Ürün Bilgisini Göster</button></p>}
        </>}
    <GapFooter work={work} ready={ready} canSave={canSave} busy={busy} checking={Boolean(checking)} allReady={allReady} onRecheck={() => void work.recheckListed(view)} onBack={onBack} onClose={onClose} />
    {fieldGap && platform && <Suspense fallback={null}><ProductCategoryFieldsDialog platformCode={platform} connectionId={fieldGap.connectionId} localCategoryId={fieldGap.categoryId}
      focus={{ items: fieldFocus(gaps, fieldGap), initialExternalAttributeId: fieldGap.externalAttributeId, initialFieldName: fieldGap.fieldName, missing: { title: fieldGap.fieldName, detail: fieldGap.detail } }}
      onClose={() => { setFieldGap(null); void work.recheckStore(fieldGap.connectionId) }} /></Suspense>}
  </div>
}

// The window marks every field of the category the selected products wait for, not only the one that was pressed.
function fieldFocus(gaps: PublishGaps, pressed: FieldMappingGap) {
  const inPlace = (gap: { connectionId: string }, categories: readonly string[]) => gap.connectionId === pressed.connectionId && categories.includes(pressed.categoryId)
  return mappingFocusItems([
    ...gaps.fields.filter(gap => inPlace(gap, [gap.categoryId])).flatMap(gap => gap.issues),
    ...gaps.values.filter(gap => inPlace(gap, gap.categoryIds)).map(gap => ({ attribute: gap.fieldName, detail: `“${gap.valueLabel}” için değer eşlemesi yok.`, externalAttributeId: gap.externalAttributeId, localValueId: gap.localValueId }))
  ], [])
}
