import { forgetRecentKey, readRecentKeys, rememberRecentKey } from '../../shared/recent-keys-storage'
import { ownsDeviceCopies, tenantStorageKey } from '../../shared/storage-scope'
import { workspaceName } from '../../shared/workspace'

export type ShippingLabelBlockKind ='trackingBarcode' | 'address' | 'orderInfo' | 'packageBarcode' | 'sender' | 'custom'
export type ShippingLabelField = 'trackingNumber' | 'packageNumber' | 'orderNumber' | 'customerName' | 'address' | 'cargoProvider' | 'senderName' | 'senderAddress' | 'customerEmail'
export type ShippingLabelAlignment = 'left' | 'center' | 'right'
export type ShippingLabelBlockPosition = { x: number; y: number; width: number; height: number }
// How a field shows its caption: above its value (the first labels), beside it ("Kargo Firması: Trendyol Express") or not at all.
export type ShippingLabelCaptionStyle = 'above' | 'beside' | 'none'

export type ShippingLabelBlock = {
  id: string
  kind: ShippingLabelBlockKind
  title: string
  fields: ShippingLabelField[]
  align: ShippingLabelAlignment
  text: string
  fontSize?: number
  rotation?: number
  // Each field on one line ("Paket Numarası: 4290000002") instead of its caption above its value. Kept for designs
  // saved before captionStyle; captionStyle wins when both are set.
  inline?: boolean
  captionStyle?: ShippingLabelCaptionStyle
  // How many fields share one row; left out it is one, as on every label before.
  fieldsPerRow?: 2 | 3
  // A black frame around the block, and its text in capitals (Turkish casing), as on Trendyol Express' own sticker.
  boxed?: boolean
  uppercase?: boolean
  // Yazıyı Kutuya Sığdır: the text grows or shrinks to fill the block. Left out, a framed block fits its text.
  fitText?: boolean
  // The number under a barcode's bars. Left out, it shows on every barcode, upright or turned a quarter (it turns with
  // the bars); only an explicit false hides it.
  barcodeText?: boolean
  position?: ShippingLabelBlockPosition
}

export function shippingLabelFitsText(block: Pick<ShippingLabelBlock, 'fitText' | 'boxed'>) {
  return block.fitText ?? Boolean(block.boxed)
}

export function shippingLabelShowsBarcodeText(block: Pick<ShippingLabelBlock, 'barcodeText'>) {
  return block.barcodeText ?? true
}

export function shippingLabelCaptionStyle(block: Pick<ShippingLabelBlock, 'captionStyle' | 'inline'>): ShippingLabelCaptionStyle {
  return block.captionStyle ?? (block.inline ? 'beside' : 'above')
}

export function shippingLabelFieldsPerRow(block: Pick<ShippingLabelBlock, 'fieldsPerRow'>): 1 | 2 | 3 {
  return block.fieldsPerRow === 2 || block.fieldsPerRow === 3 ? block.fieldsPerRow : 1
}

export const shippingLabelBlockCatalog: Array<{ kind: ShippingLabelBlockKind; label: string; description: string; fields: ShippingLabelField[] }> = [
  { kind: 'trackingBarcode', label: 'Takip Barkodu', description: 'Takip numarası ve barkod', fields: ['trackingNumber'] },
  { kind: 'address', label: 'Teslimat Adresi', description: 'Alıcı ve teslimat adresi', fields: ['customerName', 'address'] },
  { kind: 'orderInfo', label: 'Paket / Sipariş Bilgileri', description: 'Paket, sipariş ve iletişim bilgileri', fields: ['packageNumber', 'orderNumber', 'customerEmail'] },
  { kind: 'packageBarcode', label: 'Paket Barkodu', description: 'Paket numarası barkodu', fields: ['packageNumber'] },
  { kind: 'sender', label: 'Gönderici ve Kargo Bilgileri', description: 'Gönderici, adres ve kargo firması', fields: ['cargoProvider', 'senderName', 'senderAddress'] },
  { kind: 'custom', label: 'Özel İçerik Bloğu', description: 'Elle yazılan başlık ve metin', fields: [] }
]

