import { useEffect, useMemo } from 'react'
import { useDraftEdits, type DraftEntry } from '../../../shared/draft-edits'
import { parseStockInput, saveVariantStockSets, type VariantStockFailure, type VariantStockSet } from '../variant-stock-set'
import type { SavedStock } from './quick-edit-products'

// The stock drafts of the quick edit window. A draft is a count typed (or set) by the person, or an amount added to or taken
// from the stock (`by`). An amount stays an amount: it is always counted from the stock shown now, so an order that came in
// meanwhile stays deducted (5, +5, an order: 4 + 5 = 9, never 10). A typed count replaces the stock that was on screen when it
// was typed; the server refuses it when the stock moved since.
// `unsure`: a count made of an amount whose save got no answer: the amount may be in the stock already or not.
export type StockDraftValue = { text: string; by?: number; refused?: true; unsure?: true }
// Said on a cell whose unsure count was refused: neither the old nor the counted stock is there, so nobody knows if it was added.
const amountAskedAgain = 'Önceki kaydın sonucu gelmedi, stok da o arada değişti. Şu anki stoğa bakın; eksikse miktarı yeniden uygulayın.'
const sameText = (left: StockDraftValue, right: StockDraftValue) => left.text === right.text

// A draft as shown and sent: its text, and the stock it replaces (the expected on-hand of the write).
export function liveStockDraft(entry: DraftEntry<StockDraftValue>, shown: number): DraftEntry<string> {
  return entry.value.by === undefined ? { value: entry.value.text, original: entry.original.text } : { value: String(shown + entry.value.by), original: String(shown) }
}

export function useStockDrafts(shownOf: (variantId: string) => number) {
  const edits = useDraftEdits<StockDraftValue>(sameText)
  const { entries: stored, set: store, remove } = edits
  const entries = new Map([...stored].map(([id, entry]) => [id, liveStockDraft(entry, shownOf(id))]))
  // A refused count takes the stock read since as the one it replaces: the person was told to look at it, and Kaydet asks again.
  const moved = [...stored].filter(([id, entry]) => entry.value.refused && String(shownOf(id)) !== entry.original.text).map(([id]) => id)
  const movedKey = moved.map(id => `${id}|${shownOf(id)}`).join('\n')
  useEffect(() => {
    for (const line of movedKey ? movedKey.split('\n') : []) {
      const [id, shown] = line.split('|')
      const text = stored.get(id)?.value.text
      if (text === undefined) continue
      remove([id]); store(id, { text }, { text: shown })
    }
  }, [movedKey, stored, remove, store])
  const actions = useMemo(() => {
    // A count written over an amount, or one equal to a stock the screen no longer shows, starts from the stock shown now.
    const set = (id: string, text: string, shown: number) => {
      const entry = stored.get(id)
      if (entry && (entry.value.by !== undefined || (text === entry.original.text && text !== String(shown)))) remove([id])
      store(id, { text, refused: entry?.value.refused }, { text: String(shown) })
    }
    // Bu Kadar Ekle / Çıkar: on a cell holding a typed count it works on that count, else it is an amount (twice +5 is +10).
    const add = (id: string, by: number, target: number, shown: number) => {
      const entry = stored.get(id)
      if (entry?.value.unsure) { store(id, { text: String(target), unsure: true }, entry.original); return }
      if (entry && entry.value.by === undefined) { set(id, String(target), shown); return }
      remove([id]); store(id, { text: String(target), by: (entry?.value.by ?? 0) + by }, { text: String(shown) })
    }
    // The writes that were not saved. A refused one wrote nothing: an amount stays an amount, a count waits for the stock read
    // again. With no clear answer the stock may be written already, so an amount becomes the count that was sent (unsure): sent
    // again (still marked as an amount, isAmount) it is written only on the stock it was counted from, never
    // twice. Refused, it is dropped and the amount asked for again: carried to the new stock it would put back what an order
    // took. Returns the dropped ones.
    const keepFailed = (failed: readonly VariantStockFailure[], sent: ReadonlyMap<string, DraftEntry<string>>) => {
      const dropped = new Set<string>()
      for (const { variantId: id, stale, unanswered } of failed) {
        const entry = stored.get(id); const write = sent.get(id)
        if (!entry || !write || (entry.value.by !== undefined && !unanswered)) continue
        remove([id])
        if (stale && entry.value.unsure) { dropped.add(id); continue }
        store(id, { text: write.value, refused: stale || undefined, unsure: entry.value.unsure ?? (entry.value.by !== undefined || undefined) }, { text: write.original })
      }
      return dropped
    }
    // Sent as an amount (relative): the server then never takes the count as done because an order brought the stock to it.
    const isAmount = (id: string) => { const value = stored.get(id)?.value; return value?.by !== undefined || value?.unsure === true }
    return { set, add, keepFailed, isAmount }
  }, [stored, store, remove])
  // Kaydet, for the quick edit window and the variant table of a row: each count against the one it replaces. What was written leaves the
  // drafts and is shown from savedStocks until the list is read again; a refused one stays (dropped: how many amounts were asked for again).
  async function save(variantOf: (id: string) => { sku: string; onHand: number } | undefined, savedStocks: Map<string, SavedStock>) {
    const updates: VariantStockSet[] = []; const same: string[] = []
    for (const [id, entry] of entries) {
      const variant = variantOf(id); const parsed = parseStockInput(entry.value)
      if (!variant || parsed.kind !== 'value') continue
      // "05" over 5 changes nothing: that draft leaves, so nothing asks about it afterwards.
      if (parsed.value === Number(entry.original)) same.push(id)
      else updates.push({ variantId: id, sku: variant.sku, onHand: parsed.value, expectedOnHand: Number(entry.original), ...(actions.isAmount(id) ? { relative: true } : {}) })
    }
    const result = await saveVariantStockSets(updates, 'Hızlı varyant stok düzenleme')
    for (const saved of result.saved) savedStocks.set(saved.variantId, { value: saved.onHand, previousOnHand: variantOf(saved.variantId)?.onHand ?? saved.expectedOnHand })
    edits.remove([...same, ...result.saved.map(saved => saved.variantId)])
    const askedAgain = actions.keepFailed(result.failed, entries)
    const failed = result.failed.map(item => askedAgain.has(item.variantId) ? { ...item, message: amountAskedAgain } : item)
    for (const item of failed) if (item.stale) savedStocks.delete(item.variantId)
    return { saved: result.saved, failed, dropped: askedAgain.size }
  }
  return { save, entries, count: edits.count, get: (id: string) => entries.get(id), revert: edits.revert, revertAll: edits.revertAll, remove, together: edits.together, ...actions }
}
