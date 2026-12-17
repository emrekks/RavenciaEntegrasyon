import { describe, expect, it } from 'vitest'
import { entry, missingValue, readinessOf } from '../../../../test/publish-gaps'
import type { BulkProductReadiness } from '../bulk-publish-readiness'
import { collectPublishGaps } from './collect-gaps'
import { keptFor, recheckAfterSaves, waitingChoices } from './save-choices'

const stores = [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }, { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada' }]
const gomlek = { categoryId: 'gomlek', categoryName: 'Gömlek', categoryScope: '20', categoryScopeName: 'Gömlek' }
const list = (...values: string[]) => ({ beden: values.map(value => { const [externalId, name] = value.split(':'); return { externalId, name, isActive: true } }) })
const xl = (id: string, model: string, overrides: Partial<BulkProductReadiness>) => entry(id, model, { mappingIssues: [missingValue('xl', 'XL')], ...overrides })
const valuesOf = (...entries: BulkProductReadiness[]) => collectPublishGaps(readinessOf({ ty: entries }), stores)

describe('a value several categories of a store wait for', () => {
  it('is one row where they offer the same values, with its categories and all its models', () => {
    const gaps = valuesOf(xl('a1', 'A', { valueLists: list('5:XL', '6:L') }), xl('b1', 'B', { ...gomlek, valueLists: list('6:L', '5:XL') }))
    expect(gaps.values).toHaveLength(1)
    expect(gaps.values[0]).toMatchObject({ categoryNames: ['Gömlek', 'Kadın Bluz'], scopes: ['20', '10'], categoryIds: ['gomlek', 'bluz'], offered: undefined })
    expect(gaps.values[0].models.map(model => model.code)).toEqual(['B', 'A'])
    expect([gaps.total, gaps.byStore.get('ty')]).toEqual([1, 1])
  })

  it('is one row where only other values differ, and then offers what both take', () => {
    const gaps = valuesOf(xl('a1', 'A', { valueLists: list('5:XL', '6:L', '7:Standart') }), xl('b1', 'B', { ...gomlek, valueLists: list('5:XL', '6:L', '8:46') }))
    expect(gaps.values).toHaveLength(1)
    expect([...gaps.values[0].offered!]).toEqual(['5', '6'])
  })

  it('stays two rows where a category needs another value, or its list is not here to compare', () => {
    const another = valuesOf(xl('a1', 'A', { valueLists: list('5:XL', '6:L') }), xl('b1', 'B', { ...gomlek, valueLists: list('9:XL', '6:L') }))
    expect(another.values.map(gap => gap.categoryNames)).toEqual([['Gömlek'], ['Kadın Bluz']])
    const unread = valuesOf(xl('a1', 'A', { valueLists: list('5:XL') }), xl('b1', 'B', gomlek))
    expect(unread.values).toHaveLength(2)
  })

  it('leaves a mapping that went out of date on its own: the template does not write over it', () => {
    const same = { valueLists: list('5:XL') }
    const gaps = valuesOf(xl('a1', 'A', same), xl('b1', 'B', { ...gomlek, ...same, mappingIssues: [missingValue('xl', 'XL', 'beden', 'stale')] }))
    expect(gaps.values.map(gap => [gap.categoryNames.join(), gap.stale])).toEqual([['Gömlek', true], ['Kadın Bluz', false]])
  })

  it('does not join stores, fields or values', () => {
    const own = { valueLists: { ...list('5:XL', '6:L'), boy: list('5:XL', '6:L').beden } }
    const gaps = collectPublishGaps(readinessOf({
      ty: [xl('a1', 'A', { ...own, mappingIssues: [missingValue('xl', 'XL'), missingValue('l', 'L'), missingValue('xl', 'XL', 'boy')] })], hb: [xl('a1', 'A', own)]
    }), stores)
    expect(gaps.values).toHaveLength(4)
  })

  it('keeps its choice when a category joins or leaves, saves once and checks every category again', () => {
    const same = { valueLists: list('5:XL') }
    const [bluz, shirt] = [xl('a1', 'A', same), xl('b1', 'B', { ...gomlek, ...same })]
    const choice = { externalId: '5', label: 'XL', snapshotId: 's' }
    const both = valuesOf(bluz, shirt)
    const choices = new Map(both.values[0].keys.map(key => [key, choice] as const))
    expect(waitingChoices(both, choices)).toHaveLength(1)
    for (const left of [valuesOf(bluz), valuesOf(shirt)]) expect(keptFor(choices, left.values[0])).toBe(choice)
    // Chosen while only one category asked for it.
    expect(waitingChoices(both, new Map([[valuesOf(bluz).values[0].key, choice]]))).toHaveLength(1)
    expect(recheckAfterSaves({ saved: waitingChoices(both, choices), refused: [] }, readinessOf({ ty: [bluz, shirt] })).targets).toEqual([{ connectionId: 'ty', categoryIds: ['gomlek', 'bluz'] }])
  })
})
