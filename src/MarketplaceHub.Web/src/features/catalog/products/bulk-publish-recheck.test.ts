import { QueryClient } from '@tanstack/react-query'
import { beforeEach, describe, expect, it, vi } from 'vitest'

// Thirty records in two categories on three stores: what a scoped recheck asks the server.
const api = vi.hoisted(() => ({ calls: [] as string[], extraRequirement: false, listMissing: false, mapped: true }))
vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  const respond = async (path: string) => {
    api.calls.push(path)
    if (/^\/products\/[^/]+$/.test(path)) { const id = path.split('/').pop()!; return {
      id, title: id, description: 'x', brandId: 'b', categoryId: Number(id) % 2 ? 'odd' : 'even', modelCode: `M${id}`, variants: [], mediaUrls: ['https://cdn.example/a.jpg'], attributes: []
    } }
    if (path.endsWith('/attribute-requirements')) {
      const attribute = { id: 'mat', version: 1, code: 'attribute-mat', name: 'Materyal', dataType: 'LIST', roles: ['ATTRIBUTE'], values: [{ id: 'm1', value: 'Pamuk' }] }
      return api.extraRequirement ? [{ attributeId: 'mat', isRequired: true, allowsCustomValue: false, displayOrder: 1, role: 'ATTRIBUTE', isWebColor: false, attribute }] : []
    }
    if (path.includes('/publication-status/')) return { actualStatus: 'UNKNOWN', lastJobStatus: null }
    if (path.startsWith('/mappings/categories/')) return api.mapped ? { externalId: '10', snapshotId: 's', status: 'VERIFIED', version: 1 } : null
    if (path.startsWith('/reference-data/categories?')) return { snapshotId: 's', items: [{ externalId: '10', name: 'Bluz', isActive: true, isLeaf: true }] }
    if (path.includes('/attributes?')) {
      if (path.startsWith('/reference-data') && api.listMissing) throw new original.ApiRequestError('Liste yok', 422, 'REFERENCE_SNAPSHOT_UNAVAILABLE')
      return path.startsWith('/reference-data') ? { snapshotId: 'a', items: [] } : []
    }
    return []
  }
  return { ...original, hubApi: vi.fn(respond), loadAllPages: vi.fn(async () => ({ items: [{ id: 'odd', name: 'Tek' }, { id: 'even', name: 'Çift' }], nextCursor: null, hasMore: false })) }
})

import { checkProductReadiness, type BulkProductReadiness, type CheckedRecord, type ReadinessRun } from './bulk-publish-readiness'
import { recheckTargets, type ReadinessResults, type RecheckTarget } from './bulk-publish-recheck'
import { readyRun } from '../../../test/publication-readiness-answers'

const connections = ['ty', 'hb', 'n11'].map(id => ({ id, platformCode: { ty: 'TRENDYOL', hb: 'HEPSIBURADA', n11: 'N11' }[id]!, displayName: id }))
const ids = Array.from({ length: 30 }, (_, index) => String(index + 1))

async function checkAll() {
  const client = new QueryClient()
  const records = new Map<string, CheckedRecord>()
  const results: ReadinessResults = new Map()
  for (const id of ids) results.set(id, await checkProductReadiness(client, id, null, connections, readyRun(['ty', 'hb', 'n11']), record => records.set(id, record)))
  const recheck = async (targets: RecheckTarget[], run: Partial<Pick<ReadinessRun, 'fresh'>> = {}) => {
    const applied: Array<[string, BulkProductReadiness[]]> = []
    api.calls = []
    await recheckTargets({ client, records, results, connections, targets, run: { ...readyRun(['ty', 'hb', 'n11']), ...run }, apply: (place, _connectionId, entries) => applied.push([place, entries]), stopped: () => false })
    return applied
  }
  return recheck
}

beforeEach(() => { api.calls = []; api.extraRequirement = false; api.listMissing = false; api.mapped = true })

describe('recheckTargets', () => {
  it('asks only the target store and category, never the products again', async () => {
    const recheck = await checkAll()
    const applied = await recheck([{ connectionId: 'n11', categoryIds: ['odd'] }])
    expect(applied.map(([place, entries]) => [place, entries.length])).toEqual([['n11:odd', 15]])
    expect(api.calls.some(path => path.startsWith('/products/'))).toBe(false)
    expect(api.calls.filter(path => path.includes('connectionId=')).every(path => path.includes('connectionId=n11'))).toBe(true)
    // The category's requirements and the store's five sources, whatever the number of records.
    expect(api.calls).toHaveLength(6)
  })

  it('looks at every store of the category when the saved mapping brought a new required field', async () => {
    const recheck = await checkAll()
    api.extraRequirement = true
    const applied = await recheck([{ connectionId: 'n11', categoryIds: ['odd'] }])
    expect(applied.map(([place]) => place)).toEqual(['n11:odd', 'ty:odd', 'hb:odd'])
    expect(applied.every(([, entries]) => entries.every(entry => entry.productGaps?.some(gap => gap.label === 'Materyal')))).toBe(true)
  })

  it('asks for a field list that is not there once, and says it is on its way only right after a save', async () => {
    const recheck = await checkAll()
    api.listMissing = true
    const [[, waiting]] = await recheck([{ connectionId: 'hb', categoryIds: ['odd'] }], { fresh: () => true })
    expect(api.calls.filter(path => path.startsWith('/reference-data/categories/10/attributes'))).toHaveLength(1)
    expect(waiting.every(entry => entry.fetchingList && !entry.checkFailed)).toBe(true)
    const [[, failed]] = await recheck([{ connectionId: 'hb', categoryIds: ['odd'] }])
    expect(failed.every(entry => !entry.fetchingList && entry.checkError === 'hb özellik bilgisi alınamadı. Bilgi alınamadı. Eşleştirmeleri kontrol edip tekrar deneyin.')).toBe(true)
    // A failed recheck keeps nothing of what the check before it found.
    expect(failed.every(entry => !entry.mappingIssues && !entry.fixes.length)).toBe(true)
  })
})
