type VariantGenerationDefaultsInput = {
  modelCode: string
  sequence: number
  automaticBarcodes: boolean
  fallbackSalePrice: number
  fallbackListPrice: number
}

// Generated codes use only A-Z, 0-9, '.', '-' and '_' (Turkish letters folded, spaces as '-'), which every
// marketplace takes as a barcode and a stock code; barcodes stay within Trendyol's and Shopify's 40 characters.
// Hepsiburada takes such a barcode too: it keeps the seller's own code, not only an EAN-13.
export const GeneratedBarcodeMaxLength = 40

export type VariantCodeTarget = 'barcode' | 'sku'

function codeText(value: string) {
  return value
    .trim()
    .replace(/\s+/g, '-')
    .toLocaleUpperCase('tr-TR')
    .normalize('NFKD')
    .replace(/\p{M}/gu, '')
    .replace(/[^A-Z0-9._-]/g, '')
    .replace(/-{2,}/g, '-')
}

function codeWithSuffix(base: string, suffix: string, maximum: number) {
  return `${(codeText(base) || 'URUN').slice(0, Math.max(1, maximum - suffix.length))}${suffix}`
}

export function buildSequentialVariantCode(modelCode: string, sequence: number): string {
  const safeSequence = Math.max(1, Math.floor(sequence))
  return codeWithSuffix(modelCode || 'URUN', `-${String(safeSequence).padStart(2, '0')}`, GeneratedBarcodeMaxLength)
}

// A code the model-code numbering made (MODEL-01) or none yet: automatic numbering may replace it. A code the user typed or
// pasted (a real EAN) is not one, and is never overwritten by "Ürünleri Ekle".
export function isGeneratedVariantCode(code: string, modelCode: string) {
  const value = code.trim()
  if (!value) return true
  const prefix = `${buildSequentialVariantCode(modelCode, 1).slice(0, -3)}-`
  return value.startsWith(prefix) && /^\d+$/.test(value.slice(prefix.length))
}

export function buildSequentialVariantCodes(modelCode: string, variantCount: number) {
  const count = Math.floor(variantCount)
  if (!modelCode.trim() || count < 1 || count > 1000) return []

  return Array.from({ length: count }, (_, index) => buildSequentialVariantCode(modelCode, index + 1))
}

export function applyGeneratedVariantCodes<T extends { barcode: string; sku: string }>(rows: T[], target: VariantCodeTarget, codes: string[]) {
  if (rows.length !== codes.length) return rows
  return rows.map((row, index) => ({ ...row, [target]: codes[index] }))
}

export type VariantCodePlan = { codesByKey: Record<string, string>; skipped: number; highest: number }

// Model-code codes for every row ('all') or the rows whose column is empty ('missing'), keyed by row. Each row first
// takes the number of its own position (the fifth row "MODEL-05"), but never one at or below the number the row before
// it took. A number another row of the form holds, or the catalog holds (`isTaken`, the codes the server reported),
// moves it on by one until a free one is found. Returns null when a row would need a number above `scannedUpTo`: the
// caller asks the server about the next numbers and plans again.
export function planVariantCodes<T extends {
  key: string;
  barcode: string;
  sku: string
}>(
  rows: readonly T[],
  target: VariantCodeTarget,
  mode: 'all' | 'missing',
  modelCode: string,
  isTaken: (code: string) => boolean = () => false,
  scannedUpTo = Number.POSITIVE_INFINITY
): VariantCodePlan | null {
  if (!modelCode.trim() || rows.length > 1000) return { codesByKey: {}, skipped: 0, highest: 0 }
  const key = (code: string) => code.toLocaleUpperCase('tr-TR')
  const used = new Set(mode === 'all' ? [] : rows.map(row => key(row[target].trim())).filter(Boolean))
  const codesByKey: Record<string, string> = {}
  let skipped = 0
  let last = 0
  for (const [index, row] of rows.entries()) {
    if (mode === 'missing' && row[target].trim()) continue
    let number = Math.max(index + 1, last + 1)
    while (true) {
      if (number > scannedUpTo) return null
      const code = buildSequentialVariantCode(modelCode, number)
      if (!used.has(key(code)) && !isTaken(code)) break
      if (isTaken(code)) skipped++
      number++
    }
    const code = buildSequentialVariantCode(modelCode, number)
    used.add(key(code))
    codesByKey[row.key] = code
    last = number
  }
  return { codesByKey, skipped, highest: last }
}

