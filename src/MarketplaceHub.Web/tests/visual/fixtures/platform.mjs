// Admin Paneli (/admin): four workspaces, one of each state. Made-up companies and people.
import { ist } from './sales.mjs'

const row = (id, code, displayName, extra = {}) => ({
  id, code, displayName, state: 'ACTIVE', own: false, ownerName: null, ownerEmail: null, stores: 0, failingStores: 0,
  lastLoginAt: null, lastOrderReadAt: null, waitingJobs: 0, createdAt: ist('2026-10-01 10:00'), closedAt: null, packageName: null, ...extra
})
const items = [
  row('t-own', 'ravencia', 'Ravencia Moda', { own: true, ownerName: 'Deniz Yılmaz', ownerEmail: 'deniz@example.com', stores: 6, lastLoginAt: ist('2026-10-20 09:02'), lastOrderReadAt: ist('2026-10-20 09:28'), waitingJobs: 14, createdAt: ist('2026-01-05 10:00') }),
  row('t-ada', 'ada-moda', 'Ada Moda', { packageName: 'Orta', ownerName: 'Ece Kara', ownerEmail: 'ece@adamoda.example', stores: 3, failingStores: 1, lastLoginAt: ist('2026-10-19 18:40'), lastOrderReadAt: ist('2026-10-20 09:27'), waitingJobs: 5 }),
  row('t-kuzey', 'kuzey-giyim', 'Kuzey Giyim', { packageName: 'Küçük', state: 'READING_ORDERS', ownerName: 'Mert Aydın', ownerEmail: 'mert@kuzey.example', stores: 2, lastLoginAt: ist('2026-10-20 08:55'), lastOrderReadAt: ist('2026-10-12 21:10'), waitingJobs: 31 }),
  row('t-lale', 'lale-butik', 'Lale Butik', { packageName: 'Orta', state: 'CLOSED', ownerName: 'Selin Demir', ownerEmail: 'selin@lale.example', stores: 1, lastLoginAt: ist('2026-10-02 11:20'), lastOrderReadAt: ist('2026-10-03 09:58'), closedAt: ist('2026-10-03 10:00') }),
]
const store = (platformCode, displayName, lastOrderReadAt, errorCode = null, orderReadStalled = false) => ({ platformCode, displayName, status: 'ACTIVE', errorCode, lastOrderReadAt, orderReadStalled })
const detail = {
  tenant: items[1],
  owners: [{ userId: 'u-ece', displayName: 'Ece Kara', email: 'ece@adamoda.example', lockedOut: false, passwordChangePending: false, mfaEnabled: true, lastLoginAt: ist('2026-10-19 18:40') }],
  invitedOwners: [],
  stores: [store('HEPSIBURADA', 'Ada Moda Hepsiburada', ist('2026-10-20 09:27')), store('N11', 'Ada Moda n11', ist('2026-10-19 02:14'), 'N11_CREDENTIALS_REJECTED', true), store('TRENDYOL', 'Ada Moda Trendyol', ist('2026-10-20 09:26'))],
  queue: [{ status: 'PENDING', count: 4 }, { status: 'RETRY_SCHEDULED', count: 1 }],
  errors: [{ code: 'N11_CREDENTIALS_REJECTED', count: 12, lastAt: ist('2026-10-20 08:31') }, { code: 'TRENDYOL_TIMEOUT', count: 2, lastAt: ist('2026-10-18 14:05') }],
  history: [{ action: 'TENANT_OPENED', reason: 'Ekim 2026 anlaşması', actorName: 'Deniz Yılmaz', at: ist('2026-10-01 10:00') }],
}

