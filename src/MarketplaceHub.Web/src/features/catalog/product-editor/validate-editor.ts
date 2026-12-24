// The product editor's checks in one place (WEB-SAYFALAR-10): the required fields the page frames red as the form is
// filled (live), what Taslak Olarak Kaydet refuses (draft), and what Kaydet / Ürünü Oluştur / Yayınla refuse (save).
// The live checks and the save both read this; the required fields themselves are one table (required-fields.ts), in
// the server's order (ProductRequiredFields).
import { isStoredProductMediaUrl, publicProductMediaUrls } from '../product-media-editor'
import { autoWebColorIssues, isOptionRequirement, type CategoryRequirement } from './publication-readiness'
import { isProductDeliveryDays } from './product-delivery-days'
import { missingRequiredEditorFields, type RequiredEditorField } from './required-fields'
import { parseProductDesi, productDesiTooLarge, productDesiTooLargeMessage } from '../product-desi'
import { shortModelCodePlatforms, shortTitlePlatforms, variantCodeMatchKey, webColorPlatforms } from '../platform-code-rules'
import { productMediaUrlIssue } from '../product-media-url'
import { productCopyIdentifierConflicts } from '../product-copy-identifiers'
import { draftBlockingIssues, unreadableNumberIssues } from '../product-draft'
import { editorVatRateIssue } from '../product-editor-state'
import { MAX_VARIANTS } from './editor-helpers'
import { channelFieldKey, readCountField, readMoneyField } from './seeded-fields'
import { parseTrMeasure, trEntryHelp } from '../../../shared/tr-number'
import { parseEditorNumber, unreadableMeasureMessage } from './editor-number'
import { ownPriceAmountMissing } from '../own-price-amount'
import type { ChannelPricingDraft } from './marketplace-channel-pricing'
import type { VariantDraft } from './editor-types'
import type { EditorForm } from './editor-form'

export type EditorValidationInput = {
  form: EditorForm
  automaticBarcodes: boolean
  // A card with more than one variant row: each row holds its own codes.
  hasVariants: boolean
}

export type EditorSaveValidationInput = EditorValidationInput & {
  rows: VariantDraft[]
  editing: boolean
  // The desi the edit form opened with (0: none of the card's variants had one).
  initialDesi: number
  cardPriceIssue: string | null
  variantAttributeIds: string[]
  requirements: CategoryRequirement[]
  colorOptionRequirement: CategoryRequirement | undefined
  webColorRequirement: CategoryRequirement | undefined
  webColor: { autoEnabled: boolean; manualValueId: string }
  attributeSelections: Record<string, string[]>
  attributeTextValues: Record<string, string>
  mediaUrls: string[]
  mediaFileCount: number
  // The copy source's variants (a copy may not keep its codes), or null on a new card or an edit.
  copySourceVariants: ReadonlyArray<{ sku: string; barcode: string | null }> | null
  // The marketplaces picked for publishing, with their name and the card's price there.
  selectedChannels: Array<{ id: string; name: string; platformCode: string; draft: ChannelPricingDraft }>
  // Set by Hızlı Güncelle, which sends to its own stores and not the ones picked for publishing: the marketplaces this save sends the
  // card's product fields to (none for price and stock alone, which ask nothing of the card).
  updatePlatformCodes?: string[]
  // Every marketplace switched to Özel Fiyat (its card price is its own), selected or not.
  // variantsPriced: every variant has a price of its own there (Toplu Düzenle), so the card's amount is not asked.
  customChannels?: CustomChannel[]
  // Desi Hesapla is in use: its measures are sent, so an unreadable one stops the save.
  calculateDesi?: boolean
}

export type CustomChannel = { id: string; name: string; draft: ChannelPricingDraft; variantsPriced?: boolean }

export type EditorValidationMode =
  | { kind: 'live' }
  | { kind: 'draft' }
  // requireAttributes false: the category's empty required attributes do not stop it (an update of a card already out of draft);
  // emptyRequiredAttributes names them. Left out, they stop with the complete catalogue.
  | { kind: 'save'; requireCompleteCatalog: boolean; requirePublicationReadiness: boolean; requireAttributes?: boolean }

