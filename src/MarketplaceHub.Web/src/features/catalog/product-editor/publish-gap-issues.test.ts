import { describe, expect, it } from 'vitest'
import type { PublicationAttributeIssue } from '../publication-attribute-readiness'
import { missingPublicationChecks, publicationBlockingIssues, publicationProductChecks, readCategoryRequirements, type PublicationReadinessDraft } from './publication-readiness'
import { fieldNeedText, gapNeedText, publishGapIssues, requiredFieldsCheck, withRequiredFields } from './publish-gap-issues'

const attribute = (id: string, name: string) => ({
  id, version: 1, code: id, name, dataType: 'SINGLE_SELECT', selectionMode: null, unit: null, isActive: true, roles: null, values: [{ id: `${id}-0`, value: 'Pamuk', sortOrder: 0, isActive: true }]
})
const required = (id: string, name: string, displayOrder: number) => ({ attributeId: id, isRequired: true, allowsCustomValue: false, displayOrder, role: 'ATTRIBUTE', isWebColor: false, attribute: attribute(id, name) })
const requirements = readCategoryRequirements([required('mat', 'Materyal', 1), required('kal', 'Kalıp', 2)])
const draft: PublicationReadinessDraft = {
  title: 'Bluz', description: 'Açıklama', brandId: '', modelCode: 'RYP010', barcode: 'B1', categoryId: 'c1', automaticBarcodeGeneration: false, mediaCount: 1, variantsWithoutMedia: 0,
  variantAttributeIds: [], variantRows: [], attributeSelections: {}, attributeTextValues: {}, webColorAutoEnabled: true, manualWebColorValueId: ''
}
const state = { items: requirements, isLoading: false, isError: false, isSuccess: true }
const noValue = (field: string, id: string, name: string): PublicationAttributeIssue => ({
  attribute: field, detail: `Zorunlu Hepsiburada özelliği (${field}) için değer yok.`, externalAttributeId: `x-${id}`, state: 'no-value', productAttribute: { id, name }
})
const namesOf = (issues: ReadonlyArray<{ attribute: string }>) => issues.map(issue => issue.attribute)
const onHepsiburada = (checks: ReturnType<typeof publicationProductChecks>, mappings: PublicationAttributeIssue[] = []) => publicationBlockingIssues(missingPublicationChecks(checks, 'HEPSIBURADA'), [], mappings, null, 'Hepsiburada')