// The candidate codes for the numbers first..last, to ask the server about in one request.
export function variantCodeCandidates(modelCode: string, first: number, last: number) {
  return Array.from({ length: Math.max(0, last - first + 1) }, (_, index) => buildSequentialVariantCode(modelCode, first + index))
}

// Writes the given codes into one column of the keyed rows; the other column and every other row stay as they are.
export function applyVariantCodesByKey<T extends { key: string; barcode: string; sku: string }>(rows: T[], target: VariantCodeTarget, codesByKey: Readonly<Record<string, string>>) {
  return rows.map(row => Object.prototype.hasOwnProperty.call(codesByKey, row.key) ? { ...row, [target]: codesByKey[row.key] } : row)
}

export type VariantCodeChange = { target: VariantCodeTarget; mode: 'all' | 'missing' | 'clear'; codesByKey: Record<string, string> }

// The confirmation dialog's words for a column-menu code change.
export function variantCodeChangeConfirmText({ target, mode, codesByKey }: VariantCodeChange) {
  const codes = Object.values(codesByKey)
  const count = codes.length.toLocaleString('tr-TR')
  const barcode = target === 'barcode'
  if (mode === 'clear') {
    return {
      title: barcode ? 'Tüm Barkodları Temizle' : 'Tüm Stok Kodlarını Temizle',
      description: `${count} varyantın ${barcode ? 'barkodu' : 'stok kodu'} boşaltılacak.`,
      range: '',
      action: barcode ? 'Barkodları Temizle' : 'Stok Kodlarını Temizle',
    }
  }
  return {
    title: barcode ? 'Barkodları Model Kodundan Üret' : 'Stok Kodlarını Model Kodundan Üret',
    description: mode === 'missing'
      ? `${barcode ? 'Barkodu' : 'Stok kodu'} eksik ${count} varyanta kod üretilecek; dolu kodlara dokunulmaz.`
      : `Mevcut ${barcode ? 'barkod' : 'stok kodu'} alanı ${count} varyant için değiştirilecek.`,
    range: codes.length > 1 ? `${codes[0]} – ${codes.at(-1)}` : codes[0] ?? '',
    action: barcode ? 'Barkodları Üret' : 'Stok Kodlarını Üret',
  }
}

// New variant rows start with an empty barcode and stock code unless automatic barcodes are on (then both take the
// model-code code): no stock code is made up otherwise. A code is generated only when the user picks it from a column
// menu. With or without automatic barcodes a new row's first prices are the card's Liste Fiyatı and Satış Fiyatı
// (section 2; owner, 10 Nov 2026: "yeni varyantlar oluşurken ilk fiyatı 2. numaralıdaki liste ve satıştan alsın"); an
// empty list price takes the sale price. Its stock starts empty (0): never another row's stock or the card's Stok field
// (owner, 11.11.2026: 2XL rows added to RYP003T came with the first variant's stock 3, which the editor kept in that field).
export function buildVariantGenerationDefaults({ modelCode, sequence, automaticBarcodes, fallbackSalePrice, fallbackListPrice }: VariantGenerationDefaultsInput) {
  const safeSequence = Math.max(1, Math.floor(sequence))
  const prices = { salePrice: fallbackSalePrice, listPrice: fallbackListPrice || fallbackSalePrice, stock: 0 }
  if (!automaticBarcodes) return { sku: '', barcode: '', ...prices }

  // The stock code is the barcode too (owner, 6 Nov 2026: "stokları da üretsin, barkod ile aynı olsun").
  const code = buildSequentialVariantCode(modelCode, safeSequence)
  return { sku: code, barcode: code, ...prices }
}

