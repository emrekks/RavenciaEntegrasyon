import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { queryKeys } from '../../../../shared/api/query-keys'
import { useToastStack } from '../../../../shared/components/toast-stack-context'
import type { MissingFieldOutcome } from '../../missing-field/missing-field-save'
import type { BulkReadiness } from '../use-bulk-readiness'
import { categoryGapsOf, gapKeys, recheckAfterSaves, saveChoices, waitingChoices, type ChoiceItem, type GapChoice } from './save-choices'
import { filledText, imagesAssignedText, refusedText } from './gap-texts'
import { refusalNotes, type GapImageOutcome } from './gap-images'
import type { CategoryGap, ProductFieldGap, PublishGaps, ValueGap, VariantImageGap } from './gap-types'

export type GapWork = ReturnType<typeof useGapChoices>

const without = <T,>(map: ReadonlyMap<string, T>, keys: Iterable<string>) => { const next = new Map(map); for (const key of keys) next.delete(key); return next }
const withAll = <T,>(map: ReadonlyMap<string, T>, items: Iterable<readonly [string, T]>) => new Map([...map, ...items])
export const fieldModelKey = (gap: Pick<ProductFieldGap, 'key'>, model: { key: string }) => `${gap.key}|${model.key}`
const shortToast = 4_000
const longToast = 8_000

