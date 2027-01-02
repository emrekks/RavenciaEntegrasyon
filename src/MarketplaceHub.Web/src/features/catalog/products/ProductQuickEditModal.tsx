import { Suspense, useEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { lazyPage } from '../../../shared/lazy-page'
import { variantOptionParts } from '../variant-option-label'
import { colourFirstOptions } from '../variant-option-matching'
import { hubApi } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { useRootMark } from '../../../shared/root-mark'
import { UnsavedChangesGuard } from '../../../shared/components'
import { RrModal } from '../../../shared/ui/rr-components'
import { type NotificationContext } from '../../../shared/notifications'
import type { PriceChange, StockChange, VariantInfo } from './quick-edit-report'
import { bulkEditSummary, parseStockInput, stockDeltaSuffix, stockTarget } from '../variant-stock-set'
import { parseTrEntry, parseTrMeasure, trEntryHelp } from '../../../shared/tr-number'
import { bulkEditValues, channelOffer, channelTakesListPrice, inlinePrices, PANEL_PRICE_CHOICE, panelPriceIsFallback, panelPrices, panelPriceTarget, formatPriceField, initialCustomChannels, priceFieldText, panelFollowChoiceVariantIds, channelFollowMix, offerFollowsPanel, quickEditOfferPrices, quickInlinePrices, quickPriceColumns, quickPriceTarget, rebasedPriceDraft, unreadablePriceMessage, type QuickPriceColumn } from '../quick-price-edit'
import { onPhoneScreen } from '../../../shared/focus'
import { formatMoney } from '../../../shared/format-money'
import { useIsReadOnlyRole } from '../../elevated-role'
import { emptyOwnPriceCell, offerPriceTexts, openedOwnPriceCell, ownPriceAmountMissing, ownPriceAmountsDue, ownPriceDue, ownPriceSwitchResults, flippedSwitch, switchedChannelCells, waitingPriceCells } from '../own-price-amount'
import { quickEditJumpLines } from './quick-edit-jumps'
import { quickEditVariantItems, quickStockCellValue, type SavedStock } from './quick-edit-products'
import { quickEditDraftValues, type QuickEditDraftChange, type QuickEditDraftRow, type QuickEditDraftValues } from './quick-edit-draft'
import { PanelSelect, type PanelSelectOption } from '../../../shared/PanelSelect'
import { appliedListText, mirroredListHint, raisedListPrice, type PriceOperation } from './quick-price-operations'
import { draftedPrices, listPassHint, MirrorListCheck, PriceStepFields, QuickPriceCell, QuickPriceInput, QuickStockInput, shownPriceTexts, valueKindOf, valueLabels, type PriceSide } from './quick-edit-price-parts'
import { PlatformSquareMark } from '../../../shared/platform-square-mark'
import { savePriceCellsFor, type PriceCellDraft } from './quick-edit-price-save'
import { useSubmitLock } from '../../../shared/hooks/useSubmitLock'
import { QuickEditResult, quickEditTone } from './QuickEditResult'
import { costText, noCostSaved, QuickCostCell, quickEditValueTabs, readCost, type ValueTab } from './quick-edit-cost'
import { useStockDrafts } from './quick-edit-stock-drafts'
import { loadApplied, loadDraftApply, loadSaveReport } from './quick-edit-loaders'
import { useMatrixSelection } from './quick-edit-selection'
import { QuickEditHead } from './QuickEditHead'
import { QuickEditBar } from './QuickEditBar'
import { QuickEditCards, buildMatrix, cardLayout, drawnWholeUpTo, matrixCellKey, type MatrixLine } from './QuickEditCards'
import './quick-edit-matrix.css'
import { DraftLeaveDialog, DraftSaveBar, autoSendNote, draftKindNoun, draftKindOf, useDraftEdits, useUnsavedChangesGuard } from '../../../shared/draft-edits'
import { MarketplaceConnection, Product, Variant, compareLabelsAlphabetically, compareOptionValues, formatCatalogOptionLabel, isVariantOptionName, preferredColorOption, sortByVariant, variantColorKey, variantOptionEntries } from '../shared'
import { messageOf } from '../../../shared/message-of'

// The options that tell one variant from another (colour, size, number). Imported variants carry every product
// attribute in their signature ("Renk: Yeşil | Beden: XL | Boy: Regular | Cinsiyet: …"); only these name the variant.
export function variantAxisParts(signature: string | null | undefined) {
  const parts = colourFirstOptions(variantOptionParts(signature))
  const axes = parts.filter(part => isVariantOptionName(part.name))
  return axes.length ? axes : parts.slice(0, 2)
}

// "Bordo, 6 varyant", or "3 renk, 14 varyant" when the selection spans several first options (the colours).
// Why there is no apply row yet (it opens from two selected variants on); a model with one variant never has it.
const applyHint = (selected: number, total: number) => total < 2 || selected > 1 ? undefined : `Toplu uygulamak için ${selected ? 'bir varyant daha' : 'en az iki varyant'} seçin.`
function selectionSummary(variants: Array<Pick<Variant, 'optionSignature' | 'sku'>>) {
  const heads = new Set(variants.map(variant => { const values = variantAxisParts(variant.optionSignature).map(part => part.value); return values.length > 1 ? values[0] : values.join(', ') || variant.sku }))
  const multi = variants.some(variant => variantAxisParts(variant.optionSignature).length > 1)
  return `${heads.size === 1 ? [...heads][0] : `${heads.size} ${multi ? 'renk' : 'seçenek'}`}, ${variants.length} varyant`
}
// The variant's colour (its first option), size (the second, or the only one), barcode and SKU, for the bell entry of a save.
// What is only needed after an action is loaded then: the text after Uygula, the bell entry of a save. The apply row is part of
// the window's own code: the editor's window shows it at once, and its failed download took the editor and its unsaved work down.
const ImageLightboxModal = lazyPage(() => import('../shared').then(module => ({ default: module.ImageLightboxModal })))
const AdjustNotes = lazyPage(() => import('./AdjustNotes').then(module => ({ default: module.AdjustNotes })))
function variantInfoOf(variant: Pick<Variant, 'optionSignature' | 'barcode' | 'sku'> | undefined): VariantInfo {
  const values = variantAxisParts(variant?.optionSignature).map(part => part.value)
  return { color: values.length > 1 ? values[0] : '', size: values.length > 1 ? values[1] : values[0] ?? '', barcode: variant?.barcode ?? null, sku: variant?.sku ?? '' }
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
  channelPrice?: (rowKey: string, connectionId: string) => { list: string; sale: string; follows?: boolean; own?: { list: string; sale: string } | null; values?: { list: number | null; sale: number | null } } | null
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
type QuickEditItem = { product: Product; variant: Variant }
const variantItemLabel = (item: QuickEditItem) => { const parts = variantAxisParts(item.variant.optionSignature); return parts.length ? parts.map(part => part.value).join(' ') : item.variant.sku }
const optionValue = (signature: string, labels: string[], fallback: string) => {
  const labelPattern = labels.join('|')
  return signature.match(new RegExp(`(?:${labelPattern})\\s*[:=]\\s*([^|_]+)`, 'i'))?.[1]?.trim() || fallback
}
// The window's variants, sorted, grouped by colour into the Renk × Beden matrix, with each one's label: everything that
// depends on the products alone.
function quickEditLayout(products: Product[]) {
  // Each variant once, beside its own card: a product read by id lists its whole family's variants.
  const variants = quickEditVariantItems(products)
  const sortedVariants = sortByVariant(variants, item => item.variant)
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
  const selectable = sortedVariants.map(item => ({ id: item.variant.id, color: colorOf(item), size: sizeOf(item) }))
  const barcodeChars = Math.max(0, ...variants.map(item => (item.variant.barcode ?? '').length))
  return { variants, sortedVariants, itemById, matrix, labelById, selectable, barcodeChars }
}
// Kaydet reads the cost writer before it writes anything: a new version released while the window was open can take the file away, and
// the stock used to be written without the cost and the prices (39-3).
const loadCostWriter = () => import('./quick-edit-cost-write').catch(() => null)
const costWriterGone = 'Başarısız: Hiçbir şey kaydedilmedi. Sayfayı yenileyip yeniden yazın.'
// For work that ends after a wait: false once the window is gone, or while it asks whether to close.
function useWantedRef(now: boolean) {
  const wanted = useRef(now)
  useEffect(() => { wanted.current = now; return () => { wanted.current = false } }, [now])
  return wanted
}
// What the window's actions download, asked for when it opens. The editor's window only hands values to the editor, so it asks
// for that code alone: the others' failed download (their files are gone after a new release) reloads the page, which is right
// where nothing unsaved waits behind the window, and not on the editor.
function preloadActionCode(inEditor: boolean) {
  for (const load of inEditor ? [loadDraftApply] : [() => import('./quick-price-adjust'), loadApplied, () => import('./quick-edit-report').catch(() => null), loadCostWriter]) void load()
}
// The editor window's Varyantlara Uygula: the cells and the values below are checked, then handed to the editor with the
// switches flipped here. Returns why nothing was applied, or null. Code that arrives when the window is closed, or is asking
// whether to close, applies nothing.
async function handToEditor(wanted: { readonly current: boolean }, draft: QuickEditDraft, values: Record<string, QuickEditDraftValues>, targets: string[], typed: { list: string; sale: string; cost: string; stock: string } | undefined, stockAction: 'SET' | 'ADD' | 'SUBTRACT', customDrafts: Record<string, boolean>, channelChanges: QuickEditChannelChange[]) {
  const applier = await loadDraftApply()
  if (!wanted.current) return null
  if (!applier) return 'Hiçbir şey uygulanmadı. Yeniden deneyin; olmazsa pencereyi kapatıp ürünü kaydedin ve sayfayı yenileyin.'
  const bulk = { listPrice: typed?.list ?? '', salePrice: typed?.sale ?? '', costPrice: typed?.cost ?? '', stockAction, stockAmount: typed?.stock ?? '' }
  const result = applier.applyQuickEditDraft(draft.rows, values, new Set(targets), bulk, row => variantAxisParts(row.optionSignature).map(part => part.value).join(', ') || row.sku || 'Varyant')
  if (!result.ok) return result.message
  // The switches flipped here reach the editor now, with the cells; the editor's Kaydet stores them.
  for (const channel of draft.channels ?? []) if (channel.connectionId in customDrafts && customDrafts[channel.connectionId] !== channel.custom) channel.onToggleCustom()
  draft.onApply(result.changes)
  if (channelChanges.length) draft.onApplyChannelPrices?.(channelChanges)
  return null
}

export function ProductQuickEditModal({ products: savedProducts = [], connections = [], mode = 'stock', onChanged = noChange, onClose, onResult, draft }: { products?: Product[]; connections?: MarketplaceConnection[]; mode?: QuickEditMode; onChanged?: () => Promise<unknown>; onClose: () => void; onResult?: (title: string, message: string, kind: 'success' | 'error' | 'info', context?: NotificationContext) => void; draft?: QuickEditDraft }) {
  // READONLY is not given the unit cost by the server (CostVisibility): the editor rows' Maliyet value is not offered.
  const costHidden = useIsReadOnlyRole()
  // Opened from the editor, the rows are read once: what is typed here stays here until it is applied.
  const [draftProducts] = useState(() => draft ? [draftProduct(draft)] : null)
  const products = draftProducts ?? savedProducts
  const [draftValues, setDraftValues] = useState<Record<string, QuickEditDraftValues>>(() => Object.fromEntries((draft?.rows ?? []).map(row => [row.key, quickEditDraftValues(row)])))
  // The editor's marketplace prices typed here (per variant and marketplace) stay here until Varyantlara Uygula hands them over.
  type ChannelCell = { list: string; sale: string; follows?: boolean; own?: { list: string; sale: string } | null; values?: { list: number | null; sale: number | null } }
  const [channelDrafts, setChannelDrafts] = useState<Record<string, ChannelCell>>({})
  // The editor's Özel Fiyat switches as flipped in this window (O5): a draft like every cell, handed to the editor only with
  // Varyantlara Uygula; Vazgeç (or closing) leaves the editor's switches as they were.
  const [customDrafts, setCustomDrafts] = useState<Record<string, boolean>>({})
  const toggleDraftCustom = (channel: QuickEditDraftChannel) => { setNotice(''); setCustomDrafts(current => flippedSwitch(current, channel)); setChannelDrafts(current => switchedChannelCells(current, channel, customDrafts, draft?.rows ?? [], channelStored)) }
  const draftChannels: QuickEditDraftChannel[] = (draft?.channels ?? []).map(channel => ({ ...channel, custom: customDrafts[channel.connectionId] ?? channel.custom, onToggleCustom: () => toggleDraftCustom(channel) }))
  const channelStored = (rowKey: string, connectionId: string): ChannelCell | null => draft && !draft.isNewProduct ? draft.channelPrice?.(rowKey, connectionId) ?? null : null
  // As the cell opens: empty where the switch is newly on and the variant followed the panel until now, its amount is still to be typed.
  const channelOriginal = (rowKey: string, connectionId: string): ChannelCell | null =>
    openedOwnPriceCell(channelStored(rowKey, connectionId), draftChannels.some(channel => channel.connectionId === connectionId && channel.custom && !followsInMixed(rowKey, channel)))
  // A marketplace of the editor where only some variants keep their own price (O1): its switch is on, but a variant that
  // follows the panel shows the panel price read-only and gets no price from this window, as the editor's Kaydet keeps it.
  const draftChannelMixed = (connectionId: string) => { const originals = (draft?.rows ?? []).map(row => channelStored(row.key, connectionId)).filter(cell => cell != null); return originals.some(cell => cell.follows === true) && originals.some(cell => cell.follows !== true) }
  const followsInMixed = (rowKey: string, channel: QuickEditDraftChannel) => channel.custom && !(channel.connectionId in customDrafts) && draftChannelMixed(channel.connectionId) && channelStored(rowKey, channel.connectionId)?.follows === true
  const setDraftValue = (key: string, field: keyof QuickEditDraftValues, value: string) => { setNotice(''); setDraftValues(current => ({ ...current, [key]: { ...current[key], [field]: value } })) }
  // Typing in the table makes drafts only (owner, 18 Nov 2026): nothing is saved, and nothing goes to a marketplace, until
  // the person presses Kaydet in the bar and confirms. Tümüne Uygula fills drafts too.
  const priceDrafts = useDraftEdits<PriceDraft>(samePriceDraft); const costDrafts = useDraftEdits<string>()
  // A switch's draft; its original is 'mixed' on a marketplace where only some variants keep their own price (O1).
  const followDrafts = useDraftEdits<boolean | 'mixed'>()
  const [rowErrors, setRowErrors] = useState<Record<string, string>>({})
  // What an action needs is fetched as soon as the window is on screen (a small separate file each), so the first press does not wait for it.
  const inEditor = Boolean(draft); useEffect(() => preloadActionCode(inEditor), [inEditor])
  useRootMark('data-rv-sheet-full', ''); const [confirmClose, setConfirmClose] = useState(false); const [previewOpen, setPreviewOpen] = useState(false); const [applied, setApplied] = useState('')
  useEffect(() => { if (!applied) return; const timer = window.setTimeout(() => setApplied(''), 3200); return () => window.clearTimeout(timer) }, [applied])
  // Read once per product list, not on every tick or keystroke: parsing each variant's option signature to sort, group and
  // label the matrix was over half of the window's work per click (8 colours × 3 sizes: 16-20 ms down to 6-9 ms in tests).
  const { variants, sortedVariants, itemById, matrix, labelById, selectable, barcodeChars } = useMemo(() => quickEditLayout(products), [products])
  // The stock a cell shows: the one read last, or the one this window just saved. A stock draft is counted from it (useStockDrafts).
  const savedStocks = useRef(new Map<string, SavedStock>())
  const shownStock = (id: string) => quickStockCellValue(itemById.get(id)?.variant.onHand ?? 0, savedStocks.current.get(id) ?? null).value
  const stockDrafts = useStockDrafts(shownStock)
  const draftCount = stockDrafts.count + priceDrafts.count + followDrafts.count + costDrafts.count
  // The editor's window holds unapplied work: a cell or a marketplace price typed, a value typed below, a switch flipped.
  const [bulk, setBulk] = useState<Record<string, { list: string; sale: string; cost: string; stock: string }>>({})
  const editorWindowDirty = Boolean(draft) && (Object.keys(customDrafts).length > 0
    || Object.values(bulk).some(typed => Object.values(typed).some(text => text.trim() !== ''))
    || (draft?.rows ?? []).some(row => { const start = quickEditDraftValues(row); const now = draftValues[row.key]; return now != null && (now.stock !== start.stock || now.listPrice !== start.listPrice || now.salePrice !== start.salePrice || now.costPrice !== start.costPrice) })
    || Object.entries(channelDrafts).some(([key, cell]) => { const [rowKey, connectionId] = key.split('|'); const original = channelOriginal(rowKey, connectionId); return original != null && (cell.list !== original.list || cell.sale !== original.sale) }))
  const unsaved = draft ? editorWindowDirty : draftCount > 0
  useUnsavedChangesGuard(unsaved)
  useEffect(() => { if (!unsaved) setConfirmClose(false) }, [unsaved])
  const clearRowErrors = (keys: readonly string[]) => setRowErrors(current => { if (!keys.some(key => key in current)) return current; const next = { ...current }; for (const key of keys) delete next[key]; return next })
  const clearRowError = (key: string) => clearRowErrors([key])
  const contextProduct = products[0]; const contextTitle = contextProduct?.title || 'Toplu düzenleme'
  const contextModelCode = contextProduct ? contextProduct.modelCode || contextProduct.variants.find(variant => variant.modelCode)?.modelCode || '—' : null
  // A price cell's loaded texts from the stored prices as read now (after a refresh, the fresh ones).
  const freshPriceTexts = (item: typeof variants[number], columnId: string): PriceDraft => offerPriceTexts(item.variant, columnId, followDrafts.get(columnId)?.value, quickInlinePrices(columnId, item.variant, item.product))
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
  const selection = useMatrixSelection(selectable); const activeSelection = selection.ids
  // The variants whose typed value Uygula has put in since the last Kaydet: one that had that price already has no draft, but it is done with the
  // others and loses its tick with them.
  const appliedIds = useRef(new Set<string>()); const markApplied = (ids: readonly string[]) => { for (const id of ids) appliedIds.current.add(id) }
  const selectedSummary = useMemo(() => selectionSummary(activeSelection.flatMap(id => itemById.get(id)?.variant ?? [])), [activeSelection, itemById])
  const [stockAction, setStockAction] = useState<'SET' | 'ADD' | 'SUBTRACT'>('SET'); const [notice, setNotice] = useState(''); const [saving, setSaving] = useState(false); const saveOnce = useSubmitLock(); const [priceOperation, setPriceOperation] = useState<PriceOperation>('SET'); const [mirrorList, setMirrorList] = useState(true)
  // Where a price change goes: the panel's own price (preset: it sends nothing to a marketplace) or one channel the
  // person picks (its offer updated, or created when the variant has none there). The screen never picks a channel.
  // The per-variant table: stock, the panel price and every channel's price side by side, each saved on its own.
  const priceColumns = quickPriceColumns(connections)
  const channelColumns = priceColumns.filter(column => column.id !== PANEL_PRICE_CHOICE)
  // Which value the matrix edits: Stok, or one price (the panel's Satış / Liste, each marketplace's). The editor's own rows
  // (draft) edit Stok, Maliyet, Liste and Satış. Drafts of the tabs not shown are kept.
  const valueTabs: ValueTab[] = draft
    ? [{ id: 'stock', label: 'Stok', kind: 'draft', field: 'stock' }, ...(costHidden ? [] : [{ id: 'costPrice', label: 'Maliyet', kind: 'draft', field: 'costPrice' } as ValueTab]), { id: 'price', label: 'Fiyat', kind: 'draft', field: 'both' },
      ...draftChannels.flatMap((channel): ValueTab[] => channel.takesListPrice
        ? [{ id: `${channel.connectionId}:both`, label: `${channel.name} Fiyatı`, kind: 'draftChannel', columnId: channel.connectionId, field: 'both' }]
        : [{ id: `${channel.connectionId}:sale`, label: `${channel.name} Fiyatı`, kind: 'draftChannel', columnId: channel.connectionId, field: 'sale' }])]
    : quickEditValueTabs(priceColumns, costHidden)
  const [activeTabId, setActiveTabId] = useState(mode === 'price' ? `${PANEL_PRICE_CHOICE}:both` : '')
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
  const stepValue: 'stock' | 'price' | 'cost' | 'draft' = draft ? 'draft' : activeTab?.kind === 'price' ? 'price' : activeTab?.kind === 'cost' ? 'cost' : 'stock'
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
  // A switch only makes a draft, as a price cell does (owner, 18 Nov 2026): Kaydet writes it to every offer of this
  // window's variants on that marketplace: turned off as a choice alone, turned on with the amount typed in each cell. Turning a channel to "follows the panel price" drops the
  // price drafts of its cells, which turn read-only.
  function setCustomChannel(connectionId: string, custom: boolean) {
    setNotice(''); clearRowError(`f:${connectionId}`)
    followDrafts.set(connectionId, custom, customOverrides[connectionId] ?? ((derivedMixed.get(connectionId) ?? 0) > 0 ? 'mixed' : derivedCustom?.[connectionId] ?? true))
    if (!custom) priceDrafts.remove([...priceDrafts.entries.keys()].filter(key => key.endsWith(`|${connectionId}`))); else waitingPriceCells(variants, connectionId).forEach(([key, own]) => setPriceDraft(key, own, { list: '', sale: '' }))
  }
  // A marketplace that takes no list price shows only Satış Fiyatı; its offer's list price follows the sale price.
  const showListPrice = priceConnectionId === PANEL_PRICE_CHOICE || channelTakesListPrice(connections.find(connection => connection.id === priceConnectionId)?.platformCode)
  // A first offer keeps its create key for this window's life, so a resend after a lost answer cannot make two.
  const offerCreateKeys = useRef(new Map<string, string>())
  const offerCreateKey = (variantId: string) => { const key = offerCreateKeys.current.get(variantId) ?? newIdempotencyKey('channel-offer-create'); offerCreateKeys.current.set(variantId, key); return key }
  // Nothing ticked means every variant (owner, 11 Nov 2026): Renk / Beden left empty narrow nothing, so the window's
  // action goes to all of its variants; ticking rows (by hand or with Renk / Beden) narrows it to them. A colour and a size
  // ticked together that no variant has leave no target at all, never every variant.
  const targetIds = activeSelection.length || selection.nothing ? activeSelection : sortedVariants.map(item => item.variant.id)
  const scope = selection.nothing ? ['Seçilen renklerde bu ', 'beden yok', ''] : activeSelection.length ? ['', `${activeSelection.length} seçili`, ' varyanta'] : ['Seçim yok: ', `${targetIds.length} varyantın`, ' tümüne']
  const scopeText = <>{scope[0]}<b>{scope[1]}</b>{scope[2]}</>
  // The editor's marketplace prices: the cells as typed plus the values typed for each marketplace on the ticked variants, checked as
  // an offer price is (sale above 0, list not below it). Nothing is written here; the changes go to the editor's draft.
  function collectChannelChanges(): { ok: true; changes: QuickEditChannelChange[] } | { ok: false; message: string } {
    const changes: QuickEditChannelChange[] = []
    if (!draft) return { ok: true, changes }
    const targets = new Set(targetIds)
    for (const channel of draftChannels) {
      const typedBulk = bulk[`${channel.connectionId}:${channel.takesListPrice ? 'both' : 'sale'}`]; const typed = { list: typedBulk?.list ?? '', sale: typedBulk?.sale ?? '' }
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
        if ((cell.list.trim() !== '' && cellList === null) || (cell.sale.trim() !== '' && cellSale === null)) return { ok: false, message: `${channel.name}, ${row.sku || 'Varyant'}: ${trEntryHelp}` }
        const prices = quickEditOfferPrices({ listPrice: cellList, salePrice: cellSale }, bulked ? read.list : null, bulked ? read.sale : null)
        // A list price alone is no amount: it never stands for the sale price here.
        if (!prices.ok || prices.saleDefaulted) return { ok: false, message: `${channel.name}, ${row.sku || 'Varyant'}: ${prices.ok ? 'satış fiyatını da yazın.' : prices.message}` }
        const listPrice = channel.takesListPrice ? prices.listPrice : prices.salePrice
        changes.push({ rowKey: row.key, connectionId: channel.connectionId, listPrice, salePrice: prices.salePrice })
      }
    }
    return { ok: true, changes }
  }
  // The editor's window: one press at a time, the lock held while a press still downloads its code (a second one ran the
  // editor's switches twice). The window can still be closed meanwhile; what is applied is what was on screen at the press,
  // so the table and the fields take no input until then (inert).
  const [applying, setApplying] = useState(false); const wanted = useWantedRef(!confirmClose)
  async function apply(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); if (saving) return
    if (draft) {
      // Nothing is saved or sent to a marketplace here; the editor's Kaydet does that.
      const channelResult = collectChannelChanges()
      if (!channelResult.ok) { setNotice(`Başarısız: ${channelResult.message}`); return }
      if (saveOnce.held) return; setApplying(true)
      const refused = await saveOnce.run(() => handToEditor(wanted, draft, draftValues, targetIds, bulk.draft, stockAction, customDrafts, channelResult.changes)).finally(() => setApplying(false))
      if (!wanted.current) return
      if (refused) setNotice(`Başarısız: ${refused}`); else onClose()
      return
    }
    const targetSet = new Set(targetIds); const refuse = (title: string, message: string) => { setNotice(message); onResult?.(title, message, 'error') }
    if (!targetIds.length) return refuse('Varyant Yok', scope.join(''))
    if (stepValue === 'cost') {
      const done = (await import('./quick-edit-cost-write')).applyCostValue({ operation: priceOperation, text: costAmount, variants: sortedVariants.filter(value => targetSet.has(value.variant.id)).map(value => value.variant), draftOf: id => costDrafts.get(id)?.value, summary: selectedSummary })
      if (!done.ok) return refuse(done.title, done.message)
      costDrafts.together(() => { for (const [id, value, original] of done.drafts) costDrafts.set(id, value, original) }); clearRowErrors(done.drafts.map(([id]) => `c:${id}`)); markApplied(done.drafts.map(([id]) => id))
      setNotice(done.notice); setApplied(done.applied); return
    }
    const priceRequested = stepValue === 'price' && ((showListPrice && listPrice.trim() !== '') || salePrice.trim() !== ''); const stockRequested = stepValue === 'stock' && stockAmount.trim() !== ''
    if (!priceRequested && !stockRequested) return refuse('Değer Girilmedi', 'Uygulanacak fiyat veya stok değerini girin.')
    // Read as Turkish ("1.250" is 1250); a stock fraction is refused, not rounded.
    const { adjustedPrices, readPriceAdjustment } = await import('./quick-price-adjust')
    const adjusting = readPriceAdjustment(stepValue === 'price' ? priceOperation : 'SET', salePrice, listApplied, showListPrice)
    if (adjusting && !adjusting.ok) return refuse('Geçersiz Değer', adjusting.message)
    const values = bulkEditValues({ showListPrice, listPrice: stepValue === 'price' && !adjusting ? listApplied : '', salePrice: stepValue === 'price' && !adjusting ? salePrice : '', stockAmount: stepValue === 'stock' ? stockAmount : '' })
    if (!values.ok) return refuse('Geçersiz Değer', values.message)
    const { list, sale, amount } = values
    // Tümüne Uygula only fills the drafts of the table (owner, 18 Nov 2026): the values are checked and shown in their
    // cells, and Kaydet in the bar saves them. Nothing is sent from here.
    if (priceRequested && priceConnectionId !== PANEL_PRICE_CHOICE && !customChannels[priceConnectionId]) { const message = `${priceChannelName ?? 'Bu pazaryeri'} ana fiyatla satılıyor; kendi fiyatını yazmak için başlıktaki Özel Fiyat anahtarını açın ya da Panel Ana Fiyatı’nı seçin.`; setNotice(`Başarısız: ${message}`); return }
    const failures: Array<{ sku: string; message: string }> = []
    const nextStock: Array<[id: string, target: number, shown: number]> = []
    const nextPrice: Array<[string, PriceDraft, PriceDraft]> = []
    const saleDefaulted: Array<{ sku: string; currency: string }> = []; const changedIds = new Set<string>()
    for (const item of sortedVariants.filter(value => targetSet.has(value.variant.id))) {
      const variant = item.variant
      if (priceRequested) {
        try {
          const column = priceColumns.find(candidate => candidate.id === priceConnectionId)
          if (!column) throw new Error('fiyat kanalı bulunamadı')
          const target = priceConnectionId === PANEL_PRICE_CHOICE ? panelPriceTarget(variant) : quickPriceTarget(variant, priceConnectionId, connections.length)
          if (target.kind === 'blocked') throw new Error(target.reason)
          const saved = priceConnectionId === PANEL_PRICE_CHOICE ? panelPrices(variant, item.product) : target.kind === 'update' && !ownPriceDue(variant, priceConnectionId, followDrafts.get(priceConnectionId)?.value) ? target.offer : {}
          // Applied over the cell's draft when it has one (Y3): an earlier Uygula's list price stays when the sale price
          // is applied next, and the list-not-below-sale check reads the drafted list price, not the saved one.
          const draftEntry = priceDrafts.get(priceKey(variant.id, column.id)); const drafted = draftEntry ? livePriceDraft(priceKey(variant.id, column.id), draftEntry).value : undefined
          const current = drafted ? draftedPrices(drafted, saved) : saved
          if (current == null) throw new Error(`taslaktaki fiyat okunamadı; ${unreadablePriceMessage}`)
          const next = adjusting?.ok ? adjustedPrices(current, adjusting.operation, adjusting.by, showListPrice) : { ok: true as const, list: writtenList(current, list, sale), sale }; if (!next.ok) throw new Error(next.message)
          const prices = quickEditOfferPrices(current, next.list, next.sale)
          if (!prices.ok) throw new Error(prices.message)
          if (prices.listPrice !== (current as { listPrice?: number | null }).listPrice || prices.salePrice !== (current as { salePrice?: number | null }).salePrice) changedIds.add(variant.id)

          nextPrice.push([priceKey(variant.id, column.id), { list: priceFieldText(prices.listPrice), sale: priceFieldText(prices.salePrice) }, freshPriceTexts(item, column.id)])
          if (prices.saleDefaulted) saleDefaulted.push({ sku: variant.sku, currency: variant.currency || 'TRY' })
        } catch (error) {
          failures.push({ sku: variant.sku, message: `fiyat: ${messageOf(error, 'uygulanamadı')}` })
        }
      }
      if (stockRequested && amount != null) {
        const shown = shownStock(variant.id)
        // Bu Kadar Ekle / Çıkar works on the cell's draft when it has one (O4): applying +5 twice adds 10. A draft that is
        // not a stock stops it for that variant rather than adding to the saved value.
        const drafted = stockDrafts.get(variant.id)?.value
        const parsedDraft = drafted === undefined ? null : parseStockInput(drafted)
        if (stockAction !== 'SET' && parsedDraft && parsedDraft.kind !== 'value') { failures.push({ sku: variant.sku, message: 'taslaktaki stok okunamadı; önce hücreyi düzeltin.' }); continue }
        const before = parsedDraft?.kind === 'value' ? parsedDraft.value : shown
        const target = stockTarget(stockAction, amount, before)
        if (target < 0) failures.push({ sku: variant.sku, message: 'stok sıfırın altına inemez.' })
        else { if (target !== before) changedIds.add(variant.id); nextStock.push([variant.id, target, shown]) }
      }
    }
    stockDrafts.together(() => { for (const [id, target, shown] of nextStock) if (stockAction === 'SET') stockDrafts.set(id, String(target), shown); else stockDrafts.add(id, stockTarget(stockAction, amount ?? 0, 0), target, shown) })
    priceDrafts.together(() => { for (const [key, value, original] of nextPrice) setPriceDraft(key, value, original) })
    clearRowErrors([...nextStock.map(([id]) => `s:${id}`), ...nextPrice.map(([key]) => `p:${key}`)]); markApplied([...nextStock.map(([id]) => id), ...nextPrice.map(([key]) => key.split('|')[0])])
    const filled = nextStock.length + nextPrice.length; const defaultedNote = saleDefaulted.length && list != null && !adjusting ? ` Satış fiyatı girilmediği için ${saleDefaulted.length} varyantın satış fiyatı liste fiyatına (${formatMoney(list, saleDefaulted[0].currency)}) eşitlendi; kontrol edin.` : ''
    if (failures.length) { setNotice(`Başarısız: ${bulkEditSummary(targetIds.length, failures)}${listPassHint(activeTab?.field, showListPrice, failures)}${filled ? ` ${filled} hücre taslak oldu.` : ''}${defaultedNote}`); return }
    setNotice(`${filled} hücre taslak oldu; hiçbir şey kaydedilmedi. Kaydetmek için alttaki çubuktaki Kaydet’e basın.${defaultedNote}`)
    const { appliedAfter, priceLabelOf } = await loadApplied()
    setApplied(appliedAfter(selectedSummary, changedIds.size, stockRequested && amount != null ? { kind: 'stock', action: stockAction, amount } : { kind: 'price', label: priceLabelOf(valueKind, showListPrice), operation: adjusting?.ok ? adjusting.operation : 'SET', text: salePrice.trim() || listPrice.trim() }))
  }
  // Kaydet (after its confirmation line): the drafts of the table written at once. Stock goes as an absolute value against
  // the stock its draft was made on (a change made meanwhile is refused, not undone; an added amount is counted again on the
  // new stock); every price cell is saved on its own and a refused one stays a draft with its reason. A saved draft leaves;
  // the rest keep their mark.
  async function saveDrafts() {
    if (saving || draft || !saveOnce.take()) return
    setSaving(true); setNotice(''); setRowErrors({}); const costWriter = await loadCostWriter(); if (!costWriter) { setNotice(costWriterGone); saveOnce.release(); setSaving(false); return }
    const byId = itemById
    const failures: Array<{ sku: string; message: string }> = []; const errors: Record<string, string> = {}; let anyStale = false; let droppedStocks = 0
    let stockSaved = 0; let priceSaved = 0; let followSaved = 0; let costSaved = 0; const stockLog: StockChange[] = []; const priceLog: PriceChange[] = []
    try {
      const followDone: string[] = []
      // The marketplaces whose Özel Fiyat switch this Kaydet saved, for every offer there; any other offer (a switch saved
      // earlier included: the offers read since hold it, and someone may have changed one meanwhile) follows the panel
      // by its own stored choice (panelFollowerWrites decides per offer). Turned on, it goes with each cell's price below.
      const switched: Record<string, boolean> = {}
      for (const [connectionId, entry] of followDrafts.entries) {
        if (entry.value === true) { switched[connectionId] = true; continue }
        const variantIds = panelFollowChoiceVariantIds(variants.map(item => item.variant), connectionId, true)
        try {
          if (variantIds.length) await hubApi('/channel-offers/panel-price-follow', { method: 'PUT', body: JSON.stringify({ connectionId, variantIds, followsPanelPrice: true }) })
          setCustomOverrides(current => ({ ...current, [connectionId]: false }))
          followDone.push(connectionId); followSaved += 1; switched[connectionId] = false
        } catch (error) {
          const message = messageOf(error, 'beklenmeyen hata.')
          errors[`f:${connectionId}`] = message; failures.push({ sku: channelColumns.find(column => column.id === connectionId)?.label ?? 'Pazaryeri', message: `Özel Fiyat seçimi kaydedilemedi: ${message}` })
        }
      }
      followDrafts.remove(followDone)
      const stockResult = await stockDrafts.save(id => byId.get(id)?.variant, savedStocks.current)
      for (const saved of stockResult.saved) stockLog.push({ id: saved.variantId, before: saved.expectedOnHand, after: saved.onHand })
      stockSaved = stockResult.saved.length; droppedStocks = stockResult.dropped
      for (const failed of stockResult.failed) { if (failed.stale) anyStale = true; errors[`s:${failed.variantId}`] = failed.message; failures.push({ sku: failed.sku, message: `stok: ${failed.message}` }) }
      const costResult = !costDrafts.count ? noCostSaved() : await costWriter.saveCostDrafts([...costDrafts.entries].flatMap(([id, entry]) => byId.get(id) ? [{ variant: byId.get(id)!.variant, text: entry.value }] : []))
      costDrafts.remove(costResult.saved); costSaved = costResult.saved.length
      for (const failed of costResult.failed) { if (failed.stale) anyStale = true; errors[`c:${failed.id}`] = failed.message; failures.push({ sku: failed.sku, message: `maliyet: ${failed.message}` }) }
      const done: string[] = []; const cells: Array<{ key: string; sku: string; label: string; draft: PriceCellDraft }> = []
      for (const [key, entry] of priceDrafts.entries) {
        const [variantId, columnId] = key.split('|')
        const item = byId.get(variantId); const column = priceColumns.find(candidate => candidate.id === columnId)
        if (!item || !column) continue
        if (column.id !== PANEL_PRICE_CHOICE && !customChannels[column.id]) { done.push(key); continue }
        const live = livePriceDraft(key, entry)
        if (samePriceDraft(live.value, live.loaded)) { done.push(key); continue }
        cells.push({ key, sku: item.variant.sku, label: column.label, draft: { column, panelVatInclusion: item.product.vatInclusion, channels: column.id === PANEL_PRICE_CHOICE ? channelColumns : [], switched, variant: costResult.versions.has(variantId) ? { ...item.variant, version: costResult.versions.get(variantId) ?? item.variant.version } : item.variant, connectionCount: connections.length, list: live.value.list, sale: live.value.sale, loaded: live.loaded, offerCreateKey: offerCreateKey(key) } })
      }
      for (const { key, sku, label, result } of await savePriceCellsFor(cells)) if (result.ok) { const { draft: cell } = cells.find(item => item.key === key)!; done.push(key); priceSaved += 1; priceLog.push({ id: key.split('|')[0], label, before: { sale: cell.loaded?.sale ?? '', list: cell.loaded?.list ?? '' }, after: { sale: cell.sale, list: cell.list } }) } else { if (result.stale) anyStale = true; errors[`p:${key}`] = result.message; failures.push({ sku, message: `${label} fiyatı: ${result.message}` }) }
      const { saved: on, partial } = ownPriceSwitchResults(switched, cells.map(cell => cell.key), errors, variants.map(item => item.variant)); const mixed = Object.keys(partial)
      // A store written in part is a mixed one from now on: turning the switch off again reaches the server, Vazgeç shows it as mixed.
      priceDrafts.remove(done); followSaved += on.length; followDrafts.remove([...on, ...mixed]); for (const id of mixed) followDrafts.set(id, true, 'mixed')
      setDerivedMixedCounts(current => ({ ...current, ...partial })); setDerivedCustom(current => ({ ...current, ...Object.fromEntries(mixed.map(id => [id, true])) }))
      setCustomOverrides(current => Object.fromEntries([...Object.entries(current).filter(([id]) => !mixed.includes(id)), ...on.map(id => [id, true] as const)]))
      // What is written is done: its ticks go, so the next variants are ticked at once (owner, 2 Jan 2027). One with anything not saved keeps its
      // tick beside its draft, and so does one ticked since, whose value was never applied.
      const unsavedIds = new Set(Object.keys(errors).filter(key => !key.startsWith('f:')).map(key => key.slice(2).split('|')[0]))
      selection.dropSaved(new Set([...stockLog.map(saved => saved.id), ...costResult.saved, ...done.map(key => key.split('|')[0]), ...appliedIds.current].filter(id => !unsavedIds.has(id))))
      appliedIds.current.clear()
    } finally {
      await onChanged().catch(() => undefined)
      saveOnce.release(); setSaving(false)
    }
    setRowErrors(errors)
    const saved = [stockSaved ? `${stockSaved} varyantın stoğu` : '', priceSaved ? `${priceSaved} fiyat hücresi` : '', followSaved ? `${followSaved} kanalda Özel Fiyat seçimi` : '', costSaved ? `${costSaved} varyantın maliyeti` : ''].filter(Boolean).join(', ')
    if (!failures.length) { setNotice(saved ? `${saved} kaydedildi.` : 'Kaydedilecek değişiklik kalmadı.'); const report = stockLog.length || priceLog.length ? (await loadSaveReport())?.quickEditSaveReport({ product: { id: contextProduct.id, modelCode: contextModelCode ?? '', title: contextTitle }, stock: stockLog, price: priceLog, info: id => variantInfoOf(byId.get(id)?.variant), order: matrix.rows.flatMap(row => matrix.sizes.flatMap(size => (matrix.cells.get(matrixCellKey(row.key, size)) ?? []).map(item => item.variant.id))), id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}` }) : null
      if (!saved) { onResult?.('Değişiklik Yok', 'Hiçbir şey kaydedilmedi ve gönderilmedi.', 'info'); return }
      onResult?.(`${draftKindNoun[draftKindOf(stockSaved, priceSaved + followSaved, costSaved)]} Kaydedildi`, report?.message ?? `${saved} kaydedildi.`, 'success', report ? { operation: 'Hızlı Düzenleme', changes: report.changes, target: report.target, groupKey: report.groupKey } : undefined); return }
    const summary = `${saved ? `${saved} kaydedildi, ` : ''}${failures.length} değişiklik kaydedilemedi. ${failures.slice(0, 3).map(failure => `${failure.sku}: ${failure.message}`).join('; ')}`
    setNotice(`Başarısız: ${summary}${failures.length > droppedStocks ? ' Kaydedilemeyenler taslak olarak kaldı.' : ''}${anyStale ? ' Değişen değerler yenilendi; kontrol edip yeniden kaydedin.' : ''}`)
    onResult?.('Hızlı Düzenleme Tamamlanamadı', summary, 'error')
  }
  // The drafts that fail their checks (stock a whole number from 0; a sale price above 0, list not below it): Kaydet stays
  // off while one exists, and each cell tells its own problem.
  const draftErrors: Record<string, string> = {}
  for (const [id, entry] of stockDrafts.entries) { const parsed = parseStockInput(entry.value); if (parsed.kind === 'empty') draftErrors[`s:${id}`] = 'Stok boş bırakılamaz.'; else if (parsed.kind === 'invalid') draftErrors[`s:${id}`] = 'Stok sıfır veya pozitif bir tam sayı olmalıdır.' }
  for (const [key, entry] of priceDrafts.entries) { const column = priceColumns.find(candidate => candidate.id === key.split('|')[1]); const live = livePriceDraft(key, entry); const checked = inlinePrices(column?.takesListPrice === false ? live.value.sale : live.value.list, live.value.sale, column?.takesListPrice === false ? { list: live.loaded.sale, sale: live.loaded.sale } : live.loaded); if (!checked.ok) draftErrors[`p:${key}`] = checked.message }
  for (const key of ownPriceAmountsDue(variants.map(item => item.variant), followDrafts.entries, key => priceDrafts.get(key)?.value.sale)) draftErrors[key] = ownPriceAmountMissing
  for (const [id, entry] of costDrafts.entries) { const read = readCost(entry.value); if (!read.ok) draftErrors[`c:${id}`] = read.message }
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
  const jumpLines = quickEditJumpLines(priceDrafts.entries, livePriceDraft, itemById)
  const saveKind = draftKindOf(stockDrafts.count, priceDrafts.count + followDrafts.count, costDrafts.count)
  const stockDelta = stockDeltaSuffix(stockDrafts.entries.values(), priceDrafts.count + followDrafts.count).replace(/^: /, '')
  const saveFacts = [stockDrafts.count ? `${stockDrafts.count} varyantın stoğu değişecek.` : '', priceDrafts.count ? `${priceDrafts.count} fiyat hücresi değişecek.` : '', followDrafts.count ? `${followDrafts.count} kanalda Özel Fiyat seçimi değişecek.` : '', costDrafts.count ? `${costDrafts.count} varyantın maliyeti değişecek.` : '', stockDelta ? `${stockDelta[0].toLocaleUpperCase('tr')}${stockDelta.slice(1)}.` : ''].filter(Boolean)
  const canApply = stepValue === 'price' ? (showListPrice && listPrice.trim() !== '') || salePrice.trim() !== '' : stepValue === 'cost' ? costAmount.trim() !== '' : stepValue === 'stock' ? stockAmount.trim() !== '' : true
  // What the boxes show now: one value, named in the band above the sizes, in step 2's title and in its field.
  const valueKind = valueKindOf(activeTab?.field); const { heading: valueHeading } = valueLabels(valueKind)
  const changeValue = (id: string) => setActiveTabId(id)
  // The value's column titles over the boxes of every card, and the width its boxes need.
  const valueHeads = valueKind === 'both' ? ['Satış', 'Liste'] : valueKind === 'stock' ? ['Stok'] : valueKind === 'cost' ? ['Maliyet'] : ['Fiyat']
  const valueNoun = valueKind === 'stock' ? 'stoğu' : valueKind === 'cost' ? 'maliyeti' : 'fiyatı'
  const priceField = (label: string, value: string, set: (value: string) => void, className?: string, hint?: string) => <label className={`rr-fld${className ? ` ${className}` : ''}`}><small data-short={label.replace(' Fiyatı', '')}>{label}</small><input className="rr-in rr-num" type="text" inputMode="decimal" autoComplete="off" value={value} onChange={event => set(event.target.value)} placeholder={onPhoneScreen() ? label.replace(/ Fiyatı| \(.*\)/g, '') : hint ?? 'Değiştirme'} aria-label={label} /></label>; const mirrorShown = stepValue === 'price' && valueKind === 'both' && showListPrice; const mirroring = mirrorShown && mirrorList; const listApplied = appliedListText(salePrice, listPrice, priceOperation, mirroring); const raiseList = mirroring && priceOperation === 'SET' && !listPrice.trim(); const listHint = mirroring ? mirroredListHint(priceOperation) : undefined; const writtenList = (current: { listPrice?: number | null }, list: number | null, sale: number | null) => raiseList && sale != null ? raisedListPrice(current.listPrice, sale) : list
  const valueFields = valueKind === 'stock' ? null : valueKind === 'cost' && draft ? priceField(valueHeading, costAmount, setCostAmount, 'rr-qe-f140')
    : <PriceStepFields kind={valueKind} heading={valueHeading} operation={priceOperation} onOperation={value => { setNotice(''); setPriceOperation(value) }}
        sale={valueKind === 'cost' ? costAmount : salePrice} list={listPrice} onSale={valueKind === 'cost' ? setCostAmount : setSalePrice} onList={setListPrice} field={priceField} withOperation={!draft} listHint={listHint} />
  const stockFields = <><div className="rr-fld rr-qe-f200 rr-qe-fstock"><small>Stok İşlemi</small><PanelSelect ariaLabel="Stok İşlemi" value={stockAction} onChange={setStockAction} triggerLabel={onPhoneScreen() ? { SET: 'Eşitle', ADD: 'Ekle', SUBTRACT: 'Çıkar' }[stockAction] : undefined} options={[{ value: 'SET', label: 'Bu Sayıya Eşitle' }, { value: 'ADD', label: 'Bu Kadar Ekle (+)' }, { value: 'SUBTRACT', label: 'Bu Kadar Çıkar (−)' }]} /></div><label className="rr-fld rr-qe-f120"><small>Miktar (Adet)</small><input className="rr-in rr-num" type="text" inputMode="numeric" autoComplete="off" value={stockAmount} onChange={event => setStockAmount(event.target.value)} placeholder="Miktar" aria-label="Miktar (Adet)" /></label></>
  const typedFor = (tab: ValueTab) => { const typed = bulk[draft && tab.kind !== 'draftChannel' ? 'draft' : tab.id] ?? emptyBulk; return (tab.field === 'stock' ? typed.stock : tab.field === 'costPrice' ? typed.cost : tab.field === 'listPrice' || tab.field === 'list' ? typed.list : tab.field === 'both' ? typed.sale + typed.list : typed.sale).trim() !== '' }
  const tabHasDraft = (tab: ValueTab) => typedFor(tab) || (tab.kind === 'draftChannel' && Object.entries(channelDrafts).some(([key, cell]) => { const [rowKey, connectionId] = key.split('|'); const original = channelOriginal(rowKey, connectionId); return connectionId === tab.columnId && original != null && (cell.list !== original.list || cell.sale !== original.sale) })) || (tab.kind === 'stock' ? stockDrafts.count > 0 : tab.kind === 'cost' ? costDrafts.count > 0 : tab.kind === 'price' ? [...priceDrafts.entries].some(([key, entry]) => key.endsWith(`|${tab.columnId}`) && (tab.field === 'both' ? !samePriceDraft(entry.value, entry.original) : entry.value[tab.field as 'sale' | 'list'] !== entry.original[tab.field as 'sale' | 'list'])) : false)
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
        rows.push({ value: tab.id, text: tab.label, disabled: reason !== '', label: <span className="rr-mx-opt" title={reason || undefined}><PlatformSquareMark code={channel.platformCode} name={channel.name} size="sm" />{tab.label}{reason ? <small className="rr-mx-why">, {reason}</small> : null}{dot(tab)}</span> })
      }
      return rows
    }
    // One flat list: Stok, then one row a marketplace (its logo before its name), the panel first.
    return valueTabs.map((tab): PanelSelectOption => ({ value: tab.id, text: tab.label, label: <span className="rr-mx-opt">{tab.kind === 'price' && tab.columnId !== PANEL_PRICE_CHOICE && <PlatformSquareMark code={channelCodeOf(tab.columnId)} name={tab.label} size="sm" />}{tab.label}{dot(tab)}</span> }))
  })()
  // The window is as wide as its sizes need (all on one line), never wider than the screen less 32 px.
  // As wide as the cards of the widest value (the price, two boxes) need, whatever value is shown, so the window never resizes when the value changes.
  // A price box (px) holds "1.000.000,00" (bold, 14.5 px, 6 px sides) on a computer; a phone's boxes measure their own values.
  const priceBoxPx = onPhoneScreen() ? 104 : 112
  const priceCards = cardLayout(matrix.rows, matrix.sizes, barcodeChars, 2, priceBoxPx)
  const cardColumns = Math.max(1, Math.min(priceCards.max, matrix.rows.length))
  const windowWidth = `min(calc(100vw - 32px), ${Math.max(720, cardColumns * Math.max(400, priceCards.min) + (cardColumns - 1) * 12 + 120)}px)`
  // What the shown value's columns hold over every variant, for a list that is not drawn whole: a marketplace's column shows its own prices or the panel's.
  const shownTab = activeTab?.kind; const shownColumn = activeColumn?.id
  const columnTexts = useMemo(() => {
    if (variants.length <= drawnWholeUpTo || !onPhoneScreen() || shownTab === 'draftChannel') return undefined
    if (valueKind === 'stock') return [[...new Set(variants.map(item => String(item.variant.onHand)))]]
    if (valueKind === 'cost') return [shownPriceTexts(variants.map(item => item.variant.costPrice))]
    const sides = variants.flatMap(item => [panelPrices(item.variant, item.product), ...(shownColumn && shownColumn !== PANEL_PRICE_CHOICE ? [quickInlinePrices(shownColumn, item.variant, item.product)] : [])])
    const sale = shownPriceTexts(sides.map(side => side.salePrice)); const list = shownPriceTexts(sides.map(side => side.listPrice))
    return valueKind === 'both' ? [sale, list] : [valueKind === 'list' ? list : sale]
  }, [variants, shownTab, shownColumn, valueKind])
  const itemLabel = (item: typeof variants[number]) => labelById.get(item.variant.id) ?? variantItemLabel(item)
  // One cell's box: the loaded value, or the draft typed over it (purple frame, the saved value in its tooltip).
  function renderCell(item: typeof variants[number], position: { row: number; col: number }) {
    if (!activeTab) return null
    const variant = item.variant
    const where = { 'data-mr': position.row, 'data-mc': position.col }
    const identity = `${variant.sku}${variant.barcode ? `, ${variant.barcode}` : ''}`
    if (activeTab.kind === 'draftChannel') {
      const channel = activeDraftChannel
      if (!channel) return null
      const original = channelOriginal(variant.id, channel.connectionId)
      const both = activeTab.field === 'both'; const sides = both ? ['sale', 'list'] as const : ['sale'] as const
      if (!original) return <span className="rr-mx-follow" title={draft?.isNewProduct ? `Önce ürünü kaydedin: pazaryeri fiyatı kayıttan sonra yazılır. ${identity}` : `${channel.name}: bu varyantın bu pazaryerinde teklifi yok. ${identity}`}>—</span>
      if (!channel.custom || followsInMixed(variant.id, channel)) {
        const panel = draftValues[variant.id]
        const title = channel.custom ? `${channel.name}: bu varyantın Özel Fiyatı kapalı, panel fiyatıyla satılır. ${identity}` : `${channel.name} panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat’ı açın. ${identity}`
        const follow = (side: 'sale' | 'list') => <span key={side} className="rr-mx-follow" title={both ? undefined : title}>{formatPriceField(side === 'list' ? panel.listPrice : panel.salePrice) || '—'}</span>
        return both ? <span className="rr-mx-pair" title={title}>{sides.map(follow)}</span> : follow('sale')
      }
      const key = `${variant.id}|${channel.connectionId}`
      const current = channelDrafts[key] ?? original
      const drafted = channelDrafts[key] !== undefined && (channelDrafts[key].list !== original.list || channelDrafts[key].sale !== original.sale)
      return <span className={both ? 'rr-mx-pair' : `rr-mx-box${drafted ? ' rr-draft' : ''}`}>{sides.map((side, index) => <QuickPriceInput key={side} {...where} data-ms={both ? index : undefined} className={`rr-in rr-num rr-mx-in${both && current[side] !== original[side] ? ' rr-mx-changed' : ''}`} aria-invalid={original === emptyOwnPriceCell && !current.sale.trim() ? true : undefined} title={original === emptyOwnPriceCell && !current.sale.trim() ? `${ownPriceAmountMissing} ${identity}` : drafted ? `Kaydedilmedi, kayıtlı fiyat: ${original[side] || '—'}, ${identity}` : identity} aria-label={`${itemLabel(item)} ${channel.name} ${side === 'list' ? 'liste' : 'satış'} fiyatı`} value={current[side]} onValue={value => { setNotice(''); setChannelDrafts(cells => ({ ...cells, [key]: { ...current, [side]: value } })) }} />)}</span>
    }
    if (activeTab.kind === 'draft') {
      const values = draftValues[variant.id]
      const field = activeTab.field as keyof QuickEditDraftValues | 'both'
      const name = itemLabel(item)
      const aria = (key: string) => `${name} ${key === 'stock' ? 'stok' : key === 'costPrice' ? 'maliyet' : key === 'listPrice' ? 'liste fiyatı' : 'satış fiyatı'}`
      // Fiyat: both prices of the row, Satış then Liste (the card's head names the columns).
      if (field === 'both') return <span className="rr-mx-pair">{(['salePrice', 'listPrice'] as const).map((key, index) => <QuickPriceInput key={key} {...where} data-ms={index} className="rr-in rr-num rr-mx-in" title={identity} aria-label={aria(key)} value={values[key]} onValue={value => setDraftValue(variant.id, key, value)} />)}</span>
      return <span className="rr-mx-box">{field === 'stock'
        ? <QuickStockInput {...where} className="rr-in rr-num rr-mx-in" title={identity} aria-label={aria(field)} value={values[field]} onValue={value => setDraftValue(variant.id, field, value)} />
        : <QuickPriceInput {...where} className="rr-in rr-num rr-mx-in" title={identity} aria-label={aria(field)} value={values[field]} onValue={value => setDraftValue(variant.id, field, value)} />}</span>
    }
    if (activeTab.kind === 'cost') return <QuickCostCell variant={variant} draft={costDrafts.get(variant.id)?.value} error={cellError(`c:${variant.id}`)} where={where} identity={identity} onValue={value => { setNotice(''); clearRowError(`c:${variant.id}`); costDrafts.set(variant.id, value, costText(variant)) }} onRevert={() => { costDrafts.revert(variant.id); clearRowError(`c:${variant.id}`) }} />
    if (activeTab.kind === 'stock') {
      const shown = shownStock(variant.id)
      const drafted = stockDrafts.get(variant.id)?.value
      const error = cellError(`s:${variant.id}`)
      return <span className={`rr-mx-box${drafted !== undefined ? ' rr-draft' : ''}`}><QuickStockInput {...where} className="rr-in rr-num rr-mx-in" aria-label={`${variant.sku} stok`} aria-invalid={error ? true : undefined} title={error || (drafted !== undefined ? `Kaydedilmedi, kayıtlı stok: ${shown}, ${identity}` : identity)} value={drafted ?? String(shown)}
        onValue={value => { setNotice(''); clearRowError(`s:${variant.id}`); stockDrafts.set(variant.id, value, shown) }}
        onKeyDown={event => { if (event.key === 'Escape' && drafted !== undefined) { event.preventDefault(); stockDrafts.revert(variant.id); clearRowError(`s:${variant.id}`) } }} /></span>
    }
    const column = activeColumn
    if (!column) return null
    const isPanel = column.id === PANEL_PRICE_CHOICE; const offer = channelOffer(variant, column.id); const panel = panelPrices(variant, item.product)
    const panelSide = (field: PriceSide) => field === 'list' ? panel.listPrice : panel.salePrice
    // A marketplace at the panel price shows it read-only (a dash where the variant has no offer there), as does a following variant of a mixed one.
    const follow = !isPanel && !customChannels[column.id] ? { title: offer ? `${column.label} ana fiyatla satılır: panel fiyatı kaydedilince bu fiyat da güncellenir. ${identity}` : `${column.label}: bu varyantın bu pazaryerinde fiyatı yok. ${identity}`, value: (field: PriceSide) => offer ? panelSide(field) : null }
      : !isPanel && channelMixed(column.id) && offer && offerFollowsPanel(offer) ? { title: `${column.label}: bu varyantın Özel Fiyatı kapalı, panel fiyatıyla satılır. ${identity}`, value: panelSide } : null
    const original = freshPriceTexts(item, column.id); const key = priceKey(variant.id, column.id); const entry = priceDrafts.get(key)
    const target = isPanel ? panelPriceTarget(variant) : quickPriceTarget(variant, column.id, connections.length)
    return <QuickPriceCell fields={activeTab.field === 'both' ? ['sale', 'list'] : [activeTab.field as PriceSide]} where={where} identity={identity} name={itemLabel(item)} follow={follow} original={original}
      draftPair={entry ? rebasedPriceDraft(entry.value, entry.original, original).value : undefined} blocked={target.kind === 'blocked' ? target.reason : ''} error={cellError(`p:${key}`)} fallback={isPanel && panelPriceIsFallback(variant, item.product)}
      onValue={value => { setNotice(''); clearRowError(`p:${key}`); setPriceDraft(key, value, original) }} onRevert={() => { priceDrafts.revert(key); clearRowError(`p:${key}`) }} />
  }
  const crumbText = !draft && mode === 'stock' ? 'Hızlı Stok Güncelleme' : 'Toplu Düzenleme'; const modelText = contextModelCode ? `Model Kodu: ${contextModelCode}` : undefined
  const headImage = contextProduct?.primaryImageUrl || contextProduct?.mediaUrls?.[0] || null
  return <RrModal head={headImage ? <QuickEditHead image={headImage} crumb={crumbText} title={contextTitle} model={modelText} onEnlarge={() => setPreviewOpen(true)} /> : undefined} crumb={crumbText} title={contextTitle} desc={modelText} size="xl" modalClass={`rr-qe-modal rr-qe-fullscreen${mode === 'stock' ? ' rr-qe-stock' : ''}`} locked={saving} modalStyle={onPhoneScreen() ? undefined : { width: windowWidth, maxWidth: 'calc(100vw - 32px)' }} onClose={onClose} onBeforeClose={() => { if (unsaved) { setConfirmClose(true); return false } return true }} foot={draft
    ? <><span className="rr-note" role="status">{notice ? <QuickEditResult notice={notice} /> : scopeText}</span><button type="button" className="rr-btn" onClick={requestClose} disabled={saving}>Vazgeç</button>
      <button data-write type="submit" form="product-quick-edit-form" className="rr-btn rr-primary" disabled={applying || !targetIds.length} aria-busy={applying || undefined}>{applying ? 'Uygulanıyor…' : 'Varyantlara Uygula'}</button></>
    : <DraftSaveBar variant="foot" hint={applyHint(activeSelection.length, sortedVariants.length)} count={draftCount} busy={saving} invalid={firstDraftError} kind={saveKind} facts={saveFacts} warnings={jumpLines} notice={costDrafts.count === draftCount ? 'Pazaryerine bir şey gönderilmez.' : autoSendNote} result={notice ? { text: quickEditTone(notice) === 'ok' ? notice.slice(0, -1) : notice, tone: quickEditTone(notice) } : undefined} onSave={() => void saveDrafts()} onDiscard={() => { stockDrafts.revertAll(); priceDrafts.revertAll(); costDrafts.revertAll(); followDrafts.revertAll(); appliedIds.current.clear(); setRowErrors({}); setNotice('') }} onClose={onClose} />}>
    {previewOpen && headImage && <Suspense fallback={null}><ImageLightboxModal image={{ url: headImage, title: contextTitle, modelCode: contextModelCode || null }} onClose={() => setPreviewOpen(false)} /></Suspense>}
    {confirmClose && unsaved && <DraftLeaveDialog count={draft ? undefined : draftCount} onStay={() => setConfirmClose(false)} onLeave={onClose} />}
    {draft && <UnsavedChangesGuard when={unsaved} message="Toplu Düzenleme penceresinde uygulanmamış değişiklikler var. Sayfadan çıkarsanız bu değişiklikler kaybolur." />}
    <form id="product-quick-edit-form" style={{ display: 'contents' }} onSubmit={apply} inert={applying}>
      <section className="rr-step"><header><span className="rr-stepn">1</span><div className="rr-h3">Varyantları Seç</div><small className="rr-lead">Satıra basarak seçin, {valueNoun} kutuya yazın.</small></header>
        <QuickEditCards rows={matrix.rows} sizes={matrix.sizes} cells={matrix.cells} idOf={item => item.variant.id} labelOf={itemLabel} barcodeOf={item => item.variant.barcode} barcodeChars={barcodeChars} texts={columnTexts} selection={selection} renderCell={renderCell} caption={`${contextTitle}: renk ve beden varyantları`} heads={valueHeads} boxPx={valueKind === 'stock' ? 64 : priceBoxPx} head={<div className="rr-mx-tabs"><div className="rr-mx-pickfld"><PanelSelect ariaLabel="Düzenlenen Değer" value={activeTab?.id ?? ''} onChange={changeValue} width={240} options={valueOptions} triggerLabel={<span className="rr-mx-trig"><span className="rr-mx-trigk">Değer:</span>{activeTab ? valueText(activeTab) : ''}{valueTabs.some(tabHasDraft) && <i className="rr-mx-dot" aria-label="Kaydedilmemiş değişiklik var" />}</span>} /></div>
          {activeDraftChannel && <div className="rr-mx-switchrow"><label className={`rr-qt-custom${activeDraftChannel.custom ? ' rr-on' : ''}`} title={activeDraftChannel.custom ? `${activeDraftChannel.name}: kendi fiyatıyla satılır; panel fiyatı değişince değişmez.` : `${activeDraftChannel.name}: panel fiyatını izliyor; kendi fiyatını yazmak için açın.`}><input type="checkbox" role="switch" className="rr-qt-switch" checked={activeDraftChannel.custom} onChange={() => activeDraftChannel.onToggleCustom()} aria-label={`${activeDraftChannel.name} özel fiyat`} /><span>Özel Fiyat</span></label></div>}
          {activeChannel && <div className="rr-mx-switchrow" title={customChannels[activeChannel.id] ? undefined : 'Panel fiyatını izliyor; kendi fiyatını yazmak için Özel Fiyat’ı açın.'}><QuickEditCustomToggle column={activeChannel} custom={customChannels[activeChannel.id]} mixed={channelMixed(activeChannel.id) ? { own: derivedMixed.get(activeChannel.id) ?? 0, total: variants.filter(item => channelOffer(item.variant, activeChannel.id)).length } : null} onChange={value => setCustomChannel(activeChannel.id, value)} compact /></div>}</div>} />
      </section>
      {!draft && selection.nothing && <p className="rr-note rr-qe-none" role="status">{scopeText}</p>}
      <Suspense fallback={null}><QuickEditBar open={Boolean(draft) || activeSelection.length > 1} count={activeSelection.length} lead={draft && !activeSelection.length ? 'Seçim Yok' : undefined} hideApply={Boolean(draft)} two={valueKind !== 'stock'}
        summary={activeSelection.length ? selectedSummary : `${targetIds.length} varyantın tümüne`} fields={valueKind === 'stock' ? stockFields : valueFields} canApply={targetIds.length > 0 && canApply} busy={saving} locked={applying}
          onClear={() => selection.clear()}
          notes={<>{mirrorShown && <MirrorListCheck checked={mirrorList} onChange={setMirrorList} />}<p className="rr-qe-applied" role="status" aria-live="polite">{applied.split('\n').map((line, index) => index ? <small key={line}>{line}</small> : <span key={line}>{line}</span>)}</p>{stepValue === 'price' ? <AdjustNotes operation={priceOperation} sale={salePrice} list={listApplied} takesListPrice={showListPrice} columnId={priceConnectionId} items={targetIds.flatMap(id => itemById.get(id) ?? [])}
          draftOf={id => { const key = priceKey(id, priceConnectionId); const entry = priceDrafts.get(key); return entry && livePriceDraft(key, entry).value }} /> : null}</>} /></Suspense>
    </form>
  </RrModal>
}
// "Özel Fiyat" for one marketplace, a switch: on, its own prices are edited in its cells; unticked, it sells at the panel
// price. Shown beside the column title on one line, and above the table on a phone, where the table becomes cards.
// A mixed marketplace (only some variants keep their own price) shows the switch half-way, "Özel Fiyat, 2/5 Varyant";
// turning it on asks for the amount of the variants that followed the panel, turning it on and off again lets all follow.
function QuickEditCustomToggle({ column, custom, mixed = null, onChange, compact = false, className }: { column: QuickPriceColumn; custom: boolean; mixed?: { own: number; total: number } | null; onChange: (custom: boolean) => void; compact?: boolean; className?: string }) {
  const on = custom && !mixed
  return <label className={`rr-qt-custom${on ? ' rr-on' : ''}${mixed ? ' rr-mixed' : ''}${className ? ` ${className}` : ''}`} title={mixed ? `${column.label}: ${mixed.own} varyantta Özel Fiyat açık, diğerleri panel fiyatıyla satılır. Açarsanız panel fiyatıyla satılanlara da tutar yazmanız gerekir.` : custom ? `${column.label}: kendi fiyatıyla satılır; panel fiyatı değişince değişmez.` : `${column.label}: ana fiyatla satılır; panel fiyatı kaydedilince bu pazaryerinin fiyatı da aynı değere güncellenir.`}><input type="checkbox" role="switch" className="rr-qt-switch" checked={on} ref={element => { if (element) element.indeterminate = Boolean(mixed) }} onChange={event => onChange(event.currentTarget.checked)} aria-label={`${column.label} özel fiyat`} />{!compact && <b>{column.label}</b>}<span>Özel Fiyat{mixed ? `, ${mixed.own}/${mixed.total} Varyant` : ''}</span></label>
}