export const shippingLabelFields: Array<{ id: ShippingLabelField; label: string }> = [
  { id: 'trackingNumber', label: 'Takip Numarası' },
  { id: 'packageNumber', label: 'Paket Numarası' },
  { id: 'orderNumber', label: 'Sipariş Numarası' },
  { id: 'customerName', label: 'Alıcı Adı' },
  { id: 'address', label: 'Teslimat Adresi' },
  { id: 'cargoProvider', label: 'Kargo Firması' },
  { id: 'senderName', label: 'Gönderici Adı' },
  { id: 'senderAddress', label: 'Gönderici Adresi' },
  { id: 'customerEmail', label: 'Müşteri E-postası' }
]

// Code 128 patterns expressed as alternating bar/space widths. Keeping this
// in one place makes the settings preview and the printed label use the same
// scanner-readable symbol instead of a decorative repeating gradient.
const code128BWidths = [
  '212222', '222122', '222221', '121223', '121322', '131222', '122213', '122312', '132212', '221213',
  '221312', '231212', '112232', '122132', '122231', '113222', '123122', '123221', '223211', '221132',
  '221231', '213212', '223112', '312131', '311222', '321122', '321221', '312212', '322112', '322211',
  '212123', '212321', '232121', '111323', '131123', '131321', '112313', '132113', '132311', '211313',
  '231113', '231311', '112133', '112331', '132131', '113123', '113321', '133121', '313121', '211331',
  '231131', '213113', '213311', '213131', '311123', '311321', '331121', '312113', '312311', '332111',
  '314111', '221411', '431111', '111224', '111422', '121124', '121421', '141122', '141221', '112214',
  '112412', '122114', '122411', '142112', '142211', '241211', '221114', '413111', '241112', '134111',
  '111242', '121142', '121241', '114212', '124112', '124211', '411212', '421112', '421211', '212141',
  '214121', '412121', '111143', '111341', '131141', '114113', '114311', '411113', '411311', '113141',
  '114131', '311141', '411131', '211412', '211214', '211232', '2331112'
]

// Code 128 symbol values for a value: an all-digit value of four or more digits packs two digits a symbol (code set C,
// a last odd digit in code set B), which makes a 17-digit tracking number a third narrower and its bars wider at the
// same label width; anything else uses code set B.
export function code128Symbols(value: string): number[] {
  const source = Array.from(value || 'NO-TRACKING').map(character => {
    const code = character.charCodeAt(0)
    return code >= 32 && code <= 127 ? character : '?'
  }).join('').slice(0, 80) || 'NO-TRACKING'
  let symbols: number[]
  if (/^\d{4,}$/.test(source)) {
    const evenLength = source.length - source.length % 2
    symbols = [105]
    for (let index = 0; index < evenLength; index += 2) symbols.push(Number(source.slice(index, index + 2)))
    if (evenLength < source.length) symbols.push(100, source.charCodeAt(evenLength) - 32)
  } else {
    symbols = [104, ...Array.from(source, character => character.charCodeAt(0) - 32)]
  }
  const checksum = symbols.reduce((total, symbol, index) => total + symbol * Math.max(1, index), 0) % 103
  return [...symbols, checksum, 106]
}

// The barcode as modules, true for a bar, without its quiet zone.
export function code128Modules(value: string): boolean[] {
  return code128Symbols(value).flatMap(symbol => {
    let isBar = true
    return Array.from(code128BWidths[symbol], width => {
      const result = Array.from({ length: Number(width) }, () => isBar)
      isBar = !isBar
      return result
    }).flat()
  })
}

export const code128Bars = code128Modules

