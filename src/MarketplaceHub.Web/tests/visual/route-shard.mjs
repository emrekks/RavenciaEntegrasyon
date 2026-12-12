// Splits the routes of routes.mjs into `count` slices for the parallel jobs of `ui-design` (CI): the routes are dealt out in turn, so the
// heavy neighbours (the settings, reports and integration tabs) land in different slices.
//   node tests/visual/route-shard.mjs <index> <count>     the route names of slice <index> (0-based), comma separated, for --only
import { routes } from './routes.mjs'

/** The names of slice `index` of `count`. */
export function shardRoutes(index, count) {
  if (!Number.isInteger(index) || !Number.isInteger(count) || count < 1 || index < 0 || index >= count) throw new Error(`slice ${index} of ${count}`)
  return routes.map(([name]) => name).filter((_, position) => position % count === index)
}

if (import.meta.url === new URL(process.argv[1], 'file:').href || process.argv[1]?.endsWith('route-shard.mjs')) {
  const [index, count] = process.argv.slice(2).map(Number)
  const names = shardRoutes(index, count)
  if (!names.length) { console.error('empty slice'); process.exit(1) }
  console.log(names.join(','))
}
