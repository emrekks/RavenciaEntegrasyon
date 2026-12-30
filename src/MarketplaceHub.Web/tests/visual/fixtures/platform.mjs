// Admin Paneli (/admin): four workspaces, one of each state. Made-up companies and people.
import { ist } from './sales.mjs'

const row = (id, code, displayName, extra = {}) => ({
  id, code, displayName, state: 'ACTIVE', own: false, ownerName: null, ownerEmail: null, stores: 0, problems: 0,
  lastLoginAt: null, lastOrderReadAt: null, waitingJobs: 0, createdAt: ist('2026-10-01 10:00'), closedAt: null, packageName: null, version: 1, ...extra
})
const items = [
  row('t-own', 'ravencia', 'Ravencia Moda', { own: true, ownerName: 'Deniz Yılmaz', ownerEmail: 'deniz@example.com', stores: 6, lastLoginAt: ist('2026-10-20 09:02'), lastOrderReadAt: ist('2026-10-20 09:28'), waitingJobs: 14, createdAt: ist('2026-01-05 10:00') }),
  row('t-ada', 'ada-moda', 'Ada Moda', { packageName: 'Orta', ownerName: 'Ece Kara', ownerEmail: 'ece@adamoda.example', stores: 3, problems: 5, lastLoginAt: ist('2026-10-19 18:40'), lastOrderReadAt: ist('2026-10-20 09:27'), waitingJobs: 5 }),
  row('t-kuzey', 'kuzey-giyim', 'Kuzey Giyim', { packageName: 'Küçük', state: 'READING_ORDERS', ownerName: 'Mert Aydın', ownerEmail: 'mert@kuzey.example', stores: 2, lastLoginAt: ist('2026-10-20 08:55'), lastOrderReadAt: ist('2026-10-12 21:10'), waitingJobs: 31 }),
  row('t-lale', 'lale-butik', 'Lale Butik', { packageName: 'Orta', state: 'CLOSED', ownerName: 'Selin Demir', ownerEmail: 'selin@lale.example', stores: 1, lastLoginAt: ist('2026-10-02 11:20'), lastOrderReadAt: ist('2026-10-03 09:58'), closedAt: ist('2026-10-03 10:00') }),
]
// The Yönet window's stores: the last transfer of each kind, or what is wrong with it.
const at = (time, state = 'OK', count = 0) => ({ at: time && ist(time.length > 5 ? time : `2026-10-20 ${time}`), state, count })
const cells = ([orders, returns, questions, products, stock, price, invoices]) => ({ orders, returns, questions, products, stock, price, invoices })
const working = (id, platformCode, displayName, times) => ({ id, platformCode, displayName, state: 'WORKING', since: null, cells: cells(times) })
const problem = (kind, solver, extra = {}) => ({ kind, solver, connectionId: null, platformCode: null, storeName: null, since: null, count: 1, code: null, area: null, ownerUserId: null, ownerName: null, until: null, notice: null, ...extra })
const at11 = { connectionId: 's-n11', platformCode: 'N11', storeName: 'Ada Moda n11' }
const atHb = { connectionId: 's-hb', platformCode: 'HEPSIBURADA', storeName: 'Ada Moda Hepsiburada' }
const problems = [
  problem('KEY_REJECTED', 'ADMIN', { ...at11, since: ist('2026-10-19 02:14'), notice: { title: 'N11 Anahtarı Yenilenmeli', message: "N11 kayıtlı anahtarınızı artık kabul etmiyor; bu mağazada aktarım çalışmıyor. Yeni anahtarı N11 panelinizden alıp Entegrasyonlar'da girin.", sentAt: null } }),
  problem('ORDERS_STALLED', 'ADMIN', { connectionId: 's-ty', platformCode: 'TRENDYOL', storeName: 'Ada Moda Trendyol', since: ist('2026-10-20 07:52') }),
  problem('OWNER_LOCKED', 'ADMIN', { ownerUserId: 'u-ece', ownerName: 'Ece Kara', since: ist('2026-10-20 09:26'), until: ist('2026-10-20 09:41') }),
  problem('PRICE_REJECTED', 'FIRM', { ...atHb, count: 4, since: ist('2026-10-20 08:40'), notice: { title: 'Hepsiburada: 4 Fiyat Reddedildi', message: "Hepsiburada 4 bedenin fiyatını kabul etmedi; orada eski fiyat duruyor. Nedenini Loglar'da görüp fiyatı düzeltin.", sentAt: null } }),
  problem('STOCK_DIFFERENCE', 'FIRM', { ...atHb, count: 20, since: ist('2026-10-20 06:10'), notice: { title: 'Hepsiburada: 20 Bedende Stok Farkı', message: "Hepsiburada mağazanızda 20 bedenin stoğu paneldekinden farklı. Farkı Pazaryeri Karşılaştırması'nda görüp gönderin.", sentAt: ist('2026-10-20 08:15') } }),
]
const stores = [
  working('s-hb', 'HEPSIBURADA', 'Ada Moda Hepsiburada', [at('09:27'), at('09:20'), at('09:25'), at('2026-10-19 17:30'), at('09:26', 'DIFFERENT', 20), at('08:40', 'REJECTED', 4), at('09:10')]),
  { id: 's-n11', platformCode: 'N11', displayName: 'Ada Moda n11', state: 'KEY_REJECTED', since: ist('2026-10-19 02:14'), cells: null },
  working('s-ty', 'TRENDYOL', 'Ada Moda Trendyol', [at('07:46', 'STOPPED', 1), at('09:24'), at('09:27'), at('09:05'), at('09:28'), at('08:40'), at('09:12')]),
]
const storesWell = [
  working('s-hb', 'HEPSIBURADA', 'Hepsiburada', [at('09:27'), at('09:20'), at('09:25'), at('2026-10-19 17:30'), at('09:26'), at('08:40'), at('09:10')]),
  working('s-n11', 'N11', 'n11', [at('09:26'), at('09:18'), at('09:24'), at('2026-10-16 11:00'), at('09:26'), at('2026-10-19 19:05'), at('09:02')]),
  working('s-ty', 'TRENDYOL', 'Trendyol', [at('09:28'), at('09:24'), at('09:27'), at('09:05'), at('09:28'), at('08:40'), at('09:12')]),
]
const today = { orders: 38, returns: 3, questions: 5, products: 0, stockSent: 214, stockRejected: 0, priceSent: 32, priceRejected: 4, invoices: 35 }
const detail = {
  tenant: items[1],
  owners: [{ userId: 'u-ece', displayName: 'Ece Kara', email: 'ece@adamoda.example', lockedOut: true, passwordChangePending: false, mfaEnabled: true, lastLoginAt: ist('2026-10-19 18:40') }],
  invitedOwners: [],
  problems, stores,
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

// The Admin Paneli's own bell: firms, the server and its backup (PlatformNotificationEndpoints).
const notice = (key, group, severity, title, message, at, extra = {}) => ({
  key, group, severity, title, message, href: group === 'FIRM' ? '/admin' : '/admin/sunucu', actionLabel: group === 'FIRM' ? 'Firmayı Aç' : 'Sunucu Sayfasını Aç', platformCode: null, firmId: null, firmName: null,
  createdAt: ist(at), readAt: null, inBell: true, over: false, ...extra
})
const firm = (id, firmName) => ({ firmId: id, firmName, href: `/admin?firma=${id}` })
const notices = [
  notice('platform:orders:t-ada:20261020', 'FIRM', 'ERROR', 'Siparişler Okunmuyor', 'Ada Moda firmasının n11 siparişleri 7 saattir okunamıyor.', '2026-10-20 09:18', firm('t-ada', 'Ada Moda')),
  notice('job-alert:platform-block:TRENDYOL:20261020:all', 'SERVER', 'ERROR', 'Pazaryeri Sunucuyu Engelliyor', 'Trendyol sunucunun adresinden gelen istekleri kabul etmiyor.', '2026-10-20 09:04', { platformCode: 'TRENDYOL' }),
  notice('platform:limit:t-kuzey:20261020', 'FIRM', 'WARNING', 'Ürün Sınırı Doldu', 'Kuzey Giyim firması paketindeki 1.000 ürünün hepsini kullanıyor.', '2026-10-20 08:50', firm('t-kuzey', 'Kuzey Giyim')),
  notice('platform:first-login:t-kuzey', 'FIRM', 'INFO', 'Firma Sahibi İlk Kez Girdi', 'Kuzey Giyim firmasının sahibi panele ilk kez girdi.', '2026-10-20 08:12', { ...firm('t-kuzey', 'Kuzey Giyim'), readAt: ist('2026-10-20 08:30') }),
  notice('attention:offsite-backup', 'SERVER', 'ERROR', 'Google Drive Yedeği Alınamadı', 'Son kopya Google Drive’a gitmedi, birkaç saat sonra yeniden denenecek.', '2026-10-19 03:20', { href: '/admin/sunucu?bolum=yedek', actionLabel: 'Ayarlara Git', readAt: ist('2026-10-19 08:40'), inBell: false, over: true }),
]

export const platform = [
  ['GET /platform/notifications', notices],
  ['POST ^/platform/notifications/(read|unread|dismiss)$', { updated: 1 }],
  ['GET /platform/tenants', { total: 4, open: 3, closed: 1, failing: 1, openingEnabled: true, deletionEnabled: true, supportEnabled: true, room, items }],
  ['GET /platform/contact', { text: 'destek@example.com', version: 1 }],
  ['GET /auth/contact', { text: 'destek@example.com' }],
  ['GET /platform/packages', { items: packages, cadenceRules }],
  ['^/platform/tenants/([^/]+)$', ({ match }) => ({ ...detail, ...(match[1] === 't-ada' ? {} : { problems: [], stores: storesWell, owners: detail.owners.map(owner => ({ ...owner, lockedOut: false })) }), package: match[1] === 't-own' ? null : given, tenant: items.find(item => item.id === match[1]) ?? items[1] })],
  ['^/platform/tenants/([^/]+)/stores/([^/]+)/today$', today],
]

/** Google Drive's copies as they run, for Admin Paneli › Sunucu (the settings page's own fixture is not connected yet). */
export const runningBackup = {
  enabled: true, ageRecipient: 'age1ql3z7hjy54pw3hyww5ayyfg7zqgvc7w3j2elw8zmrj2kudx4ahqsn5kq4d', folderMode: 'NAME', folderValue: 'Ravencia Yedek', keepDays: 14, keepMonths: 6, clientId: '1234-ornek.apps.googleusercontent.com', clientSecretSaved: true, redirectUri: 'https://panel.ravencia.example/settings/google-drive-callback',
  scopes: 'https://www.googleapis.com/auth/drive.file', connected: true, account: 'yedek@example.com', connectedAt: ist('2026-06-01 10:00'), authorizationInvalid: false, authorizationError: null, folderId: 'f1', lastAttemptAt: ist('2026-10-20 00:10'),
  lastSuccessAt: ist('2026-10-20 00:12'), lastSet: '20261019T210000Z', lastSize: 1024 ** 3, lastError: null, lastErrorAt: null, consecutiveFailures: 0, requestedAt: null, runningSince: null, nextRunAt: ist('2026-10-21 00:05'), remoteCopies: 14,
  mediaLastError: null, lastDeltaAt: ist('2026-10-20 09:25'), updatedAt: null, version: 1,
}
