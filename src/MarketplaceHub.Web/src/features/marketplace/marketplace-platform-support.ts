import { comparePlatformCodes, platformDisplayNames, platformDisplayOrder } from '../../shared/platform-names'

export const orderMarketplacePlatformCodes = platformDisplayOrder

export type MarketplacePlatformOption = { value: string; label: string }
export type MarketplacePlatformOptionSource = { platformCode: string; displayName?: string | null; status?: string | null }

const marketplacePlatformLabels: Record<typeof orderMarketplacePlatformCodes[number], string> = platformDisplayNames

const hepsiburadaReadSyncPolicies = new Set([
  'ORDERS',
  'ORDER_RECOVERY',
  'ORDER_LIFECYCLE',
  'ORDER_INVOICE_RECONCILIATION',
  'RETURNS',
  'RETURN_LIFECYCLE',
  'QUESTIONS',
  'FINANCE',
  'REFERENCE_DATA',
  'PRICE_WRITE',
  'STOCK_WRITE',
  'SHIPMENT_WRITE',
  'RETURN_WRITE',
  'LISTING_VERIFY',
  'STOCK_RECONCILE_SHORT'
])

// The medium and daily stock reconcile rows are retired (plan of 2 Dec 2026, §9.5): the short row is the one "Bekleyen Stok ve
// Fiyat Gönderimi" flow. Their saved rows stay on the server and are not shown.
// The medium order and return reconciliation rows are retired too (3 Dec 2026): the short and daily rows cover them.
const retiredSyncPolicies = new Set(['STOCK_RECONCILE_MEDIUM', 'STOCK_RECONCILE_DAILY', 'ORDER_RECONCILE_MEDIUM', 'RETURN_RECONCILE_MEDIUM'])

// N11 flows join phase by phase.
const n11ReadSyncPolicies = new Set([
  'ORDERS',
  'ORDER_RECOVERY',
  'ORDER_RECONCILE_SHORT',
  'ORDER_RECONCILE_DAILY',
  'RETURNS',
  'QUESTIONS',
  'FINANCE',
  'REFERENCE_DATA',
  'STOCK_RECONCILE_SHORT',
  'PRICE_WRITE',
  'STOCK_WRITE',
  'SHIPMENT_WRITE',
  'RETURN_WRITE',
  'LISTING_VERIFY'
])

// Pazarama: the order reads (new orders, history, open-order status scan); its write flows join with their phases.
const pazaramaReadSyncPolicies = new Set(['ORDERS', 'ORDER_RECOVERY', 'ORDER_LIFECYCLE', 'REFERENCE_DATA', 'PRICE_WRITE', 'STOCK_WRITE', 'RETURNS', 'QUESTIONS', 'FINANCE', 'SHIPMENT_WRITE', 'RETURN_WRITE', 'LISTING_VERIFY', 'STOCK_RECONCILE_SHORT'])

// PttAVM: the order reads (new orders, history, open-order status scan), the category tree and the returned lines; its write flows join with their phases.
// MANUAL_WRITE is PttAVM's own "Manuel Dış Yazmalar" switch (panel-started price-stock and product sends).
const pttAvmReadSyncPolicies = new Set(['ORDERS', 'ORDER_RECOVERY', 'ORDER_LIFECYCLE', 'REFERENCE_DATA', 'RETURNS', 'PRICE_WRITE', 'STOCK_WRITE', 'SHIPMENT_WRITE', 'RETURN_WRITE', 'MANUAL_WRITE', 'LISTING_VERIFY', 'STOCK_RECONCILE_SHORT'])

export function isOrderMarketplacePlatform(platformCode: string) {
  return orderMarketplacePlatformCodes.includes(normalizeMarketplacePlatformCode(platformCode) as typeof orderMarketplacePlatformCodes[number])
}

export function marketplacePlatformLabel(platformCode: string) {
  const normalizedCode = normalizeMarketplacePlatformCode(platformCode)
  return marketplacePlatformLabels[normalizedCode as keyof typeof marketplacePlatformLabels] ?? (platformCode.trim() || platformCode)
}

