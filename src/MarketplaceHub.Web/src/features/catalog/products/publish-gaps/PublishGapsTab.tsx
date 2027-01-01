import { Suspense, useCallback, useEffect, useMemo, useState } from 'react'
import { lazyPage } from '../../../../shared/lazy-page'
import { useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { hubApi } from '../../../../shared/api'
import { queryKeys } from '../../../../shared/api/query-keys'
import { useUnsavedChangesGuard } from '../../../../shared/draft-edits'
import { UiIcon } from '../../../../shared/components'
import { useCanSaveMappings } from '../../../elevated-role'
import { RrImagePreview } from '../../../../shared/ui/rr-components'
import type { LightboxImage, MarketplaceConnection, Product } from '../../shared'
import { bulkPublishPlatformName } from '../bulk-publish-status'
import type { BulkReadiness } from '../use-bulk-readiness'
import { collectPublishGaps, filterPublishGaps, noGaps, productGapsHolding, type GapFilter } from './collect-gaps'
import { GapFooter } from './GapFooter'
import { GapSide, MainHead, storeStatus, type SideItem } from './GapSide'
import type { GapStore, ModelPictures } from './GapParts'
import { GapSteps } from './GapSteps'
import { LeftOutVariants } from './LeftOutVariants'
import { leftOutOf, leftOutRows } from './left-out-gaps'
import { leftOutCountText } from '../../publication-left-out-variants'
import { count } from './gap-texts'
import { modelsHeld, productSteps, productsView, shownSteps, storeSteps, useSeenSteps, type ShownStep } from './gap-steps'
import { BrandMappingDialog } from '../../BrandMappingDialog'
import { CategoryFieldsFixWindow } from '../../CategoryFieldsFixWindow'
import { fieldFocus } from './field-focus'
import type { ConnectionGap, FieldMappingGap, GapModel, GapSummary, ProductFieldGap, VariantImageGap } from './gap-types'
import { useGapChoices } from './use-gap-choices'
import './publish-gaps.css'
import { messageOf } from '../../../../shared/message-of'

const FieldFillWindow = lazyPage(() => import('./FieldFillWindow'))
const VariantImageWindow = lazyPage(() => import('./VariantImageWindow'))
const ProductEditorWindow = lazyPage(() => import('../../product-editor/ProductEditorWindow'))

// "Eksikleri Gider" of the bulk publish window, step by step (owner, 18 Dec 2026, design A): the selected stores on the left with a plain
// status, the chosen store's steps on the right, numbered, each saving its own choices; what the products lack is filled once, under
// "Ürün Bilgileri". Nothing is chosen for the user. A field with no mapping opens the category fields window over this one; what a
// product lacks is asked for in the missing field window, or in the product's own form over this one where only that holds it; a
// product's picture opens large in the product list's own preview.
// The window keeps it mounted behind Platformlar (`active` false draws nothing), so its choices stay and the tab's count is there.
export default function PublishGapsTab({ active, readiness, connections, products, filter, onFilter, onSummary, onBack }: {
  active: boolean
  readiness: BulkReadiness
  connections: readonly Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>[]
  // The selected records the product list holds, for their pictures and titles.
  products: readonly Product[]
  filter: GapFilter
  onFilter: (filter: GapFilter) => void
  onSummary: (summary: GapSummary) => void
  onBack: () => void
}) {
  const { byConnection, done } = readiness
  const gaps = useMemo(() => done ? collectPublishGaps(byConnection, connections) : noGaps, [byConnection, connections, done])
  const stores = useMemo(() => gapStores(connections), [connections])
  const work = useGapChoices(gaps, readiness)
  const saving = Boolean(work.progress)
  useUnsavedChangesGuard(work.count > 0)
  // A save or a check asked for here is running: the choices hold still.
  const busy = saving || readiness.rechecking.size > 0
  // The catalog routes' write gate (owner, administrators, operations): the mappings and the variant pictures, whose save
  // (PUT files/product-media-reconcile) is one of those routes, as on the product's own page.
  const canSave = useCanSaveMappings()
  const client = useQueryClient()

  const views = useMemo(() => new Map([...stores.map(store => [store.id, storeSteps(gaps, store.id)] as const), [productsView, productSteps(gaps)] as const]), [gaps, stores])
  const seen = useSeenSteps(views, done)
  const { choices, changing } = work
  const shown = useMemo(() => new Map([...views].map(([view, live]) => [view, shownSteps(seen.get(view), live, {
    choices, changing, reading: view !== productsView && readiness.rechecking.has(view)
  })] as const)), [changing, choices, readiness.rechecking, seen, views])
  const stepsOf = useCallback((view: string): readonly ShownStep[] => shown.get(view) ?? [], [shown])
  const open = (view: string) => stepsOf(view).filter(step => step.state !== 'done')
  // The tab's count: each store's own steps left, and the products' steps once (a store's "Ürün Bilgisi" step is the same work).
  const total = stores.reduce((sum, store) => sum + open(store.id).filter(step => step.kind !== 'product' && step.kind !== 'images').length, 0) + open(productsView).length
  useEffect(() => { onSummary({ total: done ? total : 0, unsaved: work.count, saving }) }, [done, onSummary, saving, total, work.count])

  // The view on the right: the one pressed (or whose red pill was pressed on Platformlar), else the first that has something left, kept.
  const [pinned, setPinned] = useState('')
  const first = stores.find(store => open(store.id).length)?.id ?? (open(productsView).length ? productsView : stores[0]?.id ?? '')
  if (done && !filter && !pinned && first) setPinned(first)
  const selected = filter === productsView || stores.some(store => store.id === filter) ? filter : pinned || first

  const [lightbox, setLightbox] = useState<LightboxImage | null>(null)
  const pictures = useModelPictures(products, byConnection, setLightbox)
  const [fieldGap, setFieldGap] = useState<FieldMappingGap | null>(null)
  const [brandGap, setBrandGap] = useState<ConnectionGap | null>(null)
  // As it was when "Doldur" was pressed: the window keeps its models while the row behind it shrinks.
  const [filling, setFilling] = useState<ProductFieldGap | null>(null)
  // The product whose form is open on the gap's field.
  const [editing, setEditing] = useState<{ model: GapModel; field: string } | null>(null)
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
    } catch (reason) { setImageRead({ key: gap.key, error: `Ürün okunamadı: ${messageOf(reason, 'bağlantı hatası')}` }) }
  }

  if (!active) return null
  const store = stores.find(item => item.id === selected)
  const steps = stepsOf(selected)
  const allReady = done && total === 0 && gaps.waiting.length === 0 && work.count === 0
  const unreadOn = (id: string) => gaps.checks.some(check => check.storeIds.includes(id))
  const sideStores: SideItem[] = stores.map(item => ({
    ...item, status: storeStatus(stepsOf(item.id), !done || readiness.rechecking.has(item.id), { waiting: gaps.waiting.some(place => place.connectionId === item.id), unread: unreadOn(item.id), leftOut: leftOutOf(byConnection.get(item.id)) })
  }))
  // Why the chosen store is not called ready though no step of it is left.
  const held = sideStores.find(item => item.id === selected && !open(item.id).length && (item.status.tone === 'busy' || unreadOn(item.id)))?.status
  const productItem: SideItem | null = stepsOf(productsView).length ? { id: productsView, name: 'Ürün Bilgileri', status: productStatus(open(productsView), views.get(productsView) ?? []) } : null
  const name = store?.name ?? 'Ürün Bilgileri'
  const leftOut = done && store ? leftOutOf(byConnection.get(store.id)) : 0
  const leftOutAnywhere = done ? stores.reduce((sum, item) => sum + leftOutOf(byConnection.get(item.id)), 0) : 0
  const stepsDone = steps.filter(step => step.state === 'done').length
  const allReadyText = leftOutAnywhere ? `Zorunlu eksik yok, ${leftOutCountText(leftOutAnywhere)}` : 'Hepsi hazır'
  const sentence = !done ? 'Kontrol ediliyor…' : allReady ? allReadyText
    : steps.length ? `${store ? name : 'Ürün bilgileri'} için ${count(stepsDone)} / ${count(steps.length)} adım tamam` : held ? `${name}: ${held.text}` : `${name} için eksik yok`
  const status = work.progress ? `Kaydediliyor: ${count(work.progress.done)} / ${count(work.progress.total)}`
    : busy ? 'Yeniden kontrol ediliyor…' : canSave ? '' : 'Eşlemeleri yalnız sahip, yönetici ve operasyon rolleri kaydedebilir.'
  // Checks again what the view lists, and only that.
  const recheck = async () => {
    if (!store) return work.recheckListed(filterPublishGaps(gaps, productsView))
    if (leftOut) await readiness.recheckStore(store.id)
    // A record of the store that could not be read is read again with it.
    const own = filterPublishGaps(gaps, store.id)
    return work.recheckListed({ ...own, ...productGapsHolding(gaps, store.id), checks: [...own.checks, ...gaps.checks.filter(check => check.connectionId === null && check.storeIds.includes(store.id))] })
  }
  return <>
    <div className="product-publish-popup-body pg-body" role="tabpanel" id="bulk-publish-panel" aria-labelledby="bulk-publish-tab-gaps"><div className={`publish-gaps${allReady ? ' is-ready' : ''}`}>
      {!done ? <p className="pg-waiting is-alone" role="status"><UiIcon name="loader" size={14} />Yayın hazırlığı kontrol ediliyor: {count(readiness.checked)} / {count(readiness.total)} ürün</p>
        : <div className="pg-layout">
          <GapSide stores={sideStores} products={productItem} selected={selected} onSelect={onFilter} />
          <section className="pg-main" aria-label={name}>
            <MainHead name={name} platformCode={store?.platformCode}
              note={store ? steps.length ? undefined : held?.text ?? (leftOut ? 'Zorunlu eksik yok' : undefined) : 'Bir kez doldurun, tüm mağazalar için geçerli olur'} steps={steps} busy={busy} onRecheck={() => void recheck()} />
            {held?.tone === 'warning' && <p className="pg-waiting" role="status"><UiIcon name="alert" size={14} />
              Bazı kayıtlar okunamadı; eksikleri olup olmadığı bilinmiyor ve okunana kadar gönderilmezler. Yeniden Kontrol Et ile tekrar okunur, nedeni Ürün Bilgileri’nde yazar.</p>}
            {!held && !steps.some(step => step.state !== 'done') && <p className="pg-ready-line" role="status"><UiIcon name="circleCheck" size={18} />
              <span><b>{allReady && !leftOutAnywhere ? 'Hepsi hazır' : leftOut ? `${name} seçilebilir` : `${name} hazır`}</b>
                {leftOut ? 'Zorunlu eksik kalmadı; aşağıdaki varyantlar gönderilmeyecek.' : allReady ? 'Eksik kalmadı; mağazaları Platformlar sekmesinde seçip yayınlayın.' : 'Bu bölümde eksik kalmadı; soldan sıradakini seçin.'}</span></p>}
            <GapSteps key={selected} view={selected} steps={steps} store={store} stores={stores} gaps={gaps} work={work} canSave={canSave} busy={busy} pictures={pictures} imageRead={imageRead}
              onMapField={setFieldGap} onMapBrand={setBrandGap} onFill={setFilling} onEdit={(model, field) => setEditing({ model, field })} onAssign={gap => void openImages(gap)} onRetryStore={id => void readiness.recheckStore(id)}
              onRetryCheck={check => void work.recheckListed({ ...noGaps, checks: [check] })} />
            {leftOut > 0 && store && <LeftOutVariants rows={leftOutRows(byConnection.get(store.id), store.id)} variants={leftOut} canSave={canSave} busy={busy} pictures={pictures}
              onEdit={(model, field) => setEditing({ model, field })} onMapField={setFieldGap} />}
          </section>
        </div>}
    </div></div>
    <GapFooter sentence={sentence} status={status} unsaved={work.count} allReady={allReady} onBack={onBack} />
    {fieldGap && <CategoryFieldsFixWindow platformCode={stores.find(item => item.id === fieldGap.connectionId)?.platformCode ?? ''} connectionId={fieldGap.connectionId} categoryId={fieldGap.categoryId}
      items={fieldFocus(gaps, fieldGap)} gap={{ externalAttributeId: fieldGap.externalAttributeId, fieldName: fieldGap.unnamed ? undefined : fieldGap.fieldName, title: fieldGap.fieldName, detail: fieldGap.detail }}
      onClose={() => { setFieldGap(null); void readiness.recheckStore(fieldGap.connectionId) }} />}
    {brandGap?.brandId && <BrandMappingDialog connectionId={brandGap.connectionId} platformName={stores.find(item => item.id === brandGap.connectionId)?.name ?? ''} brandId={brandGap.brandId}
      onClose={() => setBrandGap(null)} onSaved={() => void readiness.recheckStore(brandGap.connectionId)} />}
    {filling && <Suspense fallback={null}><FieldFillWindow gap={filling} stores={stores} onSaved={outcome => void work.fieldFilled(filling, outcome)} onClose={() => setFilling(null)} /></Suspense>}
    {editing && <Suspense fallback={null}><ProductEditorWindow productId={editing.model.productIds[0]} field={editing.field}
      onClose={saved => { setEditing(null); if (saved) void readiness.recheckProducts(modelRecords(editing.model, byConnection)) }} /></Suspense>}
    {assigning && <Suspense fallback={null}><VariantImageWindow gap={assigning.gap} product={assigning.product} onSaved={outcome => void work.imagesAssigned(assigning.gap, outcome)} onClose={() => setAssigning(null)} /></Suspense>}
    {/* The product list's picture preview (ImageLightboxModal draws the same, with the model code under the title). */}
    {lightbox && <RrImagePreview title={lightbox.title} crumb={lightbox.modelCode ? `Model Kodu: ${lightbox.modelCode}` : undefined} sources={[lightbox.url]} onClose={() => setLightbox(null)} />}
  </>
}