// What a save says of a card out of draft whose KDV Oranı is empty: nothing that needs it goes on, the rest is saved.
export const EMPTY_VAT_HINT = 'KDV Oranı zorunlu ve boş. Pazaryerine göndermek ve fiyat hesaplamak için KDV Oranı seçin.'

export type EditorValidation = {
  // The required fields left empty (prices of 0 included), in the page's and the server's order.
  missingRequired: RequiredEditorField[]
  // KDV Oranı: required on every card but a draft; checked apart from the eleven.
  vatRateIssue: string | undefined
  // What this save refuses, as sentences (the toast joins them): none for the live checks.
  issues: string[]
}

export function validateEditor(input: EditorValidationInput, mode: { kind: 'live' }): EditorValidation
export function validateEditor(input: EditorSaveValidationInput, mode: EditorValidationMode): EditorValidation
export function validateEditor(input: EditorValidationInput | EditorSaveValidationInput, mode: EditorValidationMode): EditorValidation {
  const missingRequired = missingRequiredEditorFields(input.form, { automaticBarcodes: input.automaticBarcodes, hasVariants: input.hasVariants })
  const vatRateIssue = editorVatRateIssue(input.form.vatRate)
  if (mode.kind === 'live') return { missingRequired, vatRateIssue, issues: [] }
  const full = input as EditorSaveValidationInput
  return { missingRequired, vatRateIssue, issues: mode.kind === 'draft' ? draftIssues(full) : saveIssues(full, mode.requireCompleteCatalog, mode.requirePublicationReadiness, mode.requireAttributes ?? mode.requireCompleteCatalog) }
}

type RequiredAttributeInput = Pick<EditorSaveValidationInput, 'requirements' | 'rows' | 'variantAttributeIds' | 'attributeSelections' | 'attributeTextValues'>
// The category's required attributes with no value: onVariants when it is picked per variant and a row lacks it.
function emptyRequired({ requirements, rows, variantAttributeIds, attributeSelections, attributeTextValues }: RequiredAttributeInput) {
  return requirements.flatMap(requirement => {
    if (isOptionRequirement(requirement) || !requirement.isRequired) return []
    const id = requirement.attributeId
    const onVariants = variantAttributeIds.includes(id)
    const empty = onVariants ? rows.some(row => !row.attributeValueIds[id]) : !(attributeSelections[id]?.length) && !(attributeTextValues[id] ?? '').trim()
    return empty ? [{ id, name: requirement.attribute.name, onVariants }] : []
  })
}

// What a save that is not stopped by them says (owner, 23 Dec 2026): the empty ones by name, and that some sends wait for them. A
// store's own default fills an empty one on the server, and the save does not know the stores' defaults: the sentence says so.
export function emptyRequiredAttributesHint(input: RequiredAttributeInput & Pick<EditorSaveValidationInput, 'webColorRequirement'>): string | undefined {
  const names = emptyRequired(input).filter(item => item.id !== input.webColorRequirement?.attributeId).map(item => item.name)
  return names.length ? `${names.join(', ')} zorunlu ve boş. Mağazanın varsayılanı yoksa bu alanı isteyen gönderim, doldurulana kadar gitmez.` : undefined
}

export const deliveryDaysIssue = 'Teslimat süresi 1-30 gün arasında tam sayı olmalıdır.'
const warrantyIssue = (form: EditorForm) => form.warrantyMonths.trim() && (
  !Number.isInteger(Number(form.warrantyMonths)) || Number(form.warrantyMonths) < 0 || Number(form.warrantyMonths) > 240
) ? 'Garanti süresi 0-240 ay arasında tam sayı olmalıdır.' : null

const rowMediaUrls = (input: EditorSaveValidationInput) => [...input.mediaUrls, ...input.rows.flatMap(row => row.mediaRefs.filter(ref => ref.startsWith('url|')).map(ref => ref.slice(4)))]

const invalidMediaUrlIssue = (urls: string[]) => {
  const invalid = publicProductMediaUrls(urls).map(productMediaUrlIssue).find((issue): issue is string => issue !== null)
  return invalid ? `Görsel bağlantısı geçersiz: ${invalid} Ürün kaydedilmeden önce düzeltin veya kaldırın.` : null
}