// The value sizes a label block can take (shippingLabelTextSizes); a saved size between the steps moves to the nearest.
export function shippingLabelTextSize(fontSize: number | undefined): 12 | 14 | 17 {
  const size = fontSize ?? 14
  if (size <= 12) return 12
  if (size >= 16) return 17
  return 14
}

const defaultLayout: ShippingLabelBlock[] = [
  { id: 'trackingBarcode', kind: 'trackingBarcode', title: 'Takip Barkodu', fields: ['trackingNumber'], align: 'center', text: '', position: { x: 4, y: 2, width: 92, height: 17 } },
  { id: 'address', kind: 'address', title: 'Teslimat Adresi', fields: ['customerName', 'address'], align: 'left', text: '', position: { x: 4, y: 21, width: 92, height: 30 } },
  { id: 'orderInfo', kind: 'orderInfo', title: 'Paket / Sipariş Bilgileri', fields: ['packageNumber', 'orderNumber', 'customerEmail'], align: 'left', text: '', position: { x: 4, y: 53, width: 45, height: 30 } },
  { id: 'packageBarcode', kind: 'packageBarcode', title: 'Paket Barkodu', fields: ['packageNumber'], align: 'center', text: '', position: { x: 4, y: 85, width: 92, height: 13 } },
  { id: 'sender', kind: 'sender', title: 'Gönderici ve Kargo Bilgileri', fields: ['cargoProvider', 'senderName', 'senderAddress'], align: 'left', text: '', position: { x: 51, y: 53, width: 45, height: 30 } }
]

// The sticker default follows Trendyol Express' own 100 x 100 mm sticker, top to bottom: the tracking barcode across the
// top, the delivery address in a frame in bold capitals, the recipient's name in a frame, then the order number, the
// tracking number and the cargo company; a second tracking barcode, turned a quarter, runs down the right side.
// Trendyol's sticker also prints a route code and a branch name; neither comes in the order or package data (they are
// drawn only inside Trendyol's own ZPL common label), so this default leaves them out rather than print a stand-in.
const trendyolExpressStickerLayout: ShippingLabelBlock[] = [
  { id: 'trackingBarcode', kind: 'trackingBarcode', title: 'Takip Barkodu', fields: ['trackingNumber'], align: 'center', text: '', fontSize: 14, rotation: 0, position: { x: 3, y: 2, width: 94, height: 19 } },
  { id: 'address', kind: 'address', title: 'Teslimat Adresi', fields: ['address'], align: 'left', text: '', fontSize: 14, rotation: 0, captionStyle: 'none', boxed: true, uppercase: true, position: { x: 3, y: 21, width: 72, height: 38 } },
  { id: 'recipient', kind: 'address', title: 'Alıcı', fields: ['customerName'], align: 'left', text: '', fontSize: 14, rotation: 0, captionStyle: 'none', boxed: true, uppercase: true, position: { x: 3, y: 61, width: 72, height: 9 } },
  {
    id: 'orderInfo',
    kind: 'orderInfo',
    title: 'Paket / Sipariş Bilgileri',
    fields: ['orderNumber', 'trackingNumber', 'cargoProvider'],
    align: 'left',
    text: '',
    fontSize: 14,
    rotation: 0,
    captionStyle: 'beside',
    uppercase: true,
    position: { x: 3, y: 73, width: 94, height: 24 }
  },
  // Turned 90 degrees: the block's own width runs down the label (49 mm beside the two frames), its height across (19 mm, as tall as the top barcode's block, so the two are twins; it sits 2 mm from the label's edge, as the top one does).
  { id: 'trackingBarcodeSide', kind: 'trackingBarcode', title: 'Takip Barkodu', fields: ['trackingNumber'], align: 'center', text: '', fontSize: 14, rotation: 90, position: { x: 64, y: 36, width: 49, height: 19 } }
]

