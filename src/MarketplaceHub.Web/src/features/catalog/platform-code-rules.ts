// The barcode and stock code each marketplace accepts for a variant, as the panel's publication composers
// enforce them (ProductPublicationComposer and the per-platform composers). A product meant for every connection
// is checked against all of them while it is edited, so one barcode and one stock code fit everywhere.
import { platformDisplayNames } from '../../shared/platform-names'
export type PlatformCodeField = 'barcode' | 'sku'
export type PlatformCodeIssue = { platformCode: string; field: PlatformCodeField; message: string }

export const platformCodeNames: Record<string, string> = platformDisplayNames

// The marketplaces that take a product name of at most 100 characters (Hepsiburada takes 200, N11 255).
export const shortTitlePlatforms: Readonly<Record<string, string>> = { TRENDYOL: platformDisplayNames.TRENDYOL, PAZARAMA: platformDisplayNames.PAZARAMA }
// The marketplaces that take a model code of at most 40 characters (ProductPublicationComposer).
export const shortModelCodePlatforms: Readonly<Record<string, true>> = { TRENDYOL: true }
// The marketplaces that have a Web Color, sent with the card's product fields.
export const webColorPlatforms: Readonly<Record<string, true>> = { TRENDYOL: true }

const simpleBarcodePattern = /^[A-Za-z0-9._-]+$/

function barcodeIssue(platformCode: string, barcode: string): string | null {
  switch (platformCode) {
    // Hepsiburada keeps the seller's own barcode ("RYP004-01"), as Trendyol does.
    case 'TRENDYOL':
    case 'HEPSIBURADA':
      if (!barcode) return 'barkod zorunlu'
      return barcode.length > 40 || !simpleBarcodePattern.test(barcode) ? 'barkod en fazla 40 karakter; yalnız harf, rakam, nokta, tire, alt çizgi' : null
    case 'PAZARAMA':
      if (!barcode) return 'barkod zorunlu'
      return barcode.length > 500 ? 'barkod en fazla 500 karakter' : null
    case 'PTTAVM':
      if (!barcode) return 'barkod zorunlu'
      return barcode.length > 250 ? 'barkod en fazla 250 karakter' : null
    case 'SHOPIFY':
      return barcode && (barcode.length > 40 || !simpleBarcodePattern.test(barcode)) ? 'barkod en fazla 40 karakter; yalnız harf, rakam, nokta, tire, alt çizgi' : null
    default:
      return null
  }
}

function skuIssue(platformCode: string, sku: string): string | null {
  const maximum = platformCode === 'N11' ? 255 : 100
  if (!(platformCode in platformCodeNames)) return null
  if (!sku) return 'stok kodu zorunlu'
  return sku.length > maximum ? `stok kodu en fazla ${maximum} karakter` : null
}

// The rules a variant's barcode and stock code break, one entry per platform and field.
export function platformCodeIssues(platformCodes: readonly string[], barcode: string, sku: string): PlatformCodeIssue[] {
  const trimmedBarcode = barcode.trim()
  const trimmedSku = sku.trim()
  const issues: PlatformCodeIssue[] = []
  for (const platformCode of new Set(platformCodes)) {
    const barcodeMessage = barcodeIssue(platformCode, trimmedBarcode)
    if (barcodeMessage) issues.push({ platformCode, field: 'barcode', message: barcodeMessage })
    const skuMessage = skuIssue(platformCode, trimmedSku)
    if (skuMessage) issues.push({ platformCode, field: 'sku', message: skuMessage })
  }
  return issues
}

// A red code field's hover text: "Barkod eksik" / "Stok kodu eksik" when it is empty and needed, otherwise the rules
// it breaks. A stock code is needed on every variant; a barcode only where some active platform requires one.
// A code a refused save named as held by another card says so first: "MZ021Y-CD-01, 'Kadın … Bluz' ürününde kullanılıyor".
// One the save gave to several of its own rows (SAME_SAVE_CODE_HOLDER) says "MZ071-M iki varyantta kullanılıyor".
export const SAME_SAVE_CODE_HOLDER = '\u0000same-save'
// duplicateOf: another row of the table with the same code (variantCodeDuplicates), named by its options:
// "RYP003T24 barkodu 2XL - Siyah varyantında da kullanılıyor" (owner, 11.11.2026: "aynı diye kırmızı yanmadı?").
export function variantCodeFieldIssueText(issues: readonly PlatformCodeIssue[], field: PlatformCodeField, value: string, heldBy?: string, duplicateOf?: string) {
  const ruleText = describePlatformCodeIssues(issues, field)
  if (value.trim() && duplicateOf) return `${value.trim()} ${field === 'barcode' ? 'barkodu' : 'stok kodu'} ${duplicateOf} varyantında da kullanılıyor`
  if (value.trim() && heldBy === SAME_SAVE_CODE_HOLDER) return `${value.trim()} iki varyantta kullanılıyor`
  if (value.trim() && heldBy) return `${value.trim()} kodu '${heldBy}' ürününde kullanılıyor`
  if (value.trim()) return ruleText
  if (field === 'sku') return 'Stok kodu eksik'
  return ruleText ? 'Barkod eksik' : ''
}

// The key the server compares codes by (CatalogKeyNormalizer.Key, behind SkuNormalized and BarcodeNormalized): accents
// dropped, ı read as I, upper case, every run of other characters one dash, no dash at either end.
export function variantCodeMatchKey(value: string) {
  let key = ''
  for (const ch of value.trim().normalize('NFD')) {
    if (/\p{Mn}/u.test(ch)) continue
    if (ch === 'ı') key += 'I'
    else if (/[\p{L}\p{N}]/u.test(ch)) key += ch.toUpperCase()
    else if (key && !key.endsWith('-')) key += '-'
  }
  return key.replace(/^-+|-+$/g, '')
}