// An Özel Fiyat that is on needs its amount (owner, 23 Dec 2026): both prices above zero.
// An empty or 0 box, or one the typed rule cannot read ("1.25"), stops every save before anything is written; the price the
// marketplace held before never becomes its own unseen. A draft stores neither the switch nor the amount, so it waits for no
// amount and says that they were not kept; only an unreadable one stops it. An untouched loaded price is read as stored (seeded-fields.ts).
const unreadableChannelIssues = (channels: readonly CustomChannel[] | undefined) =>
  customChannelIssues(channels?.filter(channel => Object.values(customChannelFieldIssues(channel)).includes('unreadable')))
export type CustomChannelIssue = 'unreadable' | 'missing'
export function customChannelFieldIssues(channel: Pick<CustomChannel, 'id' | 'draft' | 'variantsPriced'>): { listPrice: CustomChannelIssue | null; salePrice: CustomChannelIssue | null } {
  const read = (field: 'listPrice' | 'salePrice') => channel.draft[field].trim() === '' ? 0 : readMoneyField(channelFieldKey(channel.id, field), channel.draft[field])
  const issue = (value: number) => Number.isNaN(value) ? 'unreadable' as const : value > 0 || channel.variantsPriced ? null : 'missing' as const
  return { listPrice: issue(read('listPrice')), salePrice: issue(read('salePrice')) }
}
export function customChannelIssue(channel: Pick<CustomChannel, 'id' | 'draft' | 'variantsPriced'>): string | undefined {
  const { listPrice, salePrice } = customChannelFieldIssues(channel)
  const found = [listPrice, salePrice]
  return found.includes('unreadable') ? trEntryHelp : found.includes('missing') ? ownPriceAmountMissing : undefined
}
// Asked before a save's other checks (blockedByOwnPriceAmount, use-editor-checks.ts), so a draft's list of what to complete before
// going on sale does not name a switch the draft did not keep.
export const customChannelIssues = (channels: readonly CustomChannel[] | undefined) =>
  (channels ?? []).flatMap(channel => { const issue = customChannelIssue(channel); return issue ? [`${channel.name} Özel Fiyat: ${issue}`] : [] })

// Desi Hesapla's measures as the save sends them: one the Turkish rule cannot read stops the save (never saved as 0 or 1).
const measureUnreadable = (form: EditorForm) => [form.weight, form.width, form.length, form.height].some(value => value.trim() !== '' && Number.isNaN(parseEditorNumber(value)))
// A typed desi the rule cannot read ("1.5") is told so, not "above zero".
export function desiIssueText(desi: string) {
  return desi.trim() !== '' && parseTrMeasure(desi) === null ? 'Desi okunamadı; virgül kullanın (ör. 1,5).' : 'Desi sıfırdan büyük olmalıdır.'
}

// A draft is stopped only by values the server refuses (clashing codes, malformed prices or image links).
function draftIssues(input: EditorSaveValidationInput) {
  const issues = [...draftBlockingIssues(input.rows, input.form), ...unreadableChannelIssues(input.customChannels)]
  if (input.calculateDesi && measureUnreadable(input.form)) issues.push(unreadableMeasureMessage)
  const media = invalidMediaUrlIssue(rowMediaUrls(input))
  if (media) issues.push(media)
  const warranty = warrantyIssue(input.form)
  if (warranty) issues.push(warranty)
  // A draft may lack its delivery days, but one that is typed and refused (45) is not turned into 1 unseen (L100-3).
  if (input.form.deliveryDays.trim() && !isProductDeliveryDays(input.form.deliveryDays)) issues.push(deliveryDaysIssue)
  return issues
}

