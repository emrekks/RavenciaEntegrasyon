import { useEffect, useMemo, useRef, useState, type CSSProperties, type FormEvent, type InputHTMLAttributes } from 'react'
import { variantOptionParts } from '../variant-option-label'
import { colourFirstOptions } from '../variant-option-matching'
import { hubApi } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { TitleHint, UnsavedChangesGuard } from '../../../shared/components'
import { RrIcon, RrModal } from '../../../shared/ui/rr-components'
import { type NotificationContext } from '../../../shared/notifications'
import { updateVariantGroupSelection } from '../variant-bulk-edit'
import { applyVariantStockSets, bulkEditSummary, parseStockInput, setVariantOnHand, stockDeltaSuffix, stockTarget, type VariantStockSet } from '../variant-stock-set'
import { parseTrEntry, parseTrMeasure, trEntryHelp } from '../../../shared/tr-number'
import { bulkEditValues, channelOffer, channelTakesListPrice, inlinePrices, PANEL_PRICE_CHOICE, panelPriceIsFallback, panelPrices, panelPriceTarget, formatPriceField, initialCustomChannels, priceFieldText, panelFollowChoiceVariantIds, channelFollowMix, offerFollowsPanel, quickEditOfferPrices, quickInlinePrices, quickPriceColumns, quickPriceTarget, rebasedPriceDraft, unreadablePriceMessage, type QuickPriceColumn } from '../quick-price-edit'
import { formatMoney } from '../../../shared/format-money'
import { useIsReadOnlyRole } from '../../elevated-role'
import { priceJumps } from '../price-jump'
import { quickEditVariantItems, quickStockCellValue, type SavedStock } from './quick-edit-products'
import { applyQuickEditDraft, quickEditDraftValues, type QuickEditDraftChange, type QuickEditDraftRow, type QuickEditDraftValues } from './quick-edit-draft'
import { PanelSelect, type PanelSelectOption } from '../../../shared/PanelSelect'
import { adjustedPrices, adjustmentWarnings, isPercentOperation, priceOperationOptions, readAdjustment, type PriceOperation } from './quick-price-adjust'
import { PlatformSquareMark } from '../../../shared/platform-square-mark'
import { savePriceCells, type PriceCellDraft } from './quick-edit-price-save'
import { QuickEditColorRows, buildMatrix, colorRowsLayout, type MatrixLine } from './QuickEditColorRows'
import { DraftSaveBar, useDraftEdits, useUnsavedChangesGuard } from '../../../shared/draft-edits'
import { MarketplaceConnection, Product, Variant, compareLabelsAlphabetically, compareOptionValues, compareVariantOptionSignatures, formatCatalogOptionLabel, isVariantOptionName, preferredColorOption, variantColorKey, variantOptionEntries } from '../shared'

function compareVariantItemsAlphabetically(left: { variant: { optionSignature?: string | null; sku: string } }, right: { variant: { optionSignature?: string | null; sku: string } }) {
  const leftLabel = (left.variant.optionSignature || left.variant.sku).trim()
  const rightLabel = (right.variant.optionSignature || right.variant.sku).trim()
  return compareVariantOptionSignatures(leftLabel, rightLabel)
    || compareLabelsAlphabetically(left.variant.sku, right.variant.sku)
}
// The options that tell one variant from another (colour, size, number). Imported variants carry every product
// attribute in their signature ("Renk: Yeşil | Beden: XL | Boy: Regular | Cinsiyet: …"); only these name the variant.
export function variantAxisParts(signature: string | null | undefined) {
  const parts = colourFirstOptions(variantOptionParts(signature))
  const axes = parts.filter(part => isVariantOptionName(part.name))
  return axes.length ? axes : parts.slice(0, 2)
}

