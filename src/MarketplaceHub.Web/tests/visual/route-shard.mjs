// Splits the routes of routes.mjs into `count` slices for the parallel jobs of `ui-design` (CI), balanced by the measured time
// of each route: heaviest first, each to the slice with the least time so far (slice 0 starts with the tip layer and the cascade
// check it alone runs). The result depends only on routes.mjs and the table below, so every job computes the same slices.
//   node tests/visual/route-shard.mjs <index> <count>     the route names of slice <index> (0-based), comma separated, for --only
import { routes } from './routes.mjs'

// Seconds a route costs across the three route-bound checks (design sweep, phone layers, phone sheets), from Validate
// 50062125836 (17 Dec 2026): 19 s + 0.27 s per opened phone layer + 0.5 s per phone window (the counts are in each slice's
// artifact, phone-layers.json and phone-sheets.json). A route that is not listed counts as DEFAULT_SECONDS; when a slice
// runs far longer than the others, measure again and update the table.
export const ROUTE_SECONDS = {
  'products': 185, 'reports': 80, 'orders': 71, 'reports-profit': 66, 'returns': 54, 'product-editor': 49, 'reports-stock': 48,
  'reports-products': 45, 'invoices': 45, 'jobs-api-saglik': 44, 'product-new': 44, 'promotions': 41, 'settings-designer': 41,
  'integrations': 39, 'invoices-returns': 39, 'promotions-plus': 39, 'jobs-kuyruk-kota': 39, 'reports-geo': 38, 'reports-ops': 37,
  'reports-customers': 37, 'reports-payouts': 37, 'jobs': 36, 'mappings-brands': 36, 'mappings': 36, 'reports-orders': 36,
  'jobs-loglar': 35, 'questions': 34, 'settings-users': 34, 'settings-ai': 33, 'settings-sessions': 33, 'settings-offsite': 32,
  'settings-read': 32, 'invoices-cancelled': 31, 'jobs-bildirimler': 31, 'settings-sender': 31, 'jobs-pazaryeri-karsilastirma': 31,
  'settings-database': 30, 'settings-palette': 30, 'integration-detail-kontrol': 29, 'dashboard': 27, 'settings': 27,
  'settings-alerts': 26, 'settings-themes': 26, 'settings-notify': 26, 'settings-dims': 24, 'orders-unreadable': 23,
  'integration-detail': 20, 'integration-detail-akis': 20, 'integration-detail-yaz': 20, 'integration-detail-fatura': 20,
  'integration-detail-magaza': 20, 'integration-detail-arac': 20,
}
const DEFAULT_SECONDS = 35
// The tip layer and the cascade check of slice 0 (about 26 s on 17 Dec 2026).
const SLICE_0_EXTRA = 30

/** The time a route is expected to take, for balancing. */
export function routeSeconds(name) {
  return ROUTE_SECONDS[name] ?? DEFAULT_SECONDS
}

/** The names of slice `index` of `count`, in routes.mjs order. */
export function shardRoutes(index, count) {
  if (!Number.isInteger(index) || !Number.isInteger(count) || count < 1 || index < 0 || index >= count) throw new Error(`slice ${index} of ${count}`)
  const names = routes.map(([name]) => name)
  const load = Array.from({ length: count }, (_, slice) => (slice === 0 ? SLICE_0_EXTRA : 0))
  const sliceOf = new Map()
  const heaviestFirst = names.map((name, position) => ({ name, position, seconds: routeSeconds(name) }))
    .sort((a, b) => b.seconds - a.seconds || a.position - b.position)
  for (const { name, seconds } of heaviestFirst) {
    let lightest = 0
    for (let slice = 1; slice < count; slice++) if (load[slice] < load[lightest]) lightest = slice
    load[lightest] += seconds
    sliceOf.set(name, lightest)
  }
  return names.filter(name => sliceOf.get(name) === index)
}

if (import.meta.url === new URL(process.argv[1], 'file:').href || process.argv[1]?.endsWith('route-shard.mjs')) {
  const [index, count] = process.argv.slice(2).map(Number)
  const names = shardRoutes(index, count)
  if (!names.length) { console.error('empty slice'); process.exit(1) }
  console.log(names.join(','))
}
