// Splits the routes of routes.mjs into `count` slices for the parallel jobs of `ui-design` (CI), balanced by the measured time
// of each route: heaviest first, each to the slice with the least time so far (slice 0 starts with the tip layer and the cascade
// check it alone runs). The result depends only on routes.mjs and the table below, so every job computes the same slices.
//   node tests/visual/route-shard.mjs <index> <count>     the route names of slice <index> (0-based), comma separated, for --only
import { routes } from './routes.mjs'

// Seconds a route costs across the three route-bound checks (design sweep, phone layers, phone sheets). 20 Dec 2026, from the
// six slices of Validate 50627278361 and 50623792388: each check's step time in a slice was shared among the slice's routes in
// proportion to a first estimate (design sweep: 2 s + 0.6 s per shot + 0.35 s per layer, from design-sweep.log; phone layers:
// 3 s + 0.27 s per opened layer, from phone-layers.json; phone sheets: 3 s + 0.9 s per window, from phone-sheets.json), and the
// two runs averaged. The old table (17 Dec) put 486 s in one slice and 299 s in another of the same run. A route that is not
// listed counts as DEFAULT_SECONDS; when a slice runs far longer than the others, measure again and update the table.
export const ROUTE_SECONDS = {
  'products': 232, 'reports': 170, 'orders': 87, 'reports-profit': 83, 'product-editor': 68, 'invoices': 63,
  'settings-designer': 62, 'product-new': 61, 'jobs-api-saglik': 59, 'returns': 54, 'reports-products': 54, 'integrations': 52,
  'reports-payouts': 50, 'reports-customers': 50, 'reports-geo': 50, 'reports-ops': 49, 'questions': 48, 'jobs-kuyruk-kota': 48,
  'mappings': 48, 'invoices-returns': 47, 'jobs': 46, 'reports-stock': 44, 'settings-ai': 44, 'jobs-loglar': 43,
  'invoices-cancelled': 42, 'settings-sessions': 42, 'jobs-bildirimler': 40, 'promotions': 40, 'mappings-brands': 39,
  'settings-palette': 38, 'reports-orders': 36, 'promotions-plus': 36, 'settings-read': 36, 'settings-sender': 34,
  'settings-users': 31, 'settings-offsite': 31, 'settings-themes': 31, 'settings-database': 30, 'settings-notify': 30,
  'settings': 29, 'jobs-pazaryeri-karsilastirma': 26, 'settings-dims': 25, 'dashboard': 24, 'integration-detail-kontrol': 24,
  'settings-alerts': 24, 'orders-unreadable': 15, 'integration-detail-yaz': 13, 'integration-detail-fatura': 13,
  'integration-detail': 12, 'integration-detail-magaza': 12, 'integration-detail-arac': 12, 'integration-detail-akis': 11,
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
