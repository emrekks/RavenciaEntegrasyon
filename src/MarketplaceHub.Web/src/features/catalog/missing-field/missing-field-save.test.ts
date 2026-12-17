import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { CategoryRequirement } from '../product-editor/publication-readiness'

const api = vi.hoisted(() => ({ posts: [] as Array<{ path: string; body: Record<string, unknown>; key: string }>, answer: (_path: string, _body: Record<string, unknown>): unknown => ({ failures: [] }) }))
vi.mock('../../../shared/api', async importOriginal => ({
  ...await importOriginal<typeof import('../../../shared/api')>(),
  hubApi: vi.fn(async (path: string, init: RequestInit) => {
    const body = JSON.parse(String(init.body)) as Record<string, unknown>
    api.posts.push({ path, body, key: (init.headers as Record<string, string>)['Idempotency-Key'] })
    return api.answer(path, body)
  })
}))

import { missingFieldIssue, saveMissingField, type MissingFieldModel } from './missing-field-save'
import { isFillableRequirement } from './missing-fields'

const requirement = (dataType: string, values: string[] = [], role: 'ATTRIBUTE' | 'OPTION' = 'ATTRIBUTE', name = 'Materyal') => ({
  attributeId: 'mat', isRequired: true, allowsCustomValue: true, displayOrder: 1, role, isWebColor: false,
  attribute: { id: 'mat', version: 1, code: 'mat', name, dataType, values: values.map(value => ({ id: `v-${value}`, value })) }
}) as unknown as CategoryRequirement
const model = (code: string, ...productIds: string[]): MissingFieldModel => ({ key: code, code, productIds: productIds.length ? productIds : [`${code}-1`] })

beforeEach(() => { api.posts = []; api.answer = () => ({ failures: [] }) })

describe('saving a missing category attribute', () => {
  it('sends one value for every model as one item, and a value per model as one item per value, in one request', async () => {
    const list = requirement('SINGLE_SELECT', ['pamuk', 'keten'])
    await saveMissingField('attribute:mat', [model('A', 'a1', 'a2'), model('B')].map(item => ({ model: item, value: 'v-pamuk' })), list)
    await saveMissingField('attribute:mat', [{ model: model('A'), value: 'v-pamuk' }, { model: model('B'), value: 'v-keten' }, { model: model('C'), value: 'v-pamuk' }], list)
    const value = (valueId: string) => [{ valueId, textValue: null, numberValue: null, booleanValue: null }]
    expect(api.posts.map(post => [post.path, post.body])).toEqual([
      ['/products/bulk-attribute', { attributeId: 'mat', items: [{ productIds: ['a1', 'a2', 'B-1'], values: value('v-pamuk') }] }],
      ['/products/bulk-attribute', { attributeId: 'mat', items: [{ productIds: ['A-1', 'C-1'], values: value('v-pamuk') }, { productIds: ['B-1'], values: value('v-keten') }] }]
    ])
    expect(new Set(api.posts.map(post => post.key)).size).toBe(2)
  })

  it('sends a typed number, text or yes/no as the editor does', async () => {
    for (const [type, typed] of [['NUMBER', '12,5'], ['TEXT', ' El yapımı '], ['BOOLEAN', 'hayır']]) await saveMissingField('attribute:mat', [{ model: model('A'), value: typed }], requirement(type))
    expect(api.posts.map(post => (post.body.items as Array<{ values: unknown[] }>)[0].values[0])).toEqual([
      { valueId: null, textValue: null, numberValue: 12.5, booleanValue: null },
      { valueId: null, textValue: 'El yapımı', numberValue: null, booleanValue: null },
      { valueId: null, textValue: null, numberValue: null, booleanValue: false }
    ])
  })

  it('tells the models written from those left, by their products', async () => {
    api.answer = () => ({ failures: [{ model: 'B', code: 'CATEGORY_MISMATCH', message: 'Kategorisinde yok.', productIds: ['B-1'] }] })
    const outcome = await saveMissingField('attribute:mat', [model('A'), model('B')].map(item => ({ model: item, value: 'v-pamuk' })), requirement('SINGLE_SELECT', ['pamuk']))
    expect(outcome.saved.map(item => item.code)).toEqual(['A'])
    expect(outcome.failures).toEqual([{ model: model('B'), message: 'Kategorisinde yok.' }])
  })

  it('keeps a request under 500 records and stops at the one that failed, naming what was written', async () => {
    const many = Array.from({ length: 3 }, (_, index) => model(`M${index}`, ...Array.from({ length: 200 }, (_item, at) => `m${index}-${at}`)))
    api.answer = () => { if (api.posts.length === 2) throw new Error('Sunucuya ulaşılamadı.'); return { failures: [] } }
    const outcome = await saveMissingField('attribute:mat', many.map(item => ({ model: item, value: 'v-pamuk' })), requirement('SINGLE_SELECT', ['pamuk']))
    expect(api.posts.map(post => (post.body.items as Array<{ productIds: string[] }>)[0].productIds.length)).toEqual([400, 200])
    expect(outcome.saved.map(item => item.code)).toEqual(['M0', 'M1'])
    expect((outcome.error as Error).message).toBe('Sunucuya ulaşılamadı.')
  })
})

