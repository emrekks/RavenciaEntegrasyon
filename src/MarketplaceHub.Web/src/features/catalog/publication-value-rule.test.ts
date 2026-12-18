import { describe, expect, it } from 'vitest'
import { classifyPublicationAttributeIssues } from './publication-attribute-readiness'
import { publicationAttributeRules } from './product-editor/publication-readiness'
import rule from './publication-value-rule.cases.json'

// The publish check's half of one rule: the Trendyol and Hepsiburada composers run the same cases on the server
// (PublicationValueRuleAgreementPostgreSqlTests reads this file too), so what the card lets through is what the
// publication sends, and what it blocks is what the publication refuses (owner, 18 Dec 2026: "kırmızı hata yoktu ama
// gönderemedi").
type ValueKind = 'mapped' | 'unmapped' | 'stale' | 'empty'

function check(platform: { code: string; name: string }, required: boolean, kind: ValueKind) {
  const value = { id: 'v-value', label: rule.value }
  return classifyPublicationAttributeIssues({
    ...publicationAttributeRules(platform.code),
    platformName: platform.name,
    selectedAttributes: [{ attributeId: 'a-field', name: rule.attribute, isRequired: false, values: kind === 'empty' ? [] : [value], hasCustomValue: false }],
    remoteAttributes: [{ externalId: 'f-field', name: rule.attribute, isActive: true, isRequired: required, allowsCustomValue: false }],
    attributeSnapshotId: 'fields',
    attributeMappings: [{ localId: 'a-field', externalId: 'f-field', snapshotId: 'fields', status: 'VERIFIED' }],
    valueReferencesByAttribute: {
      'f-field': {
        snapshotId: 'values',
        items: [{ externalId: 'x-value', name: rule.value, isActive: true }],
        mappings: kind === 'mapped' ? [{ localId: value.id, externalId: 'x-value', snapshotId: 'values', status: 'VERIFIED' }]
          : kind === 'stale' ? [{ localId: value.id, externalId: 'x-value', snapshotId: 'values-before', status: 'VERIFIED' }]
            : []
      }
    }
  })
}

describe('one rule for a panel value: the publish check agrees with the publication', () => {
  for (const platform of rule.platforms) {
    for (const item of rule.cases) {
      it(`${platform.name}: ${item.name} ${item.blocks ? 'blocks' : 'goes'}`, () => {
        const result = check(platform, item.required, item.value as ValueKind)
        if (!item.blocks) {
          expect(result.requiredIssues).toEqual([])
          // Nothing to warn about either: an empty optional field is simply not sent.
          expect(result.optionalWarnings).toEqual([])
          return
        }
        expect(result.optionalWarnings).toEqual([])
        expect(result.requiredIssues).toHaveLength(1)
        // Named precisely: the field on the chip, the value in the line.
        expect(result.requiredIssues[0].attribute).toBe(rule.attribute)
        if (item.value !== 'empty') {
          expect(result.requiredIssues[0].detail).toContain(rule.value)
          expect(result.requiredIssues[0].fix).toEqual({ externalAttributeId: 'f-field', attributeName: rule.attribute, localValueId: 'v-value', valueLabel: rule.value })
        }
      })
    }
  }

  it('names an unmapped value as the owner reads it', () => {
    expect(check(rule.platforms[0], false, 'unmapped').requiredIssues[0].detail).toBe('“Yıkamalı” değeri Trendyol’da eşlenmemiş.')
    expect(check(rule.platforms[1], false, 'unmapped').requiredIssues[0].detail).toBe('“Yıkamalı” değeri Hepsiburada’da eşlenmemiş.')
  })
})