export type ShippingLabelSettings = {
  senderName: string
  senderAddress: string
  defaultFormat: 'a4' | 'sticker'
  showA4Button: boolean
  showStickerButton: boolean
  a4LabelsPerPage: 1 | 2 | 4
  stickerWidthMm: number
  stickerHeightMm: number
  showCustomerPhone: boolean
  sectionGapMm: number
  layout: {
    a4: ShippingLabelBlock[]
    sticker: ShippingLabelBlock[]
  }
}

export function cloneShippingLabelLayout(layout: ShippingLabelBlock[]) {
  return cloneLayout(layout)
}

function cloneLayout(layout: ShippingLabelBlock[]) {
  return layout.map(block => ({ ...block, fields: [...block.fields], position: block.position ? { ...block.position } : undefined }))
}

export function defaultShippingLabelBlockPosition(kind: ShippingLabelBlockKind, index: number): ShippingLabelBlockPosition {
  const positions: Partial<Record<ShippingLabelBlockKind, ShippingLabelBlockPosition>> = {
    trackingBarcode: { x: 4, y: 2, width: 92, height: 17 },
    address: { x: 4, y: 21, width: 92, height: 30 },
    orderInfo: { x: 4, y: 53, width: 45, height: 30 },
    packageBarcode: { x: 4, y: 85, width: 92, height: 13 },
    sender: { x: 51, y: 53, width: 45, height: 30 },
    custom: { x: 10, y: Math.min(84, 8 + index * 16), width: 80, height: 12 }
  }
  return { ...(positions[kind] ?? positions.custom)! }
}

export const defaultShippingLabelSettings: ShippingLabelSettings = {
  senderName: '', // the workspace's own name until one is saved (normalizeShippingLabelSettings)
  senderAddress: '',
  defaultFormat: 'a4',
  showA4Button: true,
  showStickerButton: true,
  a4LabelsPerPage: 1,
  stickerWidthMm: 100,
  stickerHeightMm: 100,
  showCustomerPhone: true,
  sectionGapMm: 4,
  layout: {
    a4: cloneLayout(defaultLayout),
    sticker: cloneLayout(trendyolExpressStickerLayout)
  }
}

const storageKey = 'ravencia.shippingLabelSettings'
const catalogByKind = new Map(shippingLabelBlockCatalog.map(block => [block.kind, block]))
const validFields = new Set<ShippingLabelField>(shippingLabelFields.map(field => field.id))

function boundedNumber(value: unknown, fallback: number, min: number, max: number) {
  const number = typeof value === 'number' ? value : Number(value)
  return Number.isFinite(number) ? Math.min(max, Math.max(min, number)) : fallback
}

function normalizedRotation(value: unknown) {
  const number = boundedNumber(value, 0, -360, 360)
  return (Math.round(number) % 360 + 360) % 360
}

