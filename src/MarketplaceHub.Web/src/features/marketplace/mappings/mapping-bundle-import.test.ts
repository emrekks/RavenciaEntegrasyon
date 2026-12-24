import { beforeEach, describe, expect, it, vi } from 'vitest'

type Call = { method: string; path: string; ifMatch: string | null; body: unknown }
const api = vi.hoisted(() => ({ calls: [] as Call[], refusePut: new Set<string>(), valueMappings: [] as unknown[], attributeMappings: [] as unknown[] }))

const mapping = (
  localId: string,
  externalId: string,
  extra: Record<string,
  unknown> = {}
) => (
  { id: `m-${localId}`, connectionId: 'c1', snapshotId: 's1', localId, scopeExternalId: '', externalId, status: 'VERIFIED', verifiedAt: null, version: 2, ...extra }
)

vi.mock('../../../shared/api', async importOriginal => {
  const original = await importOriginal<typeof import('../../../shared/api')>()
  return {
    ...original,
    hubApi: vi.fn(async (path: string, init?: RequestInit) => {
      const method = init?.method ?? 'GET'
      api.calls.push({ method, path, ifMatch: new Headers(init?.headers).get('If-Match'), body: init?.body ? JSON.parse(String(init.body)) : null })
      if (method === 'PUT' && api.refusePut.has(path)) throw new original.ApiRequestError('Eşleme bu sırada değişti.', 409)
      if (method === 'PUT') return {}
      if (path.startsWith('/mappings/categories?')) return [mapping('k-same', 'ext-same'), mapping('k-other', 'ext-held'), mapping('k-old', 'ext-old', { snapshotId: 's0', version: 5 })]
      if (path.startsWith('/mappings/attributes?')) return api.attributeMappings
      if (path.startsWith('/mappings/attribute-values?')) return api.valueMappings
      if (path === '/catalog/attributes/a-renk/values') return { id: 'a-renk', code: 'option-renk', name: 'Renk', dataType: 'SINGLE_SELECT', roles: ['OPTION'], values: [{ id: 'v-siyah', value: 'Siyah' }, { id: 'v-mavi-new', value: 'Mavi' }] }
      if (path.includes('/attributes/remote-renk/values?')) return { snapshotId: 'sv1', items: [{ externalId: 'r-mavi' }, { externalId: 'r-siyah' }] }
      if (path.includes('/attributes?')) return { snapshotId: 'sa1', items: [{ externalId: 'remote-renk' }, { externalId: 'remote-web' }] }
      return null
    })
  }
})

import { backupFitsPlatform, importMappingBundle, mappingImportStep, mappingImportSummary, type MappingTransferBundle } from './mapping-bundle-import'
import type { LocalAttribute, LocalCategory } from './mapping-pages/mapping-shared'

const category = (id: string, name: string) => ({ id, name, path: name, depth: 0, parentId: null, isLeaf: true, isActive: true, version: 1 }) as unknown as LocalCategory
const categories = ['k-same', 'k-other', 'k-old', 'k-new', 'k-refused'].map(id => category(id, `Kategori ${id}`))
const renk = { id: 'a-renk', code: 'option-renk', name: 'Renk', dataType: 'SINGLE_SELECT', roles: ['OPTION'], values: [{ id: 'v-siyah', value: 'Siyah' }] } as unknown as LocalAttribute
const bundle: MappingTransferBundle = {
  format: 'RAVENCIA_MAPPING_BUNDLE', version: 1, exportedAt: '2026-11-25T00:00:00Z',
  categories,
  attributes: [{ ...renk, values: [{ id: 'src-siyah', value: 'Siyah' }, { id: 'src-mavi', value: 'Mavi' }] } as unknown as LocalAttribute],
  categoryMappings: [mapping('k-same', 'ext-same'), mapping('k-other', 'ext-file'), mapping('k-refused', 'ext-r'), mapping('k-new', 'ext-new'), mapping('k-old', 'ext-old')] as never,
  attributeMappings: [],
  attributeValueMappings: [mapping('src-mavi', 'r-mavi', { scopeExternalId: 'cat-1/remote-renk' })] as never
}
const selection = { categories: true, options: true, attributes: true, mappings: true }

beforeEach(() => { api.calls.length = 0; api.refusePut.clear(); api.valueMappings = []; api.attributeMappings = [] })

