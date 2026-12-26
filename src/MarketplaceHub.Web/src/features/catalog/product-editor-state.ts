import { ApiRequestError } from '../../shared/api'
import { SAME_SAVE_CODE_HOLDER } from './platform-code-rules'
import type { VariantStockSet } from './variant-stock-set'

// The key of the product snapshot the editor form was filled from. Every place that tells the editor "this version is
// already on screen" (the seed itself, an image deletion that bumps the version) must build it the same way, or the
// next refetch reseeds the form and drops unsaved edits.
// The stamp is what the product version does not cover: a variant's stock, panel price or channel offers change on
// their own versions (the products list's quick edit, orders, imports), and the form must refill for them too.
export function editorSeedKey(mode: 'edit' | 'copy', productId: string, version: number, stamp = '') {
  return `${mode}:${productId}:${version}${stamp ? `:${stamp}` : ''}`
}

type StampVariant = {
  id: string;
  version?: number | null;
  inventoryVersion?: number | null;
  onHand?: number | null;
  platformStatuses?: ReadonlyArray<{ connectionId?: string | null; offerId?: string | null; offerVersion?: number | null; followsPanelPrice?: boolean | null; ownListPrice?: number | null; ownSalePrice?: number | null }> | null
}
// A short text that changes whenever a variant's own version, its stock or one of its channel offers changes. An
// offer's "Özel Fiyat" choice, and the own price a product file left waiting, are stored without a new offer version, so
// they are stamped on their own.
export function editorDataStamp(variants: ReadonlyArray<StampVariant>) {
  const text = variants.map(variant => [
    variant.id,
    variant.version ?? '',
    variant.inventoryVersion ?? '',
    variant.onHand ?? '',
    ...(variant.platformStatuses ?? []).map(status => `${status.offerId ?? ''}@${status.offerVersion ?? ''}${status.followsPanelPrice == null ? '' : status.followsPanelPrice ? '+' : '-'}`
      + (status.ownSalePrice == null ? '' : `${status.ownSalePrice}/${status.ownListPrice ?? ''}`))
  ].join('.')).sort().join('|')
  let hash = 5381
  for (let index = 0; index < text.length; index++) hash = (hash * 33 + text.charCodeAt(index)) >>> 0
  return hash.toString(36)
}

// An edit or a copy waits for its product and for the lists that name its values (category, brand) before the form
// shows anything: until then the form holds the empty defaults, and the single-product SKU, barcode and price fields
// would show as editable before the variant rows turn them into the varyantlı state. A new product has nothing to wait for.
export function editorAwaitingSeed({ seeding, productPending, listsPending }: { seeding: boolean; productPending: boolean; listsPending: boolean }) {
  return seeding && (productPending || listsPending)
}

// The Web Color choice of the editor: automatic (each row's own Renk) or one manual value.
export type EditorWebColor = { autoEnabled: boolean; manualValueId: string }

// Stock changes the editor sends after the product itself was saved: only rows whose stock the user changed, each as
// an absolute value against the stock loaded into the form. A row without a loaded value is a new variant: its stock
// went with the variant itself (editorOpeningStock), saved by the server with its Açılış Stoğu row, so it is not sent again.
export function editorStockUpdates(
  rows: Array<{ key: string; sku: string; stock: number; loadedStock?: number }>,
  savedVariants: Array<{ id: string; sku: string }>
): VariantStockSet[] {
  const rowsBySku = new Map(rows.map(row => [row.sku.trim().toLocaleUpperCase('tr-TR'), row]))
  return savedVariants.flatMap(variant => {
    const row = rowsBySku.get(variant.sku.trim().toLocaleUpperCase('tr-TR'))
    if (!row || row.key !== variant.id || row.loadedStock == null) return []
    if (row.stock === row.loadedStock) return []
    return [{ variantId: variant.id, sku: variant.sku, onHand: row.stock, expectedOnHand: row.loadedStock }]
  })
}

// A new variant's opening stock as the create payload carries it: a whole, non-negative number (0: none).
export function editorOpeningStock(stock: number | string | null | undefined) {
  const value = Number(stock)
  return Number.isFinite(value) && value > 0 ? value : 0
}

