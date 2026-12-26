import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { queryKeys } from '../../../shared/api/query-keys'
import { READINESS_WAIT_LIMIT_MS, READINESS_WAIT_POLL_MS } from '../publication-readiness-wait'
import type { Product } from '../shared'
import {
  bulkReadinessConcurrency, checkProductReadiness, isOnEveryStore, runLimited, summarizeConnectionReadiness, type BulkConnectionReadiness, type BulkProductReadiness, type CheckedRecord, type Connection, type ReadinessRun
} from './bulk-publish-readiness'
import type { ReadinessResults, RecheckTarget } from './bulk-publish-recheck'
import { serverReadinessBatcher } from '../publication-server-readiness'
import { productViewsReader } from '../product-views'
import { productFamilyKey } from './product-family-key'

export type BulkReadiness = ReturnType<typeof useBulkPublicationReadiness>
const recheckPlace = (connectionId: string, categoryId: string) => `${connectionId}:${categoryId}`

// `places`: how often each store and category was asked about, so a later answer wins over one still running.
type Work = { results: ReadinessResults; records: Map<string, CheckedRecord>; places: Map<string, number> }
const newWork = (): Work => ({ results: new Map(), records: new Map(), places: new Map() })

// Results of a run reach the screen at most this often: a selection of 1000 records otherwise draws the window 1000 times.
const drawEveryMs = 120