type MergeableVariantRow = { optionSignature: string; sku: string; barcode: string; salePrice: number; listPrice: number }

// "Tek Ürün": the option-less row a card holds when it was saved (e.g. as a draft) before its variants were generated.
export function isOptionlessPlaceholderRow(row: { optionSignature: string; options?: Record<string, string> }) {
  const signature = row.optionSignature.trim().toLocaleLowerCase('tr-TR')
  const hasOptions = Object.values(row.options ?? {}).some(value => value.trim())
  return !hasOptions && (signature === '' || signature === '-' || signature === 'tek ürün')
}

// Owner, 6 Nov 2026: generating several option rows on a card whose only row is the "Tek Ürün" placeholder replaces the
// placeholder instead of keeping it beside the real variants. Its stock, codes and prices are not spread over the new
// rows (they start from the card defaults like any generated row); a single generated row still takes the placeholder's
// place with its details (the branch in generateVariants).
export function generatedRowsReplacePlaceholder(current: readonly { optionSignature: string; options?: Record<string, string> }[], generated: readonly { optionSignature: string; options?: Record<string, string> }[]) {
  return current.length === 1 && isOptionlessPlaceholderRow(current[0]) && generated.length > 1 && generated.every(row => !isOptionlessPlaceholderRow(row))
}

// "Ürünleri Ekle": the rows of the combinations the form does not hold yet join the current rows; a row already there
// (same options, by `key`) is never added twice. On a saved product (`keepExisting`) the rows already there keep their
// codes and prices, and a new row's automatic barcode takes the next number no row holds (live 2026-11-06, MZ028IH: with
// the nine colours of the family pre-selected, adding Zümrüt must add only the Zümrüt rows). On a new product automatic
// barcodes number every row again in the sorted order.
export function mergeGeneratedVariantRows<T extends MergeableVariantRow>(current: readonly T[], generated: readonly T[], options: {
  key: (signature: string) => string
  sort: (rows: T[]) => T[]
  keepExisting: boolean
  automaticBarcodes: boolean
  modelCode: string
  fallbackSalePrice: number
  fallbackListPrice: number
}): T[] {
  const { key, sort, keepExisting, automaticBarcodes, modelCode, fallbackSalePrice, fallbackListPrice } = options
  const held = new Set(current.map(row => key(row.optionSignature)))
  const knownBarcodes = new Set(current.map(row => row.barcode.trim()).filter(Boolean))
  let nextSequence = current.length + 1
  const additions: T[] = []
  for (const row of generated) {
    const rowKey = key(row.optionSignature)
    if (held.has(rowKey)) continue
    held.add(rowKey)
    if (automaticBarcodes && keepExisting) {
      let defaults = buildVariantGenerationDefaults({ modelCode, sequence: nextSequence++, automaticBarcodes: true, fallbackSalePrice, fallbackListPrice })
      while (knownBarcodes.has(defaults.barcode)) defaults = buildVariantGenerationDefaults({ modelCode, sequence: nextSequence++, automaticBarcodes: true, fallbackSalePrice, fallbackListPrice })
      knownBarcodes.add(defaults.barcode)
      additions.push({ ...row, ...defaults })
    } else additions.push(row)
  }
  const rows = sort([...current, ...additions])
  // Renumbering changes only the codes: a row already in the table keeps the prices it has.
  return automaticBarcodes && !keepExisting
    ? rows.map((row, index) => {
      if (!isGeneratedVariantCode(row.barcode, modelCode) || !isGeneratedVariantCode(row.sku, modelCode)) return row
      const code = buildSequentialVariantCode(modelCode, index + 1)
      return { ...row, sku: code, barcode: code }
    })
    : rows
}
