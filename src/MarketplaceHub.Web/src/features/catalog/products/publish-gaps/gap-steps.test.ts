import { describe, expect, it } from 'vitest'
import { emptyMaterial, entry, missingValue, readinessOf, unmapped } from '../../../../test/publish-gaps'
import { collectPublishGaps } from './collect-gaps'
import { mergeSeen, modelsHeld, productSteps, shownSteps, stepChoices, storeSteps, type SeenSteps } from './gap-steps'
import { storeStatus } from './GapSide'
import { waitingChoices, type GapChoice } from './save-choices'

// Trendyol has Bluz (scope 10), Gömlek (20) and Etek mapped and lacks XL and 2XL; Hepsiburada lacks both categories; A lacks Materyal.
const stores = [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }, { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada' }]
const readiness = readinessOf({
  ty: [
    entry('a1', 'A', { mappingIssues: [missingValue('xl', 'XL'), missingValue('2xl', '2XL')], productGaps: [emptyMaterial] }),
    entry('b1', 'B', { categoryId: 'gomlek', categoryName: 'Gömlek', categoryScope: '20', mappingIssues: [missingValue('xl', 'XL')] }),
    entry('c1', 'C', { categoryId: 'etek', categoryName: 'Etek' })
  ],
  hb: [entry('a1', 'A', { ...unmapped, productGaps: [emptyMaterial] }), entry('b1', 'B', { ...unmapped, categoryId: 'gomlek', categoryName: 'Gömlek' })]
})
const gaps = collectPublishGaps(readiness, stores)
const pick = (externalId: string): GapChoice => ({ externalId, label: externalId, snapshotId: 'list' })
const views = new Map([['ty', storeSteps(gaps, 'ty')], ['hb', storeSteps(gaps, 'hb')], ['products', productSteps(gaps)]])
const none = { choices: new Map<string, GapChoice>(), changing: new Set<string>(), reading: false }

describe('the steps of a store', () => {
  it('are its categories, a step per field whose values it lacks, and what the products lack for it', () => {
    expect(views.get('ty')!.map(step => [step.kind, step.key, step.title])).toEqual([
      ['category', 'category:ty', 'Kategori'], ['value', 'value:ty:Beden', 'Beden Değerleri'], ['product', 'product:ty', 'Ürün Bilgisi']
    ])
    const values = views.get('ty')![1]
    // XL and 2XL in Bluz, XL in Gömlek: the lists are not known to be one, so the categories are asked apart.
    expect(values.kind === 'value' && values.groups.map(group => group.map(gap => gap.valueLabel))).toEqual([['XL', '2XL'], ['XL']])
    expect(views.get('hb')!.map(step => step.title)).toEqual(['Kategori', 'Ürün Bilgisi'])
    const category = views.get('hb')![0]
    expect(category.kind === 'category' && category.cells.map(cell => [cell.row.name, cell.lacking])).toEqual([['Bluz', true], ['Gömlek', true]])
  })

  it('under "Ürün Bilgileri" are a step per field, counted once', () => {
    expect(views.get('products')!.map(step => step.title)).toEqual(['Materyal'])
    expect(modelsHeld(views.get('products')!)).toEqual({ models: 1, unread: 0 })
  })

  it('stay on the list once seen, ticked when their gaps are gone, and a later one joins them', () => {
    const seen = mergeSeen(new Map(), views)
    expect(mergeSeen(seen, views)).toBe(seen)
    // Trendyol's values were saved: the step is gone from the gaps but not from the list.
    const after = shownSteps(seen.get('ty'), views.get('ty')!.filter(step => step.kind !== 'value'), none)
    expect(after.map(step => [step.title, step.state])).toEqual([['Kategori', 'done'], ['Beden Değerleri', 'done'], ['Ürün Bilgisi', 'open']])
    const later: SeenSteps = mergeSeen(seen, new Map([['hb', [...views.get('hb')!, ...views.get('ty')!.filter(step => step.kind === 'value')]]]))
    expect(shownSteps(later.get('hb'), views.get('hb')!, none).map(step => step.title)).toEqual(['Kategori', 'Beden Değerleri', 'Ürün Bilgisi'])
  })

  it('lock a field’s values while their category is changed or chosen, and read them again while the store is checked', () => {
    const seen = mergeSeen(new Map(), views)
    const state = (context: typeof none) => shownSteps(seen.get('ty'), views.get('ty')!, context).map(step => step.state)
    expect(state(none)).toEqual(['done', 'open', 'open'])
    expect(state({ ...none, changing: new Set(['category:ty:bluz']) })).toEqual(['open', 'locked', 'open'])
    expect(state({ ...none, choices: new Map([['category:ty:gomlek', pick('30')]]) })).toEqual(['done', 'locked', 'open'])
    expect(state({ ...none, reading: true })).toEqual(['done', 'reading', 'open'])
  })

  it('save their own choices only, and say which hold one not saved', () => {
    const choices = new Map([['category:hb:bluz', pick('10')], ['category:hb:gomlek', pick('20')], ['value:ty:10:beden:xl', pick('v-xl')]])
    const waiting = waitingChoices(gaps, choices)
    expect(stepChoices(views.get('hb')![0], waiting).map(item => item.gap.key)).toEqual(['category:hb:bluz', 'category:hb:gomlek'])
    expect(stepChoices(views.get('ty')![1], waiting).map(item => item.gap.key)).toEqual(['value:ty:10:beden:xl'])
    expect(stepChoices(views.get('ty')![2], waiting)).toEqual([])
    const seen = mergeSeen(new Map(), views)
    expect(shownSteps(seen.get('ty'), views.get('ty')!, { ...none, choices }).map(step => step.unsaved)).toEqual([false, true, false])
  })

  // L44-1: a record that could not be read is not called lacking, and holds back only the stores that asked for it.
  it('count a record that could not be read apart from the models that lack something', () => {
    const found = collectPublishGaps(readinessOf({ ty: [entry('x1', 'X', { unread: 'Ürün okunamadı.' })], hb: [] }), stores)
    expect(modelsHeld(productSteps(found))).toEqual({ models: 0, unread: 1 })
    expect(found.checks.map(check => check.storeIds)).toEqual([['ty']])
  })

  it('leave a store ready only when nothing of it is waited for or unread', () => {
    const done = shownSteps(mergeSeen(new Map(), views).get('ty'), views.get('ty')!.slice(0, 1), none)
    expect(storeStatus(done, false)).toEqual({ tone: 'ok', text: 'Hazır' })
    // L44-5: the fields of a category mapped just now are on their way.
    expect(storeStatus(done, false, { waiting: true })).toEqual({ tone: 'busy', text: 'Kontrol ediliyor' })
    expect(storeStatus(done, false, { unread: true })).toEqual({ tone: 'warning', text: 'Okunamayan kayıt var' })
    // A step that is left says more than either.
    expect(storeStatus(shownSteps(mergeSeen(new Map(), views).get('ty'), views.get('ty')!, none), false, { waiting: true, unread: true }).text).toBe('2 adım kaldı')
  })
})