describe('mapping backup import (A-7)', () => {
  it('reads each mapping first: skips an identical one, lists a different one, writes a stale one at its version and goes on past a refusal', async () => {
    api.refusePut.add('/mappings/categories/k-refused')
    const result = await importMappingBundle({ bundle, selection, connectionId: 'c1', referenceSnapshotId: 's1', categories, attributes: [renk] })
    const puts = api.calls.filter(call => call.method === 'PUT').map(call => [call.path, call.ifMatch, (call.body as { externalId: string }).externalId])
    expect(puts).toEqual([
      ['/mappings/categories/k-refused', null, 'ext-r'],
      ['/mappings/categories/k-new', null, 'ext-new'],
      ['/mappings/categories/k-old', '"v5"', 'ext-old'],
      // The value added from the file is mapped through the id the POST answered with.
      ['/mappings/attribute-values/v-mavi-new', null, 'r-mavi']
    ])
    expect(api.calls.find(call => call.path === '/catalog/attributes/a-renk/values')?.body).toEqual([{ value: 'Mavi', sortOrder: 1 }])
    expect(result).toEqual({ written: 3, unchanged: 1, unplaced: 0, conflicts: ['Kategori k-other'], failures: ['Kategori k-refused: Eşleme bu sırada değişti.'] })
    expect(mappingImportSummary(result)).toEqual({
      kind: 'warning',
      message: '3 eşleme yazıldı, 1 aynı olduğu için atlandı, 0 yerleştirilemedi (hedef yok), 1 çakışma. Panelde farklı eşlemesi olduğu için değiştirilmedi: Kategori k-other. 1 kayıt yazılamadı: Kategori k-refused: Eşleme bu sırada değişti.'
    })
  })

  it('decides one mapping from what the panel holds', () => {
    expect(mappingImportStep(undefined, 'x', 's1')).toEqual({ write: true, ifMatch: null })
    expect(mappingImportStep(mapping('l', 'x'), 'x', 's1')).toEqual({ write: false, reason: 'same' })
    expect(mappingImportStep(mapping('l', 'y'), 'x', 's1')).toEqual({ write: false, reason: 'conflict' })
    expect(mappingImportStep(mapping('l', 'x', { status: 'SUGGESTED', version: 7 }), 'x', 's1')).toEqual({ write: true, ifMatch: '"v7"' })
  })

  it('is red only when nothing was written and something failed, amber when some had no place to go, green when all went', () => {
    expect(mappingImportSummary({ written: 0, unchanged: 0, unplaced: 0, conflicts: [], failures: ['A: x'] }).kind).toBe('error')
    expect(mappingImportSummary({ written: 2, unchanged: 1, unplaced: 3, conflicts: [], failures: [] })).toEqual({ kind: 'warning', message: '2 eşleme yazıldı, 1 aynı olduğu için atlandı, 3 yerleştirilemedi (hedef yok), 0 çakışma.' })
    expect(mappingImportSummary({ written: 2, unchanged: 1, unplaced: 0, conflicts: [], failures: [] }).kind).toBe('success')
  })

  // Review of A-7: the server keys a value mapping by its marketplace value too, so a panel value already mapped to
  // another marketplace value gets this one beside it (no If-Match), never a conflict; the same pair is still skipped.
  it('adds a value mapping beside one held for another marketplace value, and skips the same pair', async () => {
    const valueOnly = { ...bundle, categoryMappings: [] }
    api.valueMappings = [mapping('v-mavi-new', 'r-baska', { scopeExternalId: 'cat-1/remote-renk', snapshotId: 'sv1' })]
    const added = await importMappingBundle({ bundle: valueOnly, selection, connectionId: 'c1', referenceSnapshotId: 's1', categories, attributes: [renk] })
    expect(api.calls.filter(call => call.method === 'PUT').map(call => [call.path, call.ifMatch, (call.body as { externalId: string }).externalId])).toEqual([['/mappings/attribute-values/v-mavi-new', null, 'r-mavi']])
    expect(added).toMatchObject({ written: 1, unchanged: 0, conflicts: [] })
    api.calls.length = 0
    api.valueMappings = [mapping('v-mavi-new', 'r-mavi', { scopeExternalId: 'cat-1/remote-renk', snapshotId: 'sv1' })]
    const same = await importMappingBundle({ bundle: valueOnly, selection, connectionId: 'c1', referenceSnapshotId: 's1', categories, attributes: [renk] })
    expect(api.calls.filter(call => call.method === 'PUT')).toEqual([])
    expect(same).toMatchObject({ written: 0, unchanged: 1, conflicts: [] })
  })

  // L48-06: the value ids were known only when the attributes were imported too.
  it('writes the value mappings with only Eşleşmeler chosen, on the panel values that carry the same id', async () => {
    const result = await importMappingBundle({
      bundle: { ...bundle, categoryMappings: [], attributeValueMappings: ['v-siyah', 'v-yok'].map(id => mapping(id, 'r-siyah', { scopeExternalId: 'cat-1/remote-renk' })) as never },
      selection: { categories: false, options: false, attributes: false, mappings: true },
      connectionId: 'c1',
      referenceSnapshotId: 's1',
      categories,
      attributes: [renk]
    })
    expect(api.calls.filter(call => call.method === 'PUT').map(call => call.path)).toEqual(['/mappings/attribute-values/v-siyah'])
    expect(result).toMatchObject({ written: 1, unplaced: 1, failures: [] })
  })

  it('counts a mapping with no panel item or marketplace record to put it on apart from an unchanged one', async () => {
    const result = await importMappingBundle({
      bundle: { ...bundle, categoryMappings: [mapping('k-missing', 'ext-x')] as never, attributeValueMappings: [mapping('src-mavi', 'r-yok', { scopeExternalId: 'cat-1/remote-renk' })] as never },
      selection,
      connectionId: 'c1',
      referenceSnapshotId: 's1',
      categories,
      attributes: [renk]
    })
    expect(result).toMatchObject({ written: 0, unchanged: 0, unplaced: 2 })
  })
})

