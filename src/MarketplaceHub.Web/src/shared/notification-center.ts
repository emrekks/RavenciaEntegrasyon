import type { ApiAnswer } from './api/api-answer'
import { backgroundPollInit, hubApi, isPermanentRequestError } from './api'
import { istanbulDayBoundary } from './format-date'
import { readStoredItem, writeStoredItem } from './local-storage'
import { confirmNotificationsUnread, isServerNoticeKey, readNotificationHistory, readNotificationOutcome, readStockReturns, registerNotificationSink, type AppNotification, type NotificationSink, type NotificationSubjectKind } from './notifications'
import { presentNotification } from './notification-describe'
import { scopedStorageKey } from './storage-scope'

// The notification center: the server's copy of every notification the bell shows, kept a week (İşlem Takibi ›
// Bildirimler, ops.panel_notifications). Producers never call this module: they raise notifications with
// appendNotification (shared/notifications.ts) as before, and the sink below sends each one here. Removing a
// notification from the bell (Temizle) only dismisses it for the bell; the center keeps listing it until its week is over.

export type NotificationCategory = 'ORDER' | 'PACKAGE' | 'INVOICE' | 'RETURN' | 'PRODUCT' | 'CONNECTION' | 'JOB' | 'MAPPING' | 'QUESTION' | 'ACCOUNT' | 'ATTENTION' | 'OTHER'
export type NotificationSeverity = 'SUCCESS' | 'ERROR' | 'WARNING' | 'INFO'

export const notificationCategoryLabels: Record<NotificationCategory, string> = {
  ORDER: 'Sipariş', PACKAGE: 'Gönderi', INVOICE: 'Fatura', RETURN: 'İade', PRODUCT: 'Ürün', CONNECTION: 'Entegrasyon', JOB: 'İşlem',
  MAPPING: 'Eşleştirme', QUESTION: 'Müşteri Sorusu', ACCOUNT: 'Hesap', ATTENTION: 'Arka Plan Uyarısı', OTHER: 'Diğer'
}
export const notificationSeverityLabels: Record<NotificationSeverity, string> = { ERROR: 'Hata', WARNING: 'Uyarı', SUCCESS: 'Başarılı', INFO: 'Bilgi' }

// CONTRACT: the API declares severity and category as strings; PanelNotificationService saves only the codes of
// PanelNotificationSeverities.All and PanelNotificationCategories.All (an unknown one becomes INFO / OTHER).
export type CenterNotification = Omit<ApiAnswer<'getNotifications'>['items'][number], 'severity' | 'category'> & { severity: NotificationSeverity; category: NotificationCategory }
export type CenterNotificationPage = Omit<ApiAnswer<'getNotifications'>, 'items'> & { items: CenterNotification[] }

const subjectCategories: Record<NotificationSubjectKind, NotificationCategory> = {
  product: 'PRODUCT', order: 'ORDER', package: 'PACKAGE', invoice: 'INVOICE', return: 'RETURN', connection: 'CONNECTION',
  job: 'JOB', mapping: 'MAPPING', question: 'QUESTION', account: 'ACCOUNT'
}
const pathCategories: Array<[RegExp, NotificationCategory]> = [
  [/^\/orders/u, 'ORDER'], [/^\/shipments/u, 'PACKAGE'], [/^\/invoices/u, 'INVOICE'], [/^\/returns/u, 'RETURN'], [/^\/products/u, 'PRODUCT'],
  [/^\/integrations/u, 'CONNECTION'], [/^\/jobs/u, 'JOB'], [/^\/mapping/u, 'MAPPING'], [/^\/questions/u, 'QUESTION'], [/^\/settings/u, 'ACCOUNT']
]

/** The center's Tür of a bell notification: a background notice, else its record's kind, else its destination page. */
export function notificationCategory(notification: Pick<AppNotification, 'groupKey' | 'subject' | 'items' | 'href'>): NotificationCategory {
  if (notification.groupKey?.startsWith('attention:')) return 'ATTENTION'
  const kind = notification.subject?.kind ?? notification.items?.[0]?.kind
  if (kind) return subjectCategories[kind]
  const href = notification.href ?? ''
  return pathCategories.find(([pattern]) => pattern.test(href))?.[1] ?? 'OTHER'
}

const severities: Record<AppNotification['kind'], NotificationSeverity> = { success: 'SUCCESS', error: 'ERROR', warning: 'WARNING', info: 'INFO' }
const maximumPayload = 15_000

