// Code the catalog routes share (product list, product editor): types, helpers and windows.
// Each route lives in its own module so it loads as its own chunk.
import type { ApiAnswer, Written } from '../../shared/api/api-answer'
import type { JobAccepted } from '../../shared/api/generated/api-types'
import { type ReactNode } from 'react'
import { Link } from 'react-router'
import { UiIcon, useBackTarget } from '../../shared/components'
import './product-import.css'
import './variant-header-menu.css'
import './publish-platform-issues.css'
import './products-responsive.css'
import './catalog-polish.css'
import './products-sade.css'
import { RrImagePreview } from '../../shared/ui/rr-components'
import { type VariantAttributeAssignment } from './variant-attribute-assignments'
import { mergeVariantOptionEntries, parseVariantOptionSignature } from './variant-option-matching'
import { productPublicationChannelMode } from './product-publication-channels'
import { formatPanelColorValue } from '../marketplace/color-value-format'

export type Versioned = { id: string; version: number }
export type Category = Versioned & { name: string; path: string; depth: number; isLeaf: boolean; isActive: boolean }
export type Brand = Versioned & { name: string; isActive: boolean }
export type Attribute = Versioned & { code: string; name: string; dataType: string; values: Array<{ id: string; value: string }>; roles?: string[] | null }
export type ProductAttributeAssignment = VariantAttributeAssignment
export type Variant = Product['variants'][number]
// missingVariantCount: variants the marketplace no longer knows (link NOT_FOUND or REJECTED), not in matchedVariantCount.
// onSale/offSale…VariantCount: matched variants the marketplace says are on sale / closed to sale (the rest unknown);
// offSaleStockZeroVariantCount: the closed ones whose only named reason is a stock of 0 (sale-state.ts).
// A panel row type, not an answer alias: the bulk dialogs also build these rows themselves (a queued send), and the
// contract's statuses fit into it.
export type ProductPlatformStatus = {
  platform: string;
  platformCode?: string;
  status: string;
  matchedVariantCount?: number;
  variantCount?: number;
  isChecking?: boolean;
  missingVariantCount?: number;
  onSaleVariantCount?: number;
  offSaleVariantCount?: number;
  offSaleStockZeroVariantCount?: number;
  offSaleReasonCounts?: Record<string,
  number> | null;
  rejectionReason?: string | null;
  rejectedVariantCount?: number;
  pendingVariantCount?: number;
  resubmittedVariantCount?: number;
  updatingVariantCount?: number;
  reviewVariantCount?: number;
  // Variants whose link the owner cut there (Bağlantıyı Kopar); left out when there are none.
  unlinkedVariantCount?: number | null
  // Of those the ones Eşleştirmeyi Dene cut because the marketplace did not hold them; it may ask about them again.
  unlinkedByLookupVariantCount?: number | null
  // The owner's last "Satışa Aç / Kapat" there while the marketplace's list does not show it (sale-request.ts).
  saleRequest?: { request: string; requestedAt: string; outcome: string } | null
}
// A panel row type, not an answer alias: the editor also builds these rows itself (a new card's pricing per store), and
// the contract's variant statuses fit into it.
export type VariantPlatformStatus = {
  platform: string; platformCode: string; isLinked: boolean; status?: string
  // Present at the marketplace (a variant link or a LIVE listing); isLinked also counts a variant only queued for
  // publication there.
  isMatched?: boolean
  // The marketplace no longer knows the variant (its link is NOT_FOUND or REJECTED): neither matched nor live there.
  isMissing?: boolean
  connectionId?: string | null; offerId?: string | null; listPrice?: number | null; salePrice?: number | null
  currency?: string | null; vatRate?: number | null; vatInclusion?: string | null; roundingMode?: string | null
  safetyStock?: number | null; offerVersion?: number | null; offerStatus?: string | null
  // The offer's stored "Özel Fiyat" choice (true follows the panel price); null was never chosen. Read it through
  // offerFollowsPanel (quick-price-edit.ts), never on its own.
  followsPanelPrice?: boolean | null
  // The own price a product file left waiting while Özel Fiyat is off (own-price-amount.ts › waitingOwnPrice).
  ownListPrice?: number | null
  ownSalePrice?: number | null
  // Whether the marketplace sells the variant now (ON_SALE / OFF_SALE; null unknown) and why it is closed, beside the
  // publication status and never part of it (sale-state.ts).
  saleState?: string | null; saleStateReason?: string | null
  // The variant's own listing state there (LIVE, REJECTED, APPROVAL_PENDING, UNKNOWN …; null = no listing) and the
  // marketplace's reason while it is REJECTED (variant-status.ts).
  listingStatus?: string | null; rejectionReason?: string | null
}
// A card as GET /products/{id} and the card writes answer it: every member present, null when unset.
export type Product = ApiAnswer<'getProductsById'>
// GET /products answers the same card but leaves its null members out (CatalogEndpoints.ProductListJson); the list
// pages read its rows through readProductListItem (product-list-item.ts), which gives them back as null.
export function variantColorKey(variant: Variant) {
  const color = preferredColorOption(variantOptionEntries(variant))
  return color?.value.trim().toLocaleLowerCase('tr-TR') || null
}
// One collator each, not one a comparison: a list of 2.000 variants compares its labels tens of thousands of times.
const labelOrder = new Intl.Collator('tr-TR', { sensitivity: 'base', numeric: true })
export function compareLabelsAlphabetically(left: string, right: string) {
  return labelOrder.compare(left.trim(), right.trim())
}
type SortRank = ReturnType<typeof optionValueSortRank>
const compareSortRanks = (left: SortRank, right: SortRank) => left.bucket - right.bucket
  || left.primary - right.primary
  || left.secondary - right.secondary
  || labelOrder.compare(left.text, right.text)
