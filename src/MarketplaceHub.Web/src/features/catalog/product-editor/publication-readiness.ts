import type { ApiAnswer } from '../../../shared/api/api-answer'
import type { QueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { cleanOptionValue, isColorOptionName, isVariantOptionName, isWebColorOptionName, normalizeVariantOptionName, variantOptionEntries, type Attribute, type MarketplaceConnection, type Product, type Variant } from '../shared'
import {
  classifyPublicationAttributeIssues,
  fixableValueMappings,
  type PublicationAttributeIssue,
  type PublicationAttributeIssues,
  type PublicationAttributeSelection,
  type PublicationMappingReference,
  type PublicationValueReferenceSet
} from '../publication-attribute-readiness'
import { publicationReadinessFailureDetail, readPublicationReadinessSource } from '../publication-readiness-error'
import { matchingVariantOptionValues, normalizeVariantOptionValue, parseVariantOptionSignature } from '../variant-option-matching'
import { queryKeys } from '../../../shared/api/query-keys'
import { savedAttributeText } from './editor-number'
import { attributeGapField, type PublicationProductGap } from './publication-product-gaps'
import { publishGapIssues, type PublishGapIssue } from './publish-gap-issues'
import { savedVariantsWithoutPicture } from '../variant-pictures'

// The publish step's readiness check, in one place: the editor's cards run it on the form, the product list's bulk
// publish runs it on each selected record (publicationReadinessDraftFromProduct fills the same input the editor's form
// holds right after it opened that record), so both screens list the same gaps for the same product.

type CategoryRequirementAnswer = ApiAnswer<'getCatalogCategoriesByIdAttributeRequirements'>[number]
// CONTRACT: the API declares a requirement's role as a string; CategoryRequirementRoles writes ATTRIBUTE or OPTION.
export type CategoryRequirement = Omit<CategoryRequirementAnswer, 'role' | 'attribute'> & { role: 'ATTRIBUTE' | 'OPTION'; attribute: Attribute }

// The category's requirements as the editor reads them. A role the panel does not know is read as ATTRIBUTE, an
// ordinary field: a required one still asks for its value and blocks the send, instead of being dropped from the form.
export function readCategoryRequirements(rows: ApiAnswer<'getCatalogCategoriesByIdAttributeRequirements'>): CategoryRequirement[] {
  return rows.map(row => ({ ...row, role: row.role === 'OPTION' ? 'OPTION' : 'ATTRIBUTE' }))
}

export function isOptionAttribute(attribute: Pick<Attribute, 'code' | 'name' | 'roles'>) {
  const normalizedName = normalizeVariantOptionName(attribute.name)
  return attribute.code.trim().toLocaleLowerCase('tr-TR').startsWith('option-')
    || attribute.roles?.some(role => role.toLocaleUpperCase('tr-TR') === 'OPTION') === true
    || isVariantOptionName(normalizedName)
}

export function isOptionRequirement(requirement: CategoryRequirement) {
  return requirement.role === 'OPTION' || isOptionAttribute(requirement.attribute)
}

export function optionSignatureFromOptions(options: Record<string, string>) {
  return Object.entries(options)
    .filter(([, value]) => value.trim())
    .map(([name, value]) => `${name}:${cleanOptionValue(value)}`)
    .join('_')
}

// The parts of a variant row the checks read.
export type ReadinessRow = { optionSignature: string; options: Record<string, string>; attributeValueIds: Record<string, string>; barcode: string }

export function rowOptionValue(row: Pick<ReadinessRow, 'options' | 'optionSignature'>, group: { name: string }) {
  const groupName = normalizeVariantOptionName(group.name)
  const optionRank = (name: string) => {
    const normalized = normalizeVariantOptionName(name)
    if (normalized === groupName) return 3
    if (!isColorOptionName(name) || !isColorOptionName(group.name)) return -1
    return isWebColorOptionName(name) ? 1 : 2
  }
  const options = [
    ...Object.entries(row.options).map(([name, value]) => ({ name, value })),
    ...parseVariantOptionSignature(row.optionSignature)
  ]
  return options
    .filter(option => option.value.trim())
    .sort((left, right) => optionRank(right.name) - optionRank(left.name))
    .find(option => optionRank(option.name) >= 0)?.value ?? ''
}

// A card's own pictures in its strip's order: the API's mediaUrls (CatalogFamilyMedia.StripUrls: the product-level rows
// by SortOrder, the order the owner arranged and saved, then the pictures only variants hold). Never rebuilt colour by
// colour from the variants' pictures: a picture every colour shares, such as a size chart uploaded last, then came
// back after the first colour's pictures (owner, RYP007, 6.11.2026). A variant picture the list lacks goes after it.
// Only the card's own variants count (ownerProductId): the edit page gets the whole model's variants, and the other
// colours' pictures read as the card's own made the save put a new upload right after the card's own pictures, ahead of
// the other colours it stood behind, and let the next save copy every colour's pictures onto the card (owner,
// MZ051BYC, 11.11.2026).
export function orderMediaUrlsByVariants(variants: Variant[], productMediaUrls: string[], primaryImageUrl: string | null, hasCustomMediaOrder = false, ownerProductId?: string) {
  if (hasCustomMediaOrder) return [...productMediaUrls]
  if (ownerProductId) variants = variants.filter(variant => !variant.productId || variant.productId === ownerProductId)
  const ordered: string[] = []
  const seen = new Set<string>()
  const add = (url: string | null | undefined) => {
    const normalized = url?.trim()
    if (!normalized) return
    const key = normalized.toLocaleLowerCase('tr-TR')
    if (seen.has(key)) return
    seen.add(key)
    ordered.push(normalized)
  }

  for (const url of productMediaUrls) add(url)
  for (const variant of variants) for (const url of variant.mediaUrls ?? []) add(url)
  add(primaryImageUrl)
  return ordered
}

// The category's requirements as the editor groups them.
export function publicationRequirementSets(allRequirements: CategoryRequirement[]) {
  // A category requirement is usable in the product editor when its mapped local attribute has active values or the
  // marketplace accepts a custom value.
  const mappedRequirements = allRequirements.filter(item => item.attribute.values.length > 0 || item.allowsCustomValue)
  const colorOptionRequirement = mappedRequirements.find(item => !isWebColorOptionName(item.attribute.name) && isColorOptionName(item.attribute.name) && isOptionRequirement(item))
  // Web Color is backed by the local Renk option: the explicit category mapping marker first, else Renk.
  const webColorRequirement = mappedRequirements.find(item => (item.isWebColor === true || isWebColorOptionName(item.attribute.name)) && item.attribute.values.length > 0) ?? colorOptionRequirement
  const optionRequirements = mappedRequirements.filter(item => !isWebColorOptionName(item.attribute.name) && isOptionRequirement(item)).slice(0, 2)
  return { mappedRequirements, colorOptionRequirement, webColorRequirement, optionRequirements }
}

// What the checks read of the editor's form.
export type PublicationReadinessDraft = {
  title: string
  description: string
  brandId: string
  modelCode: string
  barcode: string
  categoryId: string
  automaticBarcodeGeneration: boolean
  mediaCount: number
  // Variants that would go to the marketplaces with no picture (variantHasPicture, variant-pictures.ts: no picture of their own
  // and none on their colour card), of the editor's rows or of a saved record's model; undefined when unknown.
  variantsWithoutMedia?: number
  variantAttributeIds: string[]
  variantRows: ReadinessRow[]
  attributeSelections: Record<string, string[]>
  attributeTextValues: Record<string, string>
  webColorAutoEnabled: boolean
  manualWebColorValueId: string
}
// The category requirements query as the editor sees it.
export type PublicationRequirementsState = { items: CategoryRequirement[]; isLoading: boolean; isError: boolean; isSuccess: boolean }
// `platforms`: the marketplaces the check is about (Web Color: Trendyol only); without it every marketplace reads it.
// `gaps`: the same finding field by field, for the bulk window's "Eksikleri Gider" list, which groups gaps by their cause.
export type PublicationProductCheck = {
  title: string; detail: string; ok: boolean; shopifyOk?: boolean; shopifyDetail?: string; platforms?: readonly string[]; gaps?: PublicationProductGap[]
}

export function sortRequirements(requirements: CategoryRequirement[] | undefined) {
  return (requirements ?? []).slice().sort((a, b) => a.displayOrder - b.displayOrder)
}

// Automatic Web Color, read the way the server builds it (ProductPublicationComposer): each variant's own Renk option
// names a catalog colour, and that colour's Web Color mapping goes with the variant. So the check passes when every
// variant row carries a Renk the catalog knows, whether or not the form's option group was synced (live 2026-11-02:
// MZ068BT showed "Web Color" as missing while all seven colours had verified mappings), and it names what the server
// would refuse: rows without a Renk, and Renk values with no catalog colour (sent without a Web Color, the server stops
// on REQUIRED_ATTRIBUTE_MISSING).
// Exported for the editor's save check too, so saving and the publish checks read Renk the same way (owner, 5 Nov 2026:
// a card whose rows all carry a Renk was refused on save because the form's option group was not synced).
export function autoWebColorIssues(draft: Pick<PublicationReadinessDraft, 'variantRows' | 'variantAttributeIds' | 'attributeSelections'>, colorOptionRequirement: CategoryRequirement | undefined): string[] {
  const syncHint = 'Web Color otomatik aktarımı için Renk seçeneğini eşitleyip değer seçin.'
  if (!colorOptionRequirement) return [syncHint]
  const colorId = colorOptionRequirement.attributeId
  if (!draft.variantRows.length)
    return draft.variantAttributeIds.includes(colorId) || (draft.attributeSelections[colorId]?.length ?? 0) > 0 ? [] : [syncHint]
  const colorOf = (row: ReadinessRow) => rowOptionValue(row, { name: colorOptionRequirement.attribute.name }).trim()
  const knows = (row: ReadinessRow) => Boolean(row.attributeValueIds[colorId])
    || colorOptionRequirement.attribute.values.some(value => normalizeVariantOptionValue(value.value) === normalizeVariantOptionValue(colorOf(row)))
  const withoutColor = draft.variantRows.filter(row => !row.attributeValueIds[colorId] && !colorOf(row))
  if (withoutColor.length) return [`Web Color otomatik aktarımı için ${withoutColor.length} varyantta Renk seçilmemiş.`]
  const unknown = [...new Set(draft.variantRows.filter(row => !knows(row)).map(colorOf))]
  return unknown.length ? [`Web Color için katalogda karşılığı olmayan renk: ${unknown.join(', ')}.`] : []
}

export function publicationProductChecks(draft: PublicationReadinessDraft, requirements: PublicationRequirementsState): PublicationProductCheck[] {
  const allRequirements = requirements.items
  const { mappedRequirements, colorOptionRequirement, webColorRequirement, optionRequirements } = publicationRequirementSets(allRequirements)
  const { variantRows, variantAttributeIds, attributeSelections, attributeTextValues } = draft
  const hasBarcodeData = variantRows.length ? variantRows.every(row => row.barcode.trim()) : draft.automaticBarcodeGeneration ? Boolean(draft.modelCode.trim()) : Boolean(draft.barcode.trim())
  const hasBasicProductData = Boolean(draft.title.trim() && draft.description.trim() && draft.brandId && draft.modelCode.trim() && hasBarcodeData)
  const mediaCount = draft.mediaCount
  const hasProductMedia = mediaCount > 0
  const hasVariantData = variantAttributeIds.length === 0 || variantRows.length > 0
  const rowHasRequirementValue = (row: ReadinessRow, requirement: CategoryRequirement) => Boolean(row.attributeValueIds[requirement.attributeId]) || Boolean(rowOptionValue(row, { name: requirement.attribute.name }).trim())
  const attributeGap = (requirement: CategoryRequirement, problem: PublicationProductGap['problem'], detail: string): PublicationProductGap =>
    ({ field: attributeGapField(requirement.attributeId), label: requirement.attribute.name, problem, detail })
  const isMapped = (requirement: CategoryRequirement) => mappedRequirements.some(item => item.attributeId === requirement.attributeId)
  const requiredValueGap = (requirement: CategoryRequirement): PublicationProductGap[] => {
    const name = requirement.attribute.name
    if (variantAttributeIds.includes(requirement.attributeId))
      return variantRows.length && variantRows.every(row => rowHasRequirementValue(row, requirement)) ? [] : [attributeGap(requirement, 'variants', `${name} tüm varyantlarda seçilmelidir.`)]
    const filled = (attributeSelections[requirement.attributeId]?.length ?? 0) || Boolean((attributeTextValues[requirement.attributeId] ?? '').trim())
    return filled ? [] : [attributeGap(requirement, 'empty', `${name} zorunludur.`)]
  }
  const optionGap = (requirement: CategoryRequirement): PublicationProductGap[] => {
    const name = requirement.attribute.name
    const selected = attributeSelections[requirement.attributeId]?.length ?? 0
    const represented = variantRows.some(row => rowHasRequirementValue(row, requirement))
    if (!selected && !represented) return [attributeGap(requirement, 'empty', `${name} için seçenek değeri seçilmemiş.`)]
    const incomplete = variantAttributeIds.includes(requirement.attributeId) && (!variantRows.length || variantRows.some(row => !rowHasRequirementValue(row, requirement)))
    return incomplete ? [attributeGap(requirement, 'variants', `${name} seçenekleri varyant satırlarına aktarılmamış.`)] : []
  }
  const requiredFields = allRequirements.filter(requirement => !isOptionRequirement(requirement) && requirement.isRequired)
  const categoryValidationIssues: PublicationProductGap[] = !draft.categoryId
    ? [{ field: 'category', label: 'Kategori', problem: 'empty', detail: 'Kategori seçilmedi.', shopify: true }]
    : requirements.isLoading
      ? [{ field: 'category', label: 'Kategori Özellikleri', problem: 'unread', detail: 'Kategori özellikleri kontrol ediliyor.' }]
      : requirements.isError
        ? [{ field: 'category', label: 'Kategori Özellikleri', problem: 'unread', detail: 'Kategori özellikleri alınamadı.' }]
        : [
          ...requiredFields.filter(requirement => !isMapped(requirement)).map(requirement => attributeGap(requirement, 'setup', `${requirement.attribute.name} kategori özelliği eşleştirilmemiş.`)),
          ...mappedRequirements.filter(requirement => !isOptionRequirement(requirement) && requirement.isRequired && requirement.attributeId !== webColorRequirement?.attributeId).flatMap(requiredValueGap)
        ]
  const optionValidationIssues: PublicationProductGap[] = !draft.categoryId || !requirements.isSuccess ? [] : [
    ...allRequirements.filter(requirement => isOptionRequirement(requirement) && !isWebColorOptionName(requirement.attribute.name) && !isMapped(requirement))
      .map(requirement => attributeGap(requirement, 'setup', `${requirement.attribute.name} seçenek eşleştirmesi eksik.`)),
    ...optionRequirements.flatMap(optionGap)
  ]
  const webColorGap = (problem: PublicationProductGap['problem'], detail: string): PublicationProductGap => ({ field: 'webColor', label: 'Web Color', problem, detail })
  const webColorValidationIssues: PublicationProductGap[] = !draft.categoryId || !requirements.isSuccess ? [] : !webColorRequirement
    ? [webColorGap('setup', 'Web Color için kategori özelliği eşleştirilmemiş.')]
    : draft.webColorAutoEnabled
      ? autoWebColorIssues(draft, colorOptionRequirement).map(detail => ({ ...webColorGap('variants', detail), ...(colorOptionRequirement ? { opens: attributeGapField(colorOptionRequirement.attributeId) } : {}) }))
      : !draft.manualWebColorValueId ? [webColorGap('empty', 'Manuel Web Color için katalog rengi seçin.')]
        : webColorRequirement.attribute.values.some(value => value.id === draft.manualWebColorValueId) ? [] : [webColorGap('empty', 'Manuel Web Color değeri geçerli değil.')]
  // Web Color is a Trendyol field (no other marketplace's API has it): its check is a check of its own that only the
  // Trendyol cards read, so it never blocks Hepsiburada, N11, Pazarama or PttAVM.
  const catalogValidationIssues = [...categoryValidationIssues, ...optionValidationIssues]
  const catalogValidationDetail = catalogValidationIssues.length ? catalogValidationIssues.map(gap => gap.detail).join(' ') : 'Kategori özellikleri ve seçenekler yayınlamaya hazır.'
  const basicGap = (field: string, label: string, shopify = false): PublicationProductGap => ({ field, label, problem: 'empty', detail: `${label} boş.`, shopify })
  const basicProductGaps = [
    !draft.title.trim() && basicGap('title', 'Ürün Adı', true),
    !draft.description.trim() && basicGap('description', 'Açıklama', true),
    !draft.brandId && basicGap('brandId', 'Marka'),
    !draft.modelCode.trim() && basicGap('modelCode', 'Model Kodu'),
    !hasBarcodeData && basicGap('barcode', 'Barkod')
  ].filter((gap): gap is PublicationProductGap => Boolean(gap))
  return [
    {
      title: 'Temel Ürün Verileri',
      detail: hasBasicProductData ? 'İsim, açıklama, marka, model ve barkod bilgileri eksiksiz.' : `Eksik alanlar: ${basicProductGaps.map(gap => gap.label.toLocaleLowerCase('tr-TR')).join(', ')}.`,
      ok: hasBasicProductData,
      gaps: basicProductGaps,
      shopifyOk: Boolean(draft.title.trim() && draft.description.trim()),
      shopifyDetail: 'Shopify ürünü için ad ve açıklama gereklidir.'
    },
    {
      title: 'Görsel Kalitesi',
      detail: hasProductMedia ? `${mediaCount} adet ürün görseli eklendi.${mediaCount > 8 ? ' Trendyol için sıralamadaki ilk 8 görsel kullanılır.' : ''}` : 'En az bir yüksek çözünürlüklü görsel ekleyin.',
      ok: hasProductMedia,
      gaps: [{ field: 'images', label: 'Ürün Görseli', problem: 'empty', detail: 'Ürün görseli yok.', shopify: true }],
      shopifyOk: hasProductMedia,
      shopifyDetail: 'Shopify yayını için en az bir geçerli HTTPS görseli gerekir.'
    },
    {
      title: 'Varyant Bilgileri',
      detail: hasVariantData ? 'Varyant yapısı yayınlanmaya hazır.' : 'Seçilen seçenekler için varyant satırlarını oluşturun.',
      ok: hasVariantData,
      gaps: [{ field: 'variants', label: 'Varyantlar', problem: 'variants', detail: 'Varyant satırları oluşturulmamış.', shopify: true }],
      shopifyOk: hasVariantData,
      shopifyDetail: 'Shopify yayını için en az bir stok kodlu varyant oluşturun.'
    },
    {
      title: 'Kategori ve Seçenekler',
      detail: catalogValidationDetail,
      ok: catalogValidationIssues.length === 0,
      gaps: catalogValidationIssues,
      shopifyOk: Boolean(draft.categoryId),
      shopifyDetail: 'Shopify yayını için ürün kategorisi seçilmeli ve Eşleştirmeler › Kategori Eşleme › Shopify sekmesinde bir ürün türüyle eşlenmelidir.'
    },
    ...(
      draft.variantsWithoutMedia ? [
        {
          title: 'Varyant Görselleri',
          detail: `${draft.variantRows.length} varyanttan ${draft.variantsWithoutMedia} tanesinin hiç görseli yok: kendine atanmış görseli de, renk kartında görsel de yok. Görsel yükleyin veya “Seçeneklere görsel ata” ile atayın.`,
          ok: false,
          gaps: [{ field: 'variantImages', label: 'Varyant Görselleri', problem: 'variants' as const, detail: 'Varyant görseli yok.' }],
          shopifyOk: true,
          shopifyDetail: 'Shopify yayını varyant görseli olmadan da yapılır.'
        }
      ] : [
        ]
    ),
    {
      title: 'Web Color',
      detail: webColorValidationIssues.length ? webColorValidationIssues.map(gap => gap.detail).join(' ') : 'Web Color yayınlamaya hazır.',
      ok: webColorValidationIssues.length === 0,
      gaps: webColorValidationIssues,
      platforms: ['TRENDYOL']
    }
  ]
}

export function publicationAttributeSelectionsFor(draft: PublicationReadinessDraft, allRequirements: CategoryRequirement[]): PublicationAttributeSelection[] {
  const { webColorRequirement } = publicationRequirementSets(allRequirements)
  return allRequirements.map(requirement => {
    const valueIds = new Set(draft.attributeSelections[requirement.attributeId] ?? [])
    let hasCustomValue = Boolean((draft.attributeTextValues[requirement.attributeId] ?? '').trim())
    for (const row of draft.variantRows) {
      const optionValue = rowOptionValue(row, { name: requirement.attribute.name }).trim()
      const matchedValue = optionValue
        ? requirement.attribute.values.find(value => normalizeVariantOptionValue(value.value) === normalizeVariantOptionValue(optionValue))
        : undefined
      const rowValueId = row.attributeValueIds[requirement.attributeId] ?? matchedValue?.id
      if (rowValueId) valueIds.add(rowValueId)
      else if (optionValue && isOptionRequirement(requirement)) hasCustomValue = true
    }
    const usesManualWebColor = requirement.attributeId === webColorRequirement?.attributeId && !draft.webColorAutoEnabled
    if (usesManualWebColor) {
      valueIds.clear()
      if (draft.manualWebColorValueId) valueIds.add(draft.manualWebColorValueId)
      hasCustomValue = false
    }
    return {
      attributeId: requirement.attributeId,
      name: requirement.attribute.name,
      isRequired: requirement.isRequired,
      values: [...valueIds].map(id => ({ id, label: requirement.attribute.values.find(value => value.id === id)?.value ?? '' })),
      hasCustomValue
    }
  })
}

// The editor's form right after it opened a saved record and its category requirements came in: the seed, the inferred
// option selections and the saved Web Color choice (ProductEditorPages seedForm and the two effects after it).
export function publicationReadinessDraftFromProduct(product: Product, allRequirements: CategoryRequirement[]): PublicationReadinessDraft {
  const primary = product.variants[0]
  const { webColorRequirement, optionRequirements } = publicationRequirementSets(allRequirements)
  const selected: Record<string, string[]> = {}; const typed: Record<string, string> = {}
  for (
    const attribute of product.attributes ?? []
  ) {
    if (attribute.valueId) selected[attribute.attributeId] = [...(selected[attribute.attributeId] ?? []), attribute.valueId];
    else { const text = savedAttributeText(attribute); if (text != null) typed[attribute.attributeId] = text }
  }
  let variantRows: ReadinessRow[] = product.variants.map(variant => {
    const options = Object.fromEntries(variantOptionEntries(variant).map(option => [option.name, option.value]))
    const attributeValueIds = Object.fromEntries((variant.attributes ?? []).flatMap(attribute => attribute.valueId ? [[attribute.attributeId, attribute.valueId] as const] : []))
    return { optionSignature: optionSignatureFromOptions(options) || (variant.optionSignature && variant.optionSignature !== '-' ? variant.optionSignature : 'Tek Ürün'), options, attributeValueIds, barcode: variant.barcode ?? '' }
  })
  let variantAttributeIds: string[] = []
  if (allRequirements.length) {
    const inferred: Record<string, string[]> = {}
    for (const requirement of optionRequirements) {
      const valuesInVariants = product.variants.flatMap(variant => variantOptionEntries(variant)
        .filter(option => normalizeVariantOptionName(option.name) === normalizeVariantOptionName(requirement.attribute.name))
        .map(option => option.value))
      const ids = matchingVariantOptionValues(requirement.attribute.values, valuesInVariants).map(value => value.id)
      if (ids.length) inferred[requirement.attributeId] = ids
    }
    Object.assign(selected, inferred)
    variantAttributeIds = Object.keys(inferred)
    variantRows = product.variants.map((source, index) => {
      const options = Object.fromEntries(variantOptionEntries(source).map(option => [option.name, option.value]))
      const attributeValueIds = Object.fromEntries(optionRequirements.flatMap(requirement => {
        const option = variantOptionEntries(source).find(item => normalizeVariantOptionName(item.name) === normalizeVariantOptionName(requirement.attribute.name))
        const value = matchingVariantOptionValues(requirement.attribute.values, option ? [option.value] : [])[0]
        return value ? [[requirement.attributeId, value.id]] : []
      }))
      return { ...variantRows[index], optionSignature: optionSignatureFromOptions(options) || (source.optionSignature && source.optionSignature !== '-' ? source.optionSignature : variantRows[index].optionSignature), options, attributeValueIds }
    })
  }
  const savedManualColor = webColorRequirement ? product.trendyolWebColorValueId ?? '' : ''
  return {
    title: product.title,
    description: product.description ?? '',
    brandId: product.brandId ?? '',
    modelCode: primary?.modelCode ?? product.modelCode ?? '',
    barcode: primary?.barcode ?? '',
    categoryId: product.categoryId ?? '',
    automaticBarcodeGeneration: false,
    variantsWithoutMedia: savedVariantsWithoutPicture(product).length,
    // The form keeps the URLs as one text and splits it the same way.
    mediaCount: orderMediaUrlsByVariants(product.variants, product.mediaUrls ?? [], product.primaryImageUrl, product.hasCustomMediaOrder, product.id).join('\n').split(/\r?\n|[;|]/).map(item => item.trim()).filter(Boolean).length,
    variantAttributeIds,
    variantRows,
    attributeSelections: selected,
    attributeTextValues: typed,
    webColorAutoEnabled: !savedManualColor,
    manualWebColorValueId: savedManualColor
  }
}

type ReadinessConnection = Pick<MarketplaceConnection, 'id' | 'platformCode'>

export function publicationReadinessQueryKey(connectionId: string, categoryId: string, selectedAttributes: PublicationAttributeSelection[]) {
  return queryKeys.publicationAttributeReadiness(connectionId, categoryId, selectedAttributes)
}

// One read of the mapping check, cached in the query client under the check's own prefix: the editor's cards (one
// run per form state, so a few runs while the form settles), the bulk check and its rechecks share it, so each request
// goes once. It sits under ['publication-attribute-readiness'], so every save that invalidates the check marks these
// reads stale too and the next run reads what was saved.
export function publicationReadinessSourceKey(connectionId: string, source: string, ...parts: string[]) {
  return queryKeys.publicationAttributeReadiness('source', connectionId, source, ...parts)
}

// A batch read of several fields of one marketplace category (attributeIds=a,b,c); `connectionId` is already encoded.
export function attributeValueBatchPath(path: string, connectionId: string, categoryScope: string, attributeIds: string[], withCategory: boolean) {
  return `${path}?connectionId=${connectionId}${withCategory ? `&categoryExternalId=${encodeURIComponent(categoryScope)}` : ''}&attributeIds=${attributeIds.map(encodeURIComponent).join(',')}`
}

// The marketplaces whose publication fills every field a panel attribute is mapped to (Hepsiburada, N11 and Pazarama
// composers; owner, 17 Dec 2026). Trendyol sends one field per attribute, plus Web Color.
const fillsEveryMappedField: Readonly<Record<string, true>> = { HEPSIBURADA: true, N11: true, PAZARAMA: true }
// Trendyol's publication leaves out a value of an optional field that has no current value mapping instead of refusing the card
// (ProductPublicationComposer LeftOutAssignments; owner, 19 Dec 2026): the check warns in yellow and lets it go.
const leavesOutUnmappedOptionalValues: Readonly<Record<string, true>> = { TRENDYOL: true }

// How a marketplace's publication sends a panel attribute's values, as the mapping check needs it: the same flags for the
// editor's card, the bulk check and the test that holds the check and the server's composers to one rule
// (publication-value-rule.test.ts).
export function publicationAttributeRules(platformCode: string) {
  const platform = platformCode.trim().toUpperCase()
  return {
    // N11 sends an unmapped value of a free-text field (Boy: Regular) as its own text (N11ProductPublicationComposer).
    sendsUnmappedValuesAsFreeText: platform === 'N11',
    sendsEveryMappedField: fillsEveryMappedField[platform] === true,
    leavesOutUnmappedOptionalValues: leavesOutUnmappedOptionalValues[platform] === true
  }
}

// The card's mapping check: category mapping, the marketplace's required attributes and the value mappings of what the
// product uses. `cardName` names the marketplace in the messages.
// `categoryName` names the panel category in the "not mapped" gap.
export async function loadPublicationAttributeIssues(
  client: QueryClient,
  connection: ReadinessConnection,
  cardName: string,
  categoryId: string,
  selectedAttributes: PublicationAttributeSelection[],
  categoryName = ''
): Promise<PublicationAttributeIssues> {
  const connectionId = encodeURIComponent(connection.id)
  const cached = <T,>(source: string, parts: string[], load: () => Promise<T>) => client.fetchQuery({ queryKey: publicationReadinessSourceKey(connection.id, source, ...parts), queryFn: load, staleTime: 15_000, retry: false })
  const categoryMapping = await readPublicationReadinessSource(
    'Kategori eşlemesi',
    () => cached('category-mapping', [categoryId], () => hubApi<ApiAnswer<'getMappingsCategoriesByLocalId'>>(`/mappings/categories/${categoryId}?connectionId=${connectionId}`))
  )
  if (!categoryMapping || categoryMapping.status !== 'VERIFIED') {
    return {
      requiredIssues: [{ attribute: 'Kategori eşlemesi', detail: `${categoryName ? `${categoryName} kategorisinin` : 'Ürün kategorisinin'} ${cardName} karşılığı seçilmemiş; kategoriyi eşleyin.` }],
      optionalWarnings: [],
      categoryMapping: 'missing'
    }
  }

  // Only the mapped category's row of the list (with the list's snapshot id): the whole tree is 1.3 MB on Trendyol.
  const categoryScope = categoryMapping.externalId
  const categoryReferences = await readPublicationReadinessSource(
    `${cardName} kategori listesi`,
    () => cached('reference-category', [categoryScope], () => hubApi<ApiAnswer<'getReferenceDataCategories'>>(`/reference-data/categories?connectionId=${connectionId}&externalId=${encodeURIComponent(categoryScope)}`))
  )
  const mappedCategory = categoryReferences.items.find(item => item.externalId === categoryScope && item.isActive && item.isLeaf)
  if (categoryMapping.snapshotId !== categoryReferences.snapshotId || !mappedCategory) {
    return { requiredIssues: [{ attribute: 'Kategori eşlemesi', detail: `${cardName} kategori eşlemesi güncel değil; kategori eşlemesini yenileyin.` }], optionalWarnings: [], categoryMapping: 'stale', savedCategoryId: categoryScope }
  }
  // PttAVM has no attribute service and Shopify maps product types only (the type is the whole category mapping).
  if (['PTTAVM', 'SHOPIFY'].includes(connection.platformCode.trim().toUpperCase())) return { requiredIssues: [], optionalWarnings: [], categoryScope, categoryScopeName: mappedCategory.name, categoryScopePath: mappedCategory.path ?? undefined }

  const [attributeReferences, attributeMappings, attributeDefaults] = await Promise.all([
    readPublicationReadinessSource(
      `${cardName} kategori özellik listesi`,
      () => cached('reference-attributes', [categoryScope], () => hubApi<ApiAnswer<'getReferenceDataCategoriesByExternalIdAttributes'>>(`/reference-data/categories/${encodeURIComponent(categoryScope)}/attributes?connectionId=${connectionId}`))
    ),
    readPublicationReadinessSource(
      'Yerel kategori özellik eşlemeleri',
      () => cached('attribute-mappings', [categoryScope], () => hubApi<ApiAnswer<'getMappingsAttributes'>>(`/mappings/attributes?connectionId=${connectionId}&scopeExternalId=${encodeURIComponent(categoryScope)}`))
    ),
    // Connection defaults (e.g. Menşei = TR) cover required attributes the product leaves empty.
    cached('attribute-defaults', [], () => hubApi<ApiAnswer<'getConnectionsByConnectionIdAttributeDefaults'>>(`/connections/${connectionId}/attribute-defaults`)).catch((): ApiAnswer<'getConnectionsByConnectionIdAttributeDefaults'> => [])
  ])
  const selectedIds = new Set(selectedAttributes.map(item => item.attributeId))
  const currentMappings = attributeMappings.filter(mapping => mapping.status === 'VERIFIED' && mapping.snapshotId === attributeReferences.snapshotId)
  const selectedExternalIds = [...new Set(currentMappings.filter(mapping => selectedIds.has(mapping.localId)).map(mapping => mapping.externalId))].sort()
  // Every field's value mappings and value list in one read each (by field id) instead of two reads per field. A field
  // whose value list was never fetched is missing from the answer and reads as an empty list.
  const [valueMappingsByField, valueListsByField] = selectedExternalIds.length ? await Promise.all([
    readPublicationReadinessSource(
      'Yerel özellik değer eşlemeleri',
      () => cached(
        'attribute-value-mappings',
        [categoryScope, ...selectedExternalIds],
        () => hubApi<Record<string,
        PublicationMappingReference[]>>(attributeValueBatchPath('/mappings/attribute-values/batch', connectionId, categoryScope, selectedExternalIds, true))
      )
    ),
    readPublicationReadinessSource(
      `${cardName} özellik değer listeleri`,
      () => cached(
        'reference-attribute-values',
        [categoryScope, ...selectedExternalIds],
        () => hubApi<Record<string,
        {
          snapshotId: string;
          items: Array<{ externalId: string; name?: string; isActive: boolean }>
        }>>(attributeValueBatchPath(
          `/reference-data/categories/${encodeURIComponent(categoryScope)}/attribute-values`,
          connectionId,
          categoryScope,
          selectedExternalIds,
          false
        ))
      )
    )
  ]) : [{}, {}]
  const valueReferencesByAttribute: Record<string, PublicationValueReferenceSet> = Object.fromEntries(selectedExternalIds.map(externalAttributeId => {
    const references = valueListsByField[externalAttributeId] ?? { snapshotId: '', items: [] }
    return [externalAttributeId, { snapshotId: references.snapshotId, items: references.items, mappings: valueMappingsByField[externalAttributeId] ?? [] }] as const
  }))
  // N11 fills its brand attribute (id 1) from the product brand, so it needs no mapping.
  const brandAttributeIds = connection.platformCode.trim().toUpperCase() === 'N11' ? ['1'] : []
  const result = classifyPublicationAttributeIssues({
    defaultedAttributeIds: [...attributeDefaults.map(item => item.externalAttributeId), ...brandAttributeIds],
    ...publicationAttributeRules(connection.platformCode),
    selectedAttributes,
    remoteAttributes: attributeReferences.items,
    attributeSnapshotId: attributeReferences.snapshotId,
    attributeMappings,
    platformName: cardName,
    valueReferencesByAttribute
  })
  const valueGapFields = [...new Set(fixableValueMappings(result).map(fix => fix.externalAttributeId))]
  const missingValueLists = valueGapFields.filter(id => !valueListsByField[id])
  const valueLists = Object.fromEntries(valueGapFields.flatMap(id => valueListsByField[id] ? [[id, valueListsByField[id].items]] : []))
  return {
    ...result, categoryScope, categoryScopeName: mappedCategory.name, categoryScopePath: mappedCategory.path ?? undefined,
    ...(missingValueLists.length ? { missingValueLists } : {}), ...(missingValueLists.length < valueGapFields.length ? { valueLists } : {})
  }
}

// The card's product checks a marketplace needs (Shopify takes fewer; a check naming its marketplaces only those).
export function missingPublicationChecks(productChecks: PublicationProductCheck[], platformCode: string) {
  const platform = platformCode.trim().toUpperCase()
  const isShopify = platform === 'SHOPIFY'
  return productChecks
    .filter(check => !check.platforms || check.platforms.includes(platform))
    .filter(check => !(isShopify ? check.shopifyOk ?? check.ok : check.ok))
    .map(check => isShopify ? { ...check, detail: check.shopifyDetail ?? check.detail, gaps: check.gaps?.filter(gap => gap.shopify) } : check)
}

// The Shopify write permissions the server wants verified before it queues a publish (CatalogService
// HasShopifyPublicationEvidenceAsync, SHOPIFY_PUBLICATION_SCOPES_REQUIRED). The editor's card and the bulk check both
// read them through this key and turn them into gaps with `shopifyCapabilityIssues`, so the two agree.
export type ConnectionCapability = ApiAnswer<'getConnectionsByIdCapabilities'>[number]
export const requiredShopifyCapabilities = ['PRODUCT_WRITE', 'INVENTORY_WRITE', 'PUBLICATION_READ', 'PUBLICATION_WRITE'] as const
export function connectionCapabilitiesQueryKey(connectionId: string) {
  return queryKeys.capabilities(connectionId)
}
export function loadConnectionCapabilities(connectionId: string, signal?: AbortSignal) {
  return hubApi<ConnectionCapability[]>(`/connections/${connectionId}/capabilities`, { signal })
}
export function missingShopifyCapabilities(capabilities: ConnectionCapability[] | undefined) {
  if (!capabilities) return []
  return requiredShopifyCapabilities.filter(code => !capabilities.some(capability => capability.code === code && capability.supportLevel.toUpperCase() === 'SUPPORTED' && capability.verifiedForConnection))
}
// A Shopify card's connection gaps: the permissions not verified, or that they could not be read. Other platforms: none.
export function shopifyCapabilityIssues(platformCode: string, capabilities: ConnectionCapability[] | undefined, readFailed: boolean): Array<{ attribute: string; detail: string }> {
  if (platformCode.trim().toUpperCase() !== 'SHOPIFY') return []
  const missing = missingShopifyCapabilities(capabilities)
  return [
    ...(missing.length ? [{ attribute: 'Shopify API izinleri', detail: `Ürün göndermeden önce Entegrasyonlar bölümünde Shopify erişimini yeniden yetkilendirin ve ${missing.join(', ')} izinlerini doğrulayın.` }] : []),
    ...(readFailed ? [{ attribute: 'Shopify API izin kontrolü', detail: 'Shopify bağlantı izinleri okunamadı. Entegrasyonlar bölümünde bağlantıyı test edip izin kanıtlarını yenileyin.' }] : [])
  ]
}

// What keeps a card from publishing, one gap per field (publish-gap-issues.ts), in the card's order: the product checks, the
// connection's own gaps (the editor's Shopify permission checks), the mapping check's required gaps, or that the check itself
// failed. `attribute` is the field's name, what a chip and a row of the bulk window read.
export function publicationBlockingIssues(
  missingChecks: ReadonlyArray<Pick<PublicationProductCheck, 'title' | 'detail' | 'gaps'>>,
  connectionIssues: Array<{ attribute: string; detail: string }>,
  requiredMappingIssues: PublicationAttributeIssue[],
  mappingError: unknown,
  cardName: string
): PublishGapIssue[] {
  return publishGapIssues(missingChecks, connectionIssues, requiredMappingIssues,
    mappingError ? [{ attribute: `${cardName} özellik kontrolü`, detail: publicationReadinessFailureDetail(cardName, mappingError) }] : [])
}