/** What the server keeps of a bell notification: the fields it filters by, and the whole notification for the card. */
export function centerInput(notification: AppNotification) {
  let payload = JSON.stringify(notification)
  if (payload.length > maximumPayload) payload = JSON.stringify({ ...notification, items: notification.items?.slice(0, 10), details: notification.details?.slice(0, 10) })
  return {
    clientKey: notification.id,
    severity: severities[notification.kind],
    category: notificationCategory(notification),
    // Without a producer title the row is titled like the bell card (never the sentence cut at 80 characters).
    title: notification.title ?? presentNotification(notification).title,
    message: notification.message,
    href: notification.href ?? null,
    actionLabel: notification.actionLabel ?? null,
    platformCode: notification.platformCode ?? null,
    storeName: notification.storeName ?? null,
    count: notification.count ?? 1,
    payload: payload.length > maximumPayload ? null : JSON.parse(payload) as unknown,
    createdAt: notification.firstAt ?? notification.createdAt,
    shared: false,
    read: notification.read
  }
}

/** The bell notification the center row was made from (its card), or null when it was not kept. */
export function centerNotificationCard(row: CenterNotification): AppNotification | null {
  if (!row.payload) return null
  try {
    const value = JSON.parse(row.payload) as AppNotification
    if (!value || typeof value !== 'object' || typeof value.message !== 'string') return null
    // The fields drawn as lists or outcomes are read as the bell reads them (a malformed one is left out).
    return { ...value, outcome: readNotificationOutcome(value.outcome), stockReturns: readStockReturns(value.stockReturns) }
  } catch {
    return null
  }
}

const centerChangeEvent = 'ravencia:notification-center-change'
/** Calls listener whenever this browser sent the center something (the Bildirimler tab refreshes then). */
export function subscribeNotificationCenter(listener: () => void) {
  window.addEventListener(centerChangeEvent, listener)
  return () => window.removeEventListener(centerChangeEvent, listener)
}

type Pending = { saves: Map<string, ReturnType<typeof centerInput>>; read: Set<string>; unread: Set<string>; dismissed: Set<string> }
const flushDelayMs = 600
const migratedKey = 'ravencia.notification-history.center'

function post(path: string, body: unknown) {
  // Sent with the notification, not by the person: it does not keep an idle session alive.
  // Marks are small and may be the last thing a page sends as it goes away: they outlive it (a save can be over keepalive's 64 KB).
  return hubApi(path, backgroundPollInit({ method: 'POST', body: JSON.stringify(body), keepalive: path !== '/notifications' }))
}

/**
 * The bell's sink into the center (registered once by the signed-in shell): saves, reads and dismissals are batched
 * for a moment and sent in that order, at once when the page goes away; of a read and an unread of one entry the later counts. A refusal that a repeat cannot fix (a read-only role, not an ended session) turns the sink off for the
 * session; any other failure keeps the batch for the next send. The first time for this person on this browser the
 * bell's current history is sent too (older than a week is not kept by the server).
 */