// The cost fields of an existing variant's update. Only a cost the user changed is sent (null: leave the stored cost
// as it is), together with the cost the row was loaded with (null: it was empty). The server refuses the save when
// the stored cost is no longer that one, so a cost set meanwhile elsewhere (ürün içe aktarma) is never overwritten unseen.
export function editorVariantCostUpdate(row: { costPrice: number | null; loadedCostPrice?: number | null }): { costPrice: number | null; loadedCostPrice?: number | null } {
  // A cost emptied in the editor clears the stored one: 0 is what the server stores as no cost (PositiveOrNull), under the
  // same loaded-cost check (scan D-11). An empty cost that was empty stays unsent.
  if (row.costPrice == null && row.loadedCostPrice != null) return { costPrice: 0, loadedCostPrice: row.loadedCostPrice }
  if (row.costPrice == null || row.costPrice === row.loadedCostPrice) return { costPrice: null }
  return { costPrice: row.costPrice, loadedCostPrice: row.loadedCostPrice ?? null }
}

// The desi the form opens with. Null when no variant has a
// desi: the field opens empty instead of showing a 1 nothing stores (live 7.11.2026: RYP003T showed Desi 1 while its
// variants had none, and the Trendyol update stopped on the missing desi).
// The desi is the model's (owner, 11.11.2026: "desi marka ortak"): the value most of the model's variants hold (on a tie
// the smaller), so the field opens the same whichever colour row was opened; the editor names the colours that differ.
export function editorOpenedDesi(variants: ReadonlyArray<{ desi?: number | null }>): number | null {
  const counts = new Map<number, number>()
  for (const variant of variants) if (variant.desi != null && variant.desi > 0) counts.set(variant.desi, (counts.get(variant.desi) ?? 0) + 1)
  const [best] = [...counts.entries()].sort((left, right) => right[1] - left[1] || left[0] - right[0])
  return best ? best[0] : null
}

// The desi field of an existing variant's update. The desi is the model's (owner, 11.11.2026): written when the owner
// edited the field (typed or Hesapla), then to every size of every colour whose stored desi differs, a missing one
// included. Untouched, a variant that holds a desi keeps it (the editor names the colours that differ), but a variant
// with no desi takes the card's: every row needs one above 0 (ProductRequiredFields), and the field shows the value most
// rows hold, so a card whose other rows hold 0.5 and one holds none opened with 0.5 and was refused with "Desi" missing
// (live 14.11.2026, MZ056). The variant's stored desi goes with it as loaded, so the server refuses a desi changed
// meanwhile elsewhere (ürün içe aktarma) instead of overwriting it.
export function editorVariantDesiUpdate(desi: number, edited: boolean, loadedDesi: number | null | undefined): { desi?: number; loadedDesi?: number | null } {
  if (!(desi > 0) || loadedDesi === desi) return {}
  const holdsOwn = loadedDesi != null && loadedDesi > 0
  if (!edited && holdsOwn) return {}
  return { desi, loadedDesi: loadedDesi ?? null }
}

// Field messages the server attached to a refused save (422 fieldErrors), keyed the way the editor shows them.
export type EditorFieldErrors = Partial<Record<'title' | 'description' | 'categoryId' | 'brandId' | 'prices' | 'variants' | 'attributes' | 'stock' | 'vatRate' | 'modelCode' | 'ownPrice', string>>
const serverFieldToEditorField: Record<string, keyof EditorFieldErrors> = {
  title: 'title',
  modelcode: 'modelCode',
  vatrate: 'vatRate',
  vatinclusion: 'vatRate',
  description: 'description',
  categoryid: 'categoryId',
  brandid: 'brandId',
  prices: 'prices',
  defaultlistprice: 'prices',
  defaultsaleprice: 'prices',
  variants: 'variants',
  variantupdates: 'variants',
  variantstocreate: 'variants',
  variantidstodelete: 'variants',
  attributes: 'attributes',
  requirements: 'attributes',
  onhand: 'stock',
  expectedonhand: 'stock'
}