function safeBlock(raw: unknown, index: number): ShippingLabelBlock | null {
  if (typeof raw === 'string') {
    const catalog = catalogByKind.get(raw as ShippingLabelBlockKind)
    return catalog && catalog.kind !== 'custom' ? {
      id: catalog.kind,
      kind: catalog.kind,
      title: catalog.label,
      fields: [...catalog.fields],
      align: catalog.kind === 'trackingBarcode' || catalog.kind === 'packageBarcode' ? 'center' : 'left',
      text: '',
      position: defaultShippingLabelBlockPosition(catalog.kind, index)
    } : null
  }
  if (!raw || typeof raw !== 'object') return null
  const value = raw as Partial<ShippingLabelBlock>
  const kind = catalogByKind.has(value.kind as ShippingLabelBlockKind) ? value.kind as ShippingLabelBlockKind : 'custom'
  const catalog = catalogByKind.get(kind)!
  const fields = Array.isArray(value.fields) ? value.fields.filter((field, fieldIndex): field is ShippingLabelField => validFields.has(field as ShippingLabelField) && value.fields!.indexOf(field) === fieldIndex) : [...catalog.fields]
  const align = value.align === 'center' || value.align === 'right' ? value.align : 'left'
  const id = typeof value.id === 'string' && value.id.trim() ? value.id.trim().slice(0, 80) : `${kind}-${index + 1}`
  const rawPosition = value.position as Partial<ShippingLabelBlockPosition> | undefined
  const fallbackPosition = defaultShippingLabelBlockPosition(kind, index)
  const rotation = normalizedRotation(value.rotation)
  // A turned block is placed by its turned outline: its own box may reach past the paper's edge (a long barcode running
  // down the side), so its box is not cut to the paper as an upright block's is.
  const turned = rotation % 180 !== 0
  const position = rawPosition && typeof rawPosition === 'object' ? {
    // Up to the paper less the smallest block (8 wide, 5 high), so a thin block may lie on the bottom edge.
    x: boundedNumber(rawPosition.x, fallbackPosition.x, turned ? -50 : 0, 92),
    y: boundedNumber(rawPosition.y, fallbackPosition.y, turned ? -50 : 0, 95),
    width: boundedNumber(rawPosition.width, fallbackPosition.width, 8, 100),
    height: boundedNumber(rawPosition.height, fallbackPosition.height, 5, 100)
  } : fallbackPosition
  if (!turned) {
    position.width = Math.min(position.width, 100 - position.x)
    position.height = Math.min(position.height, 100 - position.y)
  }
  // The layout options are stored only when set, so a design saved before them stays exactly as it was.
  const captionStyle = value.captionStyle === 'above' || value.captionStyle === 'beside' || value.captionStyle === 'none' ? value.captionStyle : undefined
  const fieldsPerRow = value.fieldsPerRow === 2 || value.fieldsPerRow === 3 ? value.fieldsPerRow : undefined
  return {
    id,
    kind,
    title: typeof value.title === 'string' && value.title.trim() ? value.title.trim().slice(0, 120) : catalog.label,
    fields,
    align,
    text: typeof value.text === 'string' ? value.text.slice(0, 500) : '',
    fontSize: shippingLabelTextSize(boundedNumber(value.fontSize, 14, 8, 72)),
    rotation,
    ...(value.inline === true ? { inline: true } : {}),
    ...(captionStyle ? { captionStyle } : {}),
    ...(fieldsPerRow ? { fieldsPerRow } : {}),
    ...(value.boxed === true ? { boxed: true } : {}),
    ...(value.uppercase === true ? { uppercase: true } : {}),
    ...(typeof value.fitText === 'boolean' ? { fitText: value.fitText } : {}),
    ...(typeof value.barcodeText === 'boolean' ? { barcodeText: value.barcodeText } : {}),
    position
  }
}

function normalizeLayout(value: unknown, fallback: ShippingLabelBlock[]) {
  const selected: ShippingLabelBlock[] = []
  if (Array.isArray(value)) {
    for (const [index, raw] of value.entries()) {
      const block = safeBlock(raw, index)
      if (block && !selected.some(existing => existing.id === block.id)) selected.push(block)
    }
  }
  return selected.length ? selected : cloneLayout(fallback)
}

export function normalizeShippingLabelSettings(raw: unknown): ShippingLabelSettings {
  const value = raw && typeof raw === 'object' ? raw as Partial<ShippingLabelSettings> : {}
  const a4LabelsPerPage = value.a4LabelsPerPage === 2 || value.a4LabelsPerPage === 4 ? value.a4LabelsPerPage : 1
  return {
    senderName: typeof value.senderName === 'string' ? value.senderName.slice(0, 120) : workspaceName().slice(0, 120),
    senderAddress: typeof value.senderAddress === 'string' ? value.senderAddress.slice(0, 500) : defaultShippingLabelSettings.senderAddress,
    defaultFormat: value.defaultFormat === 'sticker' ? 'sticker' : 'a4',
    showA4Button: value.showA4Button !== false,
    showStickerButton: value.showStickerButton !== false,
    a4LabelsPerPage,
    stickerWidthMm: boundedNumber(value.stickerWidthMm, defaultShippingLabelSettings.stickerWidthMm, 40, 300),
    stickerHeightMm: boundedNumber(value.stickerHeightMm, defaultShippingLabelSettings.stickerHeightMm, 40, 300),
    showCustomerPhone: value.showCustomerPhone !== false,
    sectionGapMm: boundedNumber(value.sectionGapMm, defaultShippingLabelSettings.sectionGapMm, 0, 20),
    layout: {
      a4: normalizeLayout(value.layout?.a4, defaultLayout),
      sticker: normalizeLayout(value.layout?.sticker, trendyolExpressStickerLayout)
    }
  }
}

