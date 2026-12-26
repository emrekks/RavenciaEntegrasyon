// Ürünler (/products).
import { Pager, pagerSummary } from '../../../shared/components/Pager'
import type { ApiResponse } from '../../../shared/api/generated/api-types'
import { readProductListPage, type ProductListItem } from '../product-list-item'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { memo, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type FocusEvent } from 'react'
import { lazyPage } from '../../../shared/lazy-page'
import { platformDisplayNames, platformDisplayOrder, takesSaleStatus } from '../../../shared/platform-names'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll, loadAllPages } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { CardBackgroundIcon, StickyActionBar, TitleHint, useDockHost, useConfirmDialog } from '../../../shared/components'
import { CountUp } from '../../../shared/components/CountUp'
import { productStatusLabel } from '../../../shared/status-labels'
import { RrAnchor, RrColumnPop, RrError, RrFilterCard, RrHeadCell, RrIcon, RrLoading, RrLogo, RrModal, RrPageSize, RrRing, RrThumb, titleTr, type RingTone } from '../../../shared/ui/rr-components'
import { appendNotification, noticeRecord, notificationError, productNotificationSubject, type NotificationContext } from '../../../shared/notifications'
import { productPlatformMarkTone, productPlatformWaits } from '../product-platform-status'
import { platformMarkText, unmatchedOnSale, unmatchedVariants } from '../platform-mark-text'
import { productPlatformDisplayLabel, productPlatformDisplayState, withProductPlatformSaleState, withProductPlatformWork } from '../product-platform-status'
import { readStickySort, rememberSort, storedPageSize } from '../../../shared/sticky-sort'
import { nextProductCatalogSort, parseProductCatalogSort, productCatalogSortOptions, productCatalogSortValue, type ProductCatalogSort } from '../product-catalog-sorting'
import { productSyncLabel, productSyncPercent } from '../product-sync-progress'
import { activeProductSyncJobs as filterActiveProductSyncJobs, productSyncJobsPath, settleTrackedProductSyncJobs, splitProductImportStarts, trackProductSyncJobs } from '../product-sync-tracking'
import { productImportConnection, singleProductLookupHint, singleProductLookupLabel } from '../product-import-platforms'
import { MappingPreviewChoice } from './MappingPreviewChoice'
import { mappingStart, mappingStartWords, productImportChoiceSummary, productImportModeDescription, productImportNeedsChoice, productImportOptionVisibility as getProductImportOptionVisibility, productImportPreviewsMapping, productImportWritesContent, updateExistingHint, type PriceImportPreview, productImportWritesPriceStock, productImportOverwriteConfirmation, productImportStartedMessage, type ProductImportMethod, type ProductImportMode } from '../product-import-options'
import { ProductPlatformFilterPop } from './ProductPlatformFilterPop'
import { QUICK_EDIT_SYNC_KEYS } from '../quick-price-edit'
import { bulkStatusPlan, bulkStatusResultMessage, runInChunks } from '../bulk-status-run'
import { requiredFieldsSkipNotice, type RequiredFieldsSkipped } from '../required-fields-skip'
import { ViewTabsWithMore, viewTabLabel } from '../../../shared/view-tabs'
import { PendingRows, useProgressiveRows } from '../../../shared/progressive-rows'
import { ProductPriceCell } from './ProductPriceCell'
import { readUrlNumber, readUrlText, useListUrlSync } from '../../../shared/list-url-state'
import { useListRowsState, useProductListPager } from './use-product-list-pager'
import { useListSelection } from '../../../shared/list/useListSelection'
import { useLacksElevatedRole } from '../../elevated-role'
import { ProductTransferDialog } from './ProductTransferDialog'
import { ModelCodeCopy } from './ModelCodeCopy'
import { productGroupImage } from './product-group-image'
import { productDeleteJobNote, productDeleteListing, productDeleteMoreText, productDeleteResultMessage, type ProductDeleteResponse } from './product-delete-text'
import { loadQuickEditProducts } from './quick-edit-products'
import { PlatformSaleMark } from './PlatformSaleMark'
import { openSaleRequest, saleChoices, saleRequestLine } from './sale-request'
import type { SaleIntent } from './ProductSaleFlow'
import { linkWaitMinutes } from './link-wait'
import { useSaleIntent } from './use-sale-intent'
import { useStableHandlers } from '../../../shared/use-stable-handlers'
import { bulkSelectionContext } from './bulk-selection'
import { bulkPlatformUpdateMenuState } from './bulk-platform-update'
import { isProductUpdateConnection } from '../platform-update-targets'
import { ProductVariantCell } from './ProductVariantCell'
import { keepVariantTip } from './variant-tip'
import { scheduleDeferredPrefetch } from './deferred-prefetch'
import { ProductQuickEditModal, type QuickEditMode } from './ProductQuickEditModal'
import { ProductFilterBulk, ProductSelectionMega, ProductSelectionPhone } from './ProductSelectionBar'
import type { BulkHandlers, BulkScope } from './bulk-actions'
import { selectionModelGroups, type BulkTarget } from './bulk-selection'
import { BulkStatusModal, type BulkStatusRequest } from './BulkStatusModal'
// Loaded with the editor's stylesheet only when a bulk publication opens, like a row's publish popup.
const BulkPublishDialog = lazyPage(() => import('./BulkPublishDialog').then(module => ({ default: module.BulkPublishDialog })))
const BulkPlatformUpdateDialog = lazyPage(() => import('./BulkPlatformUpdateDialog').then(module => ({ default: module.BulkPlatformUpdateDialog })))
const BulkFieldDialog = lazyPage(() => import('./BulkFieldDialog').then(module => ({ default: module.BulkFieldDialog })))
// Fiyat / Stok Düzenle over a whole filter: one rule for every variant in place of the quick edit's matrix.
const FilterPriceStockWindow = lazyPage(() => import('./FilterPriceStockWindow').then(module => ({ default: module.FilterPriceStockWindow })))
const StockResendDialog = lazyPage(() => import('./StockResendDialog').then(module => ({ default: module.StockResendDialog })))
const ProductSaleFlow = lazyPage(() => import('./ProductSaleFlow').then(module => ({ default: module.ProductSaleFlow })))
const LowStockDetailsModal = lazyPage(() => import('./LowStockDetailsModal').then(module => ({ default: module.LowStockDetailsModal })))
// Pazaryeriyle Karşılaştır: İşlem Takibi's comparison start window for the chosen products' models (a small entry; the window loads behind it).
const ProductComparison = lazyPage(() => import('../../operations/ProductComparisonEntry'))
// The menu item of the window (the same text as stock-resend.ts stockResendMenuLabel, kept here so the list's chunk does not carry that module).
const stockResendMenuLabel = 'Stok ve Fiyatı Gönder'
import { cardCountText, toneAbove } from '../../../shared/metric-value'
import { useMetricSource } from '../../marketplace/use-metric-source'
import { ImageLightboxModal, LightboxImage, MarketplaceConnection, Product, Variant, isProductPublicationConnection } from '../shared'
import { ProductRowTags } from './ProductRowTags'
import { ProductSearchField } from './ProductSearchField'
import { ProductTagFilterField, TagSelectAllLink } from './ProductTagFilterField'
import { appendTagParams } from './product-tags'
import { ListEmptyState } from '../../../shared/components/EmptyState'
import { connectionQueries, queryKeys } from '../../../shared/api/query-keys'
import { groupByFamily, productFamilyKey } from './product-family-key'
import { productStatusOptions, productStatusTabs, productStockOptions } from './product-list-filter-options'

const productSortValues = productCatalogSortOptions.map(option => option[0])
// B14B review: a role below the owner and administrators may delete a plain draft only (no marketplace link, offer, stock
// movement or order). The list tells what it can (a draft on no platform, without stock); the server decides the rest and
// says why it refuses.
const looksPlainDraft = (product: Product | undefined) =>
  product?.status === 'DRAFT' && !product.activePlatforms?.length && (product.platformStatuses ?? []).every(state => !state.matchedVariantCount) && !product.totalStock
type ProductListFilters = { search: string; status: string; platform: string; stock: string; sort: string; tags?: string }
type ProductSyncJob = ApiAnswer<'getJobs'>[number]
const isProductImportConnection = productImportConnection
type ProductGroup = {
  id: string
  primary: Product
  products: Product[]
  variants: Array<{ product: Product; variant: Variant }>
}
// One card per model family: brand + model code, by the server's key (another brand's cards with the same code stay apart).
function productRowsAsCards(products: Product[]): ProductGroup[] {
  return groupByFamily(products).map(({ id, members }) => ({
    id,
    primary: members[0],
    products: members,
    variants: members.flatMap(product => product.variants.map(variant => ({ product, variant })))
  }))
}
// The list's filters as GET /products reads them (the page and the sort apart): the page read and Tümünü Seç ask the same.
function productFilterParams(filters: ProductListFilters) {
  const params = new URLSearchParams()
  if (filters.search) params.set('search', filters.search)
  if (filters.status) params.set('status', filters.status)
  if (filters.platform) params.set('platforms', filters.platform)
  if (filters.stock) params.set('stock', filters.stock)
  appendTagParams(params, filters.tags)
  return params
}
async function fetchProductPage(limit: number, filters: ProductListFilters, after: string | null, signal?: AbortSignal) {
  const params = productFilterParams(filters)
  params.set('limit', String(limit))
  if (after) params.set('after', after)
  if (filters.sort) params.set('sort', filters.sort)
  // GET /products leaves a row's null members out (ProductListJson): readProductListPage reads each row as the card it
  // is, the left-out members as the null they stood for (product-list-item.ts, the list's one boundary).
  return hubPoll<ApiResponse<'getProducts'>>(`/products?${params.toString()}`, { signal }).then(readProductListPage)
}
// The editor's publish step, loaded only when a row's "Platformlarda Yayınla" opens it in a popup.
const ProductPublishPopup = lazyPage(() => import('../product-editor/ProductEditorPages').then(module => ({ default: module.ProductPublishPopup })))

