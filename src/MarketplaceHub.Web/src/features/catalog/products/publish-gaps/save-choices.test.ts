import { QueryClient } from '@tanstack/react-query'
import { beforeEach, describe, expect, it, vi } from 'vitest'

const api = vi.hoisted(() => ({
  calls: [] as Array<{ method: string; path: string; ifMatch?: string; body?: Record<string, unknown> }>,
  refuse: (_path: string): [number, string, string] | null => null,
  saved: {} as Record<string, { externalId: string; version: number }>
}))
vi.mock('../../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET'
      const headers = init?.headers as Record<string, string> | undefined
      api.calls.push({ method, path, ifMatch: headers?.['If-Match'], body: init?.body ? JSON.parse(String(init.body)) : undefined })
      if (method === 'PUT') {
        const refusal = api.refuse(path)
        if (refusal) throw new original.ApiRequestError(refusal[2], refusal[0], refusal[1])
        return { version: 2 }
      }
      if (path.startsWith('/mappings/categories/')) return api.saved[path.split('?')[0]] ?? null
      return []
    })
  }
})

import { queryKeys } from '../../../../shared/api/query-keys'
import { collectPublishGaps } from './collect-gaps'
import { entry, missingValue, readinessOf, unmapped } from '../../../../test/publish-gaps'
import { recheckAfterSaves, saveChoices, waitingChoices, type GapChoice } from './save-choices'

const stores = [{ id: 'ty', platformCode: 'TRENDYOL', displayName: 'Trendyol' }, { id: 'hb', platformCode: 'HEPSIBURADA', displayName: 'Hepsiburada' }]
const readiness = readinessOf({
  ty: [
    entry('a1', 'A', { mappingIssues: [missingValue('xl', 'XL'), missingValue('2xl', '2XL')] }),
    entry('b1', 'B', { categoryId: 'gomlek', categoryName: 'Gömlek', categoryScope: '20', mappingIssues: [missingValue('xl', 'XL')] }),
    entry('c1', 'C', { categoryId: 'etek', categoryName: 'Etek' })
  ],
  hb: [entry('a1', 'A', unmapped), entry('b1', 'B', { ...unmapped, categoryId: 'gomlek', categoryName: 'Gömlek' })]
})
const gaps = collectPublishGaps(readiness, stores)
const pick = (externalId: string): GapChoice => ({ externalId, label: externalId, snapshotId: 'old-list' })
const choices = new Map([['value:ty:10:beden:xl', pick('v-xl')], ['category:hb:gomlek', pick('20')], ['category:hb:bluz', pick('10')]])

beforeEach(() => { api.calls = []; api.refuse = () => null; api.saved = {} })

describe('saveChoices', () => {
  it('saves the categories first, then the values, one after another, with the version read right before', async () => {
    api.saved = { '/mappings/categories/bluz': { externalId: '9', version: 4 } }
    const client = new QueryClient()
    client.setQueryData(queryKeys.referenceCategories('hb'), { snapshotId: 'current-list', items: [] })
    const done: number[] = []
    const result = await saveChoices(client, waitingChoices(gaps, choices), count => done.push(count))
    expect(result.refused).toEqual([])
    expect(done).toEqual([1, 2, 3])
    expect(api.calls.filter(call => call.method === 'PUT')).toEqual([
      { method: 'PUT', path: '/mappings/categories/bluz', ifMatch: '"v4"', body: { connectionId: 'hb', snapshotId: 'current-list', externalId: '10', status: 'VERIFIED' } },
      { method: 'PUT', path: '/mappings/categories/gomlek', ifMatch: undefined, body: { connectionId: 'hb', snapshotId: 'current-list', externalId: '20', status: 'VERIFIED' } },
      { method: 'PUT', path: '/mappings/attribute-values/xl', ifMatch: undefined, body: { connectionId: 'ty', snapshotId: 'old-list', scopeExternalId: '10/beden', externalId: 'v-xl', status: 'VERIFIED', updateTemplate: true } }
    ])
    // Mapping saves only: no job, no publication, no price or stock request.
    expect(api.calls.every(call => call.path.startsWith('/mappings/'))).toBe(true)
  })

  it('keeps going after a refusal in the middle and names its reason', async () => {
    api.refuse = path => path.endsWith('/gomlek') ? [412, 'CONCURRENCY_CONFLICT', 'x'] : null
    const result = await saveChoices(new QueryClient(), waitingChoices(gaps, choices))
    expect(result.saved.map(item => item.gap.key)).toEqual(['category:hb:bluz', 'value:ty:10:beden:xl'])
    expect(result.refused.map(refused => [refused.item.gap.key, refused.changedMeanwhile, refused.message])).toEqual([['category:hb:gomlek', true, 'Eşleme bu sırada başka bir işlemle değişti. Liste yenilendi; kontrol edip yeniden deneyin.']])
  })

  it('takes a change of a mapped category, but not the category it already has', () => {
    const change = new Map([['category:ty:bluz', pick('20')], ['category:ty:gomlek', pick('20')]])
    expect(waitingChoices(gaps, change).map(item => [item.gap.key, item.gap.kind === 'category' && item.gap.current?.externalId])).toEqual([['category:ty:bluz', '10']])
  })

  it('leaves out the values of a category being changed, and keeps them for when the change is dropped', () => {
    expect(waitingChoices(gaps, choices, new Set(['category:ty:bluz'])).map(item => item.gap.key)).toEqual(['category:hb:bluz', 'category:hb:gomlek'])
    expect(waitingChoices(gaps, choices, new Set(['category:hb:bluz'])).map(item => item.gap.key)).toEqual(['category:hb:bluz', 'category:hb:gomlek', 'value:ty:10:beden:xl'])
  })

  it('drops a choice whose gap is gone', () => {
    const left = collectPublishGaps(readinessOf({ hb: [entry('a1', 'A', unmapped)] }), stores)
    expect(waitingChoices(left, choices).map(item => item.gap.key)).toEqual(['category:hb:bluz'])
  })
})

describe('recheckAfterSaves', () => {
  const items = waitingChoices(gaps, choices)
  const item = (key: string) => items.find(candidate => candidate.gap.key === key)!

  it('checks a mapped category on its own store only, and waits for its fields', () => {
    expect(recheckAfterSaves({ saved: [item('category:hb:bluz')], refused: [] }, readiness)).toEqual({ targets: [{ connectionId: 'hb', categoryIds: ['bluz'] }], mapped: [{ connectionId: 'hb', categoryIds: ['bluz'] }] })
  })

  it('checks every category of the store whose products use the saved value for that field, and no other', () => {
    expect(recheckAfterSaves({ saved: [item('value:ty:10:beden:xl')], refused: [] }, readiness)).toEqual({ targets: [{ connectionId: 'ty', categoryIds: ['bluz', 'gomlek'] }], mapped: [] })
  })

  it('looks again at a refused one only when another save changed it', () => {
    const refused = { item: item('category:hb:bluz'), message: 'x' }
    expect(recheckAfterSaves({ saved: [], refused: [{ ...refused, changedMeanwhile: false }] }, readiness).targets).toEqual([])
    expect(recheckAfterSaves({ saved: [], refused: [{ ...refused, changedMeanwhile: true }] }, readiness)).toEqual({ targets: [{ connectionId: 'hb', categoryIds: ['bluz'] }], mapped: [] })
  })
})
