import { hubApi } from '../../../shared/api'
import { newIdempotencyKey } from '../../../shared/idempotency'
import type { Variant } from '../shared'
import { priceFieldText } from '../quick-price-edit'
import { bulkEditSummary, isStaleStockError } from '../variant-stock-set'
import { appliedAfter } from './quick-edit-applied'
import { costText, readCost } from './quick-edit-cost'
import { adjustPrice, readAdjustment } from './quick-price-adjust'
import type { PriceOperation } from './quick-price-operations'
import { messageOf } from '../../../shared/message-of'
// Loaded with it: Kaydet needs both, the window itself neither.
export { dropSavedTicks } from './quick-edit-saved-ticks'

// Toplu Düzenleme's Maliyet, the two actions that are needed only when pressed (loaded then, like quick-price-adjust): Uygula
// turns the typed value into cell drafts, Kaydet writes the drafts. The panel's cost only: nothing goes to a marketplace.
export const costWritesPath = '/variants/cost-writes'
// Variants per request (the server takes 500).
export const costWritesLimit = 200
const saveHint = 'Kaydetmek için alttaki çubuktaki Kaydet’e basın.'

type CostVariant = Pick<Variant, 'id' | 'sku' | 'costPrice'>
export type AppliedCost = { ok: true; drafts: Array<[string, string, string]>; notice: string; applied: string } | { ok: false; title: string; message: string }

// The typed value on each selected variant: written as typed (Değeri Yaz) or moved by a percent or an amount from the variant's
// own cost (its draft when it has one), to the kuruş. A variant with no cost cannot be moved by a percent or an amount; a cost
// is never taken below 0. A cost of 0 is "not entered" and shows as an empty box.
export function applyCostValue({ operation, text, variants, draftOf, summary }: { operation: PriceOperation; text: string; variants: ReadonlyArray<CostVariant>; draftOf: (id: string) => string | undefined; summary: string }): AppliedCost {
  if (text.trim() === '') return { ok: false, title: 'Değer Girilmedi', message: 'Uygulanacak maliyet değerini girin.' }
  const adjusting = operation === 'SET' ? null : readAdjustment(operation, text)
  if (adjusting && !adjusting.ok) return { ok: false, title: 'Geçersiz Değer', message: adjusting.message }
  const typed = readCost(text)
  if (!adjusting && !typed.ok) return { ok: false, title: 'Geçersiz Değer', message: typed.message }
  const drafts: Array<[string, string, string]> = []; const failures: Array<{ sku: string; message: string }> = []; let changed = 0
  for (const variant of variants) {
    const original = costText(variant); const shown = draftOf(variant.id) ?? original
    const current = readCost(shown)
    if (!current.ok) { failures.push({ sku: variant.sku, message: 'taslaktaki maliyet okunamadı; önce hücreyi düzeltin.' }); continue }
    let next = 0
    if (adjusting?.ok && operation !== 'SET') {
      if (!(current.value > 0)) { failures.push({ sku: variant.sku, message: 'maliyet yok; önce bir maliyet yazın.' }); continue }
      next = adjustPrice(current.value, operation, adjusting.value ?? 0)
      if (next < 0) { failures.push({ sku: variant.sku, message: 'yeni maliyet sıfırın altına inemez.' }); continue }
    } else if (typed.ok) next = typed.value
    const nextText = next > 0 ? priceFieldText(next) : ''
    if (nextText !== shown) changed += 1
    drafts.push([variant.id, nextText, original])
  }
  const notice = failures.length ? `Başarısız: ${bulkEditSummary(variants.length, failures)}${drafts.length ? ` ${drafts.length} hücre taslak oldu.` : ''}` : `${drafts.length} hücre taslak oldu; hiçbir şey kaydedilmedi. ${saveHint}`
  return { ok: true, drafts, notice, applied: failures.length ? '' : appliedAfter(summary, changed, { kind: 'price', label: 'maliyeti', operation, text: text.trim() }) }
}

type WriteAnswer = { id: string; status: number; message?: string | null; version?: number | null }
export type CostSaveResult = { saved: string[]; failed: Array<{ id: string; sku: string; message: string; stale: boolean }>; versions: Map<string, number> }

// The cost drafts written, in requests of costWritesLimit variants; each variant answers on its own (a refused one stays a draft
// with its reason). A saved cost moves the variant's version: the new one is handed back for the price cells saved after it.
export async function saveCostDrafts(items: ReadonlyArray<{ variant: Pick<Variant, 'id' | 'sku' | 'version'>; text: string }>): Promise<CostSaveResult> {
  const result: CostSaveResult = { saved: [], failed: [], versions: new Map() }
  const fail = (variant: { id: string; sku: string }, message: string, stale = false) => result.failed.push({ id: variant.id, sku: variant.sku, message, stale })
  const sendable = items.filter(({ variant, text }) => {
    const read = readCost(text)
    if (!read.ok) { fail(variant, read.message); return false }
    if (variant.version == null) { fail(variant, 'Varyant sürümü okunamadı; listeyi yenileyip tekrar deneyin.'); return false }
    return true
  })
  for (let start = 0; start < sendable.length; start += costWritesLimit) {
    const chunk = sendable.slice(start, start + costWritesLimit)
    const writes = chunk.map(({ variant, text }) => ({ variantId: variant.id, expectedVersion: variant.version, costPrice: (readCost(text) as { value: number }).value }))
    try {
      const answer = await hubApi<{ writes?: Array<WriteAnswer | null> | null } | null | undefined>(costWritesPath, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('quick-edit-costs') }, body: JSON.stringify({ writes }) })
      const answers = Array.isArray(answer?.writes) ? answer.writes : []
      chunk.forEach(({ variant }, index) => {
        const write = answers[index]
        if (write && write.status === 200) { result.saved.push(variant.id); if (write.version != null) result.versions.set(variant.id, write.version) }
        else fail(variant, `kaydedilmedi: ${write?.message || 'beklenmeyen hata.'}`, write?.status === 409 || write?.status === 412)
      })
    } catch (error) {
      for (const { variant } of chunk) fail(variant, `kaydedilmedi: ${messageOf(error, 'beklenmeyen hata.')}`, isStaleStockError(error))
    }
  }
  return result
}
