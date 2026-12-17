// What "Varyant Görsellerini Seç" and "Seçeneklere Görsel Ata" offer: the picture strip and its choices, the option groups whose
// values name the variants, each value's pictures and what a save puts on each row. The editor works them out from its form
// (use-editor-view.ts, use-variant-actions.ts); "Eksikleri Gider" of the bulk publish window from a saved model with no form
// (savedVariantMediaPicker), so both offer the same pictures in the same order and the same groups.
import { mediaImageKey, mediaStripRefs, mediaUrlsInPreferredOrder, uniqueMediaUrls } from '../product-media-editor'
import { formatColorOptionValue, mergeVariantOptionValues } from '../variant-option-matching'
import { variantMediaAssignmentKey, type VariantMediaAssignmentDrafts } from '../variant-media-assignments'
import { isColorOptionName, isWebColorOptionName, normalizeVariantOptionName, variantOptionEntries, type Product } from '../shared'
import { familySizeChartUrl } from './family-gallery-save'
import { mediaPickerLabel, mediaPickerRefs } from './media-picker-order'
import { sortOptionValues } from './option-value-order'
import { optionSignatureFromOptions, orderMediaUrlsByVariants, rowOptionValue, type CategoryRequirement } from './publication-readiness'
import { pinSizeChartLast, sizeChartKey } from './size-chart-order'
import type { ProductMediaOption } from './variant-media-options'
import type { VariantDraft, VariantMediaGroup } from './editor-types'
import { rowMatchesVariantMediaValue, sortVariantsAlphabetically } from './editor-helpers'

// What the windows read of a variant row.
export type VariantMediaRow = Pick<VariantDraft, 'key' | 'optionSignature' | 'options' | 'attributeValueIds' | 'mediaRefs'>
type MediaProduct = Pick<Product, 'familyOrderedMediaUrls' | 'familyMediaUrls' | 'familyMediaItems'>

// The strip's default order: the family's own order when a card has one, else each colour's product-level pictures, then the card's.
export function defaultFamilyMediaOrder(product: MediaProduct | null | undefined, mediaUrls: readonly string[]): string[] {
  if (product?.familyOrderedMediaUrls?.length) return product.familyOrderedMediaUrls
  const familyUrls = product?.familyMediaUrls ?? (product?.familyMediaItems ?? []).map(item => item.url)
  return [...familyUrls, ...mediaUrls]
}

// The Görseller strip: the pictures in the family's (or the user's) order without the ones leaving on the next save, new uploads where
// they stand, the size chart last. `visibleMediaUrls` are its pictures, `mediaStrip` its tiles ('url|…', 'file|<id>').
export function editorMediaStrip({ defaultOrder, mediaUrls, familyMediaOrder, pendingRemovalMediaKeys, mediaFileIds, mediaStripOrder, chartKey }: {
  defaultOrder: readonly string[]
  mediaUrls: readonly string[]
  familyMediaOrder: readonly string[]
  pendingRemovalMediaKeys: ReadonlySet<string>
  mediaFileIds: readonly string[]
  mediaStripOrder: readonly string[]
  chartKey: string | null
}) {
  // A picture the draft added by link (a size chart put in with "Kullan") shows even before the family lists know it.
  const visibleMediaUrls = pinSizeChartLast(mediaUrlsInPreferredOrder(uniqueMediaUrls([...defaultOrder, ...mediaUrls]), [...(familyMediaOrder.length ? familyMediaOrder : defaultOrder)])
    .filter(url => !pendingRemovalMediaKeys.has(mediaImageKey(url))), chartKey)
  const mediaStrip = pinSizeChartLast(mediaStripRefs(visibleMediaUrls, mediaFileIds, mediaStripOrder), chartKey)
  return { visibleMediaUrls, mediaStrip }
}

// In the strip's order (Görseller), new uploads where they stand and the size chart last, so Görsel 01, 02… are the same pictures in
// the same places as on the page (media-picker-order.ts). `extraUrls`: pictures a variant or the family holds that the strip lacks.
export function variantMediaChoices({ mediaStrip, extraUrls, mediaFiles, chartKey }: {
  mediaStrip: readonly string[]
  extraUrls: readonly string[]
  mediaFiles: ReadonlyArray<{ id: string; file: File }>
  chartKey: string | null
}): ProductMediaOption[] {
  return mediaPickerRefs(mediaStrip, extraUrls, chartKey)
    .flatMap((ref): Omit<ProductMediaOption, 'label'>[] => {
      if (!ref.startsWith('file|')) return [{ value: ref, url: ref.slice(4) }]
      const item = mediaFiles.find(file => file.id === ref.slice(5))
      return item ? [{ value: ref, file: item.file }] : []
    })
    .map((option, index) => ({ ...option, label: mediaPickerLabel(index, Boolean(option.file)) }))
}