describe('saving a missing product field', () => {
  it('writes it as Toplu Değer Ata does, one request a value', async () => {
    await saveMissingField('desi', [{ model: model('A'), value: '0,5' }, { model: model('B'), value: '2' }, { model: model('C'), value: '0,5' }])
    expect(api.posts.map(post => [post.path, post.body])).toEqual([
      ['/products/bulk-field', { productIds: ['A-1', 'C-1'], field: 'desi', value: '0.5', overwrite: false }],
      ['/products/bulk-field', { productIds: ['B-1'], field: 'desi', value: '2', overwrite: false }]
    ])
  })

  it('asks for no overwrite and counts the models the server left because they were filled meanwhile', async () => {
    api.answer = () => ({ failures: [], leftFilledModels: 1 })
    const outcome = await saveMissingField('warrantyMonths', [model('A'), model('B'), model('C')].map(item => ({ model: item, value: '12' })))
    expect(api.posts.every(post => post.body.overwrite === false)).toBe(true)
    expect(outcome.saved.map(item => item.code)).toEqual(['A', 'B', 'C'])
    expect(outcome.leftFilled).toBe(1)
    api.answer = () => ({ failures: [] })
    expect((await saveMissingField('warrantyMonths', [{ model: model('A'), value: '12' }])).leftFilled).toBe(0)
  })

  it('never loses a refusal that names no model of the request', async () => {
    api.answer = () => ({ failures: [{ model: 'Başka', message: 'Bu markada aynı kodlu model var.' }] })
    const outcome = await saveMissingField('brandId', [model('A'), model('B')].map(item => ({ model: item, value: 'b1' })))
    expect((outcome.error as Error).message).toBe('Başka: Bu markada aynı kodlu model var.')
  })
})

describe('what the window may fill', () => {
  it('leaves the variant options and an attribute with no value to choose to their own screens', () => {
    expect(isFillableRequirement(requirement('SINGLE_SELECT', ['pamuk']))).toBe(true)
    expect(isFillableRequirement(requirement('TEXT'))).toBe(true)
    expect(isFillableRequirement(requirement('SINGLE_SELECT', ['Siyah'], 'OPTION', 'Renk'))).toBe(false)
    expect(isFillableRequirement({ ...requirement('SINGLE_SELECT'), allowsCustomValue: false })).toBe(false)
  })

  it("holds a value to the editor's rules", () => {
    expect(missingFieldIssue('desi', '0')).toContain('Desi sıfırdan büyük')
    expect(missingFieldIssue('warrantyMonths', '0')).toBeNull()
    expect(missingFieldIssue('deliveryDays', '31')).toContain('1-30 gün')
    expect(missingFieldIssue('attribute:mat', '12.5', requirement('NUMBER'))).toContain('Sayı okunamadı')
    expect(missingFieldIssue('attribute:mat', '', requirement('SINGLE_SELECT', ['pamuk']))).toBe('Değer seçin.')
  })
})