// Every selected record of a model: its form writes what all its colour cards share.
function modelRecords(model: GapModel, byConnection: BulkReadiness['byConnection']) {
  const ids = [...byConnection.values()].flatMap(({ entries }) => entries.filter(entry => entry.model.key === model.key).map(entry => entry.productId))
  return [...new Set([...model.productIds, ...ids])]
}

// "2 ürün eksik": the models the products' own steps hold back; the records that could not be read apart ("2 eksik, 1 okunamadı").
function productStatus(open: readonly ShownStep[], live: Parameters<typeof modelsHeld>[0]): SideItem['status'] {
  const { models, unread } = modelsHeld(live)
  if (!open.length) return { tone: 'ok', text: 'Hazır' }
  return { tone: 'warning', text: !unread ? `${count(models)} ürün eksik` : models ? `${count(models)} eksik, ${count(unread)} okunamadı` : `${count(unread)} kayıt okunamadı` }
}

// A store goes by its platform's name, or by its own where two stores share a platform.
function gapStores(connections: readonly Pick<MarketplaceConnection, 'id' | 'platformCode' | 'displayName'>[]): GapStore[] {
  return connections.map(({ id, platformCode, displayName }) => {
    const name = bulkPublishPlatformName(platformCode)
    return { id, platformCode, name: connections.filter(other => other.platformCode === platformCode).length > 1 ? displayName || name : name }
  })
}

// A model's picture and title as the product list has them (the family gallery's first picture, as its row shows), else as the check read
// the record; read again when the check is.
function useModelPictures(products: readonly Product[], byConnection: BulkReadiness['byConnection'], open: (image: LightboxImage) => void): ModelPictures {
  return useMemo(() => {
    const listed = new Map(products.map(product => [product.id, product]))
    const known = new Map<string, { url: string | null; title: string }>()
    for (const { entries } of byConnection.values()) for (const { productId, title, picture } of entries) {
      if (known.has(productId)) continue
      const record = listed.get(productId)
      known.set(productId, { url: record?.familyImageUrl || record?.primaryImageUrl || record?.mediaUrls?.[0] || picture || null, title: (record?.title ?? title).trim() })
    }
    const first = <T,>(ids: readonly string[], read: (item: { url: string | null; title: string }) => T | null) => {
      for (const id of ids) { const item = known.get(id); const value = item ? read(item) : null; if (value) return value }
      return null
    }
    return { of: model => first(model.productIds, item => item.url), title: model => first(model.productIds, item => item.title || null) ?? '', open }
  }, [byConnection, open, products])
}