// The choices made in "Eksikleri Gider" and what became of them, with what "Doldur" wrote. Held by the window, not by the tab, so going
// to Platformlar and back keeps them, and so does a store or a step left with choices not saved: each step saves its own (saveStep).
// What a save, a "Doldur" or a "Görsel Ata" did is said in a toast; a refusal also stays under its own row.
export function useGapChoices(gaps: PublishGaps, readiness: Pick<BulkReadiness, 'byConnection' | 'recheck' | 'recheckStore' | 'recheckProducts'>) {
  const client = useQueryClient()
  const toast = useToastStack()
  const [choices, setChoices] = useState<ReadonlyMap<string, GapChoice>>(new Map())
  const [refusals, setRefusals] = useState<ReadonlyMap<string, string>>(new Map())
  // The models a "Doldur" could not write, with the reason, until they are written or leave the list.
  const [fieldRefusals, setFieldRefusals] = useState<ReadonlyMap<string, string>>(new Map())
  // The variants a "Görsel Ata" could not write, by model row, with the reasons, until the next save of that row.
  const [imageRefusals, setImageRefusals] = useState<ReadonlyMap<string, ReturnType<typeof refusalNotes>>>(new Map())
  // Saved and waiting for the check that takes the row off the list.
  const [saved, setSaved] = useState<ReadonlyMap<string, true>>(new Map())
  // The mapped categories whose "Değiştir" was pressed: their picker stands in the row, empty until a category is chosen.
  const [changing, setChanging] = useState<ReadonlySet<string>>(new Set())
  const [progress, setProgress] = useState<{ done: number; total: number } | null>(null)
  const waiting = useMemo(() => waitingChoices(gaps, choices, changing), [changing, choices, gaps])

  const choose = useCallback((gap: CategoryGap | ValueGap, choice: GapChoice | null) => {
    const keys = gapKeys(gap)
    setChoices(current => choice ? withAll(current, keys.map(key => [key, choice] as const)) : without(current, keys))
    setRefusals(current => keys.some(key => current.has(key)) ? without(current, keys) : current)
  }, [])
  // A step's "Vazgeç": its choices go, and a category being changed goes back to its mapping.
  const discard = useCallback((list: ReadonlyArray<CategoryGap | ValueGap>) => {
    const keys = list.flatMap(gapKeys)
    setChoices(current => without(current, keys))
    setRefusals(current => without(current, keys))
    setChanging(current => new Set([...current].filter(key => !keys.includes(key))))
  }, [])
  const startChange = useCallback((gap: CategoryGap) => setChanging(current => new Set([...current, gap.key])), [])
  // Back to the mapped category: the change's choice goes too.
  const stopChange = useCallback((gap: CategoryGap) => {
    setChanging(current => { const next = new Set(current); next.delete(gap.key); return next })
    setChoices(current => without(current, [gap.key]))
    setRefusals(current => current.has(gap.key) ? without(current, [gap.key]) : current)
  }, [])

  const { byConnection, recheck, recheckStore, recheckProducts } = readiness
  // One step's choices, one after another; `message` says what was saved. `onSaved` runs before the check that follows, so the next step
  // opens at once (and reads "Okunuyor" until the check is back); it hears whether everything was saved.
  const saveStep = useCallback(async (items: readonly ChoiceItem[], message: (saved: number) => string, onSaved?: (all: boolean) => void) => {
    if (!items.length) return
    setRefusals(current => without(current, items.flatMap(item => gapKeys(item.gap))))
    setProgress({ done: 0, total: items.length })
    try {
      const result = await saveChoices(client, items, done => setProgress({ done, total: items.length }))
      const savedKeys = result.saved.flatMap(item => gapKeys(item.gap))
      setSaved(new Map(savedKeys.map(key => [key, true])))
      setChoices(current => without(current, savedKeys))
      setChanging(current => new Set([...current].filter(key => !savedKeys.includes(key))))
      setRefusals(current => withAll(current, result.refused.flatMap(refused => gapKeys(refused.item.gap).map(key => [key, refused.message] as const))))
      if (result.saved.length) toast.show({ kind: 'success', message: message(result.saved.length), durationMs: shortToast })
      if (result.refused.length) toast.show({ kind: 'error', message: refusedText(result.refused.length), durationMs: longToast })
      setProgress(null)
      onSaved?.(result.refused.length === 0)
      const { targets, mapped } = recheckAfterSaves(result, byConnection)
      if (targets.length) await recheck(targets, { mapped })
    } finally { setProgress(null); setSaved(new Map()) }
  }, [byConnection, client, recheck, toast])

  // After "Doldur": the selected records of the written models are read and checked again, on every store, and no other. A write reaches
  // every colour card of its model, so a colour that already had a value is read again too. The refused models keep their reasons.
  const fieldFilled = useCallback(async (gap: ProductFieldGap, { saved: written, failures, leftFilled }: MissingFieldOutcome) => {
    if (written.length || failures.length) {
      const message = filledText(gap.label, Math.max(0, written.length - leftFilled), failures.length, Math.min(leftFilled, written.length))
      toast.show({ kind: failures.length ? 'error' : 'success', message, durationMs: failures.length ? longToast : shortToast })
    }
    setFieldRefusals(current => withAll(without(current, written.map(model => fieldModelKey(gap, model))), failures.map(({ model, message }) => [fieldModelKey(gap, model), message] as const)))
    if (!written.length) return
    const models = new Set(written.map(model => model.key))
    const ids = new Set([...byConnection.values()].flatMap(({ entries }) => entries.filter(entry => models.has(entry.model.key)).map(entry => entry.productId)))
    // The other screens' copies of these products are out of date; the list behind this window reads itself again.
    void client.invalidateQueries({ queryKey: queryKeys.products() })
    await client.invalidateQueries({ queryKey: queryKeys.product(), refetchType: 'none' })
    await recheckProducts([...ids])
  }, [byConnection, client, recheckProducts, toast])

  // After "Görsel Ata": the selected records of the model are read and checked again, on every store. The writes reached the family's
  // colour cards, so every selected record of the model is read, not only the ones the row named.
  const imagesAssigned = useCallback(async (gap: VariantImageGap, { written, failures }: GapImageOutcome) => {
    toast.show({ kind: failures.length ? 'error' : 'success', message: imagesAssignedText(gap.model.code, written, failures.length), durationMs: failures.length ? longToast : shortToast })
    setImageRefusals(current => failures.length ? withAll(current, [[gap.key, refusalNotes(failures)]]) : without(current, [gap.key]))
    if (!written) return
    const ids = new Set([...byConnection.values()].flatMap(({ entries }) => entries.filter(entry => entry.model.key === gap.model.key).map(entry => entry.productId)))
    void client.invalidateQueries({ queryKey: queryKeys.products() })
    await client.invalidateQueries({ queryKey: queryKeys.product(), refetchType: 'none' })
    await recheckProducts([...ids])
  }, [byConnection, client, recheckProducts, toast])

  // Checks what the list still names, and only that: the products a product gap is about are read again, a store's own gaps by category.
  const recheckListed = useCallback(async (listed: Pick<PublishGaps, 'categories' | 'values' | 'fields' | 'products' | 'images' | 'connections' | 'checks'>) => {
    const products = new Set([...listed.products.flatMap(gap => gap.models), ...listed.images.map(gap => gap.model)].flatMap(model => model.productIds))
    for (const check of listed.checks) if (!check.connectionId) for (const id of check.productIds) products.add(id)
    const targets = new Map<string, Set<string>>()
    const add = (connectionId: string, categoryIds: readonly string[]) => targets.set(connectionId, new Set([...(targets.get(connectionId) ?? []), ...categoryIds]))
    for (const gap of categoryGapsOf(listed)) add(gap.connectionId, [gap.categoryId])
    for (const gap of listed.values) add(gap.connectionId, gap.categoryIds)
    for (const gap of listed.fields) add(gap.connectionId, [gap.categoryId])
    for (const check of listed.checks) if (check.connectionId) add(check.connectionId, check.categories.map(category => category.id))
    // A store with a gap of its own connection (or a brand, a row each) is checked whole, once, whatever else it lists.
    const whole = new Set(listed.connections.map(gap => gap.connectionId))
    for (const id of whole) targets.delete(id)
    if (products.size) await recheckProducts([...products])
    if (targets.size) await recheck([...targets].map(([connectionId, categoryIds]) => ({ connectionId, categoryIds: [...categoryIds] })))
    for (const id of whole) await recheckStore(id)
  }, [recheck, recheckProducts, recheckStore])

  // A product opened in its own tab is read again when the user comes back to this one.
  const opened = useRef(new Set<string>())
  const productOpened = useCallback((ids: readonly string[]) => { for (const id of ids) opened.current.add(id) }, [])
  useEffect(() => {
    const back = () => {
      if (document.hidden || !opened.current.size) return
      const ids = [...opened.current]
      opened.current.clear()
      void recheckProducts(ids)
    }
    document.addEventListener('visibilitychange', back)
    return () => document.removeEventListener('visibilitychange', back)
  }, [recheckProducts])

  return {
    choices, refusals, fieldRefusals, imageRefusals, saved, changing, progress, waiting, count: waiting.length,
    choose, discard, startChange, stopChange, saveStep, fieldFilled, imagesAssigned, recheckListed, productOpened
  }
}
