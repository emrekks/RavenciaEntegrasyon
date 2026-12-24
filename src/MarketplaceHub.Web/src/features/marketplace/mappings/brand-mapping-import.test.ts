import { describe, expect, it } from 'vitest'
import { brandMappingImportSummary, importBrandMappingItems } from './brand-mapping-import'

describe('brand mapping backup import', () => {
  const write = () => ({ write: true, ifMatch: null }) as const
  const items = [{ localId: 'a', externalId: '1' }, { localId: 'b', externalId: '2' }, { localId: 'c', externalId: '3' }]

  it('goes on past a refused mapping and counts what was saved, skipped and refused', async () => {
    const sent: string[] = []
    const result = await importBrandMappingItems(items, {
      target: item => item.localId,
      step: write,
      nameOf: item => `Marka ${item.localId.toUpperCase()}`,
      send: async (_item, localId) => { if (localId === 'b') throw new Error('Sürüm değişti.'); sent.push(localId) }
    })
    expect(sent.sort()).toEqual(['a', 'c'])
    expect(result).toEqual({ mapped: 2, skipped: 0, unchanged: 0, conflicts: [], failures: [{ name: 'Marka B', message: 'Sürüm değişti.' }] })
  })

  it('skips a mapping with no target brand or marketplace value', async () => {
    const result = await importBrandMappingItems(items, { target: item => item.localId === 'a' ? null : item.localId, step: write, nameOf: item => item.localId, send: async () => undefined })
    expect(result).toEqual({ mapped: 2, skipped: 1, unchanged: 0, conflicts: [], failures: [] })
  })

  it('names what was done and the first refused brands', () => {
    const none = { created: 0, brandFailures: [], mapped: 0, skipped: 0, unchanged: 0, conflicts: [], failures: [] }
    expect(brandMappingImportSummary({ ...none, created: 1, mapped: 119, failures: [{ name: 'Marka X', message: 'Sürüm değişti.' }] }))
      .toEqual({ kind: 'warning', message: '1 marka oluşturuldu, 119 marka eşleştirmesi kaydedildi. 1 eşleştirme kaydedilemedi: Marka X (Sürüm değişti.).' })
    expect(brandMappingImportSummary({ ...none, mapped: 3, skipped: 2 }))
      .toEqual({ kind: 'warning', message: '0 marka oluşturuldu, 3 marka eşleştirmesi kaydedildi. 2 eşleştirme güncel referansta bulunamadığı için atlandı.' })
    expect(brandMappingImportSummary({ ...none, unchanged: 2, conflicts: ['Moda'] }))
      .toEqual({ kind: 'warning', message: '0 marka oluşturuldu, 0 marka eşleştirmesi kaydedildi. 2 eşleştirme zaten aynı. Panelde farklı eşlemesi olduğu için değiştirilmedi: Moda.' })
    expect(brandMappingImportSummary({ ...none, unchanged: 2 }).kind).toBe('success')
    expect(brandMappingImportSummary({ ...none, failures: [{ name: 'A', message: 'x' }] }).kind).toBe('error')
  })

  // L48-05: a brand already mapped was sent bare and the server refused it (MAPPING_EXISTS).
  it('sends a held mapping at its version, skips the same one and names a different one', async () => {
    const sent: Array<[string, string | null]> = []
    const steps = { a: { write: false, reason: 'same' }, b: { write: false, reason: 'conflict' }, c: { write: true, ifMatch: '"v4"' } } as const
    const result = await importBrandMappingItems(items, {
      target: item => item.localId,
      step: (_item, localId) => steps[localId as keyof typeof steps],
      nameOf: item => `Marka ${item.localId.toUpperCase()}`,
      send: async (_item, localId, ifMatch) => { sent.push([localId, ifMatch]) }
    })
    expect(sent).toEqual([['c', '"v4"']])
    expect(result).toEqual({ mapped: 1, skipped: 0, unchanged: 1, conflicts: ['Marka B'], failures: [] })
  })
})