// What a row's buttons do, given its group: one object for the page's life (ProductsPage keeps it pointing at the
// latest handlers), so a row draws again only when its own group, picture priority or selection changes, not on every
// render of the page (a keystroke in a window the page holds, a window opening, a toast).
type ProductRowActions = {
  select: (group: ProductGroup) => void
  quickEdit: (group: ProductGroup, mode: QuickEditMode) => void
  imageClick: (url: string, title: string, modelCode?: string) => void
  remove: (group: ProductGroup) => void
  duplicate: (group: ProductGroup) => void
  setStatus: (group: ProductGroup, status: 'ACTIVE' | 'ARCHIVED') => void
  publish: (productId: string) => void
  resendStock: (group: ProductGroup) => void
  update: (group: ProductGroup) => void
  /** One marketplace from a mark's menu, or (no platform) the window that lists every marketplace for the row's model. */
  sale: (group: ProductGroup, platformCode?: string, close?: boolean, link?: SaleIntent['link']) => void
  /** A stock saved in the row's variant table: the lists are read again, and the result is told as a quick edit's is. */
  stockSaved: () => Promise<unknown>
  toast: (title: string, message: string, kind: 'success', context?: NotificationContext) => void
}
const ProductColorRows = memo(function ProductColorRows({ group, priority, selected, actions, elevatedDenied = false, updateConnections }: { group: ProductGroup; priority?: boolean; selected: boolean; actions: ProductRowActions; elevatedDenied?: boolean; updateConnections: readonly MarketplaceConnection[] }) {
  const onSelect = () => actions.select(group); const onQuickEdit = (mode: QuickEditMode) => actions.quickEdit(group, mode); const onImageClick = actions.imageClick
  const onDelete = () => actions.remove(group); const onDuplicate = () => actions.duplicate(group); const onSetStatus = (status: 'ACTIVE' | 'ARCHIVED') => actions.setStatus(group, status); const onPublish = actions.publish; const onResendStock = () => actions.resendStock(group); const onSaleWindow = () => actions.sale(group); const onUpdate = () => actions.update(group)
  const navigate = useNavigate()
  const product = group.primary
  const platformStatuses = group.products.flatMap(item => item.platformStatuses ?? [])
  const platformStatusAggregates = new Map<string, { platform: string; platformCode: string; statuses: string[]; matchedVariantCount: number; variantCount: number; isChecking: boolean; onSale: number; offSale: number; offSaleStockZero: number; reasons: Record<string, number>; rejectionReason: string | null; missing: number; rejected: number; pending: number; resubmitted: number; updating: number; review: number; listedActive: number; unlinked: number; notHeld: number }>()
  for (const item of platformStatuses) {
    const platform = item.platform?.trim() || 'Platform'
    const upperName = platform.toUpperCase()
    const platformCode = item.platformCode?.trim().toUpperCase() || ['SHOPIFY', 'HEPSIBURADA', 'TRENDYOL', 'N11', 'PAZARAMA'].find(code => upperName.includes(code)) || (upperName.replace(/\s/g, '').includes('PTTAVM') ? 'PTTAVM' : 'UNKNOWN')
    const key = `${platformCode}:${platform}`
    const current = platformStatusAggregates.get(key)
    if (current) {
      current.statuses.push(item.status)
      current.matchedVariantCount += item.matchedVariantCount ?? 0
      current.variantCount += item.variantCount ?? 0
      current.isChecking ||= Boolean(item.isChecking)
      current.onSale += item.onSaleVariantCount ?? 0
      current.offSale += item.offSaleVariantCount ?? 0
      current.offSaleStockZero += item.offSaleStockZeroVariantCount ?? 0
      for (const [reason, count] of Object.entries(item.offSaleReasonCounts ?? {})) current.reasons[reason] = (current.reasons[reason] ?? 0) + count
      current.rejectionReason ??= item.rejectionReason?.trim() || null
      current.missing += item.missingVariantCount ?? 0
      current.rejected += item.rejectedVariantCount ?? 0
      current.pending += item.pendingVariantCount ?? 0
      current.resubmitted += item.resubmittedVariantCount ?? 0
      current.updating += item.updatingVariantCount ?? 0
      current.review += item.reviewVariantCount ?? 0
      current.listedActive += item.listedActiveVariantCount ?? 0
      current.unlinked += item.unlinkedVariantCount ?? 0
      current.notHeld += item.unlinkedByLookupVariantCount ?? 0
    } else {
      platformStatusAggregates.set(key, { platform, platformCode, statuses: [item.status], matchedVariantCount: item.matchedVariantCount ?? 0, variantCount: item.variantCount ?? 0, isChecking: Boolean(item.isChecking), onSale: item.onSaleVariantCount ?? 0, offSale: item.offSaleVariantCount ?? 0, offSaleStockZero: item.offSaleStockZeroVariantCount ?? 0, reasons: { ...item.offSaleReasonCounts }, rejectionReason: item.rejectionReason?.trim() || null, missing: item.missingVariantCount ?? 0, rejected: item.rejectedVariantCount ?? 0, pending: item.pendingVariantCount ?? 0, resubmitted: item.resubmittedVariantCount ?? 0, updating: item.updatingVariantCount ?? 0, review: item.reviewVariantCount ?? 0, listedActive: item.listedActiveVariantCount ?? 0, unlinked: item.unlinkedVariantCount ?? 0, notHeld: item.unlinkedByLookupVariantCount ?? 0 })
    }
  }
  const platformCards = [...platformStatusAggregates.entries()].map(([, item]) => {
    // The dot and the tooltip read the same counts: a variant still refused is red, one sent again or a card being
    // updated is "processing" until the marketplace answers (withProductPlatformWork).
    const publicationState = withProductPlatformWork(productPlatformDisplayState(item.statuses, item.isChecking, item.matchedVariantCount, item.variantCount), item)
    const publicationLabel = productPlatformDisplayLabel(item.platform, item.statuses, item.matchedVariantCount, item.variantCount, publicationState, item.rejectionReason, item.pending)
    // The sale state goes over the publication state (a stock of 0 is never a closure; see withProductPlatformSaleState).
    // Cut by the owner and nothing else there: said as such, not as a product that was never matched.
    const { state, label: saleLabel } = withProductPlatformSaleState(item.platform, publicationState, publicationLabel, { matched: item.matchedVariantCount, variantCount: item.variantCount, onSale: item.onSale, offSale: item.offSale, offSaleStockZero: item.offSaleStockZero, reasons: item.reasons })
    const label = item.unlinked > 0 && state === 'inactive' && item.matchedVariantCount === 0 ? `${item.platform}: Bağlantısı Koparıldı` : saleLabel
    // The tooltip breaks the group's variants down by state (owner, 14 Nov 2026); the dot keeps the state's colour.
    const breakdown = { variantCount: item.variantCount, matched: item.matchedVariantCount, missing: item.missing, onSale: item.onSale, offSale: item.offSale, offSaleStockZero: item.offSaleStockZero, rejected: item.rejected, pending: item.pending, resubmitted: item.resubmitted, updating: item.updating, review: item.review, listedActive: item.listedActive, unlinked: item.unlinked }
    const tone = productPlatformMarkTone(state, productPlatformWaits(item.statuses, item.pending), item.matchedVariantCount, item.variantCount)
    return { platform: item.platform, platformCode: item.platformCode, label, breakdown, unmatched: unmatchedOnSale(group.products, item.platform) ?? unmatchedVariants(breakdown), reason: item.rejectionReason, tone,
      counts: { matched: item.matchedVariantCount, onSale: item.onSale, offSale: item.offSale, offSaleStockZero: item.offSaleStockZero, missing: item.missing, unlinked: item.unlinked, notHeld: item.notHeld } }
  })
  const totalStock = group.products.reduce((sum, item) => sum + item.totalStock, 0)
  const statuses = new Set(group.products.map(item => item.status))
  const status = statuses.size === 1 ? product.status : 'MIXED'
  const statusLabel = productStatusLabel(status)
  const modelCode = group.products.map(item => item.modelCode).find(value => value?.trim()) ?? '—'
  const modelImage = productGroupImage(group)
  // Every marketplace is listed, those without a match grey. The dot is green when every variant is live or connected
  // there, yellow when incomplete with nothing on its way (partly live, partly closed to sale, some variants unmatched),
  // pulsing blue only while something waits for the marketplace's approval or answer, orange when archived or closed to
  // sale (Satışa Kapalı), red when refused, failed, gone there, blacklisted or locked (productPlatformMarkTone).
  const onSale = group.products.some(item => item.status === 'ACTIVE')
  const platformMarks = platformDisplayOrder.map(code => {
    const card = platformCards.find(item => item.platformCode === code)
    const name = platformDisplayNames[code]
    // The store's own name opens the label; the mark already carries the marketplace's.
    const label = !card ? `${name}: Ürün Eşleşmesi Bulunamadı` : card.label.startsWith(card.platform) ? `${name}${card.label.slice(card.platform.length)}` : card.label
    const asked = openSaleRequest(platformStatuses, code)
    const tip = [platformMarkText(name, label, card?.breakdown ?? null, card?.reason, card?.tone), asked && saleRequestLine(name, asked)].filter(Boolean).join('\n')
    const sale = takesSaleStatus(code) && !elevatedDenied ? saleChoices(name, card?.counts ?? { matched: 0, onSale: 0, offSale: 0 }, onSale) : undefined
    return { code, name, state: card?.tone ?? 'none', tip, sale, lost: card?.counts.missing, unlinked: card?.counts.unlinked, notHeld: card?.counts.notHeld, unmatched: card ? card.unmatched : group.variants.length,
      // Only an open, verified connection has a card.
      matchBlocked: !card ? `${name} bağlantısı kapalı ya da doğrulanmamış.` : onSale ? undefined : 'Önce ürünü panelde satışa aç.' }
  })
  const [ringTone, ringProgress] = ({ ACTIVE: ['ok', 1], DRAFT: ['prog', 0.3], ARCHIVED: ['off', 0], MIXED: ['bad', 0.66] } as Record<string, [RingTone, number]>)[status] ?? ['off', 0]
  const statusLabelText = status === 'MIXED' ? 'Hatalı' : titleTr(statusLabel)
  // A draft is completed in its editor (its Kaydet puts it on sale) and is never published as it is: no Platformlarda
  // Yayınla or Satışa Aç here.
  const draft = status === 'DRAFT'
  // Deleting for good: the owner and administrators any card, other roles a plain draft only (B14B review).
  const deleteDenied = elevatedDenied && !group.products.every(looksPlainDraft)
  // Ürün Bilgilerini Güncelle has the selection bar's own state for this one card (bulkPlatformUpdateMenuState): off, with its reason, while no product of it is on a store that takes an update.
  const updateState = bulkPlatformUpdateMenuState(group.products, updateConnections)
  const menuItems: Array<['edit' | 'export' | 'price' | 'dup' | 'on' | 'off' | 'trash' | 'stock' | 'refresh', string, () => void, string?, boolean?, string?] | 'hr'> = draft
    ? [['edit', 'Taslağı Tamamla', () => navigate(`/products/${product.id}`)], ['dup', 'Yeni Ürün Olarak Oluştur', onDuplicate], 'hr', ['trash', group.products.length > 1 ? 'Ürün Grubunu Sil' : 'Ürünü Sil', onDelete, 'rr-danger', deleteDenied]]
    : [['edit', 'Ürünü Düzenle', () => navigate(`/products/${product.id}`)], ['dup', 'Yeni Ürün Olarak Oluştur', onDuplicate], 'hr', ['export', 'Platformlarda Yayınla', () => onPublish(product.id)], ['refresh', 'Ürün Bilgilerini Güncelle', onUpdate, undefined, updateState.disabled, updateState.detail], ['stock', stockResendMenuLabel, onResendStock, undefined, elevatedDenied], ['on', 'Satış Durumunu Güncelle', onSaleWindow, undefined, elevatedDenied], 'hr', status === 'ACTIVE' ? ['off', 'Satışa Kapat', () => onSetStatus('ARCHIVED')] : ['on', 'Satışa Aç', () => onSetStatus('ACTIVE')], 'hr', ['trash', group.products.length > 1 ? 'Ürün Grubunu Sil' : 'Ürünü Sil', onDelete, 'rr-danger', deleteDenied]]
  // Phones select a card only through its round checkbox; a hold or a tap elsewhere on the card no longer selects it.
  return <tr className={selected ? 'rr-sel' : undefined}>
    <td className="rr-wide"><div className="rr-prodcell"><input type="checkbox" className="rr-cb" aria-label={`${product.title} ürün grubunu seç`} checked={selected} onChange={onSelect} /><RrThumb src={modelImage} alt={product.title} priority={priority} onOpen={modelImage ? () => onImageClick(modelImage, product.title, modelCode === '—' ? undefined : modelCode) : undefined} /><div><b title={product.title}>{product.title}</b><small><b className="rr-num" title="Model Kodu">{modelCode}</b>{modelCode !== '—' && <ModelCodeCopy value={modelCode} />}</small><ProductRowTags cards={group.products} title={product.title} /></div></div></td>
    <td className="rr-mid" data-l="Varyant"><ProductVariantCell title={product.title} productId={product.id} variants={group.variants.map(item => item.variant)} modelCode={modelCode} onSaved={actions.stockSaved} onResult={actions.toast} /></td>
    <ProductPriceCell products={group.products} variants={group.variants.map(item => item.variant)} title={product.title} currency={product.currency} onQuickEdit={() => onQuickEdit('price')} />
    <td className="rr-mid" data-l="Stok"><button type="button" className={`rr-qbtn${totalStock === 0 ? ' rr-zero' : ''}`} title="Stoğu hızlı düzenle" aria-label={`${product.title}: stoğu düzenle`} onClick={() => onQuickEdit('stock')}><b className="rr-num">{totalStock}</b><small>{totalStock === 0 ? 'Stoksuz' : 'adet'}</small></button></td>
    <td className="rr-mid" data-l="Platform Durumu"><div className="rr-pmarks">{platformMarks.map(mark =>
      <PlatformSaleMark key={mark.code} mark={mark} productIds={group.products.map(product => product.id)} onSale={code => actions.sale(group, code)} onLink={(code, link) => actions.sale(group, code, undefined, link)}
        retryWait={code => linkWaitMinutes(group.products.map(product => product.id), code)} />)}</div></td>
    <td className="rr-mid" data-l="Durum"><RrRing tone={ringTone} progress={ringProgress} label={statusLabelText} /></td>
    <td className="rr-mid" data-l="İşlemler"><div className="rr-actcell"><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="menu" aria-expanded={open} onClick={toggle}><span>İşlemler</span><RrIcon name="chev" /></button>}>{close => <div className="rr-menu" role="menu" aria-label={`${product.title} işlemleri`}>{menuItems.map((entry, index) => entry === 'hr' ? <hr key={`hr-${index}`} /> : <button key={entry[1]} type="button" role="menuitem" className={entry[3] || undefined} disabled={entry[4]} title={entry[4] ? (entry[5] ?? (entry[0] === 'trash' ? 'Satışa açılmış ürünü yalnız hesap sahibi ve yöneticiler silebilir; taslakları silebilirsiniz.' : 'Yalnız hesap sahibi ve yöneticiler gönderebilir.')) : undefined} onClick={() => { close(); entry[2]() }}><RrIcon name={entry[0]} />{entry[1]}</button>)}</div>}</RrAnchor><Link className="rr-btn rr-link" to={`/products/${product.id}`}>Düzenle <RrIcon name="open" /></Link></div></td>
  </tr>
})
type ProductDeleteRequest = {
  productIds: string[]
  product?: Product
  title: string
  description: string
  listing: ReturnType<typeof productDeleteListing>
}
function ProductDeleteConfirmModal({ request, deleting, onClose, onConfirm }: { request: ProductDeleteRequest; deleting: boolean; onClose: () => void; onConfirm: () => void }) {
  const isGroup = request.productIds.length > 1
  // The publication and price/stock jobs still waiting for these products: the delete cancels them.
  const preview = useQuery({
    queryKey: queryKeys.productDeletePreview(request.productIds),
    queryFn: async ({ signal }) => {
      let pendingJobCount = 0
      for (let index = 0; index < request.productIds.length; index += 500)
        pendingJobCount += (await hubApi<ApiAnswer<'postProductsDeletePreview'>>('/products/delete-preview', { method: 'POST', read: true, body: JSON.stringify({ productIds: request.productIds.slice(index, index + 500) }), signal })).pendingJobCount
      return pendingJobCount
    },
    staleTime: 0
  })
  const jobNote = productDeleteJobNote(preview.data)
  return <RrModal crumb="Katalogdan Sil" title={isGroup ? 'Ürün Grubunu Sil' : 'Ürünü Sil'} desc="Bu işlem ürünü panelin kataloğundan kalıcı olarak kaldırır ve geri alınamaz. Sipariş geçmişi korunur; pazaryeri ilanı otomatik olarak silinmez." size="sm" locked={deleting} onClose={onClose} foot={<><span className="rr-note" /><button type="button" className="rr-btn" onClick={onClose} disabled={deleting}>Vazgeç</button><button type="button" className="rr-btn rr-solid" onClick={onConfirm} disabled={deleting}><RrIcon name="trash" />{deleting ? 'Siliniyor…' : isGroup ? `${request.productIds.length} Kaydı Sil` : 'Kalıcı Olarak Sil'}</button></>}>
    <div className="rr-callout rr-danger"><RrIcon name="alert" /><span><b>{request.title}</b><br />{request.description}</span></div>
    <ul className="rr-del-list" aria-label="Silinecek ürünler">
      {request.listing.shown.map(item => <li key={item.id}><span title={item.title}>{item.title}</span><small>{item.modelCode ? `Model Kodu: ${item.modelCode}` : 'Model kodu yok'}</small></li>)}
      {request.listing.moreCount > 0 && <li className="rr-del-more">{productDeleteMoreText(request.listing.moreCount)}</li>}
    </ul>
    <p className="rr-lead">Devam ederseniz bu kayıtların varyant, stok, fiyat ve platform eşleşmeleri ile stok geçmişi (sipariş ve iade stok hareketleri, rezervasyonlar) silinir; siparişler ve iadeler kalır.</p>
    {jobNote && <p className="rr-lead" role="note">{jobNote}</p>}
  </RrModal>
}
const productPageSizes = [20, 50, 100]
// The list state a products address carries (W16); the page's cursor goes with it, so page 3 opens as page 3.
function productListFromUrl(params: URLSearchParams) {
  const filters: ProductListFilters = { search: readUrlText(params, 'q'), status: readUrlText(params, 'status'), platform: readUrlText(params, 'platform'), stock: readUrlText(params, 'stock'), tags: readUrlText(params, 'tags'), sort: productCatalogSortValue(parseProductCatalogSort(params.has('sort') ? readUrlText(params, 'sort') : readStickySort('products', productSortValues))) }
  const pageSize = readUrlNumber(params, 'size', storedPageSize('products', productPageSizes, 20), productPageSizes)
  const after = readUrlText(params, 'after')
  const pageNumber = after ? readUrlNumber(params, 'page', 1) : 1
  return { filters, pageSize, pageNumber, pageCursors: pageNumber > 1 ? { [pageNumber]: after } : {} }
}