// The selected variants as one chip per first option, the rest joined: "Bej · L - XL - 2XL" instead of a chip each.
function selectionChips(variants: Array<Pick<Variant, 'optionSignature' | 'sku'>>) {
  const groups = new Map<string, string[]>()
  for (const variant of variants) {
    const values = variantAxisParts(variant.optionSignature).map(part => part.value)
    const head = values.length > 1 ? values[0] : values.join(' · ') || variant.sku
    const rest = values.length > 1 ? values.slice(1).join(' · ') : ''
    const list = groups.get(head) ?? []
    if (rest && !list.includes(rest)) list.push(rest)
    groups.set(head, list)
  }
  return [...groups].map(([head, rest]) => rest.length ? `${head} · ${rest.join(' - ')}` : head)
}
export type QuickEditMode = 'stock' | 'price'
// The product editor's rows, given instead of saved products: the window edits them on screen only (see quick-edit-draft.ts).
// A marketplace of the editor as the window's value list shows it: the card's Özel Fiyat state (one switch for every variant)
// and each variant's price there (null: no offer). The window only reads them and hands changed cells back as drafts; the
// page's Kaydet writes them (the editor's own offer writes, no other path).
export type QuickEditDraftChannel = { connectionId: string; name: string; platformCode: string; takesListPrice: boolean; custom: boolean; onToggleCustom: () => void }
// Numbers, never text (review 23 Nov): a side left as loaded is handed over as the loaded number, not re-read from its text.
export type QuickEditChannelChange = { rowKey: string; connectionId: string; listPrice: number; salePrice: number }
export type QuickEditDraft = {
  title: string; modelCode: string; rows: QuickEditDraftRow[]; onApply: (changes: QuickEditDraftChange[]) => void
  channels?: QuickEditDraftChannel[]; isNewProduct?: boolean
  // follows: the variant's offer there follows the panel price (its Özel Fiyat is off); a staged own price does not.
  // values: the numbers the texts were made from; a side still as loaded is read as that number, never from its text.
  channelPrice?: (rowKey: string, connectionId: string) => { list: string; sale: string; follows?: boolean; values?: { list: number | null; sale: number | null } } | null
  onApplyChannelPrices?: (changes: QuickEditChannelChange[]) => void
}
const DRAFT_PRODUCT_ID = 'editor-draft'
// The editor's rows as the window's products: one card holding every row, so the colour groups and Renk / Beden
// pickers work on them as on saved variants.
function draftProduct(draft: QuickEditDraft): Product {
  const variants = draft.rows.map(row => ({ id: row.key, productId: DRAFT_PRODUCT_ID, sku: row.sku, barcode: row.barcode, modelCode: draft.modelCode, optionSignature: row.optionSignature, options: row.options, onHand: row.stock, costPrice: row.costPrice, defaultListPrice: row.listPrice, defaultSalePrice: row.salePrice }) as unknown as Variant)
  return { id: DRAFT_PRODUCT_ID, title: draft.title, modelCode: draft.modelCode, variants } as unknown as Product
}
const noChange = async () => undefined
// A price cell's unsaved text, as typed (Liste / Satış); keyed by variant and price column.
type PriceDraft = { list: string; sale: string }
const samePriceDraft = (left: PriceDraft, right: PriceDraft) => left.list === right.list && left.sale === right.sale
const priceKey = (variantId: string, columnId: string) => `${variantId}|${columnId}`
// A cell's draft as prices, by the rule Kaydet reads it with (inlinePrices): an emptied list price is no list price (B7):
// it takes the sale price, the one being applied included; an emptied sale price is the saved one; null when a drafted side cannot be read.
function draftedPrices(drafted: PriceDraft, saved: { listPrice?: number | null; salePrice?: number | null }): { listPrice: number | null; salePrice: number | null } | null {
  const read = (text: string, fallback: number | null | undefined) => text.trim() === '' ? { ok: true as const, value: fallback ?? null } : { ok: parseTrEntry(text) !== null, value: parseTrEntry(text) }
  const sale = read(drafted.sale, saved.salePrice); const list = read(drafted.list, null)
  return list.ok && sale.ok ? { listPrice: list.value, salePrice: sale.value } : null
}
type QuickEditItem = { product: Product; variant: Variant }
const variantItemLabel = (item: QuickEditItem) => { const parts = variantAxisParts(item.variant.optionSignature); return parts.length ? parts.map(part => part.value).join(' · ') : item.variant.sku }
const optionValue = (signature: string, labels: string[], fallback: string) => {
  const labelPattern = labels.join('|')
  return signature.match(new RegExp(`(?:${labelPattern})\\s*[:=]\\s*([^|_]+)`, 'i'))?.[1]?.trim() || fallback
}
// The window's variants, sorted, grouped by colour into the Renk × Beden matrix, with each one's label: everything that
// depends on the products alone.
function quickEditLayout(products: Product[]) {
  // Each variant once, beside its own card: a product read by id lists its whole family's variants.
  const variants = quickEditVariantItems(products)
  const sortedVariants = [...variants].sort(compareVariantItemsAlphabetically)
  const itemById = new Map(variants.map(item => [item.variant.id, item]))
  const colorKeys = new Map(variants.map(item => [item.variant.id, variantColorKey(item.variant) || 'Diğer']))
  const colorOf = (item: QuickEditItem) => colorKeys.get(item.variant.id) ?? 'Diğer'
  const colorLabelOf = (item: QuickEditItem) => preferredColorOption(variantOptionEntries(item.variant))?.value.trim() || 'Diğer'
  const sizeOf = (item: QuickEditItem) => optionValue(item.variant.optionSignature || '', ['BEDEN', 'SIZE'], item.variant.optionSignature || 'Ana varyant')
  const colorLabels: Record<string, string> = {}
  for (const item of sortedVariants) { const key = colorOf(item); colorLabels[key] ??= formatCatalogOptionLabel(colorLabelOf(item)) }
  const colorOptions = Object.keys(colorLabels).sort((left, right) => compareLabelsAlphabetically(colorLabels[left] || left, colorLabels[right] || right))
  const matrixColors: MatrixLine[] = colorOptions.map(color => ({ key: color, label: colorLabels[color] || formatCatalogOptionLabel(color) }))
  const matrix = buildMatrix(sortedVariants, colorOf, sizeOf, (left, right) => compareOptionValues('Beden', left, right), matrixColors)
  const labelById = new Map(variants.map(item => [item.variant.id, variantItemLabel(item)]))
  return { variants, sortedVariants, itemById, matrix, matrixColors, labelById }
}
export function ProductQuickEditModal({ products: savedProducts = [], connections = [], mode = 'stock', onChanged = noChange, onClose, onResult, draft }: { products?: Product[]; connections?: MarketplaceConnection[]; mode?: QuickEditMode; onChanged?: () => Promise<unknown>; onClose: () => void; onResult?: (title: string, message: string, kind: 'success' | 'error' | 'info', context?: NotificationContext) => void; draft?: QuickEditDraft }) {
  // READONLY is not given the unit cost by the server (CostVisibility): the editor rows' Maliyet value is not offered.
  const costHidden = useIsReadOnlyRole()
  // Opened from the editor, the rows are read once: what is typed here stays here until it is applied.
  const [draftProducts] = useState(() => draft ? [draftProduct(draft)] : null)
  const products = draftProducts ?? savedProducts
  const [draftValues, setDraftValues] = useState<Record<string, QuickEditDraftValues>>(() => Object.fromEntries((draft?.rows ?? []).map(row => [row.key, quickEditDraftValues(row)])))
  // The editor's marketplace prices typed here (per variant and marketplace) stay here until Varyantlara Uygula hands them over.
  type ChannelCell = { list: string; sale: string; follows?: boolean; values?: { list: number | null; sale: number | null } }
  const [channelDrafts, setChannelDrafts] = useState<Record<string, ChannelCell>>({})
  // The editor's Özel Fiyat switches as flipped in this window (O5): a draft like every cell, handed to the editor only with
  // Varyantlara Uygula; Vazgeç (or closing) leaves the editor's switches as they were.
  const [customDrafts, setCustomDrafts] = useState<Record<string, boolean>>({})
  const toggleDraftCustom = (channel: QuickEditDraftChannel) => { setNotice(''); setCustomDrafts(current => { const next = { ...current }; const flipped = !(current[channel.connectionId] ?? channel.custom); if (flipped === channel.custom) delete next[channel.connectionId]; else next[channel.connectionId] = flipped; return next }) }
  const draftChannels: QuickEditDraftChannel[] = (draft?.channels ?? []).map(channel => ({ ...channel, custom: customDrafts[channel.connectionId] ?? channel.custom, onToggleCustom: () => toggleDraftCustom(channel) }))
  const channelOriginal = (rowKey: string, connectionId: string): ChannelCell | null => draft && !draft.isNewProduct ? draft.channelPrice?.(rowKey, connectionId) ?? null : null
  // A marketplace of the editor where only some variants keep their own price (O1): its switch is on, but a variant that
  // follows the panel shows the panel price read-only and gets no price from this window, as the editor's Kaydet keeps it.
  const draftChannelMixed = (connectionId: string) => { const originals = (draft?.rows ?? []).map(row => channelOriginal(row.key, connectionId)).filter(cell => cell != null); return originals.some(cell => cell.follows === true) && originals.some(cell => cell.follows !== true) }
  const followsInMixed = (rowKey: string, channel: QuickEditDraftChannel) => channel.custom && !(channel.connectionId in customDrafts) && draftChannelMixed(channel.connectionId) && channelOriginal(rowKey, channel.connectionId)?.follows === true
  const setDraftValue = (key: string, field: keyof QuickEditDraftValues, value: string) => { setNotice(''); setDraftValues(current => ({ ...current, [key]: { ...current[key], [field]: value } })) }
  // Typing in the table makes drafts only (owner, 18 Nov 2026): nothing is saved, and nothing goes to a marketplace, until
  // the person presses Kaydet in the bar and confirms. Tümüne Uygula fills drafts too.
  const stockDrafts = useDraftEdits<string>()
  const priceDrafts = useDraftEdits<PriceDraft>(samePriceDraft)
  // A switch's draft; its original is 'mixed' on a marketplace where only some variants keep their own price (O1).
  const followDrafts = useDraftEdits<boolean | 'mixed'>()
  const [rowErrors, setRowErrors] = useState<Record<string, string>>({})
  const savedStocks = useRef(new Map<string, SavedStock>())
  const [confirmClose, setConfirmClose] = useState(false)
  const draftCount = stockDrafts.count + priceDrafts.count + followDrafts.count
  // The editor's window holds unapplied work: a cell or a marketplace price typed, a value typed below, a switch flipped.
  const [bulk, setBulk] = useState<Record<string, { list: string; sale: string; cost: string; stock: string }>>({})
  const editorWindowDirty = Boolean(draft) && (Object.keys(customDrafts).length > 0
    || Object.values(bulk).some(typed => Object.values(typed).some(text => text.trim() !== ''))
    || (draft?.rows ?? []).some(row => { const start = quickEditDraftValues(row); const now = draftValues[row.key]; return now != null && (now.stock !== start.stock || now.listPrice !== start.listPrice || now.salePrice !== start.salePrice || now.costPrice !== start.costPrice) })
    || Object.entries(channelDrafts).some(([key, cell]) => { const [rowKey, connectionId] = key.split('|'); const original = channelOriginal(rowKey, connectionId); return original != null && (cell.list !== original.list || cell.sale !== original.sale) }))
  const unsaved = draft ? editorWindowDirty : draftCount > 0
  useUnsavedChangesGuard(unsaved)
  useEffect(() => { if (!unsaved) setConfirmClose(false) }, [unsaved])
  const clearRowError = (key: string) => setRowErrors(current => { if (!(key in current)) return current; const next = { ...current }; delete next[key]; return next })
  const contextProduct = products[0]
  const contextTitle = contextProduct?.title || 'Toplu düzenleme'
  const contextModelCode = contextProduct ? contextProduct.modelCode || contextProduct.variants.find(variant => variant.modelCode)?.modelCode || '—' : null
  // Read once per product list, not on every tick or keystroke: parsing each variant's option signature to sort, group and
  // label the matrix was over half of the window's work per click (8 colours × 3 sizes: 16-20 ms down to 6-9 ms in tests).
  const { variants, sortedVariants, itemById, matrix, matrixColors, labelById } = useMemo(() => quickEditLayout(products), [products])
  // A price cell's loaded texts from the stored prices as read now (after a refresh, the fresh ones).
  const freshPriceTexts = (item: typeof variants[number], columnId: string): PriceDraft => { const shown = quickInlinePrices(columnId, item.variant, item.product); return { list: priceFieldText(shown.listPrice), sale: priceFieldText(shown.salePrice) } }
  // A price draft over the stored prices as they are now (rebasedPriceDraft, review 24 Nov): only the sides the person
  // changed are theirs, so a price another user saved meanwhile on the other side is shown, checked and sent as it is now.
  const livePriceDraft = (key: string, entry: { value: PriceDraft; original: PriceDraft }) => { const [variantId, columnId] = key.split('|'); const item = itemById.get(variantId); return item ? rebasedPriceDraft(entry.value, entry.original, freshPriceTexts(item, columnId)) : { value: entry.value, loaded: entry.original } }
  // A draft set against the fresh texts: one kept from before a refresh starts again from them (the caller keeps its edited sides).
  const setPriceDraft = (key: string, value: PriceDraft, fresh: PriceDraft) => { const entry = priceDrafts.get(key); if (entry && !samePriceDraft(entry.original, fresh)) priceDrafts.remove([key]); priceDrafts.set(key, value, fresh) }
  // A draft whose sides all equal the stored prices read now (another user saved the same) is no change: it is dropped,
  // so it is neither counted nor written again.
  const settledPriceKeys = [...priceDrafts.entries].filter(([key, entry]) => { const live = livePriceDraft(key, entry); return samePriceDraft(live.value, live.loaded) }).map(([key]) => key)
  const settledPriceKey = settledPriceKeys.join('\n')
  const removePriceDrafts = priceDrafts.remove
  useEffect(() => { if (settledPriceKey) removePriceDrafts(settledPriceKey.split('\n')) }, [settledPriceKey, removePriceDrafts])
  const [selectionDraft, setSelectionDraft] = useState<string[]>([])
  const [stockAction, setStockAction] = useState<'SET' | 'ADD' | 'SUBTRACT'>('SET'); const [priceOperation, setPriceOperation] = useState<PriceOperation>('SET'); const [notice, setNotice] = useState(''); const [saving, setSaving] = useState(false)
  // Where a price change goes: the panel's own price (preset: it sends nothing to a marketplace) or one channel the
  // person picks (its offer updated, or created when the variant has none there). The screen never picks a channel.
  // The per-variant table: stock, the panel price and every channel's price side by side, each saved on its own.
  const priceColumns = quickPriceColumns(connections)
  const channelColumns = priceColumns.filter(column => column.id !== PANEL_PRICE_CHOICE)
  const showStockColumn = true; const showPriceColumns = true
  // Which value the matrix edits: Stok, or one price (the panel's Satış / Liste, each marketplace's). The editor's own rows
  // (draft) edit Stok, Maliyet, Liste and Satış. Drafts of the tabs not shown are kept.
  // "Satış ve Liste Fiyatı" (owner, 15 Dec 2026) edits both prices of a column at once: each cell holds both, one Kaydet writes them.
  type ValueTab = { id: string; label: string; kind: 'stock' | 'price' | 'draft' | 'draftChannel'; columnId?: string; field: 'stock' | 'sale' | 'list' | 'both' | 'costPrice' | 'listPrice' | 'salePrice' }
  const valueTabs: ValueTab[] = draft
    ? [{ id: 'stock', label: 'Stok', kind: 'draft', field: 'stock' }, ...(costHidden ? [] : [{ id: 'costPrice', label: 'Maliyet', kind: 'draft', field: 'costPrice' } as ValueTab]), { id: 'listPrice', label: 'Liste Fiyatı', kind: 'draft', field: 'listPrice' }, { id: 'salePrice', label: 'Satış Fiyatı', kind: 'draft', field: 'salePrice' },
      ...draftChannels.flatMap((channel): ValueTab[] => channel.takesListPrice
        ? [{ id: `${channel.connectionId}:sale`, label: `${channel.name} Satış Fiyatı`, kind: 'draftChannel', columnId: channel.connectionId, field: 'sale' }, { id: `${channel.connectionId}:list`, label: `${channel.name} Liste Fiyatı`, kind: 'draftChannel', columnId: channel.connectionId, field: 'list' }]
        : [{ id: `${channel.connectionId}:sale`, label: `${channel.name} Fiyatı`, kind: 'draftChannel', columnId: channel.connectionId, field: 'sale' }])]
    : [
      ...(showStockColumn ? [{ id: 'stock', label: 'Stok', kind: 'stock', field: 'stock' } as ValueTab] : []),
      ...(showPriceColumns ? priceColumns.flatMap((column): ValueTab[] => {
        const name = column.id === PANEL_PRICE_CHOICE ? 'Panel' : column.label
        return column.takesListPrice
          ? [{ id: `${column.id}:sale`, label: `${name} Satış Fiyatı`, kind: 'price', columnId: column.id, field: 'sale' }, { id: `${column.id}:list`, label: `${name} Liste Fiyatı`, kind: 'price', columnId: column.id, field: 'list' }, { id: `${column.id}:both`, label: `${name} Satış ve Liste Fiyatı`, kind: 'price', columnId: column.id, field: 'both' }]
          : [{ id: `${column.id}:sale`, label: `${name} Fiyatı`, kind: 'price', columnId: column.id, field: 'sale' }]
      }) : [])
    ]
  const [activeTabId, setActiveTabId] = useState(mode === 'price' ? `${PANEL_PRICE_CHOICE}:sale` : '')
  const activeTab = valueTabs.find(item => item.id === activeTabId) ?? valueTabs[0]
  // What is typed in step 2 is kept per value: switching the value never loses it, and Uygula applies the shown value's only
  // (the editor's window has one set, applied together). A dot on the value list marks the values holding a typed amount.
  type Bulk = { list: string; sale: string; cost: string; stock: string }
  const emptyBulk: Bulk = { list: '', sale: '', cost: '', stock: '' }
  const bulkKey = draft && activeTab?.kind !== 'draftChannel' ? 'draft' : activeTab?.id ?? ''
  const activeDraftChannel = activeTab?.kind === 'draftChannel' ? draftChannels.find(channel => channel.connectionId === activeTab.columnId) : undefined
  const bulkNow = bulk[bulkKey] ?? emptyBulk
  const setBulkField = (field: keyof Bulk) => (value: string) => setBulk(current => ({ ...current, [bulkKey]: { ...(current[bulkKey] ?? emptyBulk), [field]: value } }))
  const { list: listPrice, sale: salePrice, cost: costAmount, stock: stockAmount } = bulkNow
  const setListPrice = setBulkField('list'); const setSalePrice = setBulkField('sale'); const setCostAmount = setBulkField('cost'); const setStockAmount = setBulkField('stock')
  const activeColumn = activeTab?.kind === 'price' ? priceColumns.find(column => column.id === activeTab.columnId) : undefined
  const activeChannel = activeColumn && activeColumn.id !== PANEL_PRICE_CHOICE ? activeColumn : undefined
  const priceConnectionId = activeColumn?.id ?? PANEL_PRICE_CHOICE
  const priceChannelName = connections.find(connection => connection.id === priceConnectionId)?.displayName ?? null
  const stepValue: 'stock' | 'price' | 'draft' = draft ? 'draft' : activeTab?.kind === 'price' ? 'price' : 'stock'
  // "Özel Fiyat" per marketplace, as in the product editor: unticked, the marketplace sells at the panel price and a
  // panel price saved here is written to its offers too. The first state is each offer's stored choice, else what its
  // prices say (see initialCustomChannels); a marketplace not read yet counts as ticked, so nothing is overwritten.
  // The products list's copies (shown until each product is read by id) carry no channel offers (variant
  // platformStatuses), so the choice is read only once every row has them: until then each marketplace counts as ticked.
  const offersRead = variants.length > 0 && variants.every(item => item.variant.platformStatuses)
  const [derivedCustom, setDerivedCustom] = useState<Record<string, boolean> | null>(() => offersRead ? initialCustomChannels(variants, priceColumns) : null)
  if (derivedCustom == null && offersRead) setDerivedCustom(initialCustomChannels(variants, priceColumns))
  // The saved choices of this window's life (a saved switch keeps showing its value until the lists are read again).
  const [customOverrides, setCustomOverrides] = useState<Record<string, boolean>>({})
  const customChannels: Record<string, boolean> = Object.fromEntries(channelColumns.map(column => [column.id, followDrafts.get(column.id)?.value === false ? false : followDrafts.get(column.id) ? true : customOverrides[column.id] ?? derivedCustom?.[column.id] ?? true]))
  // A marketplace where only some variants keep their own price, as loaded and not switched in this window (O1): shown as
  // mixed, each variant with its own choice; a variant that follows the panel shows the panel price read-only, the price
  // that goes (the server writes the panel price to it, PanelPriceOfferPolicy.FollowsOnPanelChange).
  const mixedOwnCounts = () => Object.fromEntries(channelColumns.map(column => { const mix = channelFollowMix(variants.map(item => item.variant), column.id); return [column.id, mix.mixed ? mix.own : 0] }))
  const [derivedMixedCounts, setDerivedMixedCounts] = useState<Record<string, number> | null>(() => offersRead ? mixedOwnCounts() : null)
  if (derivedMixedCounts == null && offersRead) setDerivedMixedCounts(mixedOwnCounts())
  const derivedMixed = { get: (connectionId: string) => derivedMixedCounts?.[connectionId] }
  const channelMixed = (connectionId: string) => (derivedMixed.get(connectionId) ?? 0) > 0 && !followDrafts.get(connectionId) && customOverrides[connectionId] === undefined
  // A switch only makes a draft, as a price cell does (owner, 18 Nov 2026): Kaydet writes the choice to every offer of this
  // window's variants on that marketplace (no price changes). Turning a channel to "follows the panel price" drops the
  // price drafts of its cells, which turn read-only.
  function setCustomChannel(connectionId: string, custom: boolean) {
    setNotice(''); clearRowError(`f:${connectionId}`)
    followDrafts.set(connectionId, custom, customOverrides[connectionId] ?? ((derivedMixed.get(connectionId) ?? 0) > 0 ? 'mixed' : derivedCustom?.[connectionId] ?? true))
    if (!custom) priceDrafts.remove([...priceDrafts.entries.keys()].filter(key => key.endsWith(`|${connectionId}`)))
  }
  // A marketplace that takes no list price shows only Satış Fiyatı; its offer's list price follows the sale price.
  const showListPrice = priceConnectionId === PANEL_PRICE_CHOICE || channelTakesListPrice(connections.find(connection => connection.id === priceConnectionId)?.platformCode)
  // A first offer keeps its create key for this window's life, so a resend after a lost answer cannot make two.
  const offerCreateKeys = useRef(new Map<string, string>())
  const offerCreateKey = (variantId: string) => {
    const existing = offerCreateKeys.current.get(variantId)
    if (existing) return existing
    const created = newIdempotencyKey('channel-offer-create')
    offerCreateKeys.current.set(variantId, created)
    return created
  }
  // The stock each variant had when this dialog opened (or after this dialog saved it): the value a bulk change is
  // computed from and sent as the expected current stock. A refused (stale) change resets it to the refreshed list.
  const stockBaseline = useRef<Map<string, number>>(new Map())
  const resetStockBaseline = useRef(false)
  useEffect(() => {
    for (const item of variants) if (resetStockBaseline.current || !stockBaseline.current.has(item.variant.id)) stockBaseline.current.set(item.variant.id, item.variant.onHand)
    resetStockBaseline.current = false
  })
  const selectedSet = new Set(selectionDraft)
  const activeSelection = selectionDraft
  // Nothing ticked means every variant (owner, 11 Nov 2026): Renk / Beden left empty narrow nothing, so the window's
  // action goes to all of its variants; ticking rows (by hand or with Renk / Beden) narrows it to them.
  const targetIds = selectionDraft.length ? selectionDraft : sortedVariants.map(item => item.variant.id)
  const activeSelectedSet = selectedSet
  // Ticking a row, a column, the corner or one cell's mark adds or drops those variants (updateVariantGroupSelection).
  const selectIds = (ids: string[], checked: boolean) => setSelectionDraft(current => updateVariantGroupSelection(current, ids, checked))
  // The editor's marketplace prices: the cells as typed plus the values typed for each marketplace on the ticked variants, checked as
  // an offer price is (sale above 0, list not below it). Nothing is written here; the changes go to the editor's draft.
  function collectChannelChanges(): { ok: true; changes: QuickEditChannelChange[] } | { ok: false; message: string } {
    const changes: QuickEditChannelChange[] = []
    if (!draft) return { ok: true, changes }
    const targets = new Set(targetIds)
    for (const channel of draftChannels) {
      const typed = { list: bulk[`${channel.connectionId}:list`]?.list ?? '', sale: bulk[`${channel.connectionId}:sale`]?.sale ?? '' }
      const hasTyped = typed.list.trim() !== '' || typed.sale.trim() !== ''
      if (hasTyped && !channel.custom) return { ok: false, message: `${channel.name} panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat anahtarını açın.` }
      const read = bulkEditValues({ showListPrice: channel.takesListPrice, listPrice: typed.list, salePrice: typed.sale, stockAmount: '' })
      if (!read.ok) return { ok: false, message: `${channel.name}: ${read.message}` }
      for (const row of draft.rows) {
        const original = channelOriginal(row.key, channel.connectionId)
        if (!original || !channel.custom || followsInMixed(row.key, channel)) continue
        const cell = channelDrafts[`${row.key}|${channel.connectionId}`] ?? original
        const handEdited = cell.list !== original.list || cell.sale !== original.sale
        const bulked = hasTyped && targets.has(row.key)
        if (!handEdited && !bulked) continue
        // A cell reads by the one rule of this window (parseTrEntry: "1.250" is 1250), the rule its formatted text is
        // shown by; a cell it refuses stops the apply instead of being sent as another number.
        // A side still as loaded reads as the stored value (O2: a stored 99.999 is not refused); a typed side by the rule.
        const cellRead = (text: string, start: string, loaded: number | null | undefined) => text.trim() === '' ? null : text === start ? loaded ?? parseTrMeasure(text) : parseTrEntry(text)
        const cellList = cellRead(cell.list, original.list, original.values?.list)
        const cellSale = cellRead(cell.sale, original.sale, original.values?.sale)
        if ((cell.list.trim() !== '' && cellList === null) || (cell.sale.trim() !== '' && cellSale === null)) return { ok: false, message: `${channel.name} · ${row.sku || 'Varyant'}: ${trEntryHelp}` }
        const prices = quickEditOfferPrices({ listPrice: cellList, salePrice: cellSale }, bulked ? read.list : null, bulked ? read.sale : null)
        if (!prices.ok) return { ok: false, message: `${channel.name} · ${row.sku || 'Varyant'}: ${prices.message}` }
        const listPrice = channel.takesListPrice ? prices.listPrice : prices.salePrice
        changes.push({ rowKey: row.key, connectionId: channel.connectionId, listPrice, salePrice: prices.salePrice })
      }
    }
    return { ok: true, changes }
  }
  async function apply(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); if (saving) return
    if (draft) {
      // The editor's rows: the cells as typed and the values below on the ticked rows, checked first, then given to
      // the editor's table. Nothing is saved or sent to a marketplace here; the editor's Kaydet does that.
      const panelBulk = bulk.draft ?? emptyBulk
      const channelResult = collectChannelChanges()
      if (!channelResult.ok) { setNotice(`Başarısız: ${channelResult.message}`); return }
      const result = applyQuickEditDraft(draft.rows, draftValues, new Set(targetIds), { listPrice: panelBulk.list, salePrice: panelBulk.sale, costPrice: panelBulk.cost, stockAction, stockAmount: panelBulk.stock }, row => variantAxisParts(row.optionSignature).map(part => part.value).join(' · ') || row.sku || 'Varyant')
      if (!result.ok) { setNotice(`Başarısız: ${result.message}`); return }
      // The switches flipped here reach the editor now, with the cells; the editor's Kaydet stores them.
      for (const channel of draft.channels ?? []) if (channel.connectionId in customDrafts && customDrafts[channel.connectionId] !== channel.custom) channel.onToggleCustom()
      draft.onApply(result.changes)
      if (channelResult.changes.length) draft.onApplyChannelPrices?.(channelResult.changes)
      onClose()
      return
    }
    if (!targetIds.length) { const message = 'Bu pencerede varyant yok.'; setNotice(message); onResult?.('Varyant Yok', message, 'error'); return }
    const targetSet = new Set(targetIds)
    const priceRequested = stepValue === 'price' && ((showListPrice && listPrice.trim() !== '') || salePrice.trim() !== ''); const stockRequested = stepValue === 'stock' && stockAmount.trim() !== ''
    if (!priceRequested && !stockRequested) { const message = 'Uygulanacak fiyat veya stok değerini girin.'; setNotice(message); onResult?.('Değer Girilmedi', message, 'error'); return }
    // Read as Turkish ("1.250" is 1250); a stock fraction is refused, not rounded.
    // Yüzde / Tutar Artır-Azalt read the typed number as a percent or an amount; each variant's price is moved from its own value below.
    const adjusting = stepValue === 'price' && priceOperation !== 'SET' ? priceOperation : null
    const adjustBy = adjusting ? { sale: readAdjustment(adjusting, salePrice), list: showListPrice ? readAdjustment(adjusting, listPrice) : { ok: true as const, value: null } } : null
    const adjustFailure = adjustBy && [adjustBy.sale, adjustBy.list].find(read => !read.ok)
    if (adjustFailure && !adjustFailure.ok) { setNotice(adjustFailure.message); onResult?.('Geçersiz Değer', adjustFailure.message, 'error'); return }
    const values = bulkEditValues({ showListPrice, listPrice: stepValue === 'price' && !adjusting ? listPrice : '', salePrice: stepValue === 'price' && !adjusting ? salePrice : '', stockAmount: stepValue === 'stock' ? stockAmount : '' })
    if (!values.ok) { setNotice(values.message); onResult?.('Geçersiz Değer', values.message, 'error'); return }
    const { list, sale, amount } = values
    // Tümüne Uygula only fills the drafts of the table (owner, 18 Nov 2026): the values are checked and shown in their
    // cells, and Kaydet in the bar saves them. Nothing is sent from here.
    if (priceRequested && priceConnectionId !== PANEL_PRICE_CHOICE && !customChannels[priceConnectionId]) { const message = `${priceChannelName ?? 'Bu pazaryeri'} ana fiyatla satılıyor; kendi fiyatını yazmak için başlıktaki Özel Fiyat anahtarını açın ya da Panel Ana Fiyatı’nı seçin.`; setNotice(`Başarısız: ${message}`); return }
    const failures: Array<{ sku: string; message: string }> = []
    const nextStock: Array<[string, string, string]> = []
    const nextPrice: Array<[string, PriceDraft, PriceDraft]> = []
    const saleDefaulted: Array<{ sku: string; currency: string }> = []
    for (const item of sortedVariants.filter(value => targetSet.has(value.variant.id))) {
      const variant = item.variant
      if (priceRequested) {
        try {
          const column = priceColumns.find(candidate => candidate.id === priceConnectionId)
          if (!column) throw new Error('fiyat kanalı bulunamadı')
          const target = priceConnectionId === PANEL_PRICE_CHOICE ? panelPriceTarget(variant) : quickPriceTarget(variant, priceConnectionId, connections.length)
          if (target.kind === 'blocked') throw new Error(target.reason)
          const saved = priceConnectionId === PANEL_PRICE_CHOICE ? panelPrices(variant, item.product) : target.kind === 'update' ? target.offer : {}
          // Applied over the cell's draft when it has one (Y3): an earlier Uygula's list price stays when the sale price
          // is applied next, and the list-not-below-sale check reads the drafted list price, not the saved one.
          const draftEntry = priceDrafts.get(priceKey(variant.id, column.id))
          const drafted = draftEntry ? livePriceDraft(priceKey(variant.id, column.id), draftEntry).value : undefined
          const current = drafted ? draftedPrices(drafted, saved) : saved
          if (current == null) throw new Error(`taslaktaki fiyat okunamadı; ${unreadablePriceMessage}`)
          let next = { list, sale }
          if (adjusting && adjustBy && adjustBy.sale.ok && adjustBy.list.ok) {
            const moved = adjustedPrices(current, adjusting, { sale: adjustBy.sale.value, list: adjustBy.list.value }, showListPrice)
            if (!moved.ok) throw new Error(moved.message)
            next = moved
          }
          const prices = quickEditOfferPrices(current, next.list, next.sale)
          if (!prices.ok) throw new Error(prices.message)
          const shown = quickInlinePrices(column.id, variant, item.product)
          nextPrice.push([priceKey(variant.id, column.id), { list: priceFieldText(prices.listPrice), sale: priceFieldText(prices.salePrice) }, { list: priceFieldText(shown.listPrice), sale: priceFieldText(shown.salePrice) }])
          if (prices.saleDefaulted) saleDefaulted.push({ sku: variant.sku, currency: variant.currency || 'TRY' })
        } catch (error) {
          failures.push({ sku: variant.sku, message: `fiyat: ${error instanceof Error ? error.message : 'uygulanamadı'}` })
        }
      }
      if (stockRequested && amount != null) {
        const expected = stockBaseline.current.get(variant.id) ?? variant.onHand
        // Bu Kadar Ekle / Çıkar works on the cell's draft when it has one (O4): applying +5 twice adds 10. A draft that is
        // not a stock stops it for that variant rather than adding to the saved value.
        const drafted = stockDrafts.get(variant.id)?.value
        const parsedDraft = drafted === undefined ? null : parseStockInput(drafted)
        if (stockAction !== 'SET' && parsedDraft && parsedDraft.kind !== 'value') { failures.push({ sku: variant.sku, message: 'taslaktaki stok okunamadı; önce hücreyi düzeltin.' }); continue }
        const target = stockTarget(stockAction, amount, parsedDraft?.kind === 'value' ? parsedDraft.value : expected)
        if (target < 0) failures.push({ sku: variant.sku, message: 'stok sıfırın altına inemez.' })
        else nextStock.push([variant.id, String(target), String(quickStockCellValue(variant.onHand, savedStocks.current.get(variant.id) ?? null).value)])
      }
    }
    for (const [id, value, original] of nextStock) { stockDrafts.set(id, value, original); clearRowError(`s:${id}`) }
    for (const [key, value, original] of nextPrice) { setPriceDraft(key, value, original); clearRowError(`p:${key}`) }
    const filled = nextStock.length + nextPrice.length
    const defaultedNote = saleDefaulted.length && list != null && !adjusting ? ` Satış fiyatı girilmediği için ${saleDefaulted.length} varyantın satış fiyatı liste fiyatına (${formatMoney(list, saleDefaulted[0].currency)}) eşitlendi; kontrol edin.` : ''
    // A sale price refused for passing the list price, in the Satış Fiyatı value: one line saying how to move both.
    const listHint = activeTab?.field === 'sale' && showListPrice && failures.some(failure => failure.message.includes('liste fiyatı satış fiyatından küçük olamaz')) ? ' Liste fiyatı da değişsin istiyorsanız Değer olarak “Satış ve Liste Fiyatı”nı seçin.' : ''
    if (failures.length) { setNotice(`Başarısız: ${bulkEditSummary(targetIds.length, failures)}${listHint}${filled ? ` ${filled} hücre taslak oldu.` : ''}${defaultedNote}`); return }
    setNotice(`${filled} hücre taslak oldu; hiçbir şey kaydedilmedi. Kaydetmek için alttaki çubuktaki Kaydet’e basın.${defaultedNote}`)
  }
  // Kaydet (after its confirmation line): the drafts of the table written at once. Stock goes as an absolute value against
  // the stock this window opened with (a change made meanwhile is refused, not undone); every price cell is saved on its
  // own and a refused one stays a draft with its reason. A saved draft leaves; the rest keep their mark.
  // A second click before the first one's state is drawn starts nothing: one Kaydet, one save (its price request has a key of its own).
  const savingNow = useRef(false)
  async function saveDrafts() {
    if (saving || savingNow.current || draft) return
    savingNow.current = true
    setSaving(true); setNotice(''); setRowErrors({})
    const byId = new Map(variants.map(item => [item.variant.id, item]))
    const failures: Array<{ sku: string; message: string }> = []
    const errors: Record<string, string> = {}
    let anyStale = false
    let stockSaved = 0; let priceSaved = 0; let followSaved = 0
    try {
      const followDone: string[] = []
      // The marketplaces whose Özel Fiyat switch this Kaydet saved, for every offer there; any other offer (a switch saved
      // earlier included: the offers read since hold it, and someone may have changed one meanwhile) follows the panel
      // by its own stored choice (panelFollowerWrites decides per offer).
      const switched: Record<string, boolean> = {}
      for (const [connectionId, entry] of followDrafts.entries) {
        const label = channelColumns.find(column => column.id === connectionId)?.label ?? 'Pazaryeri'
        const custom = entry.value === true
        const variantIds = panelFollowChoiceVariantIds(variants.map(item => item.variant), connectionId, !custom)
        try {
          if (variantIds.length) await hubApi('/channel-offers/panel-price-follow', { method: 'PUT', body: JSON.stringify({ connectionId, variantIds, followsPanelPrice: !custom }) })
          setCustomOverrides(current => ({ ...current, [connectionId]: custom }))
          followDone.push(connectionId); followSaved += 1; switched[connectionId] = custom
        } catch (error) {
          const message = error instanceof Error ? error.message : 'beklenmeyen hata.'
          errors[`f:${connectionId}`] = message; failures.push({ sku: label, message: `Özel Fiyat seçimi kaydedilemedi: ${message}` })
        }
      }
      followDrafts.remove(followDone)
      const updates: VariantStockSet[] = []
      for (const [id, entry] of stockDrafts.entries) {
        const item = byId.get(id); const parsed = parseStockInput(entry.value)
        if (!item || parsed.kind !== 'value') continue
        updates.push({ variantId: id, sku: item.variant.sku, onHand: parsed.value, expectedOnHand: stockBaseline.current.get(id) ?? item.variant.onHand })
      }
      const stockResult = await applyVariantStockSets(updates, update => setVariantOnHand(update, 'Hızlı varyant stok düzenleme'))
      for (const saved of stockResult.saved) {
        stockBaseline.current.set(saved.variantId, saved.onHand)
        savedStocks.current.set(saved.variantId, { value: saved.onHand, previousOnHand: byId.get(saved.variantId)?.variant.onHand ?? saved.expectedOnHand })
      }
      stockSaved = stockResult.saved.length
      stockDrafts.remove([...stockResult.saved.map(saved => saved.variantId), ...updates.filter(update => update.onHand === update.expectedOnHand).map(update => update.variantId)])
      for (const failed of stockResult.failed) { if (failed.stale) anyStale = true; errors[`s:${failed.variantId}`] = failed.message; failures.push({ sku: failed.sku, message: `stok: ${failed.message}` }) }
      const done: string[] = []
      // Every price draft goes in one request (savePriceCells); each still answers on its own, in this order.
      const cells: Array<{ key: string; sku: string; label: string; draft: PriceCellDraft }> = []
      for (const [key, entry] of priceDrafts.entries) {
        const [variantId, columnId] = key.split('|')
        const item = byId.get(variantId); const column = priceColumns.find(candidate => candidate.id === columnId)
        if (!item || !column) continue
        if (column.id !== PANEL_PRICE_CHOICE && !customChannels[column.id]) { done.push(key); continue }
        const live = livePriceDraft(key, entry)
        if (samePriceDraft(live.value, live.loaded)) { done.push(key); continue }
        cells.push({ key, sku: item.variant.sku, label: column.label, draft: { column, channels: column.id === PANEL_PRICE_CHOICE ? channelColumns : [], switched, variant: item.variant, connectionCount: connections.length, list: live.value.list, sale: live.value.sale, loaded: live.loaded, offerCreateKey: offerCreateKey(key) } })
      }
      const results = await savePriceCells(cells.map(cell => cell.draft))
      cells.forEach(({ key, sku, label }, index) => {
        const result = results[index]
        if (result.ok) { done.push(key); priceSaved += 1 } else { if (result.stale) anyStale = true; errors[`p:${key}`] = result.message; failures.push({ sku, message: `${label} fiyatı: ${result.message}` }) }
      })
      priceDrafts.remove(done)
    } finally {
      await onChanged().catch(() => undefined)
      savingNow.current = false
      setSaving(false)
    }
    setRowErrors(errors)
    const saved = [stockSaved ? `${stockSaved} varyantın stoğu` : '', priceSaved ? `${priceSaved} fiyat hücresi` : '', followSaved ? `${followSaved} kanalda Özel Fiyat seçimi` : ''].filter(Boolean).join(', ')
    if (!failures.length) { setNotice(saved ? `${saved} kaydedildi.` : 'Kaydedilecek değişiklik kalmadı.'); onResult?.('Hızlı Düzenleme Kaydedildi', saved ? `${saved} kaydedildi.` : 'Değişiklik yoktu.', 'success'); return }
    const summary = `${saved ? `${saved} kaydedildi, ` : ''}${failures.length} değişiklik kaydedilemedi. ${failures.slice(0, 3).map(failure => `${failure.sku}: ${failure.message}`).join('; ')}`
    setNotice(`Başarısız: ${summary} Kaydedilemeyenler taslak olarak kaldı.${anyStale ? ' Değişen değerler yenilendi; kontrol edip yeniden kaydedin.' : ''}`)
    onResult?.('Hızlı Düzenleme Tamamlanamadı', summary, 'error')
    if (anyStale) resetStockBaseline.current = true
  }
  // The drafts that fail their checks (stock a whole number from 0; a sale price above 0, list not below it): Kaydet stays
  // off while one exists, and each cell tells its own problem.
  const draftErrors: Record<string, string> = {}
  for (const [id, entry] of stockDrafts.entries) { const parsed = parseStockInput(entry.value); if (parsed.kind === 'empty') draftErrors[`s:${id}`] = 'Stok boş bırakılamaz.'; else if (parsed.kind === 'invalid') draftErrors[`s:${id}`] = 'Stok sıfır veya pozitif bir tam sayı olmalıdır.' }
  for (const [key, entry] of priceDrafts.entries) { const column = priceColumns.find(candidate => candidate.id === key.split('|')[1]); const live = livePriceDraft(key, entry); const checked = inlinePrices(column?.takesListPrice === false ? live.value.sale : live.value.list, live.value.sale, column?.takesListPrice === false ? { list: live.loaded.sale, sale: live.loaded.sale } : live.loaded); if (!checked.ok) draftErrors[`p:${key}`] = checked.message }
  const cellError = (key: string) => draftErrors[key] || rowErrors[key] || ''
  const firstDraftError = Object.values(draftErrors)[0] ?? ''
  useEffect(() => {
    if (draft) return
    const press = (event: KeyboardEvent) => {
      if (event.key !== 'Enter' || !(event.ctrlKey || event.metaKey) || !(event.target instanceof Element) || !event.target.closest('.rr-qe-modal')) return
      event.preventDefault()
      document.querySelector<HTMLButtonElement>('.rr-qe-modal .rv-draftbar-save:not(:disabled)')?.click()
    }
    document.addEventListener('keydown', press)
    return () => document.removeEventListener('keydown', press)
  }, [draft])
  const requestClose = () => { if (unsaved) setConfirmClose(true); else onClose() }
  // A price falling below half or rising above three times its value is named in Kaydet's confirmation (priceJumps).
  // A first offer on a marketplace (no price before) is set against the variant's panel price; without one, no warning.
  const jumpItems = new Map(variants.map(item => [item.variant.id, item]))
  const jumpLines = priceJumps([...priceDrafts.entries].flatMap(([key, entry]) => { const live = livePriceDraft(key, entry); return (['sale', 'list'] as const).flatMap(field => {
    const after = live.value[field] === live.loaded[field] ? null : parseTrEntry(live.value[field])
    const [variantId, columnId] = key.split('|')
    const item = jumpItems.get(variantId)
    const panel = item && columnId !== PANEL_PRICE_CHOICE ? panelPrices(item.variant, item.product) : null
    // The loaded text was written from the stored number (any decimals): read back as that number, not by the typed rule.
    const before = live.loaded[field].trim() === '' ? (field === 'list' ? panel?.listPrice : panel?.salePrice) : parseTrMeasure(live.loaded[field])
    return after == null ? [] : [{ key: variantId, before, after }]
  }) })).lines
  const saveSummary = <>{[stockDrafts.count ? `${stockDrafts.count} varyantın stoğu` : '', priceDrafts.count ? `${priceDrafts.count} fiyat hücresi` : '', followDrafts.count ? `${followDrafts.count} kanalda Özel Fiyat seçimi` : ''].filter(Boolean).join(', ')} değişecek{stockDeltaSuffix(stockDrafts.entries.values(), priceDrafts.count + followDrafts.count)}.{jumpLines.map(text => <span key={text} className="rv-draftbar-warn" role="alert">{text}</span>)}</>
  const canApply = stepValue === 'price' ? (showListPrice && listPrice.trim() !== '') || salePrice.trim() !== '' : stepValue === 'stock' ? stockAmount.trim() !== '' : true
  // What the boxes show now: one value, named in the band above the sizes, in step 2's title and in its field.
  const valueKind: 'stock' | 'cost' | 'list' | 'sale' | 'both' = !activeTab || activeTab.field === 'stock' ? 'stock' : activeTab.field === 'costPrice' ? 'cost' : activeTab.field === 'list' || activeTab.field === 'listPrice' ? 'list' : activeTab.field === 'both' ? 'both' : 'sale'
  // Both prices: the band names them once, in the order each cell holds them (sale above, list below).
  const valueHeading = valueKind === 'stock' ? 'Stok (Adet)' : valueKind === 'cost' ? 'Maliyet (₺)' : valueKind === 'list' ? 'Liste Fiyatı (₺)' : valueKind === 'both' ? 'Satış / Liste Fiyatı (₺)' : 'Satış Fiyatı (₺)'
  const stepTwoTitle = valueKind === 'stock' ? 'Stok Değerini Düzenle' : valueKind === 'cost' ? 'Maliyeti Düzenle' : valueKind === 'list' ? 'Liste Fiyatını Düzenle' : valueKind === 'both' ? 'Satış ve Liste Fiyatını Düzenle' : 'Satış Fiyatını Düzenle'
  const changeValue = (id: string) => setActiveTabId(id)
  const valueBand = activeTab ? <>{activeChannel && <PlatformSquareMark code={connections.find(connection => connection.id === activeChannel.id)?.platformCode} name={activeChannel.label} size="sm" />}{activeDraftChannel && <PlatformSquareMark code={activeDraftChannel.platformCode} name={activeDraftChannel.name} size="sm" />}{activeChannel ? `${activeChannel.label} · ` : activeDraftChannel ? `${activeDraftChannel.name} · ` : ''}{valueHeading}</> : null
  const priceField = (label: string, value: string, set: (value: string) => void, className?: string) => <label className={`rr-fld${className ? ` ${className}` : ''}`}><small>{label}</small><input className="rr-in rr-num" type="text" inputMode="decimal" autoComplete="off" value={value} onChange={event => set(event.target.value)} placeholder="Değiştirme" aria-label={label} /></label>
  // A price is written as typed (Değeri Yaz) or moved by a percent or an amount from each variant's own value; the field says which unit it takes.
  const operationField = valueKind === 'stock' || valueKind === 'cost' || draft ? null : <label className="rr-fld rr-qe-f200"><small>İşlem</small><PanelSelect ariaLabel="İşlem" value={priceOperation} onChange={value => { setNotice(''); setPriceOperation(value); setSalePrice(''); setListPrice(''); window.setTimeout(() => document.querySelector<HTMLInputElement>('.rr-qe-modal .rr-qe-applyrow input.rr-in')?.focus(), 0) }} options={priceOperationOptions.map(option => ({ value: option.value, label: option.label }))} /></label>
  const unit = !draft && isPercentOperation(priceOperation) ? '(%)' : '(₺)'
  // An adjustment that would more than double a selected price or cut it by more than half is named before Uygula (a warning only).
  const adjustNotes = (() => {
    if (draft || stepValue !== 'price' || priceOperation === 'SET') return []
    const sale = readAdjustment(priceOperation, salePrice); const list = showListPrice ? readAdjustment(priceOperation, listPrice) : { ok: true as const, value: null }
    if (!sale.ok || !list.ok || (sale.value == null && list.value == null)) return []
    const column = priceColumns.find(candidate => candidate.id === priceConnectionId)
    const prices = targetIds.flatMap(id => {
      const item = itemById.get(id)
      if (!item || !column) return []
      const key = priceKey(id, column.id); const entry = priceDrafts.get(key)
      const shown = quickInlinePrices(column.id, item.variant, item.product)
      const current = entry ? draftedPrices(livePriceDraft(key, entry).value, shown) : shown
      return current ? [{ key: id, ...current }] : []
    })
    return adjustmentWarnings(priceOperation, { sale: sale.value, list: list.value }, prices)
  })()
  const valueFields = valueKind === 'stock' ? null : valueKind === 'cost' ? priceField(valueHeading, costAmount, setCostAmount, 'rr-qe-f140')
    : valueKind === 'both' ? <>{operationField}{priceField(`Satış Fiyatı ${unit}`, salePrice, setSalePrice, 'rr-qe-f140')}{priceField(`Liste Fiyatı ${unit}`, listPrice, setListPrice, 'rr-qe-f140')}</>
      : <>{operationField}{valueKind === 'list' ? priceField(`Liste Fiyatı ${unit}`, listPrice, setListPrice, 'rr-qe-f140') : priceField(valueHeading.replace('(₺)', unit), salePrice, setSalePrice, 'rr-qe-f140')}</>
  const stockFields = <><label className="rr-fld rr-qe-f200"><small>Stok İşlemi</small><PanelSelect ariaLabel="Stok İşlemi" value={stockAction} onChange={setStockAction} options={[{ value: 'SET', label: 'Bu Sayıya Eşitle' }, { value: 'ADD', label: 'Bu Kadar Ekle (+)' }, { value: 'SUBTRACT', label: 'Bu Kadar Çıkar (−)' }]} /></label><label className="rr-fld rr-qe-f120"><small>Miktar (Adet)</small><input className="rr-in rr-num" type="text" inputMode="numeric" autoComplete="off" value={stockAmount} onChange={event => setStockAmount(event.target.value)} placeholder="Miktar" aria-label="Miktar (Adet)" /></label></>
  const typedFor = (tab: ValueTab) => { const typed = bulk[draft && tab.kind !== 'draftChannel' ? 'draft' : tab.id] ?? emptyBulk; return (tab.field === 'stock' ? typed.stock : tab.field === 'costPrice' ? typed.cost : tab.field === 'listPrice' || tab.field === 'list' ? typed.list : tab.field === 'both' ? typed.sale + typed.list : typed.sale).trim() !== '' }
  const tabHasDraft = (tab: ValueTab) => typedFor(tab) || (tab.kind === 'draftChannel' && Object.entries(channelDrafts).some(([key, cell]) => { const [rowKey, connectionId] = key.split('|'); const original = channelOriginal(rowKey, connectionId); return connectionId === tab.columnId && original != null && (cell.list !== original.list || cell.sale !== original.sale) })) || (tab.kind === 'stock' ? stockDrafts.count > 0 : tab.kind === 'price' ? [...priceDrafts.entries].some(([key, entry]) => key.endsWith(`|${tab.columnId}`) && (tab.field === 'both' ? !samePriceDraft(entry.value, entry.original) : entry.value[tab.field as 'sale' | 'list'] !== entry.original[tab.field as 'sale' | 'list'])) : false)
  // The one list of what can be edited, grouped by marketplace (the panel first); a value holding a draft carries a dot.
  const channelCodeOf = (columnId?: string) => connections.find(connection => connection.id === columnId)?.platformCode
  const valueText = (tab: ValueTab) => tab.kind === 'price' && !draft ? tab.label : tab.label
  const valueOptions: PanelSelectOption[] = (() => {
    const dot = (tab: ValueTab) => tabHasDraft(tab) ? <i className="rr-mx-dot" aria-label="Kaydedilmemiş değişiklik var" /> : null
    if (draft) {
      const rows: PanelSelectOption[] = []
      for (const tab of valueTabs) {
        if (tab.kind === 'draft') { rows.push({ value: tab.id, text: tab.label, label: <span className="rr-mx-opt">{tab.label}{dot(tab)}</span> }); continue }
        const channel = draftChannels.find(candidate => candidate.connectionId === tab.columnId)
        if (!channel) continue
        // A marketplace with no offer to edit (a new product, or no variant listed there) stays in the list, switched off, saying why.
        const reason = draft.isNewProduct ? 'Önce ürünü kaydedin' : !draft.rows.some(row => channelOriginal(row.key, channel.connectionId)) ? 'Bu pazaryerinde teklif yok' : ''
        if (!rows.some(option => option.value === `__group:${channel.connectionId}`)) rows.push({ value: `__group:${channel.connectionId}`, text: channel.name, label: <span className="rr-mx-group"><PlatformSquareMark code={channel.platformCode} name={channel.name} size="sm" />{channel.name}</span> })
        const short = tab.field === 'list' ? 'Liste Fiyatı' : channel.takesListPrice ? 'Satış Fiyatı' : 'Fiyatı'
        rows.push({ value: tab.id, text: `${channel.name} ${short}`, disabled: reason !== '', label: <span className="rr-mx-opt rr-mx-sub" title={reason || undefined}>{short}{reason ? <small className="rr-mx-why"> · {reason}</small> : null}{dot(tab)}</span> })
      }
      return rows
    }
    const out: PanelSelectOption[] = []
    for (const tab of valueTabs) {
      if (tab.kind === 'stock') { out.push({ value: tab.id, text: tab.label, label: <span className="rr-mx-opt">{tab.label}{dot(tab)}</span> }); continue }
      const column = priceColumns.find(candidate => candidate.id === tab.columnId)
      const name = column?.id === PANEL_PRICE_CHOICE ? 'Panel' : column?.label ?? ''
      if (!out.some(option => option.value === `__group:${tab.columnId}`)) out.push({ value: `__group:${tab.columnId}`, text: name, label: <span className="rr-mx-group">{column && column.id !== PANEL_PRICE_CHOICE && <PlatformSquareMark code={channelCodeOf(column.id)} name={name} size="sm" />}{name}</span> })
      const short = tab.field === 'list' ? 'Liste Fiyatı' : tab.field === 'both' ? 'Satış ve Liste Fiyatı' : column?.takesListPrice ? 'Satış Fiyatı' : 'Fiyatı'
      out.push({ value: tab.id, text: `${name} ${short}`, label: <span className="rr-mx-opt rr-mx-sub">{short}{dot(tab)}</span> })
    }
    return out
  })()
  // The window is as wide as its sizes need (all on one line), never wider than the screen less 32 px.
  const barcodeChars = Math.max(0, ...variants.map(item => (item.variant.barcode ?? '').length))
  const windowWidth = `min(calc(100vw - 32px), ${Math.max(720, colorRowsLayout(matrixColors, matrix.sizes, barcodeChars).windowPx)}px)`
  const itemLabel = (item: typeof variants[number]) => labelById.get(item.variant.id) ?? variantItemLabel(item)
  // One cell's box: the loaded value, or the draft typed over it (purple frame, the saved value in its tooltip).
  function renderCell(item: typeof variants[number], position: { row: number; col: number }) {
    if (!activeTab) return null
    const variant = item.variant
    const where = { 'data-mr': position.row, 'data-mc': position.col }
    const identity = `${variant.sku}${variant.barcode ? ` · ${variant.barcode}` : ''}`
    if (activeTab.kind === 'draftChannel') {
      const channel = activeDraftChannel
      if (!channel) return null
      const original = channelOriginal(variant.id, channel.connectionId)
      const field = activeTab.field as 'sale' | 'list'
      if (!original) return <span className="rr-mx-follow" title={draft?.isNewProduct ? `Önce ürünü kaydedin: pazaryeri fiyatı kayıttan sonra yazılır. · ${identity}` : `${channel.name}: bu varyantın bu pazaryerinde teklifi yok. · ${identity}`}>—</span>
      if (!channel.custom || followsInMixed(variant.id, channel)) {
        const panel = draftValues[variant.id]
        if (channel.custom) return <span className="rr-mx-follow" title={`${channel.name}: bu varyantın Özel Fiyatı kapalı, panel fiyatıyla satılır. · ${identity}`}>{formatPriceField(field === 'list' ? panel.listPrice : panel.salePrice) || '—'}</span>
        return <span className="rr-mx-follow" title={`${channel.name} panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat’ı açın. · ${identity}`}>{formatPriceField(field === 'list' ? panel.listPrice : panel.salePrice) || '—'}</span>
      }
      const key = `${variant.id}|${channel.connectionId}`
      const current = channelDrafts[key] ?? original
      const drafted = channelDrafts[key] !== undefined && (channelDrafts[key].list !== original.list || channelDrafts[key].sale !== original.sale)
      return <span className={`rr-mx-box${drafted ? ' rr-draft' : ''}`}><QuickPriceInput {...where} className="rr-in rr-num rr-mx-in" title={drafted ? `Kaydedilmedi · kayıtlı fiyat: ${original[field] || '—'} · ${identity}` : identity} aria-label={`${itemLabel(item)} ${channel.name} ${field === 'list' ? 'liste' : 'satış'} fiyatı`} value={current[field]} onValue={value => { setNotice(''); setChannelDrafts(cells => ({ ...cells, [key]: { ...current, [field]: value } })) }} /></span>
    }
    if (activeTab.kind === 'draft') {
      const values = draftValues[variant.id]
      const field = activeTab.field as keyof QuickEditDraftValues
      const name = itemLabel(item)
      const aria = `${name} ${field === 'stock' ? 'stok' : field === 'costPrice' ? 'maliyet' : field === 'listPrice' ? 'liste fiyatı' : 'satış fiyatı'}`
      return <span className="rr-mx-box">{field === 'stock'
        ? <input {...where} className="rr-in rr-num rr-mx-in" title={identity} aria-label={aria} type="text" inputMode="numeric" autoComplete="off" value={values[field]} onChange={event => setDraftValue(variant.id, field, event.target.value)} />
        : <QuickPriceInput {...where} className="rr-in rr-num rr-mx-in" title={identity} aria-label={aria} value={values[field]} onValue={value => setDraftValue(variant.id, field, value)} />}</span>
    }
    if (activeTab.kind === 'stock') {
      const shown = quickStockCellValue(variant.onHand, savedStocks.current.get(variant.id) ?? null).value
      const drafted = stockDrafts.get(variant.id)?.value
      const error = cellError(`s:${variant.id}`)
      return <span className={`rr-mx-box${drafted !== undefined ? ' rr-draft' : ''}`}><input {...where} className="rr-in rr-num rr-mx-in" aria-label={`${variant.sku} stok`} aria-invalid={error ? true : undefined} title={error || (drafted !== undefined ? `Kaydedilmedi · kayıtlı stok: ${shown} · ${identity}` : identity)} value={drafted ?? String(shown)} type="text" inputMode="numeric" autoComplete="off"
        onChange={event => { setNotice(''); clearRowError(`s:${variant.id}`); stockDrafts.set(variant.id, event.target.value, String(shown)) }}
        onKeyDown={event => { if (event.key === 'Escape' && drafted !== undefined) { event.preventDefault(); stockDrafts.revert(variant.id); clearRowError(`s:${variant.id}`) } }} /></span>
    }
    const column = activeColumn
    if (!column) return null
    // "Satış ve Liste Fiyatı": both prices in the cell, sale above and list below (the band names them once); the arrow
    // keys move between the sale boxes, Tab reaches the list box under each.
    const fields: Array<'sale' | 'list'> = activeTab.field === 'both' ? ['sale', 'list'] : [activeTab.field as 'sale' | 'list']
    const pair = fields.length > 1
    const isPanel = column.id === PANEL_PRICE_CHOICE
    const followCell = (title: string, value: (field: 'sale' | 'list') => number | null | undefined) => pair
      ? <span className="rr-mx-pair" title={title}>{fields.map(field => <span key={field} className="rr-mx-follow">{value(field) != null ? formatPriceField(value(field)!) : '—'}</span>)}</span>
      : <span className="rr-mx-follow" title={title}>{value(fields[0]) != null ? formatPriceField(value(fields[0])!) : '—'}</span>
    if (!isPanel && !customChannels[column.id]) {
      // A marketplace at the panel price shows it read-only; a variant with no offer there shows a dash.
      const listed = channelOffer(variant, column.id) != null
      const panel = panelPrices(variant, item.product)
      return followCell(listed ? `${column.label} ana fiyatla satılır: panel fiyatı kaydedilince bu fiyat da güncellenir. · ${identity}` : `${column.label}: bu varyantın bu pazaryerinde fiyatı yok. · ${identity}`, field => listed ? (field === 'list' ? panel.listPrice : panel.salePrice) : null)
    }
    if (!isPanel && channelMixed(column.id) && channelOffer(variant, column.id) && offerFollowsPanel(channelOffer(variant, column.id))) {
      const panel = panelPrices(variant, item.product)
      return followCell(`${column.label}: bu varyantın Özel Fiyatı kapalı, panel fiyatıyla satılır. · ${identity}`, field => field === 'list' ? panel.listPrice : panel.salePrice)
    }
    const original = freshPriceTexts(item, column.id)
    const key = priceKey(variant.id, column.id)
    const draftEntry = priceDrafts.get(key)
    const draftPair = draftEntry ? rebasedPriceDraft(draftEntry.value, draftEntry.original, original).value : undefined
    const current = draftPair ?? original
    const target = isPanel ? panelPriceTarget(variant) : quickPriceTarget(variant, column.id, connections.length)
    const blocked = target.kind === 'blocked' ? target.reason : ''
    const error = cellError(`p:${key}`)
    const fallback = isPanel && panelPriceIsFallback(variant, item.product)
    const draftedField = (field: 'sale' | 'list') => draftPair !== undefined && draftPair[field] !== original[field]
    const drafted = fields.some(draftedField)
    const input = (field: 'sale' | 'list', first: boolean) => <QuickPriceInput key={field} {...(first ? where : {})} className="rr-in rr-num rr-mx-in" aria-invalid={error ? true : undefined} disabled={!!blocked} placeholder={field === 'list' ? 'Liste' : 'Satış'} aria-label={`${variant.sku} ${column.label} ${field === 'list' ? 'liste' : 'satış'} fiyatı`} value={current[field]}
      title={error || blocked || (draftedField(field) ? `Kaydedilmedi · kayıtlı ${pair ? (field === 'list' ? 'liste ' : 'satış ') : ''}fiyat: ${original[field] || '—'} · ${identity}` : fallback ? 'Kayıtlı panel fiyatı yok; ürün düzenleyicideki gibi ilk aktif kanal fiyatı gösteriliyor. Değiştirirseniz panel fiyatı olarak kaydedilir.' : identity)}
      onValue={value => { setNotice(''); clearRowError(`p:${key}`); setPriceDraft(key, { ...current, [field]: value }, original) }}
      onKeyDown={event => { if (event.key === 'Escape' && draftPair !== undefined) { event.preventDefault(); priceDrafts.revert(key); clearRowError(`p:${key}`) } }} />
    return <span className={`rr-mx-box${pair ? ' rr-mx-pair' : ''}${drafted ? ' rr-draft' : ''}`}>{fields.map((field, index) => input(field, index === 0))}</span>
  }
  return <RrModal crumb={!draft && mode === 'stock' ? 'Hızlı Stok Güncelleme' : 'Toplu Düzenleme'} title={contextTitle} desc={contextModelCode ? `Model Kodu: ${contextModelCode}` : undefined} size="xl" modalClass={`rr-qe-modal${mode === 'stock' ? ' rr-qe-stock' : ''}`} locked={saving} modalStyle={typeof window !== 'undefined' && window.matchMedia?.('(max-width: 760px)').matches ? undefined : { width: windowWidth, maxWidth: 'calc(100vw - 32px)' }} onClose={onClose} onBeforeClose={() => { if (unsaved) { setConfirmClose(true); return false } return true }} foot={draft
    ? confirmClose && unsaved
      // Vazgeç, Esc or the window's X with unapplied work asks first (O5); leaving drops every draft of this window, the
      // Özel Fiyat switches included, and the editor stays as it was.
      ? <><span className="rr-note rv-draftbar-text" role="status"><b>Uygulanmamış değişiklikler var.</b> Kapatırsanız bu penceredeki değişiklikler silinir.</span><button type="button" className="rr-btn" onClick={() => setConfirmClose(false)}>Düzenlemeye Dön</button><button type="button" className="rr-btn rr-danger" onClick={onClose}>Değişiklikleri Sil ve Kapat</button></>
      : <><span className="rr-note">{activeSelection.length ? <><b>{activeSelection.length} seçili</b> varyanta</> : <>Seçim yok: <b>{targetIds.length} varyantın</b> tümüne</>}</span><button type="button" className="rr-btn" onClick={requestClose} disabled={saving}>Vazgeç</button><button type="submit" form="product-quick-edit-form" className="rr-btn rr-primary" disabled={saving || !targetIds.length}>{saving ? 'Uygulanıyor…' : 'Varyantlara Uygula'}</button></>
    : <DraftSaveBar variant="foot" lead={activeSelection.length ? `${activeSelection.length} Seçili` : undefined} count={draftCount} busy={saving} invalid={firstDraftError} summary={saveSummary} notice="Otomatik dış yazması açık pazaryerlerine gönderilir." leaving={confirmClose} onSave={() => void saveDrafts()} onDiscard={() => { stockDrafts.revertAll(); priceDrafts.revertAll(); followDrafts.revertAll(); setRowErrors({}); setNotice('') }} onStay={() => setConfirmClose(false)} onLeave={onClose} onClose={onClose} />}>
    {draft && <UnsavedChangesGuard when={unsaved} message="Toplu Düzenleme penceresinde uygulanmamış değişiklikler var. Sayfadan çıkarsanız bu değişiklikler kaybolur." />}
    <form id="product-quick-edit-form" style={{ display: 'contents' }} onSubmit={apply}>
      <section className="rr-step"><header><span className="rr-stepn">1</span><div className="rr-h3">Varyantları Seç</div><small className="rr-lead"><span className="rr-lead-long">Düzenlenecek değeri listeden seçin. Renk kutusu o rengi, beden başlığı o bedeni, beden etiketi tek varyantı seçer.</span><span className="rr-lead-short">Etikete dokunarak seçin; kutuya değeri yazın.</span></small></header>
        <QuickEditColorRows rows={matrix.rows} sizes={matrix.sizes} cells={matrix.cells} idOf={item => item.variant.id} labelOf={itemLabel} barcodeOf={item => item.variant.barcode} selected={selectedSet} onSelect={selectIds} renderCell={renderCell} caption={`${contextTitle}: renk ve beden varyantları`} band={valueBand} bandKey={activeTab?.id} head={<div className="rr-mx-tabs"><div className="rr-mx-pickfld"><PanelSelect ariaLabel="Düzenlenen Değer" value={activeTab?.id ?? ''} onChange={changeValue} width={240} options={valueOptions} triggerLabel={<span className="rr-mx-trig"><span className="rr-mx-trigk">Değer:</span>{activeTab ? valueText(activeTab) : ''}{valueTabs.some(tabHasDraft) && <i className="rr-mx-dot" aria-label="Kaydedilmemiş değişiklik var" />}</span>} /></div>
          {activeDraftChannel && <div className="rr-mx-switchrow"><label className={`rr-qt-custom${activeDraftChannel.custom ? ' rr-on' : ''}`} title={activeDraftChannel.custom ? `${activeDraftChannel.name}: kendi fiyatıyla satılır; panel fiyatı değişince değişmez.` : `${activeDraftChannel.name}: panel fiyatını izliyor; kendi fiyatını yazmak için açın.`}><input type="checkbox" role="switch" className="rr-qt-switch" checked={activeDraftChannel.custom} onChange={() => activeDraftChannel.onToggleCustom()} aria-label={`${activeDraftChannel.name} özel fiyat`} /><span>Özel Fiyat</span></label><small className="rr-note">Tüm varyantlar için{activeDraftChannel.custom ? ' · panel fiyatından farklı yazılan fiyat o varyantta Özel Fiyat olur' : ' · Panel fiyatını izliyor'}</small></div>}
          {activeChannel && <div className="rr-mx-switchrow" title={customChannels[activeChannel.id] ? undefined : 'Panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat’ı açın.'}><QuickEditCustomToggle column={activeChannel} custom={customChannels[activeChannel.id]} mixed={channelMixed(activeChannel.id) ? { own: derivedMixed.get(activeChannel.id) ?? 0, total: variants.filter(item => channelOffer(item.variant, activeChannel.id)).length } : null} onChange={value => setCustomChannel(activeChannel.id, value)} compact /></div>}</div>} />
      </section>
      <section className="rr-step"><header><span className="rr-stepn">2</span><div className="rr-h3">{stepTwoTitle}<TitleHint label={stepTwoTitle}>{draft ? 'Tablodaki hücreleri tek tek değiştirebilir, buradaki değerleri işaretli varyantlara (hiçbiri işaretli değilse tümüne) verebilirsiniz. Uygula yalnız ürün düzenleyicideki varyant tablosunu değiştirir; kalıcı olması için sayfadaki Kaydet’e basın.' : 'Değer işaretli varyantlara uygulanır; hiçbir varyant işaretli değilse tümüne uygulanır.'}</TitleHint></div></header>
        {activeSelection.length ? <div className="rr-chips">{selectionChips(variants.filter(item => activeSelectedSet.has(item.variant.id)).map(item => item.variant)).map(chip => <span key={chip} className="rr-chip">{chip}</span>)}</div> : null}
        
        {/* One value at a time, the one named above the sizes: its field (a stock change takes an action and an amount). */}
        {draft ? <div className="rr-dgrid rr-qe-row" style={{ '--qe-cols': valueKind === 'stock' ? 2 : 1 } as CSSProperties}>{valueKind === 'stock' ? stockFields : valueFields}</div>
          : <div className="rr-qe-applyrow">{valueKind === 'stock' ? stockFields : valueFields}<span className="rr-note rr-qe-scope" title={activeSelection.length ? `${activeSelection.length} seçili varyanta` : `Seçim yok: ${targetIds.length} varyantın tümüne`}>{activeSelection.length ? <><b>{activeSelection.length} seçili</b> varyanta</> : <>Seçim yok: <b>{targetIds.length} varyantın</b> tümüne</>}</span><button type="submit" className="rr-btn rr-qe-apply" disabled={saving || !targetIds.length || !canApply} title="Değeri tablodaki hücrelere taslak olarak yazar; kaydetmez.">Uygula</button></div>}
        {adjustNotes.map(text => <div key={text} className="rv-draftbar-warn" role="alert">{text}</div>)}
      </section>
      {/* The slot is always there (a result line appearing or going away must not move the boxes or resize the window). */}
      <div className="rr-qe-notice">{notice && <div className={`rr-callout${notice.startsWith('Başarısız:') ? ' rr-danger' : ''}`} role={notice.startsWith('Başarısız:') ? 'alert' : 'status'} title={notice}><RrIcon name={notice.startsWith('Başarısız:') ? 'alert' : 'info'} /><span>{notice}</span></div>}</div>
    </form>
  </RrModal>
}
// "Özel Fiyat" for one marketplace, a switch: on, its own prices are edited in its cells; unticked, it sells at the panel
// price. Shown beside the column title on one line, and above the table on a phone, where the table becomes cards.
// A mixed marketplace (only some variants keep their own price) shows the switch half-way, "Özel Fiyat · 2/5 Varyant";
// turning it on gives every variant its own price (their prices unchanged), turning it on and off again lets all follow.
function QuickEditCustomToggle({ column, custom, mixed = null, onChange, compact = false, className }: { column: QuickPriceColumn; custom: boolean; mixed?: { own: number; total: number } | null; onChange: (custom: boolean) => void; compact?: boolean; className?: string }) {
  const on = custom && !mixed
  return <label className={`rr-qt-custom${on ? ' rr-on' : ''}${mixed ? ' rr-mixed' : ''}${className ? ` ${className}` : ''}`} title={mixed ? `${column.label}: ${mixed.own} varyantta Özel Fiyat açık, diğerleri panel fiyatıyla satılır. Açarsanız tüm varyantlar kendi fiyatıyla satılır.` : custom ? `${column.label}: kendi fiyatıyla satılır; panel fiyatı değişince değişmez.` : `${column.label}: ana fiyatla satılır; panel fiyatı kaydedilince bu pazaryerinin fiyatı da aynı değere güncellenir.`}><input type="checkbox" role="switch" className="rr-qt-switch" checked={on} ref={element => { if (element) element.indeterminate = Boolean(mixed) }} onChange={event => onChange(event.currentTarget.checked)} aria-label={`${column.label} özel fiyat`} />{!compact && <b>{column.label}</b>}<span>Özel Fiyat{mixed ? ` · ${mixed.own}/${mixed.total} Varyant` : ''}</span></label>
}
// On a phone a whole price is shown without its ",00" so it fits a narrow cell (display only; the value is unchanged).
const shortOnPhone = (text: string) => typeof window !== 'undefined' && window.matchMedia?.('(max-width: 760px)').matches ? text.replace(/,00$/, '') : text
// A price field: the number as typed while focused, Turkish money digits ("1.249,90") otherwise.
function QuickPriceInput({ value, onValue, ...props }: Omit<InputHTMLAttributes<HTMLInputElement>, 'value' | 'onChange' | 'type'> & { value: string; onValue: (value: string) => void } & Record<string, unknown>) {
  const [focused, setFocused] = useState(false)
  return <input {...props} type="text" inputMode="decimal" autoComplete="off" value={focused ? value : shortOnPhone(formatPriceField(value))} onFocus={event => { setFocused(true); props.onFocus?.(event) }} onBlur={event => { setFocused(false); props.onBlur?.(event) }} onChange={event => onValue(event.target.value)} />
}