// Owner, 17 Dec 2026: a panel attribute may hold several fields of a category; two attributes never share one.
describe('mapping backup import of an attribute on several fields', () => {
  const fields = [mapping('a-renk', 'remote-renk', { scopeExternalId: 'cat-1', snapshotId: 'sa1' }), mapping('a-renk', 'remote-web', { scopeExternalId: 'cat-1', snapshotId: 'sa1' })]
  const attributeBundle = { ...bundle, categoryMappings: [], attributeValueMappings: [], attributeMappings: fields } as unknown as MappingTransferBundle
  const attributesOnly = { categories: false, options: false, attributes: false, mappings: true }

  it('writes the second field of an attribute beside its first instead of calling it a conflict', async () => {
    api.attributeMappings = [fields[0]]
    const result = await importMappingBundle({ bundle: attributeBundle, selection: attributesOnly, connectionId: 'c1', referenceSnapshotId: 's1', categories, attributes: [renk] })
    const puts = api.calls.filter(call => call.method === 'PUT').map(call => [call.path, call.ifMatch, (call.body as { externalId: string }).externalId])
    expect(puts).toEqual([['/mappings/attributes/a-renk', null, 'remote-web']])
    expect(result).toMatchObject({ written: 1, unchanged: 1, conflicts: [] })
  })

  it('leaves a field another attribute holds as a conflict', async () => {
    api.attributeMappings = [fields[0], mapping('a-other', 'remote-web', { scopeExternalId: 'cat-1', snapshotId: 'sa1' })]
    const result = await importMappingBundle({ bundle: attributeBundle, selection: attributesOnly, connectionId: 'c1', referenceSnapshotId: 's1', categories, attributes: [renk] })
    expect(api.calls.filter(call => call.method === 'PUT')).toEqual([])
    expect(result).toMatchObject({ written: 0, unchanged: 1, conflicts: ['Renk'] })
  })
})

// L48-18: a Trendyol backup loaded on the PttAVM tab tied categories to whatever carried the same number there.
describe('the marketplace of a mapping backup', () => {
  const connections = [{ id: 'ty', platformCode: 'TRENDYOL' }, { id: 'ptt', platformCode: 'PTTAVM' }]
  const check = (platformCode: unknown, connectionId: string, answer = false) => {
    const confirm = vi.fn(async () => answer)
    return { confirm, fits: backupFitsPlatform({ platformCode, mappings: [{ connectionId }], connections, target: 'PTTAVM', confirm }) }
  }

  it('refuses another marketplace, named in the file or by the connection of its mappings', async () => {
    await expect(check('TRENDYOL', 'silinmis').fits).rejects.toThrow('Bu yedekteki eşleşmeler Trendyol için; PttAVM sekmesine yüklenemez.')
    await expect(check(undefined, 'ty').fits).rejects.toThrow('Trendyol')
  })

  it('goes on for the same marketplace, and for a file without mappings', async () => {
    expect(await check('PTTAVM', 'silinmis').fits).toBe(true)
    expect(await check(undefined, 'ptt').fits).toBe(true)
    expect(await backupFitsPlatform({ mappings: [], connections, target: 'PTTAVM', confirm: async () => false })).toBe(true)
  })

  it('asks when neither the file nor a known connection tells', async () => {
    for (const answer of [true, false]) {
      const { confirm, fits } = check(undefined, 'silinmis', answer)
      expect(await fits).toBe(answer)
      expect(confirm).toHaveBeenCalledOnce()
    }
  })
})
