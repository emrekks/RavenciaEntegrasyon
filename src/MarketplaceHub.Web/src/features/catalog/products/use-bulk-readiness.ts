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

// `places`: how often each store and category was asked about, so a later answer wins over one still running. `holds`: how many checks
// are in flight for a store; it is free at none. `runs`: what they read with, stopped when the work ends (`closed`: with the window).
// `products` and `stores`: the checks in flight by kind; one of each never runs beside the other (inTurn).
type Work = {
  results: ReadinessResults; records: Map<string, CheckedRecord>; places: Map<string, number>
  holds: Map<string, number>; runs: Set<ReadinessRun>; products: Promise<unknown>; stores: Set<Promise<unknown>>; closed: boolean
}
const newWork = (closed = false): Work => ({
  results: new Map(), records: new Map(), places: new Map(), holds: new Map(), runs: new Set(), products: Promise.resolve(), stores: new Set(), closed
})
const stopRun = (run: ReadinessRun) => { run.product.stop(); run.server.stop() }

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

  // A check of `stores`: they are held until it ends, so a store opens only when nothing is in flight for it. It begins when the checks of
  // the other kind that were asked for before it have ended: a store's check reads the records as they were read last, a product's check
  // the mappings, and side by side the one that ends last would put back what the other had just found.
  const inTurn = useCallback(async (kind: 'products' | 'stores', stores: readonly string[], quiet: boolean, check: (state: Work, stopped: () => boolean) => Promise<void>) => {
    const state = work.current
    if (state.closed) return
    const stopped = () => work.current !== state
    const show = () => { if (!stopped()) setRechecking(new Set(state.holds.keys())) }
    if (!quiet) { for (const id of stores) state.holds.set(id, (state.holds.get(id) ?? 0) + 1); show() }
    const before = kind === 'products' ? Promise.allSettled([state.products, ...state.stores]) : Promise.allSettled([state.products])
    const running = before.then(() => stopped() ? undefined : check(state, stopped))
    if (kind === 'products') state.products = running
    else state.stores.add(running)
    try { await running } finally {
      state.stores.delete(running)
      if (!quiet) {
        for (const id of stores) { const left = (state.holds.get(id) ?? 1) - 1; if (left > 0) state.holds.set(id, left); else state.holds.delete(id) }
        show()
      }
    }
  }, [])
  const reading = useCallback(async (state: Work, stores: readonly string[] | undefined, check: (run: ReadinessRun) => Promise<void>) => {
    const run = newRun(stores)
    state.runs.add(run)
    try { await check(run) } finally { state.runs.delete(run) }
  }, [newRun])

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
    state.runs.add(readiness)
    void runLimited(prefetch(readiness, productIds), bulkReadinessConcurrency, async productId => {
      state.results.set(productId, await checkProductReadiness(client, productId, listById.current.get(productId) ?? null, connections, readiness, record => state.records.set(productId, record)))
      if (stopped) return
      if (state.results.size === productIds.length || Date.now() - drawn >= drawEveryMs) { window.clearTimeout(timer); draw() }
      else if (!timer) timer = window.setTimeout(draw, drawEveryMs)
    }, () => stopped)
    return () => { stopped = true; work.current = newWork(true); state.runs.forEach(stopRun); window.clearTimeout(timer) }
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
    const { places } = work.current
    for (const target of options.mapped ?? []) for (const categoryId of target.categoryIds) waits.current.set(recheckPlace(target.connectionId, categoryId), Date.now() + READINESS_WAIT_LIMIT_MS)
    const stores = [...new Set(targets.map(target => target.connectionId))]
    // A later recheck of the same store and category wins over one still running.
    const turns = new Map<string, number>()
    const takeTurn = (place: string) => { const turn = (places.get(place) ?? 0) + 1; places.set(place, turn); turns.set(place, turn) }
    for (const target of targets) for (const categoryId of target.categoryIds) takeTurn(recheckPlace(target.connectionId, categoryId))
    await inTurn('stores', stores, options.quiet ?? false, async (state, stopped) => {
      const { recheckTargets } = await import('./bulk-publish-recheck')
      if (stopped()) return
      await reading(state, stores, run => recheckTargets({
        client, records: state.records, results: state.results, connections, targets, run, stopped,
        apply: (place, connectionId, entries) => { if (!turns.has(place) || places.get(place) === turns.get(place)) apply(entries.map(entry => [connectionId, entry] as const)) }
      }))
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [apply, client, connectionKey, inTurn, reading])

  // Products that could not be read, were changed in their own window or were filled from here: read again, on every store, one check after the other.
  const recheckProducts = useCallback(async (ids: readonly string[]) => {
    await inTurn('products', connections.map(connection => connection.id), false, async (state, stopped) => {
      await Promise.all(ids.map(id => client.invalidateQueries({ queryKey: queryKeys.product(id), refetchType: 'none' })))
      const checked: Array<readonly [string, BulkProductReadiness]> = []
      await reading(state, undefined, run => runLimited(prefetch(run, ids), bulkReadinessConcurrency, async id => {
        for (const entry of await checkProductReadiness(client, id, listById.current.get(id) ?? null, connections, run, record => { if (!stopped()) state.records.set(id, record) })) checked.push(entry)
      }, stopped))
      if (!stopped()) apply(checked)
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [apply, client, connectionKey, inTurn, prefetch, reading])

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
