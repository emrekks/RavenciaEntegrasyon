// The gaps of a publish card, one per FIELD (owner, 17 Dec 2026: "ne eksik onu da göstermeli"): a chip reads "Materyal",
// never the check's group title, and a field the panel and the store both miss is one gap with both findings. The editor's
// card, the publish popup and the bulk publish window name their gaps through it (publicationBlockingIssues).
import { locative } from '../../../shared/job-outcome'
import type { PublicationAttributeIssue } from '../publication-attribute-readiness'
import type { PublicationProductCheck } from './publication-readiness'
import { attributeGapField, type PublicationProductGap } from './publication-product-gaps'
import { requiredEditorFieldLabels, type RequiredEditorField } from './required-fields'
import type { PublicationGap } from '../publication-server-readiness'

export type PublishGapIssue = {
  // The field's name, and everything found on it, joined: a finding that is a sentence is followed by a space, else by a comma.
  attribute: string
  detail: string
  // The product field behind the gap ('title', 'desi', 'attribute:<id>'); none for a gap of the store's mappings or its connection.
  field?: string
  // What the panel's own check says about it; none when only the store asks for the field.
  gap?: PublicationProductGap
  // What the store's check says about it, in its order.
  mappings: PublicationAttributeIssue[]
  // The send's own refusal, when no check of the window says it (publication-server-readiness.ts): its fix is the server's.
  server?: PublicationGap
}

type MissingCheck = Pick<PublicationProductCheck, 'title' | 'detail' | 'gaps'>
type NamedGap = { attribute: string; detail: string }

const wholeCheckFields = new Set(['images', 'variants', 'variantImages'])
const nameKey = (name: string) => `name:${name.trim().toLocaleLowerCase('tr-TR')}`
// A store field with no value on the product is the gap of the panel attribute it is mapped from.
const emptyAttribute = (issue: PublicationAttributeIssue) => issue.state === 'no-value' ? issue.productAttribute : undefined

export function publishGapIssues(missingChecks: readonly MissingCheck[], connectionGaps: readonly NamedGap[], mappingIssues: readonly PublicationAttributeIssue[], failedChecks: readonly NamedGap[]): PublishGapIssue[] {
  const issues: PublishGapIssue[] = []
  const byKey = new Map<string, PublishGapIssue>()
  const said = new Map<PublishGapIssue, Set<string>>()
  const add = (key: string, name: string, detail: string, found: { gap?: PublicationProductGap; mapping?: PublicationAttributeIssue } = {}) => {
    let issue = byKey.get(key) ?? byKey.get(nameKey(name))
    if (!issue) {
      issue = { attribute: name, detail, mappings: [] }
      issues.push(issue)
      said.set(issue, new Set([detail]))
    } else if (detail && !said.get(issue)?.has(detail)) {
      issue.detail = issue.detail ? `${issue.detail}${/[.!?]$/.test(issue.detail) ? ' ' : ', '}${detail}` : detail
      said.get(issue)?.add(detail)
    }
    byKey.set(key, issue)
    if (!byKey.has(nameKey(name))) byKey.set(nameKey(name), issue)
    if (found.gap) { issue.gap ??= found.gap; issue.field ??= found.gap.field }
    if (found.mapping) issue.mappings.push(found.mapping)
  }
  for (const check of missingChecks) {
    const gaps = check.gaps ?? []
    if (!gaps.length) add(nameKey(check.title), check.title, check.detail)
    // The picture and variant checks are about one thing and say more in their own words ("3 varyanttan 1 tanesine görsel seçilmedi").
    for (const gap of gaps) add(gap.field, gap.label, wholeCheckFields.has(gap.field) ? check.detail : gap.detail, { gap })
  }
  for (const gap of connectionGaps) add(nameKey(gap.attribute), gap.attribute, gap.detail)
  for (const mapping of mappingIssues) {
    const source = emptyAttribute(mapping)
    const field = source ? attributeGapField(source.id) : undefined
    add(field ?? (mapping.externalAttributeId ? `external:${mapping.externalAttributeId}` : nameKey(mapping.attribute)), source?.name ?? mapping.attribute, mapping.detail, { mapping })
    const issue = byKey.get(field ?? '')
    if (issue && field) issue.field ??= field
  }
  for (const gap of failedChecks) add(nameKey(gap.attribute), gap.attribute, gap.detail)
  return issues
}

const listed = (names: readonly string[]) => names.length < 2 ? names.join('') : `${names.slice(0, -1).join(', ')} ve ${names[names.length - 1]}`

// Who needs the field: "Panelde zorunlu; Hepsiburada da istiyor (Kumaş Tipi)." `fieldName`: the store's own name for it, when another.
export function fieldNeedText(panel: boolean, stores: ReadonlyArray<{ name: string; fieldName?: string }>): string {
  if (!stores.length) return panel ? 'Panelde zorunlu.' : ''
  const names = listed(stores.map(store => store.fieldName ? `${store.name} (${store.fieldName})` : store.name))
  // "da" / "de" after the last store's name, as its locative reads.
  const also = locative(stores[stores.length - 1].name).slice(-2).replace('t', 'd')
  return panel ? `Panelde zorunlu; ${names} ${also} istiyor.` : `${names} istiyor; panelde zorunlu değil.`
}

// The same for one gap on one store's card.
export function gapNeedText(issue: PublishGapIssue, platformName: string): string {
  const asking = issue.mappings.find(mapping => mapping.state === 'no-value')
  const stores = asking ? [{ name: platformName, fieldName: asking.attribute !== issue.attribute ? asking.attribute : undefined }] : []
  return fieldNeedText(Boolean(issue.gap), stores)
}

// The required fields no other check reads (desi, garanti, teslimat süresi, KDV, the prices, the stock code): every save but
// a draft's stops on them, Yayınla too, so the card names them before it is pressed. Shopify's shorter list stays as it was.
export function requiredFieldsCheck(missing: readonly RequiredEditorField[], vatMissing = false): PublicationProductCheck[] {
  const elsewhere = new Set<RequiredEditorField>(['title', 'brandId', 'categoryId', 'modelCode', 'barcode'])
  const fields = missing.filter(field => !elsewhere.has(field)).map(field => ({ field: field as string, label: requiredEditorFieldLabels[field] }))
  if (vatMissing) fields.push({ field: 'vatRate', label: 'KDV Oranı' })
  if (!fields.length) return []
  const price = (field: string) => field === 'listPrice' || field === 'salePrice'
  return [{
    title: 'Zorunlu Ürün Bilgileri',
    detail: `Boş alanlar: ${fields.map(field => field.label).join(', ')}.`,
    ok: false,
    shopifyOk: true,
    gaps: fields.map(({ field, label }) => ({ field, label, problem: 'empty', detail: price(field) ? `${label} 0'dan büyük olmalı.` : `${label} boş.` }))
  }]
}

// The product checks with the required fields right after the basics, the order of the form.
export function withRequiredFields(checks: readonly PublicationProductCheck[], missing: readonly RequiredEditorField[], vatMissing = false): PublicationProductCheck[] {
  return [...checks.slice(0, 1), ...requiredFieldsCheck(missing, vatMissing), ...checks.slice(1)]
}
