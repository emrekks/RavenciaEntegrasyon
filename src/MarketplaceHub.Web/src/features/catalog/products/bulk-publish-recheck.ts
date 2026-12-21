import type { QueryClient } from '@tanstack/react-query'
import { queryKeys } from '../../../shared/api/query-keys'
import { connectionCapabilitiesQueryKey } from '../product-editor/publication-readiness'
import { serverReadinessKey } from '../publication-server-readiness'
import { buildCheckedRecord, bulkReadinessConcurrency, checkRecordOnConnection, readRequirements, runLimited, type BulkProductReadiness, type CheckedRecord, type Connection, type ReadinessRun } from './bulk-publish-readiness'

// What a save or a "Yeniden Dene" asks to be checked again: a store, and the panel categories on it.
export type RecheckTarget = { connectionId: string; categoryIds: readonly string[] }
export type ReadinessResults = Map<string, Map<string, BulkProductReadiness>>
const recheckPlace = (connectionId: string, categoryId: string) => `${connectionId}:${categoryId}`

const sameRequirements = (left: CheckedRecord['requirements'], right: CheckedRecord['requirements']) => JSON.stringify(left) === JSON.stringify(right)

// Checks only the targets' records again (a selection of 1000 records is not read again for one mapping). The products are the ones
// read before. The category's own requirements are read once: a saved mapping can add one (the server fills a newly mapped category
// from the others), and then every store of that category is checked, not only the target. One store and category at a time, its
// first record first: a list still missing is found by that one request. \`apply\` gets each store and category whole.
export async function recheckTargets({ client, records, results, connections, targets, run, apply, stopped }: {
  client: QueryClient
  records: Map<string, CheckedRecord>
  results: ReadinessResults
  connections: Connection[]
  targets: readonly RecheckTarget[]
  run: ReadinessRun
  apply: (place: string, connectionId: string, entries: BulkProductReadiness[]) => void
  stopped: () => boolean
}) {
  const quiet = { refetchType: 'none' as const }
  await client.invalidateQueries({ queryKey: serverReadinessKey(), ...quiet })
  for (const { connectionId } of targets) {
    await client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness('source', connectionId), ...quiet })
    await client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness(connectionId), ...quiet })
    await client.invalidateQueries({ queryKey: connectionCapabilitiesQueryKey(connectionId), ...quiet })
  }
  const places = new Map<string, { connection: Connection; categoryId: string }>()
  const add = (connection: Connection | undefined, categoryId: string) => { if (connection) places.set(recheckPlace(connection.id, categoryId), { connection, categoryId }) }
  for (const target of targets) for (const categoryId of target.categoryIds) add(connections.find(connection => connection.id === target.connectionId), categoryId)

  for (const categoryId of new Set(targets.flatMap(target => target.categoryIds))) {
    const own = [...records.values()].filter(record => record.categoryId === categoryId)
    if (!categoryId || !own.length) continue
    await client.invalidateQueries({ queryKey: queryKeys.categoryRequirements(categoryId), ...quiet })
    if (sameRequirements(await readRequirements(client, categoryId), own[0].requirements)) continue
    for (const record of own) records.set(record.product.id, await buildCheckedRecord(client, record.product))
    for (const connection of connections) add(connection, categoryId)
  }

  for (const [place, { connection, categoryId }] of places) {
    if (stopped()) return
    const own = [...records.values()].filter(record => {
      const entry = results.get(record.product.id)?.get(connection.id)
      return record.categoryId === categoryId && entry && !entry.skipped
    })
    const entries: BulkProductReadiness[] = []
    const check = async (record: CheckedRecord) => {
      const before = results.get(record.product.id)?.get(connection.id)
      entries.push(await checkRecordOnConnection(client, record, connection, run, Boolean(before?.notPublished), Boolean(before?.addsToListing)))
    }
    if (!own.length) continue
    await check(own[0])
    await runLimited(own.slice(1), bulkReadinessConcurrency, check, stopped)
    if (!stopped()) apply(place, connection.id, entries)
  }
}