export function compareOptionValues(attributeName: string, left: string, right: string) {
  return compareSortRanks(optionValueSortRank(attributeName, left), optionValueSortRank(attributeName, right))
}
// What a variant is sorted by: its colour, then its size, then its whole label. Read from the label once a variant, not at every comparison of the sort.
function variantSortKey(label: string) {
  const options = parseVariantOptionSignature(label)
  const color = options.find(option => isColorOptionName(option.name))?.value
  const size = options.find(option => ['BEDEN', 'SIZE', 'SIZ', 'NUMARA', 'NUMBER'].includes(normalizeVariantOptionName(option.name)))?.value
  return { label, color, size: size ? optionValueSortRank('Beden', size) : undefined }
}
function compareVariantSortKeys(left: ReturnType<typeof variantSortKey>, right: ReturnType<typeof variantSortKey>) {
  return (left.color && right.color ? compareLabelsAlphabetically(left.color, right.color) : 0)
    || (left.size && right.size ? compareSortRanks(left.size, right.size) : 0)
    || compareLabelsAlphabetically(left.label, right.label)
}
// Variants by colour, size and label, then by stock code.
export function sortByVariant<T>(items: readonly T[], variantOf: (item: T) => { optionSignature?: string | null; sku: string }): T[] {
  return items.map(item => { const { optionSignature, sku } = variantOf(item); return { item, sku, key: variantSortKey((optionSignature || sku).trim()) } })
    .sort((left, right) => compareVariantSortKeys(left.key, right.key) || compareLabelsAlphabetically(left.sku, right.sku))
    .map(entry => entry.item)
}
export type MarketplaceConnection = ApiAnswer<'getConnections'>['items'][number]
export type AcceptedJob = Written<JobAccepted>
export const productPublicationMode = (item: MarketplaceConnection) => productPublicationChannelMode(item.platformCode, item.status, item.externalWritesEnabled)
export const isProductPublicationConnection = (item: MarketplaceConnection) => productPublicationMode(item) === 'PUBLISH'
export type LightboxImage = { url: string; title: string; modelCode?: string | null; color?: string | null; size?: string | null }
// "Model Kodu: RYP004, Renk: Lacivert, Beden: M"; what the caller does not know is left out, and without a model code nothing shows.
export function lightboxCodes(image: Pick<LightboxImage, 'modelCode' | 'color' | 'size'>) {
  const modelCode = image.modelCode?.trim()
  if (!modelCode || modelCode === '—') return ''
  return [`Model Kodu: ${modelCode}`, image.color?.trim() ? `Renk: ${image.color.trim()}` : '', image.size?.trim() ? `Beden: ${image.size.trim()}` : ''].filter(Boolean).join(', ')
}
export function ImageLightboxModal({ image, onClose }: { image: LightboxImage; onClose: () => void }) {
  return <RrImagePreview title={image.title} crumb={lightboxCodes(image) || undefined} sources={[image.url]} onClose={onClose} />
}
export type ParsedVariantOption = { name: string; value: string }
// A catalogue has a handful of option names and asks about each of them for every variant: each is worked out once.
const normalizedOptionNames = new Map<string, string>()
export function normalizeVariantOptionName(name: string) {
  const known = normalizedOptionNames.get(name)
  if (known !== undefined) return known
  // "Size" upper-cased in Turkish is "SİZE": the dot goes, so an English name is known too.
  const normalized = name.replace(/[\s_-]+/g, '').toLocaleUpperCase('tr-TR').replaceAll('İ', 'I')
  normalizedOptionNames.set(name, normalized)
  return normalized
}
export function isWebColorOptionName(name: string) {
  return ['WEBCOLOR', 'WEBCOLOUR', 'WEBRENK'].includes(normalizeVariantOptionName(name))
}
export function isColorOptionName(name: string) {
  return ['RENK', 'RENKLER', 'COLOR', 'COLORS', 'COLOUR', 'COLOURS', 'WEBCOLOR', 'WEBCOLOUR', 'WEBRENK'].includes(normalizeVariantOptionName(name))
}
export function formatCatalogOptionLabel(value: string) {
  const legacyColorLabels: Record<string, string> = {
    GRI: 'Gri',
    HAKI: 'Haki',
    KAHVERENGI: 'Kahverengi',
    LACIVERT: 'Lacivert',
    SIYAH: 'Siyah',
    YESIL: 'Yeşil',
    MAVI: 'Mavi',
    KIRMIZI: 'Kırmızı'
  }
  const key = value.trim().toLocaleUpperCase('tr-TR')
  return legacyColorLabels[key] ?? formatPanelColorValue(value)
}
export function preferredColorOption(options: ParsedVariantOption[]) {
  return options.find(option => isColorOptionName(option.name) && !isWebColorOptionName(option.name))
    ?? options.find(option => isColorOptionName(option.name))
}
export function variantOptionEntries(variant: Pick<Variant, 'optionSignature' | 'options'>) {
  const options = Object.entries(variant.options ?? {}).map(([name, value]) => ({ name, value: cleanOptionValue(value) }))
  return mergeVariantOptionEntries(options, parseVariantOptionSignature(variant.optionSignature ?? ''))
}
export function cleanOptionValue(value: string) {
  return value.replace(/^["“”]+|["“”]+$/g, '').trim()
}
export const standardSizeOrder = new Map([
  ['XXXS', 0], ['3XS', 0], ['XXS', 1], ['2XS', 1], ['XS', 2], ['S', 3], ['M', 4], ['L', 5], ['XL', 6],
  ['2XL', 7], ['3XL', 8], ['4XL', 9], ['5XL', 10], ['6XL', 11], ['7XL', 12], ['8XL', 13], ['9XL', 14]
])
export function optionValueSortRank(attributeName: string, rawValue: string) {
  const name = normalizeVariantOptionName(attributeName)
  const value = cleanOptionValue(rawValue).toLocaleUpperCase('tr-TR').replace(/\s+/g, ' ').trim()
  const compactValue = value.replace(/\s+/g, '')
  if (!['BEDEN', 'SIZE', 'SIZ', 'NUMARA', 'NUMBER'].includes(name)) return { bucket: 0, primary: 0, secondary: 0, text: value }

  const ageRange = value.match(/^(\d+(?:[.,]\d+)?)\s*[-–]\s*(\d+(?:[.,]\d+)?)\s*AY$/)
  if (ageRange) return { bucket: 0, primary: Number(ageRange[1].replace(',', '.')), secondary: Number(ageRange[2].replace(',', '.')), text: value }
  const numericValue = value.match(/^\d+(?:[.,]\d+)?$/)
  if (numericValue) return { bucket: 1, primary: Number(value.replace(',', '.')), secondary: 0, text: value }
  const standardRank = standardSizeOrder.get(compactValue)
  if (standardRank !== undefined) return { bucket: 2, primary: standardRank, secondary: 0, text: value }
  return { bucket: 3, primary: 0, secondary: 0, text: value }
}
export function isVariantOptionName(name: string) {
  const normalized = normalizeVariantOptionName(name)
  return ['RENK', 'COLOR', 'COLOUR', 'WEBCOLOR', 'WEBCOLOUR', 'WEBRENK', 'BEDEN', 'SIZE', 'SIZ', 'NUMARA', 'NUMBER'].includes(normalized)
}
export const Tag = ({ children }: { children: ReactNode }) => <span className="tag">{children}</span>
export function Page({
  title,
  eyebrow,
  meta,
  action,
  className,
  children
}: {
  title: string;
  eyebrow: string;
  meta?: ReactNode;
  action?: ReactNode;
  className?: string;
  children: ReactNode
}) {
  const productBack = className?.includes('product-add-page');
  const shellBack = useBackTarget(productBack ? { to: '/products', label: 'Ürünler' } : null);
  return <section className={
    `content stitch-page ${className ?? ''}`
  }>
    <div className={
      `page-heading rv-page-head${productBack ? ' product-page-heading' : ''}`
    }>
      <div className={
        productBack ? `product-page-heading-copy${shellBack ? ' is-solo' : ''}` : undefined
      }>
        {productBack && !shellBack && <Link className="product-heading-back" to="/products" aria-label="Ürünler listesine dön"><UiIcon name="arrowLeft" /><span>Ürünler</span></Link>}
        <div className={productBack ? 'product-page-heading-title' : undefined}><p className="eyebrow">{eyebrow}</p><h1 title={title}>{title}</h1>{meta}</div>
      </div>
      {action}
    </div>
    {children}
  </section>
}