// The option groups "Seçeneklere Görsel Ata" assigns by: the card's saved options, the category's option attributes and what the rows'
// option texts hold, merged by name (every colour name is "Renk"), each value once and in its own order.
export function variantMediaGroups({ productOptions, optionRequirements, attributeSelections, variantRows, removedVariantCount }: {
  productOptions: Product['options'] | undefined
  optionRequirements: readonly CategoryRequirement[]
  attributeSelections: Readonly<Record<string, readonly string[]>>
  variantRows: readonly VariantMediaRow[]
  removedVariantCount: number
}): VariantMediaGroup[] {
  const groups: VariantMediaGroup[] = []
  const groupsByName = new Map<string, VariantMediaGroup>()
  const hasPanelColorSource = (productOptions ?? []).some(option => isColorOptionName(option.label) && !isWebColorOptionName(option.label))
    || optionRequirements.some(item => isColorOptionName(item.attribute.name) && !isWebColorOptionName(item.attribute.name))
    || variantRows.some(row => variantOptionEntries(row).some(option => isColorOptionName(option.name) && !isWebColorOptionName(option.name)))
  const addGroup = (source: VariantMediaGroup) => {
    // Persisted options and stale attribute selections can still list values whose
    // variants were deleted; only offer values that some variant row still uses.
    const group = variantRows.length
      ? { ...source, values: source.values.filter(value => variantRows.some(row => rowMatchesVariantMediaValue(row, source, value))) }
      : source
    if (hasPanelColorSource && isWebColorOptionName(group.name)) return
    const canonicalName = isColorOptionName(group.name) ? 'Renk' : group.name.trim()
    const name = canonicalName.toLocaleLowerCase('tr-TR')
    if (!group.values.length) return
    const formatValues = (values: VariantMediaGroup['values']) => isColorOptionName(canonicalName)
      ? values.map(value => ({ ...value, value: formatColorOptionValue(value.value) }))
      : values
    const existing = groupsByName.get(name)
    if (existing) {
      existing.values = sortOptionValues(canonicalName, formatValues(mergeVariantOptionValues(existing.values, group.values)))
      existing.attributeId ??= group.attributeId
      return
    }
    const mergedGroup = { ...group, name: canonicalName, values: sortOptionValues(canonicalName, formatValues(group.values)) }
    groupsByName.set(name, mergedGroup)
    groups.push(mergedGroup)
  }
  // Existing products expose their persisted option groups separately from
  // category requirements. Prefer these IDs/values so imported variants such
  // as “Beden: Tek Ebat” can be targeted even when the current category no
  // longer exposes the original option requirement.
  // When every variant was cleared the persisted options are stale; the option
  // selections above on the page are the source of truth then.
  const persistedOptions = variantRows.length || !removedVariantCount ? productOptions ?? [] : []
  for (const option of persistedOptions) {
    addGroup({ id: `product-option:${option.id}`, name: option.label, values: option.values.map(value => ({ id: value.id, value: value.label })) })
  }
  for (const item of optionRequirements) {
    const selectedIds = attributeSelections[item.attributeId] ?? []
    const sameText = (row: VariantMediaRow, value: { value: string }) => rowOptionValue(row, { name: item.attribute.name }).trim().toLocaleLowerCase('tr-TR') === value.value.trim().toLocaleLowerCase('tr-TR')
    const values = item.attribute.values
      .filter(value => selectedIds.includes(value.id) || variantRows.some(row => row.attributeValueIds[item.attributeId] === value.id || sameText(row, value)))
      .map(value => ({ id: value.id, value: value.value }))
    addGroup({ id: `category-attribute:${item.attributeId}`, name: item.attribute.name, attributeId: item.attributeId, values })
  }
  const signatureValues = new Map<string, { name: string; values: Map<string, string> }>()
  for (const row of variantRows) {
    for (const option of variantOptionEntries(row)) {
      const groupKey = option.name.trim().toLocaleLowerCase('tr-TR')
      const group = signatureValues.get(groupKey) ?? { name: option.name.trim(), values: new Map<string, string>() }
      group.values.set(option.value.trim().toLocaleLowerCase('tr-TR'), option.value.trim())
      signatureValues.set(groupKey, group)
    }
  }
  for (const group of signatureValues.values()) {
    addGroup({ id: `variant-signature:${group.name.toLocaleLowerCase('tr-TR')}`, name: group.name, values: [...group.values].map(([id, value]) => ({ id, value })) })
  }
  return groups
}