function saveIssues(input: EditorSaveValidationInput, requireCompleteCatalog: boolean, requirePublicationReadiness: boolean, requireAttributes: boolean) {
  const { form, rows, variantAttributeIds, webColor, webColorRequirement, attributeSelections } = input
  // Web Color stops only a save that sends the card's fields to a marketplace that has it: one picked for publishing, or in Hızlı
  // Güncelle one of its stores (the server refuses that send too, after the product is saved).
  const checkWebColor = requireCompleteCatalog && (input.updatePlatformCodes ?? input.selectedChannels.map(channel => channel.platformCode)).some(code => webColorPlatforms[code])
  const issues: string[] = []; const requirementList = input.requirements
  if (
    requireCompleteCatalog && (variantAttributeIds.length > 2 || variantAttributeIds.some(id => { const requirement = requirementList.find(item => item.attributeId === id); return !requirement || !isOptionRequirement(requirement) }))
  ) issues.push('Varyant için en fazla 2 seçenek başlığı kullanılabilir.')
  if (checkWebColor && !webColor.autoEnabled && (!webColorRequirement || !webColor.manualValueId)) issues.push('Manuel Web Color aktarımı için gönderilecek panel renk değerini seçin.')
  if (!webColor.autoEnabled && webColorRequirement && webColor.manualValueId && !webColorRequirement.attribute.values.some(value => value.id === webColor.manualValueId)) issues.push('Manuel Web Color için seçilen değer geçerli değil.')
  // Automatic Web Color reads each row's own Renk, as the publish checks and the server do (publication-readiness).
  if (checkWebColor && webColor.autoEnabled && webColorRequirement) issues.push(...autoWebColorIssues({ variantRows: rows, variantAttributeIds, attributeSelections }, input.colorOptionRequirement))
  if (!form.title.trim()) issues.push('Ürün adı zorunludur.')
  if (input.cardPriceIssue) issues.push(input.cardPriceIssue)
  if (input.automaticBarcodes && !form.modelCode.trim()) issues.push('Otomatik barkod oluşturmak için model kodu zorunludur.')
  if (requireCompleteCatalog && !form.description.trim()) issues.push('Açıklama zorunludur.')
  if (requireCompleteCatalog) {
    for (const requirement of requirementList) {
      const selectedCount = attributeSelections[requirement.attributeId]?.length ?? 0
      if (!variantAttributeIds.includes(requirement.attributeId) && requirement.attribute.dataType === 'SINGLE_SELECT' && selectedCount > 1) issues.push(`${requirement.attribute.name} yalnız bir ürün değeri kabul eder.`)
    }
  }
  if (requireAttributes) issues.push(...emptyRequired(input).map(item => item.onVariants ? `${item.name} tüm varyantlarda seçilmelidir.` : `${item.name} zorunludur.`))
  if (rows.length > MAX_VARIANTS) issues.push(`En fazla ${MAX_VARIANTS} varyant oluşturulabilir.`)
  const publicationMediaRefs = rowMediaUrls(input)
  const media = invalidMediaUrlIssue(publicationMediaRefs)
  if (media) issues.push(media)
  const skus = rows.map(row => variantCodeMatchKey(row.sku)); if (rows.some(row => !row.sku.trim())) issues.push('Tüm varyantlarda stok kodu zorunludur.'); if (new Set(skus).size !== skus.length) issues.push('Stok kodları benzersiz olmalıdır.')
  const signatures = rows.map(row => row.optionSignature); if (new Set(signatures).size !== signatures.length) issues.push('Aynı varyant kombinasyonu iki kez oluşturulamaz.')
  const barcodes = rows.map(row => row.barcode.trim()).filter(Boolean); if (new Set(barcodes.map(variantCodeMatchKey)).size !== barcodes.length) issues.push('Barkodlar benzersiz olmalıdır.')
  if (input.copySourceVariants) {
    const conflicts = productCopyIdentifierConflicts(input.copySourceVariants, rows)
    if (conflicts.barcodes) issues.push('Kaynak ürünün barkodları zaten kayıtlı. Yeni ürünü oluşturmak için çakışan barkodları değiştirin.')
    if (conflicts.skus) issues.push('Kaynak ürünün stok kodları zaten kayıtlı. Yeni ürünü oluşturmak için çakışan stok kodlarını değiştirin.')
  }
  issues.push(...unreadableNumberIssues(rows))
  if (
    !Number.isFinite(readCountField('safetyStock', form.safetyStock || 0)) || !Number.isFinite(readCountField('initialStock', form.initialStock || 0))
  ) issues.push('Stok ve güvenlik stoğu 1.250 gibi sıfır veya pozitif bir tam sayı olmalıdır (en çok 999.999).')
  if (rows.some(row => row.salePrice < 0 || row.listPrice < row.salePrice)) issues.push('Her varyantta liste fiyatı satış fiyatından küçük olamaz.')
  // Owner, 10 Nov 2026 ("0 olmayacak onlarda"): a variant's list and sale price are above 0, like the card's.
  if (rows.some(row => !(row.salePrice > 0) || !(row.listPrice > 0))) issues.push('Her varyantta liste ve satış fiyatı 0\'dan büyük olmalı.')
  // A card none of whose variants has a desi opens with the field empty (no guessed 1) and may be saved so.
  if (!(input.editing && input.initialDesi === 0 && !form.desi.trim()) && (!form.desi.trim() || parseProductDesi(form.desi) <= 0)) issues.push(desiIssueText(form.desi))
  if (input.calculateDesi && measureUnreadable(form)) issues.push(unreadableMeasureMessage)
  if (productDesiTooLarge(form.desi)) issues.push(productDesiTooLargeMessage)
  const warranty = warrantyIssue(form)
  if (warranty) issues.push(warranty)
  if (!isProductDeliveryDays(form.deliveryDays)) issues.push(deliveryDaysIssue)
  if (requireCompleteCatalog && requirePublicationReadiness && input.selectedChannels.length) {
    if (!form.brandId) issues.push('Yayınlamak için marka zorunludur.');
    if (!form.modelCode.trim()) issues.push('Yayınlamak için model kodu zorunludur.')
    if (form.modelCode.trim().length > 40 && input.selectedChannels.some(channel => shortModelCodePlatforms[channel.platformCode])) issues.push('Trendyol için model kodu en fazla 40 karakter olabilir.');
    const shortTitles = [...new Set(input.selectedChannels.flatMap(channel => shortTitlePlatforms[channel.platformCode] ?? []))]
    if (shortTitles.length && form.title.trim().length > 100) issues.push(`${shortTitles.join(' ve ')} için ürün adı en fazla 100 karakter olabilir.`)
    const publicMediaUrls = publicProductMediaUrls(publicationMediaRefs)
    const hasLocalPublicationMedia = input.mediaFileCount > 0 || publicationMediaRefs.some(isStoredProductMediaUrl)
    if (!publicMediaUrls.length && !hasLocalPublicationMedia) issues.push('Yayınlamak için en az bir ürün görseli ekleyin.')
    if (publicMediaUrls.some(url => !url.startsWith('https://'))) issues.push('Tüm görsel adresleri HTTPS olmalıdır.')
    if (rows.some(row => !row.barcode.trim() || !/^[a-zA-Z0-9._-]+$/.test(row.barcode.trim()))) issues.push('Yayınlamak için her varyantta geçerli ve benzersiz barkod zorunludur.')
    for (const channel of input.selectedChannels) {
      const listPrice = readMoneyField(channelFieldKey(channel.id, 'listPrice'), channel.draft.listPrice); const salePrice = readMoneyField(channelFieldKey(channel.id, 'salePrice'), channel.draft.salePrice)
      if (!Number.isFinite(listPrice) || !Number.isFinite(salePrice) || salePrice <= 0 || listPrice < salePrice) issues.push(`${channel.name} için liste fiyatı satış fiyatından küçük olamaz; satış fiyatı sıfırdan büyük olmalıdır.`)
    }
  }
  return issues
}

// What empty required fields do to a press (owner, 10–11 Nov 2026): Taslak Olarak Kaydet ignores them; Kaydet / Ürünü
// Oluştur on a new card or a draft keeps the card as a draft; every other save (a card on sale or closed, publishing, a
// platform update) stops until they are filled.
export function requiredFieldsOutcome(missing: readonly RequiredEditorField[], options: { explicitDraft: boolean; plainSave: boolean; draftAllowed: boolean }) {
  const counted = options.explicitDraft ? [] : [...missing]
  const autoDraft = counted.length > 0 && options.plainSave && options.draftAllowed
  return { missing: counted, autoDraft, stop: counted.length > 0 && !autoDraft }
}