describe('publish gaps, one per field', () => {
  it('names the missing fields, never the check they came from', () => {
    const names = namesOf(onHepsiburada(publicationProductChecks(draft, state)))
    expect(names).toEqual(['Marka', 'Materyal', 'Kalıp'])
  })

  it('makes one gap of a field the panel and the store both miss, with both findings', () => {
    const issues = onHepsiburada(publicationProductChecks({ ...draft, brandId: 'b1', attributeSelections: { kal: ['kal-0'] } }, state), [noValue('Materyal', 'mat', 'Materyal')])
    expect(namesOf(issues)).toEqual(['Materyal'])
    expect(issues[0].detail).toBe('Materyal zorunludur. Zorunlu Hepsiburada özelliği (Materyal) için değer yok.')
    expect(issues[0].field).toBe('attribute:mat')
    expect(gapNeedText(issues[0], 'Hepsiburada')).toBe('Panelde zorunlu; Hepsiburada da istiyor.')
  })

  it("keeps the panel's name for a store field of another name, and says the store's", () => {
    const issues = onHepsiburada(publicationProductChecks({ ...draft, brandId: 'b1', attributeSelections: { kal: ['kal-0'] } }, state), [noValue('Kumaş Tipi', 'mat', 'Materyal')])
    expect(namesOf(issues)).toEqual(['Materyal'])
    expect(gapNeedText(issues[0], 'Hepsiburada')).toBe('Panelde zorunlu; Hepsiburada (Kumaş Tipi) da istiyor.')
  })

  it('joins findings that are no sentences by a comma, each once', () => {
    const [issue] = publishGapIssues([], [{ attribute: 'Marka', detail: 'eşleme yok' }, { attribute: 'Marka', detail: 'onay bekliyor' }, { attribute: 'Marka', detail: 'eşleme yok' }], [], [])
    expect(issue.detail).toBe('eşleme yok, onay bekliyor')
  })

  it('takes a field only the store asks for as the product field it is', () => {
    const [issue] = publishGapIssues([], [], [noValue('Kumaş Tipi', 'mat', 'Materyal')], [])
    expect(issue).toMatchObject({ attribute: 'Materyal', field: 'attribute:mat' })
    expect(gapNeedText(issue, 'Hepsiburada')).toBe('Hepsiburada (Kumaş Tipi) istiyor; panelde zorunlu değil.')
  })

  it('counts the unmapped values of one field once and keeps a field with no mapping as a gap of its own', () => {
    const value = (label: string): PublicationAttributeIssue => ({
      attribute: 'Beden', detail: `“${label}” için değer eşlemesi yok.`, externalAttributeId: 'x-b', state: 'values', fix: { externalAttributeId: 'x-b', attributeName: 'Beden', localValueId: label, valueLabel: label }
    })
    const unmapped: PublicationAttributeIssue = { attribute: 'Kesim', detail: 'Eşleme yok.', externalAttributeId: 'x-k', state: 'unmapped' }
    const issues = publishGapIssues([], [], [value('XS'), unmapped, value('XL')], [])
    expect(namesOf(issues)).toEqual(['Beden', 'Kesim'])
    expect(issues[0].mappings).toHaveLength(2)
    expect(issues.every(issue => issue.field === undefined)).toBe(true)
  })

  it('merges a store field of the same name that has no mapping yet: one chip, the product value first', () => {
    const unmapped: PublicationAttributeIssue = { attribute: 'Materyal', detail: 'Eşleme yok.', externalAttributeId: 'x-m', state: 'unmapped' }
    const issues = onHepsiburada(publicationProductChecks({ ...draft, brandId: 'b1', attributeSelections: { kal: ['kal-0'] } }, state), [unmapped])
    expect(namesOf(issues)).toEqual(['Materyal'])
    expect(issues[0].gap?.problem).toBe('empty')
    expect(issues[0].mappings).toEqual([unmapped])
  })

  it('keeps a check that names no field, the connection gaps and a failed check under their own words', () => {
    const issues = publicationBlockingIssues([{ title: 'Kategori', detail: 'x' }], [{ attribute: 'Shopify API izinleri', detail: 'y' }], [], new Error('ağ'), 'Shopify')
    expect(namesOf(issues)).toEqual(['Kategori', 'Shopify API izinleri', 'Shopify özellik kontrolü'])
  })

  it('leaves the shorter list Shopify asks for as it was', () => {
    const checks = withRequiredFields(publicationProductChecks(draft, state), ['desi', 'listPrice'], true)
    expect(namesOf(publicationBlockingIssues(missingPublicationChecks(checks, 'SHOPIFY'), [], [], null, 'Shopify'))).toEqual([])
    expect(namesOf(publicationBlockingIssues(missingPublicationChecks(checks, 'TRENDYOL'), [], [], null, 'Trendyol'))).toEqual(['Marka', 'Desi', 'Liste Fiyatı', 'KDV Oranı', 'Materyal', 'Kalıp', 'Web Color'])
  })
})

describe('the required fields no other check reads', () => {
  it('names each once, beside those the basics already name', () => {
    expect(requiredFieldsCheck([])).toEqual([])
    const [check] = requiredFieldsCheck(['title', 'brandId', 'categoryId', 'modelCode', 'barcode', 'baseSku', 'desi', 'warrantyMonths', 'deliveryDays', 'salePrice'], true)
    expect(check.gaps?.map(gap => gap.label)).toEqual(['Stok Kodu', 'Desi', 'Garanti Süresi', 'Teslimat Süresi', 'Satış Fiyatı', 'KDV Oranı'])
    expect(check.ok).toBe(false)
  })
})

describe('who needs a field', () => {
  it('reads as a Turkish sentence for no, one and several stores', () => {
    expect(fieldNeedText(true, [])).toBe('Panelde zorunlu.')
    expect(fieldNeedText(true, [{ name: 'N11' }])).toBe('Panelde zorunlu; N11 de istiyor.')
    expect(fieldNeedText(true, [{ name: 'Hepsiburada' }, { name: 'Trendyol' }])).toBe('Panelde zorunlu; Hepsiburada ve Trendyol da istiyor.')
    expect(fieldNeedText(false, [{ name: 'Pazarama' }])).toBe('Pazarama istiyor; panelde zorunlu değil.')
  })
})