// The group the window opens on: Renk when the model has one, else the first.
export function defaultVariantMediaGroup(groups: readonly VariantMediaGroup[]) {
  return groups.find(item => normalizeVariantOptionName(item.name) === 'RENK') ?? groups[0]
}

// Each value's pictures as the window opens: every picture the value's rows hold, in the choices' order.
export function bulkVariantMediaDrafts(groups: readonly VariantMediaGroup[], rows: readonly VariantMediaRow[], choices: readonly ProductMediaOption[]): VariantMediaAssignmentDrafts {
  return Object.fromEntries(groups.flatMap(group => group.values.map(value => {
    const assignedRefs = new Set(rows.filter(row => rowMatchesVariantMediaValue(row, group, value)).flatMap(row => row.mediaRefs))
    return [variantMediaAssignmentKey(group.id, value.id), choices.filter(option => assignedRefs.has(option.value)).map(option => option.value)]
  })))
}

// "Tüm Eşlemeleri Kaydet": each value of the group with its pictures and the rows it names; a value no row has is left out.
export function bulkVariantMediaAssignments<T extends VariantMediaRow>(group: VariantMediaGroup, rows: readonly T[], drafts: VariantMediaAssignmentDrafts) {
  return group.values.map(value => ({
    value,
    refs: [...(drafts[variantMediaAssignmentKey(group.id, value.id)] ?? [])],
    matchingRows: rows.filter(row => rowMatchesVariantMediaValue(row, group, value))
  })).filter(assignment => assignment.matchingRows.length > 0)
}

// The picture windows over a saved model, as the edit page opens them before any change (use-editor-seed.ts and use-editor-view.ts
// with an untouched form): the opened card's pictures, the family's strip, the model's size chart. Each row holds the variant's OWN
// saved pictures (the edit page shows a variant without any with its colour's), `productId` the card the variant is saved on.
export function savedVariantMediaPicker(product: Product) {
  const chartKey = sizeChartKey(familySizeChartUrl(product.familyGalleries, product.sizeChartUrl ?? null))
  const savedMediaUrls = orderMediaUrlsByVariants(product.variants, product.mediaUrls ?? [], product.primaryImageUrl, product.hasCustomMediaOrder, product.id)
  const mediaUrls = pinSizeChartLast(savedMediaUrls, chartKey)
  const familyMediaUrls = product.familyMediaUrls ?? []
  const savedFamilyMediaUrls = product.familyMediaUrls ?? product.familyMediaItems?.map(item => item.url) ?? []
  const familyMediaOrder = uniqueMediaUrls(product.familyOrderedMediaUrls?.length ? product.familyOrderedMediaUrls : [...savedFamilyMediaUrls, ...savedMediaUrls])
  const draftMediaKeys = new Set(mediaUrls.map(mediaImageKey))
  const pendingRemovalMediaKeys = new Set((product.mediaUrls ?? []).map(mediaImageKey).filter(key => !draftMediaKeys.has(key)))
  const rows = sortVariantsAlphabetically(product.variants).map(variant => {
    const options = Object.fromEntries(variantOptionEntries(variant).map(option => [option.name, option.value]))
    return {
      key: variant.id,
      productId: variant.productId || product.id,
      optionSignature: optionSignatureFromOptions(options) || (variant.optionSignature && variant.optionSignature !== '-' ? variant.optionSignature : 'Tek Ürün'),
      options,
      attributeValueIds: Object.fromEntries((variant.attributes ?? []).flatMap(attribute => attribute.valueId ? [[attribute.attributeId, attribute.valueId] as const] : [])),
      mediaRefs: [...new Set((variant.mediaUrls ?? []).filter(Boolean).map(url => `url|${url}`))]
    }
  })
  const { mediaStrip } = editorMediaStrip({ defaultOrder: defaultFamilyMediaOrder(product, mediaUrls), mediaUrls, familyMediaOrder, pendingRemovalMediaKeys, mediaFileIds: [], mediaStripOrder: [], chartKey })
  const assignedMediaUrls = [...new Set(rows.flatMap(row => row.mediaRefs.map(ref => ref.slice(4))))]
  const choices = variantMediaChoices({ mediaStrip, extraUrls: [...mediaUrls, ...familyMediaUrls.filter(url => !pendingRemovalMediaKeys.has(mediaImageKey(url))), ...assignedMediaUrls], mediaFiles: [], chartKey })
  const groups = variantMediaGroups({ productOptions: product.options, optionRequirements: [], attributeSelections: {}, variantRows: rows, removedVariantCount: 0 })
  return { chartKey, choices, groups, rows }
}
export type SavedVariantMediaPicker = ReturnType<typeof savedVariantMediaPicker>
