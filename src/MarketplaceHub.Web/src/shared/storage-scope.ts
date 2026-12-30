import { inSupportView } from './support-view'

// What one person saw in the panel (notification history, remembered tab counts) is kept in the browser under a key
// of its tenant and user, so a colleague signing in on the same browser, or the same person in another tenant, never
// sees it. Signing out removes it altogether, and so does the next person's sign-in after a session that ran out.
let scope = 'anonymous'
let tenant: string | null = null
let user: string | null = null
let hostWorkspace = false

/** The scope of one tenant and user (`anonymous` when either is missing). */
export function storageScopeOf(tenantId: string | null | undefined, userId: string | null | undefined) {
  return tenantId && userId ? `${tenantId}:${userId}` : 'anonymous'
}

/** host: Me.hostWorkspace, the installation's own workspace (a server that does not say serves no other). */
export function setStorageScope(tenantId: string | null | undefined, userId: string | null | undefined, host = true) {
  user = userId ?? null
  const next = storageScopeOf(tenantId, userId)
  if (next === scope) return
  scope = next
  tenant = tenantId && userId ? tenantId : null
  hostWorkspace = tenant !== null && host
  // In a firm's panel (support view) his own keys stay: other tabs of his panel wait for his return.
  if (!tenant || inSupportView()) return
  // A session that ran out was never signed out: what it kept for its own person goes when the next one signs in.
  clearPersonalKeys(blockedOrMissing(() => localStorage), isOfAnother)
  clearPersonalKeys(blockedOrMissing(() => sessionStorage), isOfAnother)
  // Claimed at sign-in, not when a page first asks: on a browser used before, the account that comes next is the one that used it.
  if (hostWorkspace) claimDeviceCopies(tenant)
}

export function currentStorageScope() {
  return scope
}

/** The tenant and user whose workspace this tab shows (X-Screen-Account, shared/api/client.ts), the user alone at a sign-in step; null before one is known. */
export function screenAccount() {
  return tenant ? scope : user && `:${user}`
}

/** The browser-storage key of `base` for the signed-in tenant and user. */
export function scopedStorageKey(base: string) {
  return `${base}@${scope}`
}

/** The browser-storage key of `base` for the signed-in tenant: what colleagues at the same desk share. */
export function tenantStorageKey(base: string) {
  return `${base}@${tenant ?? 'anonymous'}`
}

// What a browser kept before it was kept per account (label settings and templates, the Hızlı Güncelle choice, printed labels, price
// assumptions) says nowhere whose it is. Those copies are older than the first workspace opened for another shop, so only the installation's
// own workspace may claim them, and only the account that claimed them first sees them or takes them over: the sender's name and address on another shop's label would be a leak. The key carries the templates' name because they had it first.
const deviceCopiesOwnerKey = 'ravencia.shippingLabelTemplatesOwner'

function claimDeviceCopies(tenantId: string): string | null {
  try {
    if (localStorage.getItem(deviceCopiesOwnerKey) === null) localStorage.setItem(deviceCopiesOwnerKey, tenantId)
    return localStorage.getItem(deviceCopiesOwnerKey)
  } catch { return null }
}

/** Whether this browser's copies without a name are the signed-in tenant's; false before sign-in, in another shop's workspace and when the store is blocked. */
export function ownsDeviceCopies() {
  return tenant !== null && hostWorkspace && claimDeviceCopies(tenant) === tenant
}

// Every key that holds one person's view, removed at sign-out; the unscoped keys of earlier versions start with the same
// names. A new key goes here or in deviceStorageKeyPrefixes (storage-scope.test.ts reads every write in the sources).
export const personalStorageKeyPrefixes = [
  'ravencia.notification-history', 'rv-tab-counts:', 'rv-question-sync-count', 'rv-appearance-settings',
  // Background notices already raised, and the store and tariff the commission tab last opened on.
  'ravencia.attention-notices', 'ravencia.new-order-notices', 'price-stock-monitor-notified', 'rv-commission-tariff-last',
  // The background runs this person started here (their end notice also comes as a toast).
  'rv-started-background-runs',
  // The jobs this person's screens started and follow here (Çalışanlar asks for them: shared/started-sends.ts).
  'rv-started-sends',
  // sessionStorage: "Sonra Karar Ver" on the workspace invitations window, for this tab until sign-out.
  'rv-invitations-later',
  // sessionStorage: the two-factor reminder strip's earlier tab-only hide (now rv-mfa-reminder-hidden:, below); cleared.
  'rv-mfa-reminder-later',
  // sessionStorage: the answers typed under a question and not sent yet (features/questions/answer-drafts.ts), per person, until sign-out.
  'rv-answer-drafts',
  // sessionStorage: the "Eşleştirmeyi Dene" lookups this tab follows (features/catalog/products/link-wait.ts).
  'rv-link-searches',
  // The placeholder rows Tam Sıfırlama reserves for the marketplace list, per person.
  'ravencia.reset-marketplace-rows',
  // This phone's notification token in the iOS app, and the one the server confirmed (shared/native-push-device.ts): after sign-out notifications are turned on again.
  'rv-push-device',
  // The first load's head start (shared/boot.ts): the session hint, the last colours and font, the last reads per address.
  'rv-boot-'
] as const