export function startNotificationCenterSink(send: (path: string, body: unknown) => Promise<unknown> = post) {
  const pending: Pending = { saves: new Map(), read: new Set(), unread: new Set(), dismissed: new Set() }
  let timer: number | null = null
  let sending = false
  let stopped = false
  let failures = 0
  const schedule = () => {
    if (stopped || timer !== null) return
    timer = window.setTimeout(() => { timer = null; void flush() }, flushDelayMs * Math.min(1 + failures * 4, 50))
  }
  const flush = async () => {
    if (stopped || sending) return
    sending = true
    const saves = [...pending.saves.values()]
    const read = [...pending.read]
    const unread = [...pending.unread]
    const dismissed = [...pending.dismissed]
    pending.saves.clear(); pending.read.clear(); pending.unread.clear(); pending.dismissed.clear()
    try {
      for (let index = 0; index < saves.length; index += 50) await send('/notifications', { items: saves.slice(index, index + 50) })
      if (read.length > 0) await send('/notifications/read', { clientKeys: read })
      if (unread.length > 0) { await send('/notifications/unread', { clientKeys: unread }); confirmNotificationsUnread(unread) }
      if (dismissed.length > 0) await send('/notifications/dismiss', { clientKeys: dismissed })
      failures = 0
      if (saves.length + read.length + unread.length + dismissed.length > 0) window.dispatchEvent(new CustomEvent(centerChangeEvent))
    } catch (error) {
      // A session that ended (401) comes back with Oturum Doldu: the batch waits for it.
      if (isPermanentRequestError(error) && (error as { status?: number }).status !== 401) { stopped = true; return }
      failures += 1
      // Newer saves of the same notification win over the ones that failed.
      for (const save of saves) if (!pending.saves.has(save.clientKey)) pending.saves.set(save.clientKey, save)
      read.forEach(key => { if (!pending.unread.has(key)) pending.read.add(key) })
      unread.forEach(key => { if (!pending.read.has(key)) pending.unread.add(key) })
      dismissed.forEach(key => pending.dismissed.add(key))
    } finally {
      sending = false
      if (!stopped && pending.saves.size + pending.read.size + pending.unread.size + pending.dismissed.size > 0) schedule()
    }
  }
  const sink: NotificationSink = {
    // Background notices (attention:…), new-order and cancelled-order notices (new-orders:…, cancelled-orders:…), job alerts
    // (job-alert:…), catch-up notices (connection-catchup:…) and invoice problem notices (invoice-problem:…) are the
    // server's to record (isServerNoticeKey); the rest is this person's own.
    saved: notification => { if (notification.id.startsWith('attention:') || isServerNoticeKey(notification.id)) return; pending.saves.set(notification.id, centerInput(notification)); schedule() },
    read: ids => { ids.forEach(id => { pending.unread.delete(id); pending.read.add(id) }); schedule() },
    unread: ids => { ids.forEach(id => { pending.read.delete(id); pending.unread.add(id) }); schedule() },
    dismissed: ids => { ids.forEach(id => pending.dismissed.add(id)); schedule() }
  }
  const unregister = registerNotificationSink(sink)
  const leave = () => void flush()
  window.addEventListener('pagehide', leave)
  try {
    if (readStoredItem(scopedStorageKey(migratedKey)) !== '1') {
      readNotificationHistory().forEach(notification => sink.saved(notification))
      writeStoredItem(scopedStorageKey(migratedKey), '1')
    }
  } catch { /* the move is best effort; new notifications reach the center either way */ }
  return () => {
    unregister()
    window.removeEventListener('pagehide', leave)
    if (timer !== null) window.clearTimeout(timer)
    void flush()
    stopped = true
  }
}

// The center's list filters (İşlem Takibi › Bildirimler).
export type CenterFilters = { categories: string[]; severities: string[]; state: '' | 'UNREAD' | 'READ'; from: string; to: string; search: string }
export const emptyCenterFilters: CenterFilters = { categories: [], severities: [], state: '', from: '', to: '', search: '' }

export function centerFilterCount(filters: CenterFilters) {
  return (filters.categories.length > 0 ? 1 : 0) + (filters.severities.length > 0 ? 1 : 0) + (filters.state ? 1 : 0) + (filters.from || filters.to ? 1 : 0) + (filters.search.trim() ? 1 : 0)
}

/** The list's query string; from/to are Istanbul days (yyyy-MM-dd), sent as the day's start and end in Istanbul time. */
export function centerQueryString(filters: CenterFilters, after?: string | null) {
  const params = new URLSearchParams()
  params.set('limit', '50')
  if (after) params.set('after', after)
  if (filters.categories.length > 0) params.set('categories', filters.categories.join(','))
  if (filters.severities.length > 0) params.set('severities', filters.severities.join(','))
  if (filters.state) params.set('state', filters.state)
  const from = filters.from ? istanbulDayBoundary(filters.from) : ''
  const to = filters.to ? istanbulDayBoundary(filters.to, true) : ''
  if (from) params.set('dateFrom', from)
  if (to) params.set('dateTo', to)
  if (filters.search.trim()) params.set('search', filters.search.trim().slice(0, 100))
  return `?${params.toString()}`
}

export const markCenterNotificationsRead = (selection: { ids?: string[]; all?: boolean }) => hubApi<ApiAnswer<'postNotificationsRead'>>('/notifications/read', { method: 'POST', body: JSON.stringify(selection) })

/** İşlem Takibi › Bildirimler, where the bell's "Tüm Bildirimler" leads (jobs-url-state: ?sekme=bildirimler). */
export const notificationCenterHref = '/jobs?sekme=bildirimler'

/** A notification links only inside the panel: one leading '/', not "//host" or "/\host", no control characters. */
export function internalNotificationHref(href: string | null | undefined): string | null {
  const value = href?.trim() ?? ''
  if (!value.startsWith('/') || value.startsWith('//')) return null
  // eslint-disable-next-line no-control-regex
  if (/[\u0000-\u001f\u007f\\]/.test(value)) return null
  return value
}