/** This browser's own copy, only for the account it belongs to (ownsDeviceCopies); any other sees the defaults. */
export function loadShippingLabelSettings(): ShippingLabelSettings {
  try {
    return normalizeShippingLabelSettings(ownsDeviceCopies() ? JSON.parse(localStorage.getItem(storageKey) ?? 'null') : null)
  } catch {
    return normalizeShippingLabelSettings(null)
  }
}

export function hasStoredShippingLabelSettings() {
  try {
    return ownsDeviceCopies() && localStorage.getItem(storageKey) !== null
  } catch {
    return false
  }
}

// Per tenant; the list without one is what the browser kept before, read only for the account it belongs to until it ages out.
const printedLabelsStorageKey = () => tenantStorageKey('ravencia.printedShippingLabels')
const earlierPrintedLabelsStorageKey = 'ravencia.printedShippingLabels'

export type ShippingLabelFormat = 'a4' | 'sticker'

export function printedShippingLabelKey(orderId: string, format: ShippingLabelFormat) {
  return `${orderId}:${format}`
}

// The labels printed in this browser, kept as a bounded recent list (WEB-ALTYAPI-5): old and surplus keys drop out so
// the list cannot fill the site's storage.
export function loadPrintedShippingLabels(): string[] {
  const printed = readRecentKeys(printedLabelsStorageKey())
  return ownsDeviceCopies() ? [...readRecentKeys(earlierPrintedLabelsStorageKey), ...printed] : printed
}

// The server refused the print's record (LABEL_BLOCKED_BY_INVOICE): this browser's mark goes too.
export function unmarkShippingLabelPrinted(orderId: string, format: ShippingLabelFormat) {
  forgetRecentKey(printedLabelsStorageKey(), printedShippingLabelKey(orderId, format))
  if (ownsDeviceCopies()) forgetRecentKey(earlierPrintedLabelsStorageKey, printedShippingLabelKey(orderId, format))
}

export function markShippingLabelPrinted(orderId: string, format: ShippingLabelFormat) {
  const key = printedShippingLabelKey(orderId, format)
  rememberRecentKey(printedLabelsStorageKey(), key)
  return key
}

// The fields an address block prints, the recipient's name first; a block saved without fields
// prints the name and the address (audit 2026-10-20 S1: the label printed the address only).
export function addressBlockFields(fields: readonly ShippingLabelField[]): ShippingLabelField[] {
  const own = fields.length > 0 ? [...fields] : ['customerName', 'address'] as ShippingLabelField[]
  return [...own.filter(field => field === 'customerName'), ...own.filter(field => field !== 'customerName')]
}

// The printed page: a sticker prints on a page of its own size without margins, A4 on A4 (audit 2026-10-20 S25).
export function shippingLabelPageCss(format: ShippingLabelFormat, settings: Pick<ShippingLabelSettings, 'stickerWidthMm' | 'stickerHeightMm'>) {
  const size = format === 'sticker' ? `${settings.stickerWidthMm}mm ${settings.stickerHeightMm}mm` : 'A4 portrait'
  return `@media print { @page { size: ${size}; margin: ${format === 'sticker' ? '0' : '8mm'}; } }`
}
