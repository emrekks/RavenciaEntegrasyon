import { Suspense, lazy, useEffect, useMemo, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { hubApi } from '../../../../shared/api'
import { queryKeys } from '../../../../shared/api/query-keys'
import { useUnsavedChangesGuard } from '../../../../shared/draft-edits'
import { UiIcon } from '../../../../shared/components'
import { useCanSaveMappings } from '../../../elevated-role'
import type { MarketplaceConnection, Product } from '../../shared'
import { bulkPublishPlatformName } from '../bulk-publish-status'
import type { BulkReadiness } from '../use-bulk-readiness'
import { collectPublishGaps, filterPublishGaps, noGaps, productGapsHolding, productsFilter, readyRecords, type GapFilter } from './collect-gaps'
import { CategoryGaps } from './CategoryGaps'
import { ConnectionGaps } from './ConnectionGaps'
import { GapChips } from './GapChips'
import { GapFooter } from './GapFooter'
import type { GapStore } from './GapParts'
import { ProductGaps } from './ProductGaps'
import { ValueGaps } from './ValueGaps'
import { count } from './gap-texts'
import type { FieldMappingGap, GapSummary, ProductFieldGap, VariantImageGap } from './gap-types'
import { useGapChoices } from './use-gap-choices'
import './publish-gaps.css'

const FieldGapWindow = lazy(() => import('./FieldGapWindow'))
const FieldFillWindow = lazy(() => import('./FieldFillWindow'))
const VariantImageWindow = lazy(() => import('./VariantImageWindow'))

// "Eksikleri Gider" of the bulk publish window (owner, 17 Dec 2026): what keeps the selected products off the stores, listed by cause
// for every store at once instead of product by product. Category and value mappings are chosen here and saved together; nothing is
// chosen for the user. A field with no mapping opens the category fields window over this one; what a product lacks is asked for in
// the missing field window, or opens the product in a tab of its own where only its form holds it.
// The window keeps it mounted behind Platformlar (`active` false draws nothing), so its choices stay and the tab's count is there.
export default function PublishGapsTab({ active, readiness, connections, filter, onFilter, onSummary, onBack, onClose }: {
  active: boolean
  readiness: BulkReadiness
  connections: readonly Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>[]
  filter: GapFilter
  onFilter: (filter: GapFilter) => void
  onSummary: (summary: GapSummary) => void
  onBack: () => void
  onClose: () => void
}) {
  const { byConnection, done } = readiness
  const gaps = useMemo(() => done ? collectPublishGaps(byConnection, connections) : noGaps, [byConnection, connections, done])
  const ready = useMemo(() => readyRecords(byConnection, gaps, connections), [byConnection, connections, gaps])
  const stores = useMemo(() => gapStores(connections), [connections])
  const work = useGapChoices(gaps, readiness)
  const saving = Boolean(work.progress)
  useUnsavedChangesGuard(work.count > 0)
  useEffect(() => { onSummary({ total: gaps.total, unsaved: work.count, saving }) }, [gaps.total, onSummary, saving, work.count])
  // A save or a check asked for here is running: the choices hold still.
  const busy = saving || readiness.rechecking.size > 0
  // The catalog routes' write gate (owner, administrators, operations): the mappings and the variant pictures, whose save
  // (PUT files/product-media-reconcile) is one of those routes, as on the product's own page.
  const canSave = useCanSaveMappings()
  const client = useQueryClient()
  const [fieldGap, setFieldGap] = useState<FieldMappingGap | null>(null)
  // As it was when "Doldur" was pressed: the window keeps its models while the row behind it shrinks.
  const [filling, setFilling] = useState<ProductFieldGap | null>(null)
  // "Görsel Ata": the model is read again (the whole family, as its product page reads it), then its picture window opens over this one.
  const [imageRead, setImageRead] = useState<{ key: string; error?: string } | null>(null)
  const [assigning, setAssigning] = useState<{ gap: VariantImageGap; product: Product } | null>(null)
  const openImages = async (gap: VariantImageGap) => {
    const id = gap.model.productIds[0]
    setImageRead({ key: gap.key })
    try {
      const product = await client.fetchQuery({ queryKey: queryKeys.product(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getProductsById'>>(`/products/${id}`, { signal }), staleTime: 0, retry: false })
      setImageRead(null)
      setAssigning({ gap, product })
    } catch (reason) { setImageRead({ key: gap.key, error: `Ürün okunamadı: ${reason instanceof Error ? reason.message : 'bağlantı hatası'}` }) }
  }
  const view = useMemo(() => filterPublishGaps(gaps, filter), [filter, gaps])
  const store = stores.find(item => item.id === filter)
  const holding = store ? productGapsHolding(gaps, store.id) : null
  const held = holding ? holding.products.length + holding.images.length : 0
  const allReady = done && gaps.total === 0 && gaps.waiting.length === 0

  if (!active) return null
  return <>
    <div className="product-publish-popup-body pg-body" role="tabpanel" id="bulk-publish-panel" aria-labelledby="bulk-publish-tab-gaps"><div className={`publish-gaps${allReady ? ' is-ready' : ''}`}>
    {!done ? <p className="pg-waiting is-alone" role="status"><UiIcon name="loader" size={14} />Yayın hazırlığı kontrol ediliyor: {count(readiness.checked)} / {count(readiness.total)} ürün</p>
      : allReady ? <>
        <div className="pg-ready" role="status"><UiIcon name="circleCheck" size={28} /><strong>Hepsi hazır</strong><p>Eksik kalmadı; mağazaları Platformlar sekmesinde seçip yayınlayın.</p></div>
        {/* A category mapped to the wrong place is changed here too, whatever else is ready. */}
        {view.categories.length > 0 && <CategoryGaps rows={view.categories} stores={stores} work={work} canSave={canSave} busy={busy} />}
      </>
        : <>
          <GapChips gaps={gaps} stores={stores} filter={filter} onFilter={onFilter} />
          {view.categories.length > 0 && <CategoryGaps rows={view.categories} stores={stores} work={work} canSave={canSave} busy={busy} />}
          {view.values.length + view.fields.length + view.waiting.length > 0 && <ValueGaps gaps={view} stores={stores} work={work} canSave={canSave} busy={busy} onMapField={setFieldGap} />}
          <ProductGaps gaps={view} stores={stores} work={work} busy={busy} canAssign={canSave} imageRead={imageRead} onFill={setFilling} onAssign={gap => void openImages(gap)} />
          {view.connections.length + view.checks.length > 0 && <ConnectionGaps gaps={view} stores={stores} busy={busy} onRetryStore={id => void readiness.recheckStore(id)}
            onRetryCheck={check => void work.recheckListed({ ...view, categories: [], values: [], fields: [], products: [], images: [], connections: [], checks: [check] })} />}
          {store && view.total === 0 && !view.waiting.length && <p className="pg-also">{store.name} için yapılacak eşleme kalmadı{held > 0 ? '; ürünlerde şu eksikler var:' : '.'}</p>}
          {store && held > 0 && (view.total > 0 || view.waiting.length > 0
            ? <p className="pg-also">{store.name} ayrıca {count(held)} ürün bilgisi eksiğini bekliyor. <button type="button" onClick={() => onFilter(productsFilter)}>Ürün Bilgisini Göster</button></p>
            : <ProductGaps gaps={holding!} stores={stores} work={work} busy={busy} canAssign={canSave} imageRead={imageRead} onFill={setFilling} onAssign={gap => void openImages(gap)} />)}
          {filter === productsFilter && view.total === 0 && <p className="pg-also">Ürün bilgisi eksiği kalmadı.</p>}
        </>}
    </div></div>
    <GapFooter work={work} ready={ready} canSave={canSave} busy={busy} checking={!done} allReady={allReady} onRecheck={() => void work.recheckListed(view)} onBack={onBack} onClose={onClose} />
    {fieldGap && <Suspense fallback={null}><FieldGapWindow gap={fieldGap} gaps={gaps} platformCode={stores.find(item => item.id === fieldGap.connectionId)?.platformCode ?? ''}
      onClose={() => { setFieldGap(null); void readiness.recheckStore(fieldGap.connectionId) }} /></Suspense>}
    {filling && <Suspense fallback={null}><FieldFillWindow gap={filling} stores={stores} onSaved={outcome => void work.fieldFilled(filling, outcome)} onClose={() => setFilling(null)} /></Suspense>}
    {assigning && <Suspense fallback={null}><VariantImageWindow gap={assigning.gap} product={assigning.product} onSaved={outcome => void work.imagesAssigned(assigning.gap, outcome)} onClose={() => setAssigning(null)} /></Suspense>}
  </>
}

// A store goes by its platform's name, or by its own where two stores share a platform.
function gapStores(connections: readonly Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>[]): GapStore[] {
  return connections.map(({ id, platformCode, displayName }) => {
    const name = bulkPublishPlatformName(platformCode)
    return { id, platformCode, name: connections.filter(other => other.platformCode === platformCode).length > 1 ? displayName || name : name }
  })
}
