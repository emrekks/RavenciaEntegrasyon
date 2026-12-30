import { describe, expect, it } from 'vitest'
import { blockLeftOutWhenAdding, classifyPublicationAttributeIssues, lacksWebColorMatch, withoutOwnWebColors, type PublicationAttributeIssues } from './publication-attribute-readiness'
import { publicationAttributeRules } from './product-editor/publication-readiness'
import rule from './publication-value-rule.cases.json'

// The publish check's half of one rule: the Trendyol and Hepsiburada composers run the same cases on the server
// (PublicationValueRuleAgreementPostgreSqlTests reads this file too), so what the card lets through is what the
// publication sends, and what it blocks is what the publication refuses (owner, 18 Dec 2026: "kırmızı hata yoktu ama
// gönderemedi"). A value the publication leaves out (leftOutOn) is a yellow warning that says so (owner, 19 Dec 2026).
type ValueKind = 'mapped' | 'unmapped' | 'stale' | 'empty'
type RuleCase = { name: string; required: boolean; value: string; blocks: boolean; leftOutOn?: string[] }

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

const fix = { externalAttributeId: 'f-field', attributeName: rule.attribute, localValueId: 'v-value', valueLabel: rule.value }

describe('one rule for a panel value: the publish check agrees with the publication', () => {
  for (const platform of rule.platforms) {
    for (const item of rule.cases as RuleCase[]) {
      const leftOut = item.leftOutOn?.includes(platform.code) === true
      it(`${platform.name}: ${item.name} ${leftOut ? 'goes without the value, with a warning' : item.blocks ? 'blocks' : 'goes'}`, () => {
        const result = check(platform, item.required, item.value as ValueKind)
        if (leftOut) {
          // Never a block: one yellow warning naming the field and the value, saying it is not sent, with its fix.
          expect(result.requiredIssues).toEqual([])
          expect(result.optionalWarnings).toHaveLength(1)
          expect(result.optionalWarnings[0]).toMatchObject({ attribute: rule.attribute, leftOut: true, fix })
          expect(result.optionalWarnings[0].detail).toContain(rule.value)
          expect(result.optionalWarnings[0].detail).toContain('gönderilmez')
          return
        }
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
          expect(result.requiredIssues[0].fix).toEqual(fix)
        }
      })
    }
  }

  it('names an unmapped value as the owner reads it', () => {
    expect(check(rule.platforms[0], false, 'unmapped').optionalWarnings[0].detail).toBe('“Yıkamalı” değeri Trendyol’da eşlenmemiş. Alan zorunlu değil; eşlenene kadar bu değer gönderilmez.')
    expect(check(rule.platforms[0], true, 'unmapped').requiredIssues[0].detail).toBe('“Yıkamalı” değeri Trendyol’da eşlenmemiş.')
    expect(check(rule.platforms[1], false, 'unmapped').requiredIssues[0].detail).toBe('“Yıkamalı” değeri Hepsiburada’da eşlenmemiş.')
  })

  // Variants added to a card already on Trendyol: the publication refuses a left-out value there (review of 19 Dec 2026).
  it('blocks a left-out value when the send adds variants to a card already on the store', () => {
    const issues = check(rule.platforms[0], false, 'unmapped')
    expect(blockLeftOutWhenAdding(issues, false)).toBe(issues)
    const adding = blockLeftOutWhenAdding(issues, true)
    expect(adding.optionalWarnings).toEqual([])
    expect(adding.requiredIssues).toHaveLength(1)
    expect(adding.requiredIssues[0]).toMatchObject({ attribute: rule.attribute, fix, leftOut: undefined })
    expect(adding.requiredIssues[0].detail).toBe('“Yıkamalı” değeri Trendyol’da eşlenmemiş. Trendyol\'da kayıtlı olabilir ve yayındaki karta eklenen varyantlarla silinirdi; eşleyin.')
    // A required field's gap and Hepsiburada's stay as they were.
    const hepsiburada = check(rule.platforms[1], false, 'unmapped')
    expect(blockLeftOutWhenAdding(hepsiburada, true)).toBe(hepsiburada)
  })

  // The server's send history (publication status attributeHistory) decides as the send does: a field no send of the panel carried
  // was never there, so nothing is deleted and it stays yellow; one a send carried, or no known history, blocks.
  it('blocks an added variant’s left-out value only when the card’s send history says the store may hold it', () => {
    const issues = check(rule.platforms[0], false, 'unmapped')
    expect(blockLeftOutWhenAdding(issues, true, { known: true, heldFieldIds: ['other'] })).toBe(issues)
    expect(blockLeftOutWhenAdding(issues, true, { known: true, heldFieldIds: ['f-field'] }).requiredIssues).toHaveLength(1)
    expect(blockLeftOutWhenAdding(issues, true, { known: false, heldFieldIds: [] }).requiredIssues).toHaveLength(1)
    expect(blockLeftOutWhenAdding(issues, true, null).requiredIssues).toHaveLength(1)
  })

  // A colour without a match goes with the Web Color Trendyol itself shows for it (server TrendyolOwnWebColors): the card says no gap.
  it('drops the Web Color gap of a colour the send takes from the store, and only that one', () => {
    const gap = (label: string, attribute = 'Web Color') => ({
      attribute, detail: label, state: 'values' as const,
      fix: { externalAttributeId: '348', attributeName: attribute, localValueId: label, valueLabel: label }
    })
    const issues: PublicationAttributeIssues = { requiredIssues: [gap('Kırmızı'), gap('Violet'), gap('Violet', 'Desen')], optionalWarnings: [] }
    expect(lacksWebColorMatch(issues)).toBe(true)
    expect(withoutOwnWebColors(issues, null)).toBe(issues)
    expect(withoutOwnWebColors(issues, { known: true, heldFieldIds: ['348'], ownWebColors: null })).toBe(issues)
    const left = withoutOwnWebColors(issues, { known: true, heldFieldIds: ['348'], ownWebColors: ['VIOLET'] })
    expect(left.requiredIssues).toEqual([gap('Kırmızı'), gap('Violet', 'Desen')])
  })
})
