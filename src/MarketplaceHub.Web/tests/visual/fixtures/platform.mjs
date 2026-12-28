// Admin Paneli (/admin): four workspaces, one of each state. Made-up companies and people.
import { ist } from './sales.mjs'

const row = (id, code, displayName, extra = {}) => ({
  id, code, displayName, state: 'ACTIVE', own: false, ownerName: null, ownerEmail: null, stores: 0, failingStores: 0,
  lastLoginAt: null, lastOrderReadAt: null, waitingJobs: 0, createdAt: ist('2026-10-01 10:00'), closedAt: null, ...extra
})
const items = [
  row('t-own', 'ravencia', 'Ravencia Moda', { own: true, ownerName: 'Deniz Yılmaz', ownerEmail: 'deniz@example.com', stores: 6, lastLoginAt: ist('2026-10-20 09:02'), lastOrderReadAt: ist('2026-10-20 09:28'), waitingJobs: 14, createdAt: ist('2026-01-05 10:00') }),
  row('t-ada', 'ada-moda', 'Ada Moda', { ownerName: 'Ece Kara', ownerEmail: 'ece@adamoda.example', stores: 3, failingStores: 1, lastLoginAt: ist('2026-10-19 18:40'), lastOrderReadAt: ist('2026-10-20 09:27'), waitingJobs: 5 }),
  row('t-kuzey', 'kuzey-giyim', 'Kuzey Giyim', { state: 'READING_ORDERS', ownerName: 'Mert Aydın', ownerEmail: 'mert@kuzey.example', stores: 2, lastLoginAt: ist('2026-10-20 08:55'), lastOrderReadAt: ist('2026-10-12 21:10'), waitingJobs: 31 }),
  row('t-lale', 'lale-butik', 'Lale Butik', { state: 'CLOSED', ownerName: 'Selin Demir', ownerEmail: 'selin@lale.example', stores: 1, lastLoginAt: ist('2026-10-02 11:20'), lastOrderReadAt: ist('2026-10-03 09:58'), closedAt: ist('2026-10-03 10:00') }),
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

export const platform = [
  ['GET /platform/tenants', { total: 4, open: 3, closed: 1, failing: 1, openingEnabled: true, items }],
  ['^/platform/tenants/([^/]+)$', ({ match }) => ({ ...detail, tenant: items.find(item => item.id === match[1]) ?? items[1] })],
]