// The packages: what each allows and how often its marketplaces are read.
const everywhere = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY']
const reads = [
  { type: 'ORDERS', platforms: everywhere, seconds: () => 120, minimum: 60, maximum: 3600 },
  { type: 'ORDER_LIFECYCLE', platforms: everywhere.filter(code => code !== 'N11'), seconds: code => ({ HEPSIBURADA: 120, PAZARAMA: 120, PTTAVM: 900 })[code] ?? 1800, minimum: 120, maximum: 21600 },
  { type: 'ORDER_RECOVERY', platforms: everywhere, seconds: () => 3600, minimum: 900, maximum: 21600 },
  { type: 'ORDER_CARGO_INFO', platforms: ['TRENDYOL'], seconds: () => 3600, minimum: 900, maximum: 21600 },
  { type: 'ORDER_RECONCILE_SHORT', platforms: ['TRENDYOL', 'N11', 'SHOPIFY'], seconds: () => 3600, minimum: 900, maximum: 21600 },
  { type: 'ORDER_RECONCILE_DAILY', platforms: ['TRENDYOL', 'N11', 'SHOPIFY'], seconds: () => 172_800, minimum: 21600, maximum: 259_200 },
  { type: 'RETURNS', platforms: everywhere, seconds: () => 600, minimum: 600, maximum: 3600 },
  { type: 'RETURN_LIFECYCLE', platforms: ['TRENDYOL', 'HEPSIBURADA'], seconds: () => 5400, minimum: 900, maximum: 21600 },
  { type: 'RETURN_RECONCILE_SHORT', platforms: ['TRENDYOL'], seconds: () => 5400, minimum: 900, maximum: 21600 },
  { type: 'RETURN_RECONCILE_DAILY', platforms: ['TRENDYOL'], seconds: () => 172_800, minimum: 21600, maximum: 259_200 },
  { type: 'QUESTIONS', platforms: everywhere.slice(0, 4), seconds: () => 120, minimum: 120, maximum: 3600 },
  { type: 'ORDER_INVOICE_RECONCILIATION', platforms: ['TRENDYOL', 'HEPSIBURADA', 'SHOPIFY'], seconds: () => 2700, minimum: 900, maximum: 21600 },
  { type: 'FINANCE', platforms: everywhere.slice(0, 4), seconds: () => 43_200, minimum: 21600, maximum: 86_400 },
  { type: 'REFERENCE_DATA', platforms: everywhere.slice(0, 5), seconds: () => 259_200, minimum: 86_400, maximum: 259_200 },
]
const cadenceRules = reads.flatMap(read => read.platforms.map(platformCode => ({
  platformCode, resourceType: read.type, minimumSeconds: read.minimum, maximumSeconds: read.maximum, defaultSeconds: read.seconds(platformCode), requestsPerRun: platformCode === 'TRENDYOL' ? 4 : null, requestsPerMinute: platformCode === 'TRENDYOL' ? 30 : null
})))
const cadences = cadenceRules.map(({ platformCode, resourceType, defaultSeconds }) => ({ platformCode, resourceType, seconds: defaultSeconds }))
const pack = (id, name, tenants, [stores, products, users, storageGb, jobs, catalogRequests, panelRequests], fullStockFrequency) =>
  ({ id, name, tenants, version: 1, limits: { stores, products, users, storageGb, jobs, catalogRequests, panelRequests, querySeconds: 30 }, cadences, fullStockFrequency })
const packages = [
  pack('p-small', 'Küçük', 1, [2, 1000, 2, 5, 2, 15, 8], 'DAILY'),
  pack('p-middle', 'Orta', 2, [4, 5000, 3, 10, 3, 25, 12], 'EVERY_4_HOURS'),
  pack('p-large', 'Büyük', 0, [8, 20000, 6, 25, 5, 40, 16], 'EVERY_2_HOURS'),
]
const none = Object.fromEntries(Object.keys(packages[0].limits).map(key => [key, null]))
const given = {
  packageId: 'p-middle', packageName: 'Orta', version: 1, own: { ...none, products: 8000 }, limits: { ...packages[1].limits, products: 8000 }, used: { stores: 3, products: 5240, users: 3, storageBytes: 4.2 * 1024 ** 3 }
}

const room = { full: false, measures: [['DISK', 41.3, 70], ['BACKUP', 64.3, 70], ['QUEUE', 0.1, 5], ['CONNECTIONS', 18, 80]].map(([code, value, limit]) => ({ code, value, limit, over: value > limit })) }

export const platform = [
  ['GET /platform/tenants', { total: 4, open: 3, closed: 1, failing: 1, openingEnabled: true, deletionEnabled: true, room, items }],
  ['GET /platform/packages', { items: packages, cadenceRules }],
  ['^/platform/tenants/([^/]+)$', ({ match }) => ({ ...detail, package: match[1] === 't-own' ? null : given, tenant: items.find(item => item.id === match[1]) ?? items[1] })],
]
