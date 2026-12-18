import { describe, expect, it } from 'vitest'
import { classifyPublicationAttributeIssues, fixableValueMappings } from './publication-attribute-readiness'

const baseInput = {
  selectedAttributes: [{ attributeId: 'local-extra', name: 'Ek Özellik', isRequired: false, values: [{ id: 'soft', label: 'Extra Soft' }], hasCustomValue: false }],
  remoteAttributes: [{ externalId: 'remote-extra', name: 'Ek Özellik', isActive: true, isRequired: false, allowsCustomValue: false }],
  attributeSnapshotId: 'attributes-v2',
  attributeMappings: [{ localId: 'local-extra', externalId: 'remote-extra', snapshotId: 'attributes-v2', status: 'VERIFIED' }],
  valueReferencesByAttribute: {
    'remote-extra': {
      snapshotId: 'values-v2',
      items: [{ externalId: 'remote-soft', isActive: true }],
      mappings: [{ localId: 'soft', externalId: 'remote-soft', snapshotId: 'values-v2', status: 'VERIFIED' }]
    }
  }
}

const withoutFix = (issues: Array<{ attribute: string; detail: string }>) => issues.map(({ attribute, detail }) => ({ attribute, detail }))

describe('publication attribute readiness', () => {
  // Owner, 18 Dec 2026 (MZ048 Ürün Detayı "Yıkamalı"): the publication refuses an optional field's value it cannot send, so the
  // check blocks it too instead of a yellow warning.
  it('blocks an unmapped value of an optional field, as the publication refuses it', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      valueReferencesByAttribute: { 'remote-extra': { ...baseInput.valueReferencesByAttribute['remote-extra'], mappings: [] } }
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Ek Özellik', detail: '“Extra Soft” değeri Trendyol’da eşlenmemiş.' }])
    expect(result.optionalWarnings).toEqual([])
  })

  it('lets an unmapped value through where the marketplace sends it as free text, and only there', () => {
    const unmapped = { ...baseInput.valueReferencesByAttribute['remote-extra'], snapshotId: '', items: [], mappings: [] }
    const freeTextField = [{ ...baseInput.remoteAttributes[0], allowsCustomValue: true }]
    const n11 = classifyPublicationAttributeIssues({ ...baseInput, platformName: 'n11', remoteAttributes: freeTextField, valueReferencesByAttribute: { 'remote-extra': unmapped }, sendsUnmappedValuesAsFreeText: true })
    expect(n11.requiredIssues).toEqual([])
    expect(n11.optionalWarnings).toEqual([])

    const listOnly = classifyPublicationAttributeIssues({ ...baseInput, platformName: 'n11', valueReferencesByAttribute: { 'remote-extra': unmapped }, sendsUnmappedValuesAsFreeText: true })
    expect(withoutFix(listOnly.requiredIssues)).toEqual([{ attribute: 'Ek Özellik', detail: '“Extra Soft” değeri n11’de eşlenmemiş.' }])

    const otherMarketplace = classifyPublicationAttributeIssues({ ...baseInput, remoteAttributes: freeTextField, valueReferencesByAttribute: { 'remote-extra': unmapped } })
    expect(withoutFix(otherMarketplace.requiredIssues)).toEqual([{ attribute: 'Ek Özellik', detail: '“Extra Soft” değeri Trendyol’da eşlenmemiş.' }])
  })

  it('blocks a required attribute whose selected value has no current verified mapping', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ ...baseInput.selectedAttributes[0], isRequired: true }],
      valueReferencesByAttribute: { 'remote-extra': { ...baseInput.valueReferencesByAttribute['remote-extra'], mappings: [] } }
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Ek Özellik', detail: '“Extra Soft” değeri Trendyol’da eşlenmemiş.' }])
    expect(withoutFix(result.optionalWarnings)).toEqual([])
  })

  it('does not report a required attribute the connection fills with a default', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [],
      remoteAttributes: [...baseInput.remoteAttributes, { externalId: 'origin', name: 'Menşei', isActive: true, isRequired: true, allowsCustomValue: false }],
      defaultedAttributeIds: ['origin']
    })

    expect(result.requiredIssues).toEqual([])
  })

  it('carries what the publish card needs to map a missing value in place', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ ...baseInput.selectedAttributes[0], isRequired: true }],
      valueReferencesByAttribute: { 'remote-extra': { ...baseInput.valueReferencesByAttribute['remote-extra'], mappings: [] } }
    })

    expect(result.requiredIssues[0].fix).toEqual({ externalAttributeId: 'remote-extra', attributeName: 'Ek Özellik', localValueId: 'soft', valueLabel: 'Extra Soft' })
    expect(fixableValueMappings({ ...result, optionalWarnings: [result.requiredIssues[0]] })).toHaveLength(1)
    expect(fixableValueMappings(undefined)).toEqual([])
  })

  it('treats stale snapshots and inactive remote values as missing mappings', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      valueReferencesByAttribute: {
        'remote-extra': {
          snapshotId: 'values-v2',
          items: [{ externalId: 'remote-soft', isActive: false }],
          mappings: [{ localId: 'soft', externalId: 'remote-soft', snapshotId: 'values-v1', status: 'VERIFIED' }]
        }
      }
    })

    expect(result.optionalWarnings).toEqual([])
    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Ek Özellik', detail: '“Extra Soft” değerinin Trendyol eşlemesi güncel listede yok; yeniden eşleyin.' }])
    expect(result.requiredIssues[0].state).toBe('stale')
  })

  it('flags every unmapped required Trendyol attribute even before a local value is selected', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      remoteAttributes: [...baseInput.remoteAttributes, { externalId: 'remote-size', name: 'Beden', isActive: true, isRequired: true }]
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Beden', detail: 'Zorunlu Trendyol özelliği için güncel ve doğrulanmış eşleme yok.' }])
  })

  it('uses the selected marketplace name in Hepsiburada publication checks', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      platformName: 'Hepsiburada',
      remoteAttributes: [{ externalId: 'remote-size', name: 'Beden', isActive: true, isRequired: true }]
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Beden', detail: 'Zorunlu Hepsiburada özelliği için güncel ve doğrulanmış eşleme yok.' }])
  })

  it('flags a required Trendyol attribute that is mapped but has no product or variant value', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ ...baseInput.selectedAttributes[0], values: [], hasCustomValue: false }],
      remoteAttributes: [{ ...baseInput.remoteAttributes[0], isRequired: true }]
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{
      attribute: 'Ek Özellik',
      detail: 'Zorunlu Trendyol özelliği için ürün veya varyant değeri seçilmemiş ya da girilmemiş.'
    }])
  })

  it('accepts a populated value for a mapped required Trendyol attribute', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      remoteAttributes: [{ ...baseInput.remoteAttributes[0], isRequired: true }]
    })

    expect(withoutFix(result.requiredIssues)).toEqual([])
  })

  it('accepts a custom Renk value without requiring a marketplace color-value mapping', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ attributeId: 'local-color', name: 'Renk', isRequired: true, values: [{ id: 'emerald', label: 'Zümrüt' }], hasCustomValue: false }],
      remoteAttributes: [{ externalId: 'remote-color', name: 'Renk', isActive: true, isRequired: true, allowsCustomValue: false }],
      attributeMappings: [{ localId: 'local-color', externalId: 'remote-color', snapshotId: 'attributes-v2', status: 'VERIFIED' }],
      valueReferencesByAttribute: {
        'remote-color': { snapshotId: 'values-v2', items: [], mappings: [] }
      }
    })

    expect(withoutFix(result.requiredIssues)).toEqual([])
  })

  it('uses the mapped Renk attribute for the colour but still asks for the Web Color value mapping', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ attributeId: 'local-color', name: 'Renk', isRequired: true, values: [{ id: 'emerald', label: 'Zümrüt' }], hasCustomValue: false }],
      remoteAttributes: [
        { externalId: 'remote-web-color', name: 'Web Color', isActive: true, isRequired: true, allowsCustomValue: false },
        { externalId: 'remote-color', name: 'Renk', isActive: true, isRequired: true, allowsCustomValue: false }
      ],
      attributeMappings: [
        { localId: 'local-color', externalId: 'remote-web-color', snapshotId: 'attributes-v2', status: 'VERIFIED' },
        { localId: 'local-color', externalId: 'remote-color', snapshotId: 'attributes-v2', status: 'VERIFIED' }
      ],
      valueReferencesByAttribute: {
        'remote-web-color': { snapshotId: 'values-v2', items: [], mappings: [] },
        'remote-color': { snapshotId: 'values-v2', items: [], mappings: [] }
      }
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Web Color', detail: '“Zümrüt” değeri Trendyol’da eşlenmemiş.' }])
  })

  it('still requires an exact value mapping for Web Color values', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ attributeId: 'local-color', name: 'Renk', isRequired: true, values: [{ id: 'emerald', label: 'Zümrüt' }], hasCustomValue: false }],
      remoteAttributes: [{ externalId: 'remote-web-color', name: 'Web Color', isActive: true, isRequired: true, allowsCustomValue: false }],
      attributeMappings: [{ localId: 'local-color', externalId: 'remote-web-color', snapshotId: 'attributes-v2', status: 'VERIFIED' }],
      valueReferencesByAttribute: {
        'remote-web-color': { snapshotId: 'values-v2', items: [], mappings: [] }
      }
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Renk', detail: '“Zümrüt” değeri Trendyol’da eşlenmemiş.' }])
  })

  it('says nothing about a panel attribute the marketplace category has no field for', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      platformName: 'Hepsiburada',
      selectedAttributes: [...baseInput.selectedAttributes, { attributeId: 'local-pocket', name: 'Cep', isRequired: true, values: [{ id: 'yes', label: 'Var' }], hasCustomValue: false }]
    })
    expect(result.requiredIssues).toEqual([])
    expect(result.optionalWarnings.map(issue => issue.attribute)).not.toContain('Cep')
  })

  it('warns when the category has a same-named field that is still unmapped', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      remoteAttributes: [...baseInput.remoteAttributes, { externalId: 'remote-pocket', name: 'CEP', isActive: true, isRequired: false, allowsCustomValue: false }],
      selectedAttributes: [...baseInput.selectedAttributes, { attributeId: 'local-pocket', name: 'Cep', isRequired: true, values: [{ id: 'yes', label: 'Var' }], hasCustomValue: false }]
    })
    expect(result.requiredIssues).toEqual([])
    expect(result.optionalWarnings.find(issue => issue.attribute === 'Cep')?.detail).toContain('“CEP” alanı eşlenmemiş')
  })

  it('names the synonym field the category offers (Kumaş Tipi ≈ Materyal) and never blocks for it', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      platformName: 'Hepsiburada',
      remoteAttributes: [...baseInput.remoteAttributes, { externalId: 'materyal', name: 'Materyal', isActive: true, isRequired: false, allowsCustomValue: true }],
      selectedAttributes: [...baseInput.selectedAttributes, { attributeId: 'local-fabric', name: 'Kumaş Tipi', isRequired: true, values: [{ id: 'cotton', label: 'Pamuk' }], hasCustomValue: false }]
    })
    expect(result.requiredIssues).toEqual([])
    expect(result.optionalWarnings.find(issue => issue.attribute === 'Kumaş Tipi')?.detail).toContain('“Materyal”')
  })

  it('does not warn for an unused optional attribute', () => {
    const result = classifyPublicationAttributeIssues({
      ...baseInput,
      selectedAttributes: [{ ...baseInput.selectedAttributes[0], values: [] }],
      attributeMappings: []
    })

    expect(result).toEqual({ requiredIssues: [], optionalWarnings: [] })
  })

  it('blocks a required Web Color that has no value mapping for a selected colour', () => {
    const result = classifyPublicationAttributeIssues({
      selectedAttributes: [{ attributeId: 'local-colour', name: 'Renk', isRequired: false, values: [{ id: 'brown', label: 'Açık Kahve' }], hasCustomValue: false }],
      remoteAttributes: [
        { externalId: 'remote-colour', name: 'Renk', isActive: true, isRequired: true, allowsCustomValue: true },
        { externalId: 'remote-webcolor', name: 'Web Color', isActive: true, isRequired: true, allowsCustomValue: false }
      ],
      attributeSnapshotId: 'attributes-v2',
      attributeMappings: [
        { localId: 'local-colour', externalId: 'remote-colour', snapshotId: 'attributes-v2', status: 'VERIFIED' },
        { localId: 'local-colour', externalId: 'remote-webcolor', snapshotId: 'attributes-v2', status: 'VERIFIED' }
      ],
      valueReferencesByAttribute: { 'remote-webcolor': { snapshotId: 'values-v2', items: [{ externalId: 'remote-brown', isActive: true }], mappings: [] } }
    })

    expect(withoutFix(result.requiredIssues)).toEqual([{ attribute: 'Web Color', detail: '“Açık Kahve” değeri Trendyol’da eşlenmemiş.' }])
  })

  // Owner, 17 Dec 2026 (MZ068BT): Kalıp mapped to Hepsiburada's "Kalıp" and "Kesim Kalıbı" fills both, each through its own
  // value mapping; two panel attributes on one field stay a gap the window fixes.
  describe('one panel attribute on several fields', () => {
    const fit = { attributeId: 'local-fit', name: 'Kalıp', isRequired: false, values: [{ id: 'relaxed', label: 'Relaxed' }], hasCustomValue: false }
    const fields = [
      { externalId: '00005OH6', name: 'Kalıp', isActive: true, isRequired: false, allowsCustomValue: false },
      { externalId: 'kesim_kalibi', name: 'Kesim Kalıbı', isActive: true, isRequired: false, allowsCustomValue: false }
    ]
    const mapped = (externalId: string, localId = 'local-fit') => ({ localId, externalId, snapshotId: 'attributes-v2', status: 'VERIFIED' })
    const values = (externalId: string, withRelaxed: boolean) => ({
      snapshotId: `values-${externalId}`,
      items: [{ externalId: `${externalId}-relaxed`, isActive: true }],
      mappings: withRelaxed ? [{ localId: 'relaxed', externalId: `${externalId}-relaxed`, snapshotId: `values-${externalId}`, status: 'VERIFIED' }] : []
    })
    const input = (secondMapped: boolean, sendsEveryMappedField = true) => ({
      ...baseInput,
      platformName: 'Hepsiburada',
      sendsEveryMappedField,
      selectedAttributes: [fit],
      remoteAttributes: fields,
      attributeMappings: [mapped('00005OH6'), mapped('kesim_kalibi')],
      valueReferencesByAttribute: { '00005OH6': values('00005OH6', true), kesim_kalibi: values('kesim_kalibi', secondMapped) }
    })

    it('needs nothing when every field has the value mapped', () => {
      const result = classifyPublicationAttributeIssues(input(true))
      expect(result.requiredIssues).toEqual([])
      expect(result.optionalWarnings).toEqual([])
    })

    it('names the field that lacks the value, with a fix for that field', () => {
      const result = classifyPublicationAttributeIssues(input(false))
      expect(result.optionalWarnings).toEqual([])
      expect(result.requiredIssues).toEqual([expect.objectContaining({
        attribute: 'Kalıp',
        detail: '“Relaxed” değeri Hepsiburada’da eşlenmemiş (Kesim Kalıbı alanı).',
        externalAttributeId: 'kesim_kalibi',
        fix: { externalAttributeId: 'kesim_kalibi', attributeName: 'Kesim Kalıbı', localValueId: 'relaxed', valueLabel: 'Relaxed' }
      })])
      expect(fixableValueMappings(result)).toHaveLength(1)
    })

    it('checks only the first field where the marketplace sends one field per attribute (Trendyol)', () => {
      const result = classifyPublicationAttributeIssues(input(false, false))
      expect(result.requiredIssues).toEqual([])
      expect(result.optionalWarnings).toEqual([])
    })

    it('blocks two panel attributes on one field, naming them and the field', () => {
      const result = classifyPublicationAttributeIssues({
        ...input(true),
        selectedAttributes: [fit, { attributeId: 'local-cut', name: 'Kesim', isRequired: false, values: [], hasCustomValue: false }],
        attributeMappings: [mapped('00005OH6'), mapped('00005OH6', 'local-cut')]
      })
      expect(result.requiredIssues).toEqual([{
        attribute: 'Kalıp',
        detail: 'Hepsiburada kategorisinde “Kalıp” alanına iki panel özelliği eşli (Kalıp, Kesim). Birini kaldırın.',
        externalAttributeId: '00005OH6',
        state: 'conflict',
        fieldName: 'Kalıp'
      }])
    })

    it('says another panel attribute when the product does not use it', () => {
      const result = classifyPublicationAttributeIssues({ ...input(true), attributeMappings: [mapped('00005OH6'), mapped('00005OH6', 'local-other')] })
      expect(result.requiredIssues[0].detail).toBe('Hepsiburada kategorisinde “Kalıp” alanına iki panel özelliği eşli (Kalıp, başka bir panel özelliği). Birini kaldırın.')
    })
  })
})