export function variantCodeFieldKey(rowKey: string, field: PlatformCodeField) {
  return `${rowKey}:${field}`
}

// Codes two rows of the table share, barcode with barcode and stock code with stock code (the server refuses both on
// save; a stock code twice breaks its unique index): row and field → the other row's label. Live 11.11.2026, RYP003T:
// RYP003T24 typed on "2XL - Mürdüm" while "2XL - Siyah" held it, and neither field turned red.
export function variantCodeDuplicates(rows: readonly { key: string; barcode: string; sku: string; label: string }[]): Map<string, string> {
  const result = new Map<string, string>()
  for (const field of ['barcode', 'sku'] as const) {
    const byCode = new Map<string, { key: string; label: string }[]>()
    for (const row of rows) {
      const code = variantCodeMatchKey(row[field])
      if (code) byCode.set(code, [...(byCode.get(code) ?? []), { key: row.key, label: row.label }])
    }
    for (const holders of byCode.values()) {
      if (holders.length < 2) continue
      for (const holder of holders) result.set(variantCodeFieldKey(holder.key, field), holders.filter(other => other.key !== holder.key).map(other => other.label).join(', '))
    }
  }
  return result
}

export type VariantCodeIssueSummary = { missingBarcodes: number; missingSkus: number; ruleRows: number; heldRows: number; duplicateRows: number; duplicateSkuRows: number; issueRows: number; rulePlatforms: string[]; title: string }

// The variant code callout (issueRows: the rows with any red code field, the count the step tab shows): missing codes, codes another card holds and broken rules counted apart, the platforms
// named only for the rules. `isHeld` says whether a refused save (or the live check) named a row's code as another
// card's; `isDuplicate` whether another row of the table holds the same code (variantCodeDuplicates).
export function summarizeVariantCodeIssues(
  rows: readonly { key: string; barcode: string; sku: string }[],
  issuesByKey: ReadonlyMap<string,
  readonly PlatformCodeIssue[]>,
  isHeld: (field: PlatformCodeField, code: string) => boolean = () => false,
  isDuplicate: (rowKey: string, field: PlatformCodeField) => boolean = () => false
): VariantCodeIssueSummary | null {
  let duplicateRows = 0
  let duplicateSkuRows = 0
  let missingBarcodes = 0
  let missingSkus = 0
  let ruleRows = 0
  let bothMissingRows = 0
  let heldRows = 0
  let issueRows = 0
  const platforms = new Set<string>()
  for (const row of rows) {
    const issues = issuesByKey.get(row.key) ?? []
    const barcodeEmpty = !row.barcode.trim()
    const skuEmpty = !row.sku.trim()
    const duplicateSku = !skuEmpty && isDuplicate(row.key, 'sku')
    const duplicate = duplicateSku || (!barcodeEmpty && isDuplicate(row.key, 'barcode'))
    const held = (!barcodeEmpty && isHeld('barcode', row.barcode)) || (!skuEmpty && isHeld('sku', row.sku))
    const barcodeMissing = barcodeEmpty && issues.some(issue => issue.field === 'barcode')
    const broken = issues.filter(issue => issue.field === 'barcode' ? !barcodeEmpty : !skuEmpty)
    if (duplicate) duplicateRows++
    if (duplicateSku) duplicateSkuRows++
    if (held) heldRows++
    if (barcodeMissing) missingBarcodes++
    if (skuEmpty) missingSkus++
    if (barcodeMissing && skuEmpty) bothMissingRows++
    if (duplicate || held || barcodeMissing || skuEmpty || broken.length) issueRows++
    if (broken.length) {
      ruleRows++
      for (const issue of broken) platforms.add(platformCodeNames[issue.platformCode] ?? issue.platformCode)
    }
  }
  // The same rows missing both codes (a table just made) read as one sentence, "Tüm varyantlarda" when it is every row of several.
  const bothMissing = missingBarcodes > 0 && missingBarcodes === bothMissingRows && missingSkus === bothMissingRows
  const missingRows = bothMissing && rows.length > 1 && missingBarcodes === rows.length ? 'Tüm varyantlarda' : `${missingBarcodes.toLocaleString('tr-TR')} varyantta`
  const parts = [
    bothMissing ? `${missingRows} barkod ve stok kodu eksik` : missingBarcodes ? `${missingBarcodes.toLocaleString('tr-TR')} varyantta barkod eksik` : '',
    bothMissing ? '' : missingSkus ? `${missingSkus.toLocaleString('tr-TR')} varyantta stok kodu eksik` : '',
    duplicateRows ? `${duplicateRows.toLocaleString('tr-TR')} varyantta yinelenen barkod/stok kodu` : '',
    heldRows ? `${heldRows.toLocaleString('tr-TR')} varyantın kodu başka üründe kullanılıyor` : '',
    ruleRows ? `${ruleRows.toLocaleString('tr-TR')} varyantın kodu platform kurallarına uymuyor` : '',
  ].filter(Boolean)
  return parts.length ? { missingBarcodes, missingSkus, ruleRows, heldRows, duplicateRows, duplicateSkuRows, issueRows, rulePlatforms: [...platforms], title: parts.join(', ') } : null
}

// "Hepsiburada: barkod en fazla 40 karakter; yalnız harf, rakam, nokta, tire, alt çizgi, Trendyol: …" for a field's issues.
export function describePlatformCodeIssues(issues: readonly PlatformCodeIssue[], field: PlatformCodeField) {
  return issues.filter(issue => issue.field === field).map(issue => `${platformCodeNames[issue.platformCode] ?? issue.platformCode}: ${issue.message}`).join(', ')
}
