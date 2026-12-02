import { parseVariantOptionSignature } from '../catalog/variant-option-matching'

// A write job's barcodes grouped by the model they belong to (JobWriteSummaryView.BarcodeModels: the panel variant each
// barcode is, looked up on the server). Nothing is guessed from the barcode itself: one the panel does not know goes to
// the "unknown" group.
export type BarcodeModel = { barcode: string; modelCode?: string | null; productTitle?: string | null; optionSignature?: string | null }
export type BarcodeColour = { colour: string | null; barcodes: string[] }
export type BarcodeGroup = { key: string; modelCode: string | null; title: string | null; barcodes: string[]; colours: BarcodeColour[] }

/** Above this many barcodes a request is grouped by model; fewer are shown as chips straight away. */
export const barcodeGroupingThreshold = 12
export const unknownModelLabel = 'Model Bilinmiyor'

const colourNames = new Set(['RENK', 'RENKLER', 'COLOR', 'COLORS', 'COLOUR', 'COLOURS'])
function colourOf(signature: string | null | undefined): string | null {
  if (!signature) return null
  const entry = parseVariantOptionSignature(signature).find(option => colourNames.has(option.name.replace(/[\s_-]+/g, '').toUpperCase()))
  return entry?.value ?? null
}

const lower = (text: string | null | undefined) => (text ?? '').toLocaleLowerCase('tr-TR')

/** The groups in model-code order (unknown last); null when no barcode has a known model, so the caller lists chips. */
export function groupBarcodes(barcodes: readonly string[], models: readonly BarcodeModel[] | null | undefined, query = ''): BarcodeGroup[] | null {
  if (!models?.some(model => model.modelCode)) return null
  const byBarcode = new Map(models.map(model => [model.barcode, model]))
  const needle = lower(query.trim())
  const groups = new Map<string, BarcodeGroup>()
  for (const barcode of barcodes) {
    const model = byBarcode.get(barcode)
    const modelCode = model?.modelCode?.trim() || null
    const title = model?.productTitle ?? null
    if (needle && !lower(barcode).includes(needle) && !lower(modelCode).includes(needle) && !lower(title).includes(needle)) continue
    const key = modelCode ?? '\u0000unknown'
    const group = groups.get(key) ?? { key, modelCode, title, barcodes: [], colours: [] }
    group.barcodes.push(barcode)
    const colour = colourOf(model?.optionSignature)
    let bucket = group.colours.find(item => item.colour === colour)
    if (!bucket) { bucket = { colour, barcodes: [] }; group.colours.push(bucket) }
    bucket.barcodes.push(barcode)
    groups.set(key, group)
  }
  return [...groups.values()].sort((left, right) => left.modelCode === null ? 1 : right.modelCode === null ? -1 : left.modelCode.localeCompare(right.modelCode, 'tr-TR'))
}

export function filterBarcodes(barcodes: readonly string[], query: string): string[] {
  const needle = lower(query.trim())
  return needle ? barcodes.filter(barcode => lower(barcode).includes(needle)) : [...barcodes]
}