export function normalizeMarketplacePlatformCode(platformCode: string) {
  return platformCode.trim().toUpperCase()
}

export function isActiveMarketplaceConnection(connection: { platformCode: string; status: string }) {
  const status = connection.status.trim().toUpperCase()
  return isOrderMarketplacePlatform(connection.platformCode) && (status === 'ACTIVE' || status === 'VERIFIED')
}

export function marketplacePlatformOptions(...sources: ReadonlyArray<readonly MarketplacePlatformOptionSource[]>): MarketplacePlatformOption[] {
  const options = new Map<string, MarketplacePlatformOption>(orderMarketplacePlatformCodes.map(platformCode => [
    platformCode,
    { value: platformCode, label: marketplacePlatformLabels[platformCode] }
  ]))

  for (const source of sources) {
    for (const item of source) {
      const rawCode = item.platformCode.trim()
      if (!rawCode) continue
      const normalizedCode = normalizeMarketplacePlatformCode(rawCode)
      if (normalizedCode === 'TRENDYOL_EFATURAM') continue
      // A passive (draft, disabled, hidden) store neither gets an option nor lends its name to one: a passive
      // "SIT Hepsiburada" connection used to rename the Hepsiburada option.
      const status = item.status?.trim().toUpperCase()
      if (status && status !== 'ACTIVE' && status !== 'VERIFIED') continue
      const value = isOrderMarketplacePlatform(normalizedCode) ? normalizedCode : rawCode
      options.set(value, {
        value,
        label: item.displayName?.trim() || marketplacePlatformLabels[normalizedCode as typeof orderMarketplacePlatformCodes[number]] || rawCode
      })
    }
  }

  return Array.from(options.values()).sort((left, right) => comparePlatformCodes(left.value, right.value) || left.label.localeCompare(right.label, 'tr-TR'))
}

export function isMarketplacePlatformSelected(selectedCodes: string[] | null, platformCode: string) {
  if (!selectedCodes?.length) return true
  const normalizedCode = normalizeMarketplacePlatformCode(platformCode)
  return selectedCodes.some(selectedCode => normalizeMarketplacePlatformCode(selectedCode) === normalizedCode)
}

export function supportsSyncPolicyManagement(platformCode: string) {
  return platformCode === 'TRENDYOL' || platformCode === 'SHOPIFY' || platformCode === 'HEPSIBURADA' || platformCode === 'N11' || platformCode === 'PAZARAMA' || platformCode === 'PTTAVM'
}

export function supportsSyncPolicy(platformCode: string, resourceType: string) {
  if (!supportsSyncPolicyManagement(platformCode) || retiredSyncPolicies.has(resourceType)) return false
  if (platformCode === 'N11') return n11ReadSyncPolicies.has(resourceType)
  if (platformCode === 'PAZARAMA') return pazaramaReadSyncPolicies.has(resourceType)
  if (platformCode === 'PTTAVM') return pttAvmReadSyncPolicies.has(resourceType)
  if (resourceType === 'MANUAL_WRITE') return false
  return platformCode !== 'HEPSIBURADA' || hepsiburadaReadSyncPolicies.has(resourceType)
}

// A check interval in the largest whole unit: 21600 → "6 saat", 2700 → "45 dakika", 90 → "90 saniye".
export function syncIntervalText(seconds: number) {
  if (seconds > 0 && seconds % 86400 === 0) return `${seconds / 86400} gün`
  if (seconds > 0 && seconds % 3600 === 0) return `${seconds / 3600} saat`
  if (seconds > 0 && seconds % 60 === 0) return `${seconds / 60} dakika`
  return `${seconds} saniye`
}

export function syncPolicyIntervalChoices(intervals: Array<[number, string]>, requiresExternalWrites: boolean) {
  return intervals.filter(([seconds]) => requiresExternalWrites || seconds >= 30)
}