// The table scrolls sideways inside its wrapper when the window is narrower than it (owner, 16 Dec 2026). A control reached
// with the keyboard that lies partly outside the wrapper is brought whole into view: the browser itself only scrolls to a
// control that is wholly outside. Sideways only; a pointer click moves nothing.
function revealFocusedInTable(event: FocusEvent<HTMLDivElement>) {
  const wrap = event.currentTarget
  const target = event.target
  if (wrap.scrollWidth <= wrap.clientWidth || !(target instanceof HTMLElement) || !target.matches(':focus-visible')) return
  const box = wrap.getBoundingClientRect()
  const own = target.getBoundingClientRect()
  const gap = 12
  if (own.right > box.right) wrap.scrollLeft += own.right - box.right + gap
  else if (own.left < box.left) wrap.scrollLeft -= box.left - own.left + gap
}

// Tüm Ürünler and Satışa Açık come from the summary, which counts colour cards; Taslak and Satışa Kapalı are the list's totals: models.
const tabUnit = (value: string) => value === '' || value === 'ACTIVE' ? 'Renk kartı sayısı' : 'Model sayısı'

export function ProductsPage() {
  const lacksElevatedRole = useLacksElevatedRole()
  const [searchParams] = useSearchParams()
  const [initialList] = useState(() => productListFromUrl(searchParams))
  const [trackedProductImportJobIds, setTrackedProductImportJobIds] = useState<string[]>([])
  const [confirmImport, confirmImportDialog] = useConfirmDialog()
  const client = useQueryClient(); const navigate = useNavigate(); const [search, setSearch] = useState(initialList.filters.search); const [searchFilter, setSearchFilter] = useState(initialList.filters.search); const [status, setStatus] = useState(initialList.filters.status); const [platform, setPlatform] = useState(initialList.filters.platform); const [stock, setStock] = useState(initialList.filters.stock); const [selectedProductCache, setSelectedProductCache] = useState<Record<string, Product>>({}); const [allProductsSelected, setAllProductsSelected] = useState(false); const [selectingAllProducts, setSelectingAllProducts] = useState(false); const [quickEdit, setQuickEdit] = useState<{ productIds: string[]; mode: QuickEditMode } | null>(null); const toastStack = useToastStack(); const [statusRequest, setStatusRequest] = useState<BulkStatusRequest | null>(null); const [deleteRequest, setDeleteRequest] = useState<ProductDeleteRequest | null>(null); const [deletingProducts, setDeletingProducts] = useState(false); const [productImportOpen, setProductImportOpen] = useState(false); const [productImportMethod, setProductImportMethod] = useState<ProductImportMethod>('BULK'); const [productImportConnectionIds, setProductImportConnectionIds] = useState<string[]>([]); const [productImportMode, setProductImportMode] = useState<ProductImportMode>('FULL'); const [productImportLookup, setProductImportLookup] = useState(''); const [productImportIncludeArchived, setProductImportIncludeArchived] = useState(true); const [productImportSummaryOnly, setProductImportSummaryOnly] = useState(true); const [productImportUpdateExistingProducts, setProductImportUpdateExistingProducts] = useState(false); const [productImportUpdatePrices, setProductImportUpdatePrices] = useState(false); const [productImportUpdateStock, setProductImportUpdateStock] = useState(false); const [productImporting, setProductImporting] = useState(false); const [lightboxImage, setLightboxImage] = useState<LightboxImage | null>(null); const [lowStockOpen, setLowStockOpen] = useState(() => searchParams.get('details') === 'low-stock'); const [transferOpen, setTransferOpen] = useState(false); const [bulkPublishTarget, setBulkPublishTarget] = useState<BulkTarget | null>(null); const [bulkUpdateTarget, setBulkUpdateTarget] = useState<BulkTarget | null>(null); const [rowUpdateIds, setRowUpdateIds] = useState<string[] | null>(null); const [bulkFieldTarget, setBulkFieldTarget] = useState<BulkTarget | null>(null); const [stockResendIds, setStockResendIds] = useState<string[] | null>(null); const [compareIds, setCompareIds] = useState<string[] | null>(null);const [publishProductId, setPublishProductId] = useState<string | null>(null); const [pageSize, setPageSize] = useState(initialList.pageSize)
  // The list head's Toplu İşlemler panel is open: the head carries the selection bar's panel rules (filter-bulk.css).
  const [bulkHeadOpen, setBulkHeadOpen] = useState(false); const [filterEdit, setFilterEdit] = useState<{ target: BulkTarget; mode: QuickEditMode } | null>(null)
  const [pageJumping, setPageJumping] = useState(false); const [tags, setTags] = useState(initialList.filters.tags ?? '')
  const [catalogSort, setCatalogSortState] = useState<ProductCatalogSort>(() => parseProductCatalogSort(initialList.filters.sort))
  // Every pick is remembered (Sıralama stays as chosen, also across visits); Temizle does not reset it.
  const setCatalogSort = useCallback((next: ProductCatalogSort | ((current: ProductCatalogSort) => ProductCatalogSort)) => setCatalogSortState(current => { const value = typeof next === 'function' ? next(current) : next; rememberSort('products', productCatalogSortValue(value) || 'default'); return value }), [])
  const [productImportIncludePendingApproval, setProductImportIncludePendingApproval] = useState(false)
  const productFilters = useMemo<ProductListFilters>(() => ({ search: searchFilter, status, platform, stock, tags, sort: productCatalogSortValue(catalogSort) }), [searchFilter, status, platform, stock, tags, catalogSort])
  const productFilterKey = JSON.stringify(productFilters)
  // Another filter, search, status tab, sort or page size goes back to page 1 (useProductListPager) and clears the selection with the
  // copies of the picked cards; the picks stay across the pages of the same list (W6: Ürünler's bulk actions work on every card picked).
  const productListKey = `${productFilterKey}|${pageSize}`
  const { pager, pagerKey, keyNow: listKeyNow, restart } = useProductListPager(productListKey, initialList.pageNumber, initialList.pageCursors)
  const { page: pageNumber, setPage: setPageNumber, cursor: pageCursor, rememberCursor } = pager
  const selection = useListSelection({ filterKey: productListKey, onReset: () => { setSelectedProductCache({}); setAllProductsSelected(false) } })
  const { selectedIds: selectedProductIds, set: setSelectedProductIds } = selection
  const query = useQuery({
    queryKey: queryKeys.products(productFilters, pageSize, pageNumber, pageCursor),
    queryFn: ({ signal }) => fetchProductPage(pageSize, productFilters, pageCursor, signal),
    placeholderData: keepPreviousData,
    staleTime: 30_000,
    refetchOnWindowFocus: true,
    refetchInterval: 60_000,
    refetchIntervalInBackground: false
  })
  const rowsOfOtherList = useListRowsState(query, productListKey, restart)
  const summaryQuery = useQuery({ queryKey: queryKeys.products('summary'), queryFn: ({ signal }) => hubApi<ApiAnswer<'getProductsSummary'>>('/products/summary', { signal }), staleTime: 30_000, refetchOnWindowFocus: true })
  // The summary has no draft or archived counts; a one-item page carries the total.
  const draftCountQuery = useQuery({ queryKey: queryKeys.products('count', 'DRAFT'), queryFn: ({ signal }) => fetchProductPage(1, { search: '', status: 'DRAFT', platform: '', stock: '', sort: '' }, null, signal), staleTime: 60_000 })
  const archivedCountQuery = useQuery({ queryKey: queryKeys.products('count', 'ARCHIVED'), queryFn: ({ signal }) => fetchProductPage(1, { search: '', status: 'ARCHIVED', platform: '', stock: '', sort: '' }, null, signal), staleTime: 60_000 })
  const lowStockQuery = useQuery({ queryKey: queryKeys.products('low-stock-details'), queryFn: ({ signal }) => loadAllPages<ProductListItem>('/products?stock=LOW', { limit: 200, signal }).then(readProductListPage), enabled: lowStockOpen, staleTime: 15_000, refetchOnWindowFocus: true })
  const connectionsQuery = useQuery(connectionQueries.list<MarketplaceConnection>())
  const updateConnections = useMemo(() => (connectionsQuery.data?.items ?? []).filter(isProductUpdateConnection), [connectionsQuery.data])
  const productSyncJobsQuery = useQuery({ queryKey: queryKeys.jobs('product-import'), queryFn: ({ signal }) => hubPoll<ProductSyncJob[]>(productSyncJobsPath, { cache: 'no-store', signal }), enabled: productImportOpen || trackedProductImportJobIds.length > 0, refetchInterval: query => productImportOpen && filterActiveProductSyncJobs(query.state.data ?? []).length ? 1500 : trackedProductImportJobIds.length ? 3000 : false, refetchIntervalInBackground: true, refetchOnWindowFocus: true, staleTime: 0 })
  const products = useMemo(() => query.data?.items ?? [], [query.data]); const connections = (connectionsQuery.data?.items ?? []).filter(isProductImportConnection); const publicationConnections = (connectionsQuery.data?.items ?? []).filter(isProductPublicationConnection); const selectedImportPlatforms = productImportConnectionIds.map(connectionId => connections.find(connection => connection.id === connectionId)?.platformCode ?? '').filter(Boolean); const selectedImportHasShopify = selectedImportPlatforms.some(code => code.trim().toUpperCase() === 'SHOPIFY'); const singleLookupLabel = singleProductLookupLabel(selectedImportPlatforms[0] ?? ''); const platforms = summaryQuery.data?.platforms ?? []
  const selectedImportHasTrendyol = selectedImportPlatforms.some(code => code.trim().toUpperCase() === 'TRENDYOL')
  const productImportSupportsPendingApproval = productImportMethod === 'BULK' && selectedImportHasTrendyol && (productImportMode === 'FULL' || productImportMode === 'NEW_ONLY' || productImportMode === 'MAPPING_ONLY')
  const productImportOptions = getProductImportOptionVisibility({ method: productImportMethod, mode: productImportMode, platformCodes: selectedImportPlatforms, supportsPendingApproval: productImportSupportsPendingApproval })
  const productImportMappingStart = mappingStart(productImportOptions.showMappingPreview, productImportSummaryOnly, selectedImportPlatforms)
  // A choice the selected platforms do not honour is hidden and counts as unticked (it is neither sent nor announced).
  const productImportChoices = { updateExisting: productImportOptions.showUpdateExisting && productImportUpdateExistingProducts, updatePrices: productImportOptions.showPriceStock && productImportUpdatePrices, updateStock: productImportOptions.showPriceStock && productImportUpdateStock }
  const productImportChoiceMissing = productImportNeedsChoice({ method: productImportMethod, mode: productImportMode, hasTrendyol: selectedImportPlatforms.some(code => code.trim().toUpperCase() === 'TRENDYOL'), showUpdateExisting: productImportOptions.showUpdateExisting, ...productImportChoices })
  useEffect(() => { if (!productImportOptions.showExistingMode && productImportMode === 'EXISTING_ONLY') setProductImportMode('MAPPING_ONLY') }, [productImportOptions.showExistingMode, productImportMode])
  const totalCount = query.data?.totalCount ?? products.length; const totalPages = Math.max(1, Math.ceil(totalCount / pageSize)); const currentPage = Math.min(pageNumber, totalPages); const pageProducts = useMemo(() => currentPage === pageNumber ? products : [], [currentPage, pageNumber, products]); const pageProductGroups = useMemo(() => productRowsAsCards(pageProducts), [pageProducts])
  const catalogCount = query.data ? `Toplam ${totalCount.toLocaleString('tr-TR')} model` : query.isError ? 'Ürünler okunamadı' : 'Yükleniyor…'
  const activeProductSyncJobs = useMemo(() => filterActiveProductSyncJobs(productSyncJobsQuery.data ?? []), [productSyncJobsQuery.data])
  const cancelProductSync = useMutation({ mutationFn: (jobId: string) => hubApi(`/jobs/${jobId}/cancel`, { method: 'POST', headers: { 'Idempotency-Key': `cancel-product-import:${jobId}` } }), onSuccess: () => { void productSyncJobsQuery.refetch(); void client.invalidateQueries({ queryKey: queryKeys.jobs() }) } })
  const pageCopyOf = (id: string) => products.find(product => product.id === id) ?? selectedProductCache[id]
  // While the quick edit is open its products are read by id, once a model (loadQuickEditProducts): its saves refresh ['products'], which
  // covers this query, so every cell works on the latest versions. The page's copies show until the first answer.
  const quickEditIds = quickEdit?.productIds ?? []
  // Product, not ApiAnswer<'getProductsById'>: the card type the editor shares says a variant's options and mediaUrls are
  // absent or set (?:), where GET /products/{id} writes null; every read of them uses ?. or ??.
  const quickEditQuery = useQuery({ queryKey: queryKeys.products('by-ids', quickEditIds), queryFn: ({ signal }) => loadQuickEditProducts(quickEditIds, id => hubApi<Product>(`/products/${id}`, { cache: 'no-store', signal }), pageCopyOf, id => productFamilyKey(pageCopyOf(id), id)), enabled: quickEditIds.length > 0, staleTime: 0, gcTime: 0 })
  // The page's copies as one array per change of the window, the list or the cache, not a new one on every render of this
  // page: the window lays out its matrix again whenever its products array changes (quickEditLayout).
  const quickEditPageCopies = useMemo(() => (quickEdit?.productIds ?? []).map(id => products.find(product => product.id === id) ?? selectedProductCache[id]).filter((product): product is Product => Boolean(product)), [products, quickEdit, selectedProductCache])
  const quickEditProducts = quickEdit ? quickEditQuery.data ?? quickEditPageCopies : []
  const selectedProductCardCount = useMemo(() => productRowsAsCards(Object.values(selectedProductCache)).length, [selectedProductCache])
  const nextPageCursor = query.data?.nextCursor ?? null
  const productListRef = useRef<HTMLDivElement>(null); useLayoutEffect(keepVariantTip)
  const productPagerRef = useRef<HTMLElement>(null)
  useEffect(() => {
    if (!productImportOpen || !activeProductSyncJobs.length) return
    const timer = window.setInterval(() => {
      void client.invalidateQueries({ queryKey: queryKeys.products(productFilters, pageSize, pageNumber, pageCursor) })
      void client.invalidateQueries({ queryKey: queryKeys.products('summary') })
    }, 1500)
    return () => window.clearInterval(timer)
  }, [activeProductSyncJobs.length, client, pageCursor, pageNumber, pageSize, productFilters, productImportOpen])
  // An import's end refreshes the list whether or not its window is still open; each job is followed until it ends.
  useEffect(() => {
    const { finished, remaining } = settleTrackedProductSyncJobs(trackedProductImportJobIds, productSyncJobsQuery.data ?? [])
    if (!finished.length) return
    void client.invalidateQueries({ queryKey: queryKeys.products() })
    setTrackedProductImportJobIds(remaining)
  }, [client, productSyncJobsQuery.data, trackedProductImportJobIds])
  useEffect(() => { const timer = window.setTimeout(() => setSearchFilter(search.trim()), 250); return () => window.clearTimeout(timer) }, [search])
  useListUrlSync({ q: searchFilter, status, platform, stock, tags, sort: productFilters.sort, size: pageSize, page: pageNumber, after: pageNumber > 1 ? pageCursor : null, details: lowStockOpen ? 'low-stock' : null }, { size: 20, page: 1 })
  useEffect(() => {
    if (query.data?.totalCount == null) return
    const nextTotalPages = Math.max(1, Math.ceil(query.data.totalCount / pageSize))
    // The last page, or page 1 when the last page's cursor was never read: without it the request answers page 1's rows.
    if (pageNumber > nextTotalPages) setPageNumber(pager.knows(nextTotalPages) ? nextTotalPages : 1)
  }, [pageNumber, pageSize, pager, query.data?.totalCount, setPageNumber])
  useEffect(() => {
    if (query.isPlaceholderData || !nextPageCursor || !query.data?.hasMore) return
    const nextPage = currentPage + 1
    rememberCursor(nextPage, nextPageCursor)
    // Read ahead only after this page's pictures (or near the list's end), so it does not take their bandwidth.
    return scheduleDeferredPrefetch(() => void client.prefetchQuery({ queryKey: queryKeys.products(productFilters, pageSize, nextPage, nextPageCursor), queryFn: ({ signal }) => fetchProductPage(pageSize, productFilters, nextPageCursor, signal), staleTime: 30_000 }), { root: productListRef.current, nearEnd: productPagerRef.current })
  }, [client, currentPage, nextPageCursor, pageSize, productFilters, query.data?.hasMore, query.isPlaceholderData, rememberCursor])
  useEffect(() => {
    if (!products.length || !selectedProductIds.length) return
    setSelectedProductCache(current => {
      let changed = false; const next = { ...current }
      for (const product of products) if (selectedProductIds.includes(product.id) && next[product.id] !== product) { next[product.id] = product; changed = true }
      return changed ? next : current
    })
  }, [products, selectedProductIds])
  useEffect(() => {
    if (!quickEdit?.productIds.length || !products.length) return
    const missingProducts = products.filter(product => quickEdit.productIds.includes(product.id) && !selectedProductCache[product.id])
    if (!missingProducts.length) return
    setSelectedProductCache(current => ({ ...current, ...Object.fromEntries(missingProducts.map(product => [product.id, product])) }))
  }, [products, quickEdit, selectedProductCache])
  // The first rows are drawn in the frame that shows a tab or page, the rest right after it (shared/progressive-rows.tsx).
  const progressiveProducts = useProgressiveRows(pageProductGroups, group => group.id)
  const allVisibleSelected = pageProductGroups.length > 0 && pageProductGroups.every(group => group.products.every(product => selectedProductIds.includes(product.id)))
  const hasMoreProductsToSelect = totalCount > pageProductGroups.length
  const refresh = () => client.invalidateQueries({ queryKey: queryKeys.products() })
  const { saleIntent, openSale, closeSale } = useSaleIntent()
  // A row's window keeps its cards in the cache as it opens (the effect above does the same one render later, which would
  // draw the whole page and the window's matrix a second time before the first answer).
  function openQuickEdit(cards: Product[], mode: QuickEditMode) {
    setSelectedProductCache(current => { const missing = cards.filter(product => !current[product.id]); return missing.length ? { ...current, ...Object.fromEntries(missing.map(product => [product.id, product])) } : current })
    setQuickEdit({ productIds: cards.map(product => product.id), mode })
  }
  // The rows' handlers as this render has them; the rows call them through rowActions, which never changes (ProductColorRows).
  const rowActions = useStableHandlers<ProductRowActions>({
    select: group => toggleProductGroup(group),
    quickEdit: (group, mode) => openQuickEdit(group.products, mode),
    imageClick: (url, title, modelCode) => setLightboxImage({ url, title, modelCode }),
    remove: group => requestDeleteProductGroup(group),
    duplicate: group => navigate('/products/new', { state: { duplicateProductId: group.primary.id } }),
    setStatus: (group, next) => { const plan = bulkStatusPlan(group.products.map(product => product.id), id => group.products.find(product => product.id === id)?.status, next); if (!plan.targetIds.length) return; setSelectedProductCache(current => ({ ...current, ...Object.fromEntries(group.products.map(product => [product.id, product])) })); setStatusRequest({ productIds: plan.targetIds, status: next, skippedCount: plan.alreadyIds.length, draftCount: plan.draftIds.length }) },
    publish: productId => setPublishProductId(productId),
    resendStock: group => setStockResendIds(group.products.map(product => product.id)),
    update: group => setRowUpdateIds(group.products.map(product => product.id)), stockSaved: () => refreshQuickEdit({ throwOnError: true }), toast: (...told) => showProductToast(...told),
    sale: (group, code, close, link) => openSale({ productIds: group.products.map(product => product.id), variantIds: group.variants.map(item => item.variant.id), close, link, mark: code === undefined ? undefined :
      { model: group.products.map(product => product.modelCode?.trim()).find(Boolean) ?? group.primary.title, platformCode: code } })
  })
  // A quick edit changes what the product editor shows too (panel price, channel prices, stock): both refresh.
  const refreshQuickEdit = (options?: { throwOnError: boolean }) => Promise.all(QUICK_EDIT_SYNC_KEYS.map(queryKey => client.invalidateQueries({ queryKey }, options)))
  // Each result lands below the toasts already shown and goes to the notification history.
  function showProductToast(title: string, message: string, kind: 'success' | 'error' | 'info' | 'warning', context?: NotificationContext, shape: { lines?: string[]; persistent?: boolean } = {}) {
    // D-8: a finished warning (skipped cards, a partial result) is kept in the history like a job's final result; a
    // persistent one is work in progress, and validation or local feedback stays a toast (noticeRecord).
    appendNotification({ ...context, title, message, kind, record: noticeRecord(context?.record, `${title} ${message}`, kind, shape.persistent) })
    toastStack.show({ kind, title, message, lines: shape.lines, durationMs: shape.persistent ? undefined : shape.lines?.length ? 8000 : 4000 })
  }
  function openProductImport() {
    setProductImportMethod('BULK')
    setProductImportConnectionIds(connections.length === 1 ? [connections[0].id] : [])
    setProductImportMode('FULL'); setProductImportLookup('')
    setProductImportIncludeArchived(true); setProductImportSummaryOnly(true)
    setProductImportUpdateExistingProducts(false); setProductImportUpdatePrices(false); setProductImportUpdateStock(false)
    setProductImportOpen(true)
  }
  async function importProductsFromPlatforms() {
    if (productImporting) return
    if (!productImportConnectionIds.length) { showProductToast('Bağlantı Seçilmedi', 'Çekim için en az bir aktif pazaryeri bağlantısı seçin.', 'error'); return }
    if (productImportMethod === 'SINGLE' && productImportConnectionIds.length !== 1) { showProductToast('Tek Bağlantı Seçin', 'Tek ürün çekiminde yalnızca bir bağlantı seçilebilir.', 'error'); return }
    if (productImportMethod === 'SINGLE' && !productImportLookup.trim()) { showProductToast('Ürün Bilgisi Gerekli', `Tek ürün çekimi için ${singleLookupLabel} girin.`, 'error'); return }
    // Decision D: the panel is the stock master; taking the marketplace's prices and stock over the panel's is a
    // deliberate step, confirmed here.
    const overwrites = productImportMethod === 'SINGLE' || productImportMode === 'EXISTING_ONLY'
    // How many sizes' panel prices may change, from the server (read only); the dialog goes without the count if it fails.
    const pricePreview = overwrites && productImportChoices.updatePrices
      ? await hubApi<PriceImportPreview>(`/channel-offers/price-import-preview?connectionIds=${productImportConnectionIds.join(',')}`).catch(() => null)
      : null
    const overwriteConfirmation = overwrites ? productImportOverwriteConfirmation(productImportChoices.updatePrices, productImportChoices.updateStock, pricePreview) : null
    if (overwriteConfirmation) {
      const accepted = await confirmImport({ ...overwriteConfirmation, confirmLabel: 'Pazaryeri Değerlerini Al', destructive: true })
      if (!accepted) return
    }
    setProductImporting(true); const runName = productImportMappingStart ? mappingStartWords[productImportMappingStart].name : 'Ürün Çekimi'
    try {
      const full = productImportMode === 'FULL'
      const newOnly = productImportMode === 'NEW_ONLY'
      const existingOnly = productImportMode === 'EXISTING_ONLY'
      const mappingOnly = productImportMode === 'MAPPING_ONLY'
      const optionsOnly = false
      const includePendingApproval = productImportSupportsPendingApproval && productImportIncludePendingApproval
      const requestedConnectionIds = productImportConnectionIds
      const results = await Promise.allSettled(requestedConnectionIds.map(connectionId => {
        const connection = connections.find(item => item.id === connectionId)
        const platformCode = connection?.platformCode.trim().toUpperCase()
        // Each connection gets only the choices its platform honours (product-import-options).
        const updateExistingProducts = productImportWritesContent(platformCode ?? '') && productImportChoices.updateExisting
        const priceStockAllowed = productImportWritesPriceStock(platformCode ?? '')
        const updatePrices = priceStockAllowed && productImportChoices.updatePrices
        const updateStock = priceStockAllowed && productImportChoices.updateStock
        const query = new URLSearchParams({ full: String(productImportMethod === 'BULK' && full), newOnly: String(productImportMethod === 'BULK' && newOnly), existingOnly: String(productImportMethod === 'BULK' && existingOnly), mappingOnly: String(productImportMethod === 'BULK' && mappingOnly), optionsOnly: String(productImportMethod === 'BULK' && optionsOnly), includeArchived: String(productImportIncludeArchived), includeDrafts: String(productImportMethod === 'BULK' && productImportIncludeArchived && platformCode === 'SHOPIFY'), includePendingApproval: String(includePendingApproval && platformCode === 'TRENDYOL'), updateExistingProducts: String(updateExistingProducts), updatePrices: String(updatePrices), updateStock: String(updateStock) })
        if (productImportMethod === 'SINGLE') query.set('lookup', productImportLookup.trim()); else if (productImportMappingStart && productImportSummaryOnly && productImportPreviewsMapping(platformCode ?? '')) query.set('mappingPreview', 'true')
        return hubApi<ApiAnswer<'postConnectionsByConnectionIdProductSyncJobs'>>(`/connections/${connectionId}/product-sync-jobs?${query.toString()}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' })
      }))
      const { jobIds, startedConnectionIds, failed } = splitProductImportStarts(requestedConnectionIds, results, connectionId => connections.find(item => item.id === connectionId)?.displayName ?? connectionId)
      if (jobIds.length) setTrackedProductImportJobIds(current => trackProductSyncJobs(current, jobIds))
      if (startedConnectionIds.length) { void productSyncJobsQuery.refetch(); void client.invalidateQueries({ queryKey: queryKeys.jobs() }) }
      if (failed.length) {
        // Only the refused connections stay selected, so Çekimi Başlat again does not send a second import to the others.
        setProductImportConnectionIds(failed.map(item => item.connectionId))
        const title = startedConnectionIds.length ? `${runName} ${startedConnectionIds.length} Bağlantıda Başladı, ${failed.length} Bağlantıda Başlatılamadı` : `${runName} Başlatılamadı`
        showProductToast(title, startedConnectionIds.length ? 'Başlayan çekimler izleniyor; yeniden denemede yalnızca başlatılamayan bağlantılar seçili.' : 'Platform ürünleri panele alınamadı.', 'error', undefined, { lines: failed.map(item => `${item.name}: ${item.message}`) })
        return
      }
      const scope = productImportMethod === 'SINGLE' ? 'single' as const : full ? 'full' as const : productImportMode === 'NEW_ONLY' ? 'new' as const : productImportMode === 'MAPPING_ONLY' ? 'mapping' as const : 'existing' as const
      showProductToast(`${runName} Kuyruğa Alındı`, productImportStartedMessage({
        connectionCount: productImportConnectionIds.length,
        scope: productImportMappingStart === 'summary' ? 'mappingPreview' : productImportMappingStart === 'mixed' ? 'mappingMixed' : scope,
        includeArchived: productImportIncludeArchived,
        includeDrafts: productImportIncludeArchived && selectedImportHasShopify,
        includePendingApproval,
        contentChoice: productImportMethod === 'BULK' && (full || existingOnly) ? productImportChoices.updateExisting : null,
        priceStock: (productImportMethod === 'SINGLE' || existingOnly) && productImportOptions.showPriceStock ? { updatePrices: productImportChoices.updatePrices, updateStock: productImportChoices.updateStock } : null
      }), 'info')
    } catch (err) {
      showProductToast(`${runName} Başlatılamadı`, err instanceof Error ? err.message : 'Platform ürünleri panele alınamadı.', 'error')
    } finally {
      setProductImporting(false)
    }
  }
  function toggleProductGroup(group: ProductGroup) {
    const groupIds = group.products.map(product => product.id)
    const allSelected = groupIds.every(id => selectedProductIds.includes(id))
    setAllProductsSelected(false)
    setSelectedProductIds(ids => allSelected ? ids.filter(id => !groupIds.includes(id)) : [...new Set([...ids, ...groupIds])])
    setSelectedProductCache(current => {
      const next = { ...current }
      if (allSelected) groupIds.forEach(id => delete next[id])
      else group.products.forEach(product => { next[product.id] = product })
      return next
    })
  }
  function toggleAllVisible() {
    if (rowsOfOtherList) return; const pageIds = new Set(pageProducts.map(product => product.id))
    if (allProductsSelected) {
      setSelectedProductIds([])
      setSelectedProductCache({})
      setAllProductsSelected(false)
      return
    }
    if (allVisibleSelected) {
      setSelectedProductIds(ids => ids.filter(id => !pageIds.has(id)))
      setSelectedProductCache(current => { const next = { ...current }; pageIds.forEach(id => delete next[id]); return next })
      setAllProductsSelected(false)
    } else {
      setSelectedProductIds(ids => [...new Set([...ids, ...pageProducts.map(product => product.id)])])
      setSelectedProductCache(current => ({ ...current, ...Object.fromEntries(pageProducts.map(product => [product.id, product])) }))
    }
  }
  async function selectAllFilteredProducts() {
    if (selectingAllProducts || !hasMoreProductsToSelect) return
    setSelectingAllProducts(true)
    try {
      const selectListKey = pagerKey
      const all = readProductListPage(await loadAllPages<ProductListItem>(`/products?${productFilterParams(productFilters).toString()}`, 200))
      // Another filter, sort or page size meanwhile cleared the selection; the list before must not come back into it.
      if (listKeyNow.current !== selectListKey) { showProductToast('Ürünler Seçilmedi', 'Siz beklerken liste değişti. Yeni listeyi seçmek için Tümünü Seç’e yeniden basın.', 'info'); return }
      const ids = all.items.map(product => product.id)
      setSelectedProductIds(ids)
      setSelectedProductCache(Object.fromEntries(all.items.map(product => [product.id, product])))
      setAllProductsSelected(true)
      showProductToast('Tüm Ürünler Seçildi', `${productRowsAsCards(all.items).length.toLocaleString('tr-TR')} model, ${ids.length.toLocaleString('tr-TR')} renk kartı tüm sayfalardan seçildi.`, 'success')
    } catch (err) {
      showProductToast('Ürünler Seçilemedi', err instanceof Error ? err.message : 'Tüm sayfalardaki ürünler seçilemedi.', 'error')
    } finally {
      setSelectingAllProducts(false)
    }
  }
  function goToNextPage() {
    if (!nextPageCursor || currentPage >= totalPages) return
    const nextPage = currentPage + 1
    rememberCursor(nextPage, nextPageCursor)
    setPageNumber(nextPage)
  }

  async function goToPage(nextPage: number) {
    const target = Math.min(Math.max(1, nextPage), totalPages)
    if (pageJumping || target === currentPage) return
    if (pager.knows(target)) { setPageNumber(target); return }
    setPageJumping(true)
    // The cursors read on the way belong to this list; a filter changed meanwhile drops them.
    const jumpListKey = pagerKey
    try {
      let cursor = pager.cursorOf(2)
      for (let page = 2; page <= target; page += 1) {
        if (pager.knows(page)) { cursor = pager.cursorOf(page); continue }
        const result = await fetchProductPage(pageSize, productFilters, cursor)
        if (!result.nextCursor) return
        cursor = result.nextCursor
        rememberCursor(page, result.nextCursor, jumpListKey)
      }
      if (listKeyNow.current === jumpListKey) setPageNumber(target)
    } catch (err) {
      showProductToast('Ürün Sayfası Yüklenemedi', err instanceof Error ? err.message : 'İstenen ürün sayfası yüklenemedi.', 'error')
    } finally {
      setPageJumping(false)
    }
  }

  // Cards a bulk run is done with leave the selection (and "Tüm modeller seçildi" with them).
  function forgetSelected(ids: ReadonlySet<string>) {
    if (!ids.size) return
    setSelectedProductIds(current => current.filter(id => !ids.has(id)))
    setSelectedProductCache(current => { const next = { ...current }; ids.forEach(id => delete next[id]); return next })
    setAllProductsSelected(false)
  }
  // One bulk status run at a time: the window stays open and locked while it runs and shows how far it got; a failed
  // chunk leaves the products it did not reach selected, and the list is refreshed whatever happened.
  const statusRunning = useRef(false)
  const [statusProgress, setStatusProgress] = useState<{ done: number; total: number } | null>(null)
  async function bulkSetProductStatus(newStatus: 'ACTIVE' | 'ARCHIVED', targetIds: string[], scope: BulkScope = 'selection') {
    if (!targetIds.length || statusRunning.current) return
    statusRunning.current = true
    setStatusProgress({ done: 0, total: targetIds.length })
    try {
      // A closed card missing a required field is skipped by the server and returned; the run goes on with the rest.
      const skipped: RequiredFieldsSkipped[] = []
      const result = await runInChunks(targetIds, 500, async productIds => {
        const response = await hubApi<ApiAnswer<'postProductsBulkStatus'>>('/products/bulk-status', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ productIds, status: newStatus }) })
        skipped.push(...(response?.skipped ?? []))
      }, (done, total) => setStatusProgress({ done, total }))
      const outcome = bulkStatusResultMessage(productStatusLabel(newStatus), result, skipped.length)
      const notice = requiredFieldsSkipNotice(skipped)
      showProductToast(outcome.title, notice ? `${outcome.message} ${notice.message}` : outcome.message, outcome.kind, notice ? { operation: 'Toplu Satışa Aç', details: notice.details, target: notice.target, record: true } : undefined)
      // A skipped card stays selected, so it can be opened again once it is complete; a run over the filter leaves the selection alone.
      const skippedIds = new Set(skipped.map(card => card.productId))
      if (scope === 'selection') forgetSelected(new Set(result.doneIds.filter(id => !skippedIds.has(id))))
    } finally {
      statusRunning.current = false
      setStatusProgress(null)
      setStatusRequest(null)
      await refresh().catch(() => undefined)
    }
  }
  // Records already in the target status are not sent again: an all-active selection is not offered Satışa Aç, and a
  // mixed one opens only the rest (owner, 30 Oct 2026).
  const loadedProductById = new Map(products.map(product => [product.id, product]))
  const productStatusOf = (id: string) => (selectedProductCache[id] ?? loadedProductById.get(id))?.status
  const bulkActivatePlan = bulkStatusPlan(selectedProductIds, productStatusOf, 'ACTIVE')
  const bulkArchivePlan = bulkStatusPlan(selectedProductIds, productStatusOf, 'ARCHIVED')
  // Deleting for good: the owner and administrators any card, every other catalogue role draft cards only (B14B review).
  const bulkDeleteDenied = lacksElevatedRole && selectedProductIds.some(id => !looksPlainDraft(selectedProductCache[id] ?? loadedProductById.get(id)))
  function requestBulkStatus(target: BulkTarget, newStatus: 'ACTIVE' | 'ARCHIVED') {
    const recordOf = recordIn(target)
    const plan = bulkStatusPlan(target.ids, id => recordOf(id)?.status, newStatus)
    if (!statusRunning.current && plan.targetIds.length) setStatusRequest({ productIds: plan.targetIds, status: newStatus, skippedCount: plan.alreadyIds.length, draftCount: plan.draftIds.length, scope: target.scope, records: target.scope === 'filter' ? target.records : undefined })
  }

  const productForDelete = (id: string) => selectedProductCache[id] ?? loadedProductById.get(id)

  function requestDeleteProduct(product: Product) {
    setDeleteRequest({ productIds: [product.id], product, title: product.title, description: 'Bir renk kartı ve ona bağlı varyantlar silinecek.', listing: productDeleteListing([product.id], () => product) })
  }

  function requestDeleteProductGroup(group: ProductGroup) {
    if (group.products.length === 1) return requestDeleteProduct(group.primary)
    const ids = group.products.map(product => product.id)
    setDeleteRequest({ productIds: ids, title: group.primary.title, description: `Bu satırdaki ${ids.length.toLocaleString('tr-TR')} renk kartının tamamı silinecek.`, listing: productDeleteListing(ids, id => group.products.find(product => product.id === id)) })
  }

  async function confirmProductDelete() {
    const request = deleteRequest
    if (!request || deletingProducts) return
    setDeletingProducts(true)
    // The records already deleted, chunk by chunk: they leave the selection even when a later chunk fails.
    const deletedIds = new Set<string>()
    const dropDeleted = () => forgetSelected(deletedIds)
    try {
      const responses: ProductDeleteResponse[] = []
      if (request.product && request.productIds.length === 1) {
        // The delete goes against the product's current version, not the one the row had when the dialog opened
        // (a sync or an edit since then refused it with 412 again on every try).
        const latest = await hubApi<ApiAnswer<'getProductsById'>>(`/products/${request.product.id}`, { cache: 'no-store' })
        responses.push(await hubApi<ProductDeleteResponse>(`/products/${request.product.id}`, { method: 'DELETE', headers: { 'If-Match': `"v${latest.version}"`, 'Idempotency-Key': newIdempotencyKey() } }))
        deletedIds.add(request.product.id)
      } else {
        for (let index = 0; index < request.productIds.length; index += 500) {
          const productIds = request.productIds.slice(index, index + 500)
          responses.push(await hubApi<ProductDeleteResponse>('/products/bulk-delete', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ productIds }) }))
          productIds.forEach(id => deletedIds.add(id))
        }
      }
      dropDeleted()
      setDeleteRequest(null)
      // A deleted product has no page any more: the notice names it without a link.
      showProductToast(request.productIds.length === 1 ? 'Ürün Silindi' : 'Ürünler Silindi', productDeleteResultMessage(responses, request.productIds.length), 'success', { operation: 'Katalogdan silme', subject: productNotificationSubject({ name: request.title, modelCode: request.product?.modelCode }) })
    } catch (err) {
      const failure = notificationError(err, 'Ürün silinemedi.')
      // A part-way bulk delete: the deleted chunks leave the selection and the dialog, the rest stay to try again.
      dropDeleted()
      const remaining = request.productIds.filter(id => !deletedIds.has(id))
      if (deletedIds.size && remaining.length) setDeleteRequest({ ...request, productIds: remaining, listing: productDeleteListing(remaining, productForDelete), description: `${deletedIds.size.toLocaleString('tr-TR')} renk kartı silindi; kalan ${remaining.length.toLocaleString('tr-TR')} renk kartı silinmedi.` })
      const message = deletedIds.size ? `${deletedIds.size.toLocaleString('tr-TR')} kayıt silindi, ${remaining.length.toLocaleString('tr-TR')} kayıt silinemedi: ${failure.message}` : failure.message
      showProductToast(request.productIds.length === 1 ? 'Ürün Silinemedi' : 'Ürünler Silinemedi', message, 'error', { operation: 'Katalogdan silme', code: failure.code, subject: productNotificationSubject({ id: request.product?.id, name: request.title, modelCode: request.product?.modelCode }) })
    } finally {
      setDeletingProducts(false)
      await refresh().catch(() => undefined)
    }
  }

  function bulkDeleteProducts() {
    const ids = [...selectedProductIds]
    if (!ids.length) return
    setDeleteRequest({ productIds: ids, title: `${selectedProductCardCount.toLocaleString('tr-TR')} Model`, description: `${ids.length.toLocaleString('tr-TR')} renk kartı seçildi. Siparişler ve iadeler korunur; ürünlerin katalog ve stok kayıtları silinir.`, listing: productDeleteListing(ids, productForDelete) })
  }

  const dockPhone = Boolean(useDockHost()?.phone)
  function toggleCatalogSort(field: 'price' | 'stock') {
    setCatalogSort(current => nextProductCatalogSort(current, field))
  }

  const metricSource = useMetricSource()
  const metric = (value: number | undefined, query: { isLoading: boolean; isError: boolean } = summaryQuery) => cardCountText(value, { loading: query.isLoading, error: query.isError, hasSource: metricSource })
  const outOfStock = summaryQuery.data?.outOfStockCount ?? 0
  const lowStock = summaryQuery.data?.lowStockCount ?? 0
  const tabCount = (value: string) => { const count = value === '' ? summaryQuery.data?.totalCount : value === 'ACTIVE' ? summaryQuery.data?.activeCount : value === 'DRAFT' ? draftCountQuery.data?.totalCount : archivedCountQuery.data?.totalCount; return count == null ? '…' : count.toLocaleString('tr-TR') }
  const sortOptions = productCatalogSortOptions
  const sortValue = productCatalogSortValue(catalogSort) || 'default'
  const setSortValue = (value: string) => setCatalogSort(parseProductCatalogSort(value))
  const platformPop = (close: () => void) => <ProductPlatformFilterPop value={platform} platforms={platforms} onPick={setPlatform} close={close} />
  const columnPop = (label: string, options: Array<{ value: string; label: string }>, current: string, pick: (value: string) => void, right?: boolean) => (close: () => void) => <RrColumnPop label={label} options={options} value={current || 'ALL'} right={right} onPick={value => { pick(value === 'ALL' ? '' : value); close() }} />
  // A bulk window's cards: the target's own, else what the page holds of them.
  const recordIn = (target: BulkTarget) => { const byId = new Map(target.records.map(product => [product.id, product])); return (id: string) => byId.get(id) ?? selectedProductCache[id] ?? loadedProductById.get(id) }
  // The windows the bulk actions open, on the selection bar's picked cards or the filter's products (Silmek: the selection's only).
  const openFor = (target: BulkTarget): BulkHandlers => ({
    publish: () => setBulkPublishTarget(target), update: () => setBulkUpdateTarget(target), resendStock: () => setStockResendIds(target.ids), compare: () => setCompareIds(target.ids),
    editPrice: () => target.scope === 'filter' ? setFilterEdit({ target, mode: 'price' }) : setQuickEdit({ productIds: target.ids, mode: 'price' }),
    editStock: () => target.scope === 'filter' ? setFilterEdit({ target, mode: 'stock' }) : setQuickEdit({ productIds: target.ids, mode: 'stock' }), assignField: () => setBulkFieldTarget(target),
    activate: () => requestBulkStatus(target, 'ACTIVE'), archive: () => requestBulkStatus(target, 'ARCHIVED'), remove: () => { if (target.scope === 'selection') bulkDeleteProducts() },
    updateSale: () => openSale({ productIds: target.ids, scope: target.scope }) })
  const selectionTarget: BulkTarget = { scope: 'selection', ids: selectedProductIds, cardCount: selectedProductCardCount, records: Object.values(selectedProductCache) }
  // The selection bar's actions (bulk-actions.ts, ProductSelectionBar.tsx) read the selection and call the old Toplu İşlemler menu's handlers.
  const bulkContext = bulkSelectionContext({ ids: selectedProductIds, cardCount: selectedProductCardCount, elevatedDenied: lacksElevatedRole, deleteDenied: bulkDeleteDenied,
    records: selectionTarget.records, connections: connectionsQuery.data?.items ?? [], activate: bulkActivatePlan, archive: bulkArchivePlan }, openFor(selectionTarget))
  return <section className="content f3 rr rr-products">{confirmImportDialog}{saleIntent && <Suspense fallback={null}><ProductSaleFlow key={saleIntent.press} intent={saleIntent} refresh={refresh} onDone={() => closeSale(saleIntent)} /></Suspense>}
    <div className="rr-ph"><div><div className="rr-crumb">Katalog</div><h1>Ürünler</h1></div><div className="rr-acts"><button type="button" className="rr-btn" onClick={() => setTransferOpen(true)} aria-haspopup="dialog"><RrIcon name="export" /><span className="rr-lbl-long">İçe / Dışa Aktar</span><span className="rr-lbl-short">Excel</span></button><button type="button" className="rr-btn" onClick={openProductImport}><RrIcon name="import" /><span className="rr-lbl-long">Platformdan Ürün Çek</span><span className="rr-lbl-short">Ürün Çek</span></button><Link className="rr-btn rr-primary" to="/products/new"><RrIcon name="plus" /><span className="rr-lbl-long">Yeni Ürün Ekle</span><span className="rr-lbl-short">Yeni Ürün</span></Link></div></div>
    <div className="rr-metrics rr-metrics-6"><article title="Katalogdaki renk kartı sayısı"><CardBackgroundIcon name="products" /><small>Toplam Ürün</small><strong><CountUp value={metric(summaryQuery.data?.totalCount)} /></strong></article><article title="Tüm varyantların stok toplamı"><CardBackgroundIcon name="layers" /><small>Stok Adeti</small><strong><CountUp value={metric(summaryQuery.data?.totalUnits)} /></strong></article><article title="Satışa açık renk kartı sayısı"><CardBackgroundIcon name="circleCheck" /><small>Aktif Ürün</small><strong><CountUp value={metric(summaryQuery.data?.activeCount)} /></strong></article><article title="Taslak kartı olan model sayısı"><CardBackgroundIcon name="packagePen" /><small>Taslak Ürün</small><strong><CountUp value={metric(draftCountQuery.data?.totalCount ?? undefined, draftCountQuery)} /></strong></article><article className={outOfStock > 0 ? 'rr-bad' : undefined} title="Tüm varyantları tükenen renk kartı sayısı"><CardBackgroundIcon name="shirtX" tone={toneAbove(outOfStock, 'bad')} /><small>Stoksuz Ürün</small><strong><CountUp value={metric(summaryQuery.data?.outOfStockCount)} /></strong></article><button type="button" className={lowStock > 0 ? 'rr-metric-btn rr-warn' : 'rr-metric-btn'} onClick={() => setLowStockOpen(true)} aria-haspopup="dialog" title="Stoğu azalan renk kartı sayısı"><CardBackgroundIcon name="alertTriangle" tone={toneAbove(lowStock, 'warn')} /><small>Düşük Stok</small><strong><CountUp value={metric(summaryQuery.data?.lowStockCount)} /></strong></button></div>
    <div className="rr-fshell">
      <ViewTabsWithMore className="product-status-tabs" ariaLabel="Ürün durumları" value={status || 'ALL'} onChange={value => setStatus(value === 'ALL' ? '' : value)} items={productStatusTabs.map(([value, label, icon]) => ({ value: value || 'ALL', label: viewTabLabel(icon, <span className="rv-tab-text" data-text={label} title={tabUnit(value)}>{label}</span>), count: tabCount(value) }))} />
      <RrFilterCard active={[Boolean(platform), Boolean(stock), Boolean(tags), Boolean(catalogSort)].filter(Boolean).length}><div className="rr-filters rr-has-sort">
        <ProductSearchField value={search} onChange={setSearch} onSearch={text => setSearchFilter(text.trim())} />
        <div className="rr-fld"><small>Stok Durumu</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} onClick={toggle}><span>{productStockOptions.find(option => option.value === (stock || 'ALL'))?.label}</span><RrIcon name="chev" /></button>}>{columnPop('Stok Durumu', productStockOptions, stock, setStock)}</RrAnchor></div>
        <ProductTagFilterField value={tags} onChange={setTags} />
        <div className="rr-fld"><small>Sıralama</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} onClick={toggle}><span>{sortOptions.find(option => option[0] === sortValue)?.[1]}</span><RrIcon name="chev" /></button>}>{close => <div className="rr-pop" role="listbox">{sortOptions.map(([value, label]) => { const on = value === sortValue; return <button key={value} type="button" className={`rr-opt${on ? ' rr-on' : ''}`} role="radio" aria-checked={on} onClick={() => { setSortValue(value); close() }}><span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{label}</span></button> })}</div>}</RrAnchor></div>
        <div className="rr-fbtns"><button type="button" className="rr-btn rr-clear" disabled={!(search || status || platform || stock || tags)} onClick={() => { setSearch(''); setStatus(''); setPlatform(''); setStock(''); setTags('') }}>Temizle</button><button type="button" className="rr-btn rr-primary" onClick={() => setSearchFilter(search.trim())}>Filtrele</button></div>
      </div></RrFilterCard>
    </div>
    {(query.error ?? summaryQuery.error ?? connectionsQuery.error) && <RrError error={query.error ?? summaryQuery.error ?? connectionsQuery.error} onRetry={() => { void query.refetch(); void summaryQuery.refetch() }} />}
    <div className="rr-panel"><div className={`rr-panel-h${bulkHeadOpen ? ' rr-pbulk pbulk-head' : ''}`}><div><h2>Ürün Kataloğu</h2><p>{catalogCount}
        <TagSelectAllLink tags={tags} count={totalCount} done={allProductsSelected || allVisibleSelected && !hasMoreProductsToSelect} busy={selectingAllProducts}
          onSelect={() => hasMoreProductsToSelect ? void selectAllFilteredProducts() : toggleAllVisible()} /></p>
      </div><ProductFilterBulk count={totalCount} active={Boolean(searchFilter || status || platform || stock || tags)} phone={dockPhone} filterKey={productFilterParams(productFilters).toString()}
        onOpen={setBulkHeadOpen} panel={{ elevatedDenied: lacksElevatedRole, connections: connectionsQuery.data?.items ?? [], open: openFor, notify: showProductToast,
          filters: { status, setStatus, stock, setStock, tags, setTags, platform, setPlatform, search, setSearch, platforms } }} />
      <RrPageSize remember="products" value={pageSize} sizes={[20, 50, 100]} onChange={setPageSize} label={!dockPhone} /></div>
      {selectedProductIds.length > 0 && hasMoreProductsToSelect && <div className="rr-xsel" role="status"><span><b>{allProductsSelected ? 'Tüm modeller seçildi.' : `${selectedProductCardCount.toLocaleString('tr-TR')} model seçildi.`}</b> {allProductsSelected ? `${selectedProductIds.length.toLocaleString('tr-TR')} renk kartı toplu işlemlere dahil.` : 'Diğer sayfalardaki modeller seçime dahil değil.'}</span>{allProductsSelected ? <button type="button" className="rr-btn rr-link" onClick={() => { setSelectedProductIds([]); setSelectedProductCache({}); setAllProductsSelected(false) }}>Seçimi Temizle</button> : <button type="button" className="rr-btn rr-link" onClick={() => void selectAllFilteredProducts()} disabled={selectingAllProducts}>{selectingAllProducts ? 'Tüm Sayfalar Seçiliyor…' : `Tüm ${totalCount.toLocaleString('tr-TR')} Modeli Seç`}</button>}</div>}
      <div ref={productListRef} onFocus={revealFocusedInTable} className={`rr-tblwrap${query.isPlaceholderData ? ' is-stale-data' : ''}`} aria-busy={query.isPlaceholderData || undefined} inert={rowsOfOtherList || undefined}>{query.isLoading && !pageProducts.length ? <RrLoading text="Ürünler yükleniyor…" /> : <table className="rr-tbl rr-ptbl">
        <colgroup><col className="rr-c-pd" /><col className="rr-c-var" /><col className="rr-c-pr" /><col className="rr-c-st" /><col className="rr-c-pl" /><col className="rr-c-status" /><col className="rr-c-act" /></colgroup>
        <thead><tr>
          <RrHeadCell label="Ürün Detayı" extra={<input type="checkbox" className="rr-cb" checked={allVisibleSelected} onChange={toggleAllVisible} aria-label={`${pageProductGroups.length} modelin tümünü seç`} style={{ marginRight: 8 }} />} />
          <RrHeadCell label="Varyant" />
          <RrHeadCell label="Fiyat" sort={catalogSort?.field === 'price' ? catalogSort.direction : null} onSort={() => toggleCatalogSort('price')} />
          <RrHeadCell label="Stok" sort={catalogSort?.field === 'stock' ? catalogSort.direction : null} onSort={() => toggleCatalogSort('stock')} active={Boolean(stock)} pop={columnPop('Stok Durumu', productStockOptions, stock, setStock)} />
          <RrHeadCell label="Platform Durumu" active={Boolean(platform)} pop={platformPop} />
          <RrHeadCell label="Durum" active={Boolean(status)} pop={columnPop('Ürün Durumu', productStatusOptions, status, setStatus, true)} />
          <RrHeadCell label="İşlemler" />
        </tr></thead>
        <tbody ref={progressiveProducts.containerRef}>{!pageProducts.length ? !query.isError && <tr><td className="rr-empty-row" colSpan={7}><ListEmptyState icon="products" noun="Ürün" hasActiveFilters={Boolean(search || status || platform || stock || tags)} filteredHint="Filtrelerle eşleşen ürün yok." emptyHint="Ürünler pazaryerlerinden çekilir ya da elle eklenir." onClear={() => { setSearch(''); setStatus(''); setPlatform(''); setStock(''); setTags('') }} /></td></tr> : progressiveProducts.rows.map((group, rowIndex) => <ProductColorRows priority={rowIndex < 6} key={group.id} group={group} selected={group.products.every(product => selectedProductIds.includes(product.id))} actions={rowActions} elevatedDenied={lacksElevatedRole} updateConnections={updateConnections} />)}{pageProducts.length > 0 && <PendingRows height={progressiveProducts.pendingHeight} colSpan={7} />}</tbody>
      </table>}</div>
      {totalCount > 0 && <Pager ref={productPagerRef} page={currentPage} totalPages={totalPages} hasNext={currentPage < totalPages && Boolean(nextPageCursor)} disabled={query.isFetching} loading={pageJumping} onPageChange={value => void goToPage(value)} onPrevious={() => void goToPage(currentPage - 1)} onNext={goToNextPage} summary={pagerSummary({ page: currentPage, pageSize, shown: pageProductGroups.length, total: totalCount, noun: "model" })} ariaLabel="Ürün sayfaları" />}
    </div>
    <StickyActionBar open={selectedProductIds.length > 0} label="Toplu işlemler" className="rr-bulk rr-pbulk" lead={<span className="rr-grow rr-bulk-count"><span>{allProductsSelected ? 'Tüm modeller seçildi' : `${selectedProductCardCount.toLocaleString('tr-TR')} model seçildi`}</span>{hasMoreProductsToSelect && !allProductsSelected && <button type="button" className="rr-btn rr-link rr-bulk-all" onClick={() => void selectAllFilteredProducts()} disabled={selectingAllProducts}>{selectingAllProducts ? 'Seçiliyor…' : `Tümünü Seç (${totalCount.toLocaleString('tr-TR')})`}</button>}</span>}><button type="button" className="rr-btn rr-quiet rr-bulk-clear" data-dock-clear data-dock-count={selectedProductCardCount} aria-label={`${selectedProductCardCount} seçili, seçimi kaldır`} title="Seçimi Temizle" onClick={() => { setSelectedProductIds([]); setSelectedProductCache({}); setAllProductsSelected(false) }}><RrIcon name="close" /><span>Seçimi Temizle</span></button>{dockPhone && !allProductsSelected && (hasMoreProductsToSelect || !allVisibleSelected) && <button type="button" className="rr-btn rr-bulk-select-all" data-dock-keep onClick={() => hasMoreProductsToSelect ? void selectAllFilteredProducts() : toggleAllVisible()} disabled={selectingAllProducts}>{selectingAllProducts ? 'Seçiliyor…' : `Tümünü Seç (${(hasMoreProductsToSelect ? totalCount : pageProductGroups.length).toLocaleString('tr-TR')})`}</button>}{dockPhone ? <ProductSelectionPhone context={bulkContext} /> : <ProductSelectionMega context={bulkContext} />}</StickyActionBar><span className="sr-only" aria-live="polite">{selectedProductIds.length > 0 && (dockPhone || !hasMoreProductsToSelect) ? (allProductsSelected ? 'Tüm modeller seçildi' : `${selectedProductCardCount.toLocaleString('tr-TR')} model seçildi`) : ''}</span>
    {statusRequest && <BulkStatusModal request={statusRequest} recordOf={id => selectedProductCache[id] ?? loadedProductById.get(id)} progress={statusProgress}
      onClose={() => setStatusRequest(null)} onConfirm={() => void bulkSetProductStatus(statusRequest.status, statusRequest.productIds, statusRequest.scope)} />}
    {filterEdit && <Suspense fallback={null}><FilterPriceStockWindow mode={filterEdit.mode} target={filterEdit.target} connections={publicationConnections} onClose={() => setFilterEdit(null)}
      onDone={notice => { showProductToast(notice.title, notice.message, notice.kind, { operation: filterEdit.mode === 'price' ? 'Toplu Fiyat Değişikliği' : 'Toplu Stok Değişikliği', details: notice.details, record: true }); void refreshQuickEdit() }} /></Suspense>}
    {quickEdit && <ProductQuickEditModal products={quickEditProducts} connections={publicationConnections} mode={quickEdit.mode} onChanged={refreshQuickEdit} onResult={showProductToast} onClose={() => setQuickEdit(null)} />}
    {deleteRequest && <ProductDeleteConfirmModal request={deleteRequest} deleting={deletingProducts} onClose={() => setDeleteRequest(null)} onConfirm={() => void confirmProductDelete()} />}
    {productImportOpen && <RrModal crumb="Katalog Çekimi" label="Platformdan Ürün Çekme" modalClass="rr-pimport-modal" title={<>Platformdan Ürün Çekme<TitleHint label="Platformdan Ürün Çekme">Bağlı pazaryerlerindeki ürünleri panel kataloğunuza çekin. İşlem salt okunurdur; pazaryerlerine hiçbir veri gönderilmez.</TitleHint></>} size="lg" locked={productImporting} onClose={() => setProductImportOpen(false)} foot={<><span className="rr-note">{productImportConnectionIds.length ? <><b>{productImportConnectionIds.length} bağlantı</b> seçili, {productImportMappingStart ? mappingStartWords[productImportMappingStart].run : productImportMethod === 'SINGLE' ? 'Tek Ürün Çekimi' : titleTr(productImportModeLabels[productImportMode] ?? '')}</> : 'Bağlantı seçilmedi'}</span><button type="button" className="rr-btn" onClick={() => setProductImportOpen(false)} disabled={productImporting}>Vazgeç</button><button type="button" className="rr-btn rr-primary" onClick={() => void importProductsFromPlatforms()} disabled={productImporting || !productImportConnectionIds.length || productImportChoiceMissing} title={productImportChoiceMissing ? 'En az bir seçenek işaretleyin' : undefined}><RrIcon name="import" />{productImporting ? 'Kuyruğa Alınıyor…' : productImportMappingStart ? mappingStartWords[productImportMappingStart].button : 'Çekimi Başlat'}</button></>}>
      <div className="rr-conns-head"><div className="rr-h3">Pazaryeri Bağlantıları</div>{productImportMethod === 'BULK' && connections.length > 1 && <button type="button" className="rr-btn rr-link" onClick={() => setProductImportConnectionIds(ids => connections.every(connection => ids.includes(connection.id)) ? [] : connections.map(connection => connection.id))}>{connections.every(connection => productImportConnectionIds.includes(connection.id)) ? 'Seçimi Kaldır' : 'Tümünü Seç'}</button>}</div>
      {connections.length ? <div className="rr-srcs rr-conns">{connections.map(connection => { const selected = productImportConnectionIds.includes(connection.id); return <label key={connection.id} className={`rr-src${selected ? ' rr-on' : ''}`} title={`${connection.platformCode}, ${connection.externalStoreId}`}><input type="checkbox" className="rr-cb" checked={selected} onChange={() => setProductImportConnectionIds(ids => selected ? ids.filter(id => id !== connection.id) : productImportMethod === 'SINGLE' ? [connection.id] : [...ids, connection.id])} /><RrLogo code={connection.platformCode} /><span><b><span>{connection.displayName}</span><span className="rr-src-ok" title="Aktif bağlantı" aria-label="Aktif bağlantı"><RrIcon name="check" size={13} /></span></b><small>Mağaza {shortStoreId(connection.externalStoreId)}</small></span></label> })}</div> : <div className="rr-callout rr-warn"><RrIcon name="alert" /><span>Çekime uygun, aktif veya doğrulanmış bir pazaryeri bağlantısı bulunamadı.</span></div>}
      <div className="rr-seg" role="tablist" aria-label="Ürün çekim türü"><button type="button" role="tab" aria-selected={productImportMethod === 'BULK'} className={productImportMethod === 'BULK' ? 'rr-on' : undefined} onClick={() => setProductImportMethod('BULK')}>Toplu Çekim</button><button type="button" role="tab" aria-selected={productImportMethod === 'SINGLE'} className={productImportMethod === 'SINGLE' ? 'rr-on' : undefined} onClick={() => { setProductImportMethod('SINGLE'); setProductImportConnectionIds(ids => ids.slice(0, 1)) }}>Tek Ürün Çekimi</button></div>
      {productImportMethod === 'SINGLE' ? <label className="rr-fld"><small>{titleTr(singleLookupLabel)}</small><input className="rr-in" value={productImportLookup} onChange={event => setProductImportLookup(event.target.value)} placeholder={singleLookupLabel} /><em>{singleProductLookupHint(selectedImportPlatforms[0] ?? '')}</em></label> : <><div className="rr-h3">Çekim Kapsamı</div><div className="rr-radios">{([['FULL', 'Tam Katalog Taraması'], ['NEW_ONLY', 'Yeni Ürünleri Çek'], ...(productImportOptions.showExistingMode ? [['EXISTING_ONLY', 'Mevcut Ürünleri Güncelle']] : []), ['MAPPING_ONLY', 'Ürün Eşleme']] as Array<[typeof productImportMode, string]>).map(([value, label]) => <label key={value} className={`rr-rcard${productImportMode === value ? ' rr-on' : ''}`}><input type="radio" name="product-import-mode" value={value} checked={productImportMode === value} onChange={() => setProductImportMode(value)} hidden /><span className="rr-radio-dot" aria-hidden="true" /><span><b>{label}</b><small>{productImportModeDescription(value, selectedImportPlatforms)}</small></span></label>)}</div></>}
      {productImportOptions.showOptionsSection && <><div className="rr-h3">Gelişmiş Seçenekler</div><div className="rr-srcs">
        {productImportOptions.showUpdateExisting && <label className={`rr-src${productImportUpdateExistingProducts ? ' rr-on' : ''}`}><input type="checkbox" className="rr-cb" checked={productImportUpdateExistingProducts} onChange={event => setProductImportUpdateExistingProducts(event.target.checked)} /><span><b>Mevcut Ürün Bilgilerini Güncelle</b><small>{updateExistingHint(productImportUpdateExistingProducts)}{productImportOptions.updateExistingScopeNote ? ` ${productImportOptions.updateExistingScopeNote}` : ''}</small></span></label>}
        {productImportOptions.showPriceStock && <label className={`rr-src${productImportUpdatePrices ? ' rr-on' : ''}`}><input type="checkbox" className="rr-cb" checked={productImportUpdatePrices} onChange={event => setProductImportUpdatePrices(event.target.checked)} /><span><b>Fiyatları Güncelle</b><small>{productImportUpdatePrices ? 'Açık: panel satış ve liste fiyatı pazaryerindeki fiyatla değiştirilir.' : 'Kapalı: panelde var olan fiyatlar korunur.'}{productImportOptions.priceStockScopeNote ? ` ${productImportOptions.priceStockScopeNote}` : ''}</small></span></label>}
        {productImportOptions.showPriceStock && <label className={`rr-src${productImportUpdateStock ? ' rr-on' : ''}`}><input type="checkbox" className="rr-cb" checked={productImportUpdateStock} onChange={event => setProductImportUpdateStock(event.target.checked)} /><span><b>Stokları Güncelle</b><small>{productImportUpdateStock ? 'Açık: panel stoğu pazaryerindeki stokla değiştirilir; değişim stok hareketlerine yazılır.' : 'Kapalı: panelde var olan stok korunur.'}{productImportOptions.priceStockScopeNote ? ` ${productImportOptions.priceStockScopeNote}` : ''}</small></span></label>}
        {productImportOptions.readOnlyNotes.map(note => <div key={note} className="rr-src"><span><b>İçerik Koruması</b><small>{note}</small></span></div>)}
        {productImportOptions.showArchived && <label className={`rr-src${productImportIncludeArchived ? ' rr-on' : ''}`}><input type="checkbox" className="rr-cb" checked={productImportIncludeArchived} onChange={event => setProductImportIncludeArchived(event.target.checked)} /><span><b>{selectedImportHasShopify ? 'Arşiv ve Taslak Ürünlerini Dahil Et' : 'Arşiv Ürünlerini Dahil Et'}</b><small>{productImportIncludeArchived ? 'Açık: aktif ve arşivlenmiş ürünler birlikte çekilir.' : 'Kapalı: yalnızca aktif ürünler çekilir.'}</small></span></label>}
        {productImportMappingStart && <MappingPreviewChoice start={productImportMappingStart} onChange={setProductImportSummaryOnly} />}
        {productImportOptions.showPendingApproval && <label className={`rr-src${productImportIncludePendingApproval ? ' rr-on' : ''}`}><input type="checkbox" className="rr-cb" checked={productImportIncludePendingApproval} onChange={event => setProductImportIncludePendingApproval(event.target.checked)} /><span><b>Onay Bekleyen Ürünleri Dahil Et</b><small>{productImportIncludePendingApproval ? 'Açık: onay sürecindeki Trendyol ürünleri de işlenir.' : 'Kapalı: yalnızca onaylı Trendyol ürünleri işlenir.'}</small></span></label>}
      </div></>}
      {(productImportOptions.showUpdateExisting || productImportOptions.showPriceStock) && <div className={`rr-callout${productImportChoiceMissing ? ' rr-warn' : ''}`} role="status" data-testid="product-import-choice-summary"><RrIcon name={productImportChoiceMissing ? 'alert' : 'info'} /><span>{productImportChoiceSummary(productImportMethod, productImportChoices)}</span></div>}
      {activeProductSyncJobs.length > 0 && <section className="rr-dsec" aria-live="polite"><header><div className="rr-h3">Devam Eden Çekimler</div><p>{activeProductSyncJobs.length} işlem</p></header>{activeProductSyncJobs.map(job => { const received = Math.max(0, job.progressReceived); const percent = productSyncPercent(job); const label = job.progressLabel ? productSyncLabel(job.progressLabel) : (job.status === 'PENDING' ? 'Kuyrukta bekliyor' : 'Çekim çalışıyor'); const mapping = job.progressLabel?.includes('Eşlenen') ?? false; const jobConnection = (connectionsQuery.data?.items ?? []).find(item => item.id === job.connectionId); return <div className="rr-job" key={job.id}><div className="rr-job-h">{jobConnection && <RrLogo code={jobConnection.platformCode} />}<b>{jobConnection && <span className="rr-job-src">{jobConnection.displayName}</span>}{label}</b><span className="rr-num">{percent == null ? '—' : `%${percent}`}</span><button type="button" className="rr-btn rr-quiet" style={{ height: 28 }} disabled={cancelProductSync.isPending} onClick={() => cancelProductSync.mutate(job.id)}>Durdur</button></div><span className={percent == null ? 'rr-bar rr-bar-wait' : 'rr-bar'} role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent ?? undefined}><i style={percent == null ? undefined : { width: `${percent}%` }} /></span><div className="rr-job-c"><span>Alınan <b className="rr-num">{received.toLocaleString('tr-TR')}</b></span><span>{mapping ? 'Eşlenen' : 'İşlenen'} <b className="rr-num">{job.progressProcessed.toLocaleString('tr-TR')}</b></span><span>{mapping ? 'Eşleşmeyen' : 'Atlanan'} <b className="rr-num">{job.progressSkipped.toLocaleString('tr-TR')}</b></span><span>Hatalı <b className="rr-num rr-bad">{job.progressFailed.toLocaleString('tr-TR')}</b></span></div></div> })}</section>}
    </RrModal>}
    {transferOpen && <ProductTransferDialog onClose={() => setTransferOpen(false)} />}
    {publishProductId && <Suspense fallback={null}><ProductPublishPopup productId={publishProductId} onClose={() => { setPublishProductId(null); void client.invalidateQueries({ queryKey: queryKeys.products() }) }} /></Suspense>}
    {/* One product card (a whole model family) opens the very same popup as its row's Platformlarda Yayınla. */}
    {compareIds && compareIds.length > 0 && <Suspense fallback={null}><ProductComparison productIds={compareIds} onClose={() => setCompareIds(null)} /></Suspense>}
    {stockResendIds && stockResendIds.length > 0 && <Suspense fallback={null}><StockResendDialog productIds={stockResendIds} onClose={() => setStockResendIds(null)} onDone={notice => showProductToast(notice.title, notice.message, notice.kind, { operation: stockResendMenuLabel, record: true, settledJobIds: notice.settledJobIds }, { lines: notice.lines, persistent: notice.kind !== 'success' })} /></Suspense>}
    {bulkFieldTarget && bulkFieldTarget.ids.length > 0 && <Suspense fallback={null}><BulkFieldDialog {...selectionModelGroups(bulkFieldTarget.ids, recordIn(bulkFieldTarget))} cardCount={bulkFieldTarget.cardCount} scope={bulkFieldTarget.scope} onClose={() => setBulkFieldTarget(null)} onDone={async outcome => { showProductToast(outcome.title, outcome.message, outcome.kind, outcome.skipped ? { operation: 'Toplu Değer Ata', details: outcome.skipped.details, target: outcome.skipped.target, record: true } : { operation: 'Toplu Değer Ata' }); setBulkFieldTarget(null); await refresh().catch(() => undefined) }} /></Suspense>}
    {bulkPublishTarget && bulkPublishTarget.cardCount === 1 && bulkPublishTarget.ids[0] && <Suspense fallback={null}><ProductPublishPopup productId={bulkPublishTarget.ids[0]} onClose={() => { setBulkPublishTarget(null); void client.invalidateQueries({ queryKey: queryKeys.products() }) }} /></Suspense>}
    {(bulkUpdateTarget || rowUpdateIds) && <Suspense fallback={null}><BulkPlatformUpdateDialog productIds={rowUpdateIds ?? bulkUpdateTarget?.ids ?? []} cardCount={rowUpdateIds ? 1 : bulkUpdateTarget?.cardCount ?? 0} scope={rowUpdateIds ? 'selection' : bulkUpdateTarget?.scope} connections={connectionsQuery.data?.items ?? []} products={[...(bulkUpdateTarget?.records ?? Object.values(selectedProductCache)), ...products]} onClose={() => { setBulkUpdateTarget(null); setRowUpdateIds(null) }} onDone={notice => showProductToast(notice.title, notice.message, notice.kind, { operation: 'Toplu Güncelleme', settledJobIds: notice.settledJobIds, ...notice.details ? { details: notice.details, record: true } : { record: notice.record } }, { lines: notice.lines, persistent: notice.persistent })} /></Suspense>}
    {bulkPublishTarget && bulkPublishTarget.cardCount !== 1 && <Suspense fallback={null}><BulkPublishDialog productIds={bulkPublishTarget.ids} cardCount={bulkPublishTarget.cardCount} scope={bulkPublishTarget.scope} connections={publicationConnections} products={[...bulkPublishTarget.records, ...products]} onClose={() => setBulkPublishTarget(null)} onDone={notice => showProductToast(notice.title, notice.message, notice.kind, { operation: 'Toplu Yayın', settledJobIds: notice.settledJobIds, ...notice.details ? { details: notice.details, record: true } : { record: notice.record } }, { lines: notice.lines, persistent: notice.persistent })} /></Suspense>}
    {lowStockOpen && <Suspense fallback={null}><LowStockDetailsModal products={lowStockQuery.data?.items ?? []} loading={lowStockQuery.isLoading} error={lowStockQuery.error} onClose={() => setLowStockOpen(false)} onImageClick={(url, title, modelCode, color) => setLightboxImage({ url, title, modelCode, color })} /></Suspense>}
    {lightboxImage && <ImageLightboxModal image={lightboxImage} onClose={() => setLightboxImage(null)} />}
  </section>
}
const productImportModeLabels: Record<string, string> = { FULL: 'Tam katalog taraması', NEW_ONLY: 'Yeni ürünleri çek', EXISTING_ONLY: 'Mevcut ürünleri güncelle', MAPPING_ONLY: 'Ürün eşleme' }
function shortStoreId(id: string) { return id.length > 14 ? `${id.slice(0, 8)}…${id.slice(-4)}` : id }
