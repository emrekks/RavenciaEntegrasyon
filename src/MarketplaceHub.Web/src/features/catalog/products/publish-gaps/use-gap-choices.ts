import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import type { BulkConnectionReadiness } from '../bulk-publish-readiness'
import type { RecheckTarget } from '../bulk-publish-recheck'
import { categoryGapsOf, recheckAfterSaves, saveChoices, waitingChoices, type GapChoice } from './save-choices'
import type { PublishGaps } from './gap-types'

type Readiness = {
  byConnection: ReadonlyMap<string, BulkConnectionReadiness>
  recheck: (targets: readonly RecheckTarget[], options?: { mapped?: readonly RecheckTarget[]; quiet?: boolean }) => Promise<void>
  recheckProducts: (ids: readonly string[]) => Promise<void>
}

export type GapWork = ReturnType<typeof useGapChoices>

// The choices made in "Eksikleri Gider" and what became of them. Held by the window, not by the tab, so going to Platformlar and back
// keeps them.
export function useGapChoices(gaps: PublishGaps, readiness: Readiness) {
  const client = useQueryClient()
  const [choices, setChoices] = useState<ReadonlyMap<string, GapChoice>>(new Map())
  const [refusals, setRefusals] = useState<ReadonlyMap<string, string>>(new Map())
  // Saved and waiting for the check that takes the row off the list.
  const [saved, setSaved] = useState<ReadonlySet<string>>(new Set())
  const [progress, setProgress] = useState<{ done: number; total: number } | null>(null)
  const [outcome, setOutcome] = useState<{ saved: number; refused: number } | null>(null)
  const waiting = useMemo(() => waitingChoices(gaps, choices), [choices, gaps])

  const without = <T,>(map: ReadonlyMap<string, T>, keys: Iterable<string>) => { const next = new Map(map); for (const key of keys) next.delete(key); return next }
  const choose = useCallback((key: string, choice: GapChoice | null) => {
    setChoices(current => choice ? new Map(current).set(key, choice) : without(current, [key]))
    setRefusals(current => current.has(key) ? without(current, [key]) : current)
    setOutcome(null)
  }, [])
  const discard = useCallback(() => { setChoices(new Map()); setRefusals(new Map()); setOutcome(null) }, [])

  const { byConnection, recheck, recheckProducts } = readiness
  const save = useCallback(async () => {
    if (!waiting.length) return
    setOutcome(null); setRefusals(new Map())
    setProgress({ done: 0, total: waiting.length })
    try {
      const result = await saveChoices(client, waiting, done => setProgress({ done, total: waiting.length }))
      const savedKeys = result.saved.map(item => item.gap.key)
      setSaved(new Set(savedKeys))
      setChoices(current => without(current, savedKeys))
      setRefusals(new Map(result.refused.map(refused => [refused.item.gap.key, refused.message])))
      setOutcome({ saved: result.saved.length, refused: result.refused.length })
      setProgress(null)
      const { targets, mapped } = recheckAfterSaves(result, byConnection)
      if (targets.length) await recheck(targets, { mapped })
    } finally { setProgress(null); setSaved(new Set()) }
  }, [byConnection, client, recheck, waiting])

  // Checks what the list still names, and only that: the products a product gap is about are read again, a store's own gaps by category.
  const recheckListed = useCallback(async (listed: PublishGaps) => {
    setOutcome(null)
    const products = new Set([...listed.products.flatMap(gap => gap.models), ...listed.images.map(gap => gap.model)].flatMap(model => model.productIds))
    for (const check of listed.checks) for (const id of check.productIds) products.add(id)
    const targets = new Map<string, Set<string>>()
    const add = (connectionId: string, categoryIds: readonly string[]) => targets.set(connectionId, new Set([...(targets.get(connectionId) ?? []), ...categoryIds]))
    for (const gap of categoryGapsOf(listed)) add(gap.connectionId, [gap.categoryId])
    for (const gap of listed.values) add(gap.connectionId, gap.categoryIds)
    for (const gap of listed.fields) add(gap.connectionId, [gap.categoryId])
    for (const gap of listed.connections) add(gap.connectionId, categoriesOn(byConnection, gap.connectionId))
    if (products.size) await recheckProducts([...products])
    if (targets.size) await recheck([...targets].map(([connectionId, categoryIds]) => ({ connectionId, categoryIds: [...categoryIds] })))
  }, [byConnection, recheck, recheckProducts])
  const recheckStore = useCallback((connectionId: string) => recheck([{ connectionId, categoryIds: categoriesOn(byConnection, connectionId) }]), [byConnection, recheck])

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

  return { choices, refusals, saved, progress, outcome, count: waiting.length, choose, discard, save, recheckListed, recheckStore, productOpened }
}

function categoriesOn(byConnection: ReadonlyMap<string, BulkConnectionReadiness>, connectionId: string) {
  return [...new Set((byConnection.get(connectionId)?.entries ?? []).flatMap(entry => entry.skipped ? [] : [entry.categoryId ?? '']))]
}