// The popup's check of the selection: "x/y ürün kontrol edildi" while it runs, then each connection's summary. After a save only the
// stores and categories it touched are checked again (recheck with targets); the others keep what they showed.
export function useBulkPublicationReadiness(productIds: string[], connections: Connection[], listRecords: Array<Product | null> | null) {
  const client = useQueryClient()
  const [results, setResults] = useState<ReadinessResults>(new Map())
  const [rechecking, setRechecking] = useState<ReadonlySet<string>>(new Set())
  // What the runs work on; `results` is the copy on screen. Another selection, or the window's end, gives it a new one, which stops them.
  const work = useRef(newWork())
  // A category mapped in the last 90 s: its lists may still be on their way, so they are waited for instead of called a failure.
  const waits = useRef(new Map<string, number>())
  const listById = useRef(new Map<string, Product>())
  listById.current = useMemo(() => new Map((listRecords ?? []).filter((record): record is Product => record !== null).map(record => [record.id, record])), [listRecords])
  const connectionKey = connections.map(connection => connection.id).join(',')
  // `stores`: the ones a recheck is about; the send is asked about those alone.
  const newRun = useCallback((stores?: readonly string[]): ReadinessRun => ({
    missingLists: new Map(),
    product: productViewsReader(),
    server: serverReadinessBatcher(stores ?? (connectionKey ? connectionKey.split(',') : [])),
    fresh: (connectionId, categoryId) => (waits.current.get(recheckPlace(connectionId, categoryId)) ?? 0) > Date.now()
  }), [connectionKey])

  // What a run reads of the records themselves goes out at once, in full requests, a model's cards together (their family is read once);
  // the records are then checked a few at a time as the answers come.
  const prefetch = useCallback((run: ReadinessRun, ids: readonly string[]) => {
    const recordOf = (id: string) => listById.current.get(id) ?? null
    const models = new Map<string, string[]>()
    for (const id of ids) { const key = productFamilyKey(recordOf(id) ?? undefined, id); models.set(key, [...models.get(key) ?? [], id]) }
    const ordered = [...models.values()].flat()
    run.product.prefetch(ordered)
    run.server.prefetch(ordered.filter(id => !isOnEveryStore(recordOf(id), connections)))
    return ordered
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [connectionKey])

  const productKey = productIds.join(',')
  useEffect(() => {
    let stopped = false
    let timer = 0
    const state = newWork()
    work.current = state
    setResults(new Map())
    setRechecking(new Set())
    let drawn = 0
    const draw = () => { timer = 0; drawn = Date.now(); if (!stopped) setResults(new Map(state.results)) }
    const readiness = newRun()
    void runLimited(prefetch(readiness, productIds), bulkReadinessConcurrency, async productId => {
      state.results.set(productId, await checkProductReadiness(client, productId, listById.current.get(productId) ?? null, connections, readiness, record => state.records.set(productId, record)))
      if (stopped) return
      if (state.results.size === productIds.length || Date.now() - drawn >= drawEveryMs) { window.clearTimeout(timer); draw() }
      else if (!timer) timer = window.setTimeout(draw, drawEveryMs)
    }, () => stopped)
    return () => { stopped = true; readiness.product.stop(); readiness.server.stop(); window.clearTimeout(timer); work.current = newWork() }
    // The selection and the connections are the inputs.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [client, productKey, connectionKey])

  const apply = useCallback((entries: ReadonlyArray<readonly [connectionId: string, entry: BulkProductReadiness]>) => {
    const { results: current } = work.current
    for (const [connectionId, entry] of entries) current.set(entry.productId, new Map(current.get(entry.productId)).set(connectionId, entry))
    setResults(new Map(current))
  }, [])

  // `mapped`: a category was mapped just now, so its lists are waited for. `quiet`: the poll below, which shows no busy state.
  const recheck = useCallback(async (targets: readonly RecheckTarget[], options: { mapped?: readonly RecheckTarget[]; quiet?: boolean } = {}) => {
    const state = work.current
    for (const target of options.mapped ?? []) for (const categoryId of target.categoryIds) waits.current.set(recheckPlace(target.connectionId, categoryId), Date.now() + READINESS_WAIT_LIMIT_MS)
    const stores = [...new Set(targets.map(target => target.connectionId))]
    // A later recheck of the same store and category wins over one still running.
    const turns = new Map<string, number>()
    const stopped = () => work.current !== state
    const takeTurn = (place: string) => { const turn = (state.places.get(place) ?? 0) + 1; state.places.set(place, turn); turns.set(place, turn) }
    for (const target of targets) for (const categoryId of target.categoryIds) takeTurn(recheckPlace(target.connectionId, categoryId))
    if (!options.quiet) setRechecking(current => new Set([...current, ...stores]))
    try {
      const { recheckTargets } = await import('./bulk-publish-recheck')
      await recheckTargets({
        client, records: state.records, results: state.results, connections, targets, run: newRun(stores), stopped,
        apply: (place, connectionId, entries) => { if (!turns.has(place) || state.places.get(place) === turns.get(place)) apply(entries.map(entry => [connectionId, entry] as const)) }
      })
    } finally {
      if (!options.quiet && !stopped()) setRechecking(current => new Set([...current].filter(id => !stores.includes(id))))
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [apply, client, connectionKey, newRun])

  // Products that could not be read, were changed in their own window or were filled from here: read again, on every store. Two of these can
  // run at once (a second save in the window that fills them); the stores are free when the last one is done.
  const productRuns = useRef(0)
  const recheckProducts = useCallback(async (ids: readonly string[]) => {
    await Promise.all(ids.map(id => client.invalidateQueries({ queryKey: queryKeys.product(id), refetchType: 'none' })))
    const state = work.current
    const readiness = newRun()
    const checked: Array<readonly [string, BulkProductReadiness]> = []
    setRechecking(new Set(connections.map(connection => connection.id)))
    productRuns.current += 1
    await runLimited(prefetch(readiness, ids), bulkReadinessConcurrency, async id => {
      for (const entry of await checkProductReadiness(client, id, listById.current.get(id) ?? null, connections, readiness, record => state.records.set(id, record))) checked.push(entry)
    }, () => work.current !== state).finally(() => { productRuns.current -= 1 })
    if (work.current !== state) return
    apply(checked)
    if (!productRuns.current) setRechecking(new Set())
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [apply, client, connectionKey, newRun, prefetch])

  const done = results.size >= productIds.length
  const byConnection = useMemo(
    () => new Map(connections.map(connection => [connection.id, summarizeConnectionReadiness(productIds.flatMap(id => results.get(id)?.get(connection.id) ?? []))])),
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [results, productKey, connectionKey]
  )
  // While a mapped category's lists are on their way: look again at that store and category every 3 s (not in a hidden tab), and once
  // more when the 90 s are up, which then says what is missing.
  const waiting = useMemo(() => {
    const places = new Map<string, RecheckTarget>()
    for (const [connectionId, summary] of byConnection) for (const entry of summary.entries) {
      if (entry.fetchingList && entry.categoryId) places.set(recheckPlace(connectionId, entry.categoryId), { connectionId, categoryIds: [entry.categoryId] })
    }
    return [...places.values()]
  }, [byConnection])
  useEffect(() => {
    if (!waiting.length) return undefined
    let timer = 0
    const left = () => Math.min(...waiting.map(target => (waits.current.get(recheckPlace(target.connectionId, target.categoryIds[0])) ?? 0) - Date.now()))
    const next = () => { timer = window.setTimeout(look, Math.max(0, Math.min(READINESS_WAIT_POLL_MS, left()))) }
    const look = () => { if (document.hidden && left() > 0) next(); else void recheck(waiting, { quiet: true }) }
    next()
    return () => window.clearTimeout(timer)
  }, [recheck, waiting])

  // Every category of one store: its permissions were given again, or a window over this one mapped something there.
  const recheckStore = useCallback((connectionId: string) => recheck([{ connectionId, categoryIds: categoriesOn(byConnection.get(connectionId)) }]), [byConnection, recheck])
  return { checked: results.size, total: productIds.length, done, byConnection, rechecking, recheck, recheckStore, recheckProducts }
}

const categoriesOn = (readiness: BulkConnectionReadiness | undefined) => [...new Set((readiness?.entries ?? []).flatMap(entry => entry.skipped ? [] : [entry.categoryId ?? '']))]