export function editorFieldErrors(error: unknown): EditorFieldErrors {
  if (!(error instanceof ApiRequestError) || !error.fieldErrors) return {}
  const result: EditorFieldErrors = {}
  for (const [field, messages] of Object.entries(error.fieldErrors)) {
    const target = serverFieldToEditorField[field.split(/[[.]/)[0].replace(/[^a-z]/gi, '').toLowerCase()]
    const message = (messages ?? []).filter(Boolean).join(' ')
    if (!target || !message) continue
    result[target] = result[target] ? `${result[target]} ${message}` : message
  }
  return result
}

export function variantCodeKey(field: 'barcode' | 'sku', code: string) {
  return `${field}:${code.trim().toLocaleUpperCase('tr-TR')}`
}

// The codes a refused save names as held by another card ("sku\tMZ021Y-CD-01\tKadın … Bluz"), keyed by field and
// code, with the holding card's title. A code the save gave to several of its own rows ("sku\tMZ071-M\t\tSAME_SAVE\t…")
// maps to SAME_SAVE_CODE_HOLDER, so every row holding it is marked.
export function variantCodeConflictsFrom(error: unknown): Record<string, string> {
  if (!(error instanceof ApiRequestError)) return {}
  const entries = error.fieldErrors?.variantCodeConflicts ?? error.fieldErrors?.VariantCodeConflicts ?? []
  const result: Record<string, string> = {}
  for (const entry of entries) {
    const [field, code, title, kind] = entry.split('\t')
    if ((field === 'sku' || field === 'barcode') && code?.trim()) result[variantCodeKey(field, code)] = kind === 'SAME_SAVE' ? SAME_SAVE_CODE_HOLDER : title?.trim() || 'başka bir ürün'
  }
  return result
}

// After a save, rows the form still holds under a temporary key take the id of the saved variant with their stock
// code, so a second Kaydet updates them instead of creating them again, even before the form is refilled.
export function rekeySavedVariantRows<T extends { key: string; sku: string }>(rows: T[], saved: ReadonlyArray<{ id: string; sku: string }>): T[] {
  const savedIds = new Set(saved.map(variant => variant.id))
  const idBySku = new Map(saved.map(variant => [variant.sku.trim().toLocaleUpperCase('tr-TR'), variant.id]))
  const usedIds = new Set(rows.filter(row => savedIds.has(row.key)).map(row => row.key))
  let changed = false
  const next = rows.map(row => {
    if (savedIds.has(row.key) || !row.sku.trim()) return row
    const id = idBySku.get(row.sku.trim().toLocaleUpperCase('tr-TR'))
    if (!id || usedIds.has(id)) return row
    usedIds.add(id)
    changed = true
    return { ...row, key: id }
  })
  return changed ? next : rows
}

// Turkey's VAT rates since 10 July 2023 (8 and 18 became 10 and 20); 0 is for exempt goods.
export const TURKISH_VAT_RATES = ['0', '1', '8', '10', '20']
export const DEFAULT_VAT_RATE = '10'

type VatSource = { vatRate?: number | null; vatInclusion?: string | null }
// KDV Oranı and KDV Dahil mi as the editor opens a saved product: its model's. A model without a rate opens with the
// field empty and the save asks for it: neither an offer's rate nor a usual one is put there for the user. (A new
// product's form starts at DEFAULT_VAT_RATE, editor-form.ts.)
export function editorVat(product: VatSource): { vatRate: string; vatIncluded: string } {
  return { vatRate: product.vatRate == null ? '' : String(product.vatRate), vatIncluded: product.vatInclusion === 'EXCLUDED' ? 'EXCLUDED' : 'INCLUDED' }
}

export const VAT_RATE_REQUIRED_MESSAGE = 'KDV oranı zorunludur.'
// KDV Oranı is required on every product card. A new card, a draft going on sale and Yayınla stop without a rate 0-100; a card
// already out of draft saves without one, and its field says it is required and empty (owner, 24 Dec 2026).
export function editorVatRateIssue(vatRate: string): string | undefined {
  const value = vatRate.trim()
  return value === '' || !Number.isFinite(Number(value)) || Number(value) < 0 || Number(value) > 100 ? VAT_RATE_REQUIRED_MESSAGE : undefined
}
