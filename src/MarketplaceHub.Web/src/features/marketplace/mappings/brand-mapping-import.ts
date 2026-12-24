import { runInBatches } from './value-drafts'

export type BrandImportFailure = { name: string; message: string }

// A brand mapping backup's mappings, written four at a time (WEB-SAYFALAR-7). A refused one no longer stops the rest:
// it is counted with its brand's name, so the result says what was saved, skipped and refused. A mapping the panel
// already holds is not sent bare (the server refuses that): the same one is skipped or written at its version, a
// different one stays as it is and is named, as in the category backup (mapping-bundle-import.ts).
export async function importBrandMappingItems<T>(items: readonly T[], plan: {
  // The panel brand the mapping is written to, or null when it is skipped (no such brand, or the marketplace value is
  // not in the current reference list).
  target: (item: T) => string | null
  step: (item: T, targetLocalId: string) => { write: true; ifMatch: string | null } | { write: false; reason: 'same' | 'conflict' }
  nameOf: (item: T) => string
  send: (item: T, targetLocalId: string, ifMatch: string | null) => Promise<unknown>
}) {
  let skipped = 0
  let unchanged = 0
  const conflicts: string[] = []
  const planned = items.flatMap(item => {
    const targetLocalId = plan.target(item)
    if (!targetLocalId) { skipped++; return [] }
    const step = plan.step(item, targetLocalId)
    if (step.write) return [{ item, targetLocalId, ifMatch: step.ifMatch }]
    if (step.reason === 'same') unchanged++; else conflicts.push(plan.nameOf(item))
    return []
  })
  const result = await runInBatches(planned, 4, entry => plan.send(entry.item, entry.targetLocalId, entry.ifMatch))
  return {
    mapped: result.saved,
    skipped,
    unchanged,
    conflicts,
    failures: result.failures.map(failure => ({ name: plan.nameOf(failure.item.item), message: failure.error instanceof Error ? failure.error.message : 'Kaydedilemedi.' }))
  }
}

const listed = (names: readonly string[]) => names.slice(0, 3).join(', ') + (names.length > 3 ? ` ve ${names.length - 3} tane daha` : '')
const refused = (failures: readonly BrandImportFailure[]) => listed(failures.map(failure => `${failure.name} (${failure.message})`))

export type BrandImportResult = { created: number; brandFailures: readonly BrandImportFailure[] } & Awaited<ReturnType<typeof importBrandMappingItems>>

// Red when nothing was done and something was refused, amber when only part of the backup went, green otherwise.
export function brandMappingImportSummary(result: BrandImportResult): { message: string; kind: 'success' | 'warning' | 'error' } {
  const { created, brandFailures, mapped, skipped, unchanged, conflicts, failures } = result
  const message = [
    `${created} marka oluşturuldu, ${mapped} marka eşleştirmesi kaydedildi.`,
    brandFailures.length ? `${brandFailures.length} marka hazırlanamadı: ${refused(brandFailures)}.` : '',
    unchanged ? `${unchanged} eşleştirme zaten aynı.` : '',
    skipped ? `${skipped} eşleştirme güncel referansta bulunamadığı için atlandı.` : '',
    conflicts.length ? `Panelde farklı eşlemesi olduğu için değiştirilmedi: ${listed(conflicts)}.` : '',
    failures.length ? `${failures.length} eşleştirme kaydedilemedi: ${refused(failures)}.` : ''
  ].filter(Boolean).join(' ')
  const failed = brandFailures.length + failures.length > 0
  return { message, kind: failed && !mapped && !created ? 'error' : failed || skipped || conflicts.length ? 'warning' : 'success' }
}
