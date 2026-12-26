// Bulk Satışa Aç / Satışa Kapat: the selection goes out in chunks, one after the other. A failed chunk stops the run;
// the chunks before it are already saved, so the result names what went through and what did not.

export type ChunkRunResult = { doneIds: string[]; remainingIds: string[]; error: unknown }

export async function runInChunks(ids: readonly string[], chunkSize: number, send: (chunk: string[]) => Promise<unknown>, onProgress?: (done: number, total: number) => void): Promise<ChunkRunResult> {
  const doneIds: string[] = []
  for (let index = 0; index < ids.length; index += chunkSize) {
    const chunk = ids.slice(index, index + chunkSize)
    try {
      await send(chunk)
    } catch (error) {
      return { doneIds, remainingIds: ids.slice(index), error }
    }
    doneIds.push(...chunk)
    onProgress?.(doneIds.length, ids.length)
  }
  return { doneIds, remainingIds: [], error: null }
}

// skippedCount: cards of the sent chunks the server left closed for a missing required field (Satışa Aç only); they are
// counted apart from the updated ones and named by the caller's notification.
export function bulkStatusResultMessage(statusLabel: string, result: ChunkRunResult, skippedCount = 0): { title: string; message: string; kind: 'success' | 'error' } {
  const reason = result.error instanceof Error ? result.error.message : 'Toplu durum güncelleme başarısız.'
  const updated = Math.max(0, result.doneIds.length - skippedCount)
  if (!result.remainingIds.length && !skippedCount) return { title: 'Ürün Durumları Güncellendi', message: `${updated} renk kartının durumu “${statusLabel}” olarak güncellendi.`, kind: 'success' }
  if (!result.remainingIds.length) return { title: updated ? 'Ürün Durumları Kısmen Güncellendi' : 'Ürün Durumları Güncellenemedi', message: `${updated} renk kartı “${statusLabel}” olarak güncellendi.`, kind: 'error' }
  if (!result.doneIds.length) return { title: 'Ürün Durumları Güncellenemedi', message: reason, kind: 'error' }
  return { title: 'Ürün Durumları Kısmen Güncellendi', message: `${updated} renk kartı “${statusLabel}” olarak güncellendi; kalan ${result.remainingIds.length} renk kartı güncellenemedi: ${reason}`, kind: 'error' }
}

// Which selected records a Satışa Aç / Satışa Kapat would change: those already in the target status are left out, so
// no no-op update is sent. A draft is left out too: it goes on sale only from its editor, with every rule met (the
// server leaves it as it is as well). A record whose status the list does not hold stays in: unknown is never read as
// "already".
export type BulkStatusPlan = { targetIds: string[]; alreadyIds: string[]; draftIds: string[] }

export function bulkStatusPlan(ids: readonly string[], statusOf: (id: string) => string | null | undefined, target: 'ACTIVE' | 'ARCHIVED'): BulkStatusPlan {
  const targetIds: string[] = []
  const alreadyIds: string[] = []
  const draftIds: string[] = []
  for (const id of ids) {
    const status = statusOf(id)?.trim().toUpperCase()
    if (status === target) alreadyIds.push(id)
    else if (status === 'DRAFT') draftIds.push(id)
    else targetIds.push(id)
  }
  return { targetIds, alreadyIds, draftIds }
}