// Keys that belong to this browser rather than to the person signed in, kept at sign-out on purpose: layout and theme
// choices, the remembered sign-in e-mail ("Beni Hatırla" is for the next sign-in), label settings and templates, the
// labels printed on this device, and the answered idempotency keys (a resend after sign-in must not repeat an answered
// request). The label templates live on the account since 26 Nov 2026 (GET/PUT settings/shipping-label-templates):
// ravencia.shippingLabelTemplates is the list a browser kept before, moved to the account once and never deleted, and
// ravencia.shippingLabelTemplatesMoved marks that move (shipping-label-templates.ts), ravencia.shippingLabelTemplatesOwner the
// account every copy without a name in its key belongs to (ownsDeviceCopies, above).
// The remembered e-mail is read before anyone has signed in, so it cannot carry an account: only the person who ticked "Beni Hatırla"
// left it, and unticking it at the next sign-in removes it.
// ravencia.printedShippingLabels is kept here although the 15 Nov 2026 scan (WEB-ALTYAPI-9) proposed clearing it at
// sign-out: it records which labels this device printed (order ids and a format, no buyer data, a bounded recent list)
// and only backs up the server's labelPrintedAt when the label-printed call failed (label-printed.ts); clearing it would
// drop that backup for the next person at the same packing desk. It carries the tenant in its key, so another shop's list is
// never read; the price window's last commission and cargo carry tenant and user, and go when another shop signs in (shopFigureKeyPrefix).
export const deviceStorageKeyPrefixes = [
  'ravencia.sidebarPinned', 'ravencia.rememberedEmail', 'ravencia.rememberMe', 'ravencia.visualTheme',
  'ravencia.shippingLabelSettings', 'ravencia.shippingLabelTemplates', 'ravencia.printedShippingLabels',
  'rv-answered-idempotency-keys', 'rv.priceSuggestion.assumptions', 'commission-table-zoom', 'rv-category-library-open', 'rv-brand-library-open', 'rv-option-library-open', 'rv-attribute-library-open', 'rv-height:',
  // The last sort picked on each list page, per person (tenant and user in the key): it outlasts sign-out on purpose.
  'rv-sort:', 'rv-page-size:',
  // The releases a person has opened in Sürüm Notları (shared/release-notes-seen.ts), tenant and user in the key: signing in again brings no dots back.
  'rv-release-notes-seen',
  // "Gizle" on the two-factor reminder strip, per user (the user id in the key): the owner's choice outlasts sign-out.
  'rv-mfa-reminder-hidden:',
  // sessionStorage, this tab only: the one reload after a new build, and the first off-site backup run just started.
  'rv-reloaded-for-new-build', 'offsite-first-run'
] as const

const personalKeyPrefixes: readonly string[] = personalStorageKeyPrefixes
// Fiyat Hesapla's last figures outlast a sign-out, for the same person's next sign-in, but not another shop's.
const shopFigureKeyPrefix = 'rv.priceSuggestion.assumptions'

type ClearableStorage = Pick<Storage, 'length' | 'key' | 'removeItem'>

/**
 * Removes every person's notification history and remembered counts from this browser (at sign-out): from localStorage
 * and this tab's sessionStorage, or from the one store given.
 */
export function clearPersonalStorage(storage?: ClearableStorage | null) {
  if (storage !== undefined) { clearPersonalKeys(storage); return }
  clearPersonalKeys(blockedOrMissing(() => localStorage))
  clearPersonalKeys(blockedOrMissing(() => sessionStorage))
}

/** Removes what the workspace on screen kept for this person (leaving a firm's panel, shared/support-leave.ts); every other account's keys stay. */
export function clearScopeStorage() {
  if (!tenant) return
  const ofThis = (key: string) => key.includes(`@${scope}`) || key.includes(`@${tenant}`)
  clearPersonalKeys(blockedOrMissing(() => localStorage), ofThis)
  clearPersonalKeys(blockedOrMissing(() => sessionStorage), ofThis)
}

function blockedOrMissing(read: () => Storage): ClearableStorage | null {
  try { return read() } catch { return null }
}

const startsPersonal = (key: string) => personalKeyPrefixes.some(prefix => key.startsWith(prefix))
/** A key named for another tenant or user than the signed-in one. */
const isOfAnother = (key: string) => key.includes('@') && (startsPersonal(key) ? !key.endsWith(`@${scope}`) : key.startsWith(shopFigureKeyPrefix) && !key.includes(`@${tenant}:`))

function clearPersonalKeys(storage: ClearableStorage | null, unwanted = startsPersonal) {
  if (!storage) return
  try {
    const keys: string[] = []
    for (let index = 0; index < storage.length; index++) {
      const key = storage.key(index)
      if (key && unwanted(key)) keys.push(key)
    }
    for (const key of keys) storage.removeItem(key)
  } catch {
    // A blocked store has nothing to clear.
  }
}
