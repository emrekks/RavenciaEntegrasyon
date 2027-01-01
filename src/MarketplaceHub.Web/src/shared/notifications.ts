import { formatDateTime } from './format-date'
import { scopedStorageKey } from './storage-scope'
import { platformDisplayNames } from './platform-names'
import { finishedEarlierTitle, isFinishedEarlier, isStillRunning, stillRunningTitle } from './idempotency'
import { readToastReport, type ToastReportCarrier } from './toast-report'
import { readChangeTable, type NotificationChangeTable } from './notification-changes'
export type NotificationTarget = { href: string; label: string }
export type NotificationDetail = { label: string; value: string; tone?: 'success' | 'error' }

// What a notification is about: a product, an order, an invoice… with the page that shows it when there is one.
export type NotificationSubjectKind = 'product' | 'order' | 'package' | 'invoice' | 'return' | 'connection' | 'job' | 'mapping' | 'question' | 'account'
/** What happened to one record of a batch: done, left out (already in that state) or refused with its reason. */
export type NotificationItemResult = 'success' | 'skipped' | 'error'
export type NotificationSubject = { kind: NotificationSubjectKind; id?: string; label: string; href?: string; result?: NotificationItemResult; reason?: string; /** The colour card of a model (its cards share the label) */ colour?: string }
export type NotificationStatusChange = { from?: string; to: string }
/** The outcome a producer states itself (the Ayrıntı's "Sonuç"), instead of the one read from the notification's tone. */
export type NotificationOutcome = { value: string; tone?: 'success' | 'error' }
/**
 * One cancelled line of a "Sipariş İptal Edildi" notice (server CancelledOrderNotice.StockReturnsAsync): the units it is
 * about, the units that went back to panel stock, the product and, when fewer came back, why (no note: not known).
 */
export type StockReturnLine = { quantity: number; returned: number; modelCode?: string; name: string; variant?: string; barcode?: string; note?: string }
export type StockReturnOrder = { orderNumber: string; lines: StockReturnLine[] }

export type AppNotification = {
  id: string
  message: string
  kind: 'success' | 'error' | 'info' | 'warning'
  createdAt: string
  read: boolean
  // Marked unread again here: true until the server holds it, then the moment it confirmed (serverRead below).
  keptUnread?: true | number
  // Where the notification leads: the page that explains or fixes what it reports.
  href?: string
  actionLabel?: string
  // The destination was derived from the message (inferNotificationTarget), so it is derived again on read.
  targetInferred?: boolean
  // Rows of the Ayrıntı section beyond the standard ones (for example one line per return with its outcome).
  details?: NotificationDetail[]; changes?: NotificationChangeTable
  // The operation and its outcome in a few words ("Yayın Durumu Sorgulanamadı"); derived from the message when absent.
  title?: string
  // The operation alone ("Yayın Durumu Sorgulama"), for the Ayrıntı rows.
  operation?: string
  // Where it happened: the marketplace and the store (connection) it was done in.
  platformCode?: string
  connectionId?: string
  storeName?: string
  subject?: NotificationSubject
  // The marketplace's or the server's own code of a failure, kept for support.
  code?: string
  jobId?: string
  // The marketplace send jobs whose final result this notice tells (owner, 20 Dec 2026): the server then writes no notice of its
  // own for those sends (RunningSendNoticePolicy, "send-result:"). At most toldJobLimit.
  settledJobIds?: string[]
  // Identical notifications in a burst collapse into one: the key, how many there were, since when, and what they touched.
  groupKey?: string
  groupMessage?: string
  count?: number
  firstAt?: string
  items?: NotificationSubject[]
  // A producer kept it on purpose, outside the wording policy (shouldRecordNotification).
  recorded?: boolean
  // Who did it (the signed-in user's name) and from where (the page, or "Otomatik" for the panel's own jobs).
  actor?: string
  source?: string
  // How long the operation took, and the status it moved a record from and to.
  durationMs?: number
  statusChange?: NotificationStatusChange
  outcome?: NotificationOutcome
  // A cancellation's products and what each gave back to stock, by order (only the server's cancellation notices).
  stockReturns?: StockReturnOrder[]
} & ToastReportCarrier

// Context a producer knows about its notification. Everything is optional: a bare sentence still makes a notification.
export type NotificationContext = {
  title?: string
  operation?: string
  platformCode?: string | null
  connectionId?: string | null
  storeName?: string | null
  subject?: NotificationSubject | null
  code?: string | null
  jobId?: string | null
  /** The send jobs whose final result this notice tells (AppNotification.settledJobIds). */
  settledJobIds?: readonly string[] | null
  details?: NotificationDetail[]; changes?: NotificationChangeTable
  /** Notifications with the same key within a few minutes collapse into one with a count. */
  groupKey?: string
  /** The summary once several collapsed; "{count}" is replaced by their number. */
  groupMessage?: string
  /** Kept in the history even when the wording policy would leave it a toast (a connection test, for example). */
  record?: boolean
  /** Shown on screen only, never kept in the history: the server's own notice tells the same result there. */
  toastOnly?: boolean
  /** The button of the notification; by default the subject's page, else a page derived from the message. */
  target?: NotificationTarget | null
  /** Every record a batch touched (the detail lists up to ten, with their result). */
  items?: NotificationSubject[]
  /** The page or action it came from; by default the page the user is on, "Otomatik" for background notices. */
  source?: string
  actor?: string
  durationMs?: number
  statusChange?: NotificationStatusChange
}

export type NotificationInput = NotificationContext & ToastReportCarrier & { message: string; kind?: AppNotification['kind'] }

const subjectActions: Record<NotificationSubjectKind, string> = {
  product: 'Ürüne Git', order: 'Siparişe Git', package: 'Gönderiye Git', invoice: 'Faturaya Git', return: 'İadeye Git',
  connection: 'Entegrasyona Git', job: 'İşleme Git', mapping: 'Eşleştirmeye Git', question: 'Sorulara Git', account: 'Ayarlara Git'
}

export const notificationSubjectLabels: Record<NotificationSubjectKind, string> = {
  product: 'Ürün', order: 'Sipariş', package: 'Paket', invoice: 'Fatura', return: 'İade', connection: 'Bağlantı', job: 'İş', mapping: 'Eşleştirme', question: 'Soru', account: 'Hesap'
}

const platformNames: Record<string, string> = platformDisplayNames

const pageAreas: Array<[string, string]> = [
  ['/returns', 'İade Yönetimi'], ['/orders', 'Siparişler'], ['/invoices', 'Faturalar'], ['/products', 'Ürün Kataloğu'],
  ['/mappings', 'Eşleştirmeler'], ['/jobs', 'İşlem Takibi'], ['/integrations', 'Entegrasyonlar'], ['/shipments', 'Gönderiler'], ['/settings', 'Ayarlar'],
  ['/questions', 'Müşteri Soruları'], ['/reports', 'Raporlar'], ['/dashboard', 'Genel Bakış']
]
/** The panel area an address belongs to ("/invoices/12" gives "Faturalar"). */
export function notificationArea(path: string | null | undefined) {
  const value = path?.split('?')[0] ?? ''
  return pageAreas.find(([prefix]) => value.startsWith(prefix))?.[1] ?? null
}

// The signed-in user's name, for the "Kullanıcı" row; the shell registers it once.
let actorResolver: (() => string | null) | null = null
export function registerNotificationActorResolver(resolver: (() => string | null) | null) {
  actorResolver = resolver
}

export function notificationPlatformName(platformCode: string | null | undefined) {
  const code = platformCode?.trim().toUpperCase() ?? ''
  return code ? platformNames[code] ?? code : null
}

/** The code of a marketplace named in words ("Pazarama", "PttAVM"); the panel's own name and unknown words give none. */
export function platformCodeFromName(name: string | null | undefined) {
  const normalized = name?.trim().toLocaleLowerCase('tr-TR').replace(/[\s-]+/gu, '') ?? ''
  if (!normalized) return undefined
  const match = Object.entries(platformNames).find(([code, label]) => label.toLocaleLowerCase('tr-TR').replace(/[\s-]+/gu, '') === normalized || code.toLocaleLowerCase('tr-TR') === normalized)
  if (match) return match[0]
  return normalized === 'efaturam' ? 'TRENDYOL_EFATURAM' : undefined
}

// A link to one record where the panel has a route for it; lists open filtered on it otherwise.
export const notificationLinks = {
  product: (id: string) => `/products/${id}`,
  order: (orderNumber: string) => `/orders?search=${encodeURIComponent(orderNumber)}`,
  package: (id: string) => `/shipments/${id}`,
  invoice: (id: string) => `/invoices/${id}`,
  return: (id: string) => `/returns/${id}`,
  // A connection opens as the window over Entegrasyonlar (?baglanti=), on a tab (?sekme=: genel, akis, yaz, fatura, magaza).
  connection: (id: string, section?: string) => `/integrations?baglanti=${id}${section ? `&sekme=${section}` : ''}`,
  job: (search: string) => `/jobs?ara=${encodeURIComponent(search)}`
}

export function productNotificationSubject(product: { id?: string | null; name?: string | null; modelCode?: string | null; colour?: string | null }): NotificationSubject | null {
  const name = product.name?.trim()
  const model = product.modelCode?.trim()
  const label = name && model && !name.includes(model) ? `${name} (${model})` : name || model
  if (!label) return null
  return { kind: 'product', id: product.id ?? undefined, label, href: product.id ? notificationLinks.product(product.id) : undefined, colour: product.colour?.trim() || undefined }
}

// Most notifications are plain sentences, so the destination is derived from what they talk about.
export function inferNotificationTarget(message: string): NotificationTarget | null {
  const text = message.toLocaleLowerCase('tr-TR')
  // A connection's own events (for example "… bağlantısında seçilen veriler sıfırlandı: iade verileri…") lead to
  // the connection even when they name the data they touched.
  if (/(dış yazma|yazma anahtar|bağlantı doğrulan|bağlantı test|api anahtar|kimlik doğrulama|bağlantısında)/u.test(text)) return { href: '/integrations', label: 'Entegrasyonlara Git' }
  if (/iade/u.test(text)) {
    if (/(onaylanamadı|reddedilemedi|başarısız|hata|alınamadı)/u.test(text)) return { href: '/returns?status=ACTION_REQUIRED', label: 'Bekleyen İadelere Git' }
    if (/(reddi|reddedildi|ret kararı)/u.test(text)) return { href: '/returns?status=REJECTED', label: 'Reddedilen İadelere Git' }
    if (/(kabul|onaylandı)/u.test(text)) return { href: '/returns?status=APPROVED', label: 'Onaylanan İadelere Git' }
    return { href: '/returns', label: 'İadelere Git' }
  }
  if (/sipariş/u.test(text)) return { href: '/orders', label: 'Siparişlere Git' }
  if (/fatura/u.test(text)) return { href: '/invoices', label: 'Faturalara Git' }
  if (/(ürün|katalog|stok|varyant|yayın)/u.test(text)) return { href: '/products', label: 'Ürünlere Git' }
  if (/(eşleş|kategori|marka|özellik)/u.test(text)) return { href: '/mappings/categories', label: 'Eşleştirmelere Git' }
  if (/(kuyruğa|senkron|eşitle)/u.test(text)) return { href: '/jobs', label: 'İşlem Takibine Git' }
  return null
}

// Kept per tenant and user (storage-scope.ts): the history of one person is never shown to the next one on this browser.
const notificationStorageKey = 'ravencia.notification-history'
const notificationChangeEvent = 'ravencia:notification-change'
const historyLimit = 20

// The server's shared notices the bell pulls (GET /notifications/new-orders): "Yeni Sipariş", "Sipariş İptal Edildi", the job alerts, the others below and the end of a bulk return decision (background-runs.ts). Each kind
// keeps its own 20 entries beside the 20 of everything else (owner, 28 Nov 2026), so a burst of job alerts never pushes the order notices out of the bell.
export const newOrderNoticePrefix = 'new-orders:'
export const cancelledOrderNoticePrefix = 'cancelled-orders:'
export const jobAlertPrefix = 'job-alert:'
// "Pasif Dönem Okuması Tamamlandı" (ReactivationCatchUpPolicy): one per connection made active again after a pause.
export const catchUpNoticePrefix = 'connection-catchup:'
// An invoice that went wrong in the background (InvoiceProblemNoticePolicy, owner 29 Nov 2026): one per invoice and state.
export const invoiceProblemPrefix = 'invoice-problem:'
// An order the panel could not take in (OrderQuarantinePolicy, 3 Dec 2026): one per quarantined order, leading to Okunamayan Siparişler.
export const orderQuarantinePrefix = 'order-quarantine:'
export const backgroundRunPrefix = 'background-run:'
// The result of a person's marketplace send that no browser told (RunningSendNoticePolicy, owner 20 Dec 2026): one per send.
export const sendResultPrefix = 'send-result:'
const serverNoticePrefixes = [newOrderNoticePrefix, cancelledOrderNoticePrefix, jobAlertPrefix, catchUpNoticePrefix, invoiceProblemPrefix, orderQuarantinePrefix, backgroundRunPrefix,
  // The last: what the platform administrator told the firm ("Firmaya Bildir", PlatformTenantNotices).
  sendResultPrefix, 'stock-check-digest:', 'security:', 'admin-request:', 'unmatched-listings:'] as const

// How many told send jobs a notice names: the server needs one of each send, and the notice stays well within the center's payload.
const toldJobLimit = 100
/** The told job ids of a stored or produced notice: strings only, each once, at most toldJobLimit; none is undefined. */
export function toldJobIds(value: unknown): string[] | undefined {
  if (!Array.isArray(value)) return undefined
  const ids = [...new Set(value.filter((id): id is string => typeof id === 'string' && id.length > 0 && id.length <= 80))].slice(0, toldJobLimit)
  return ids.length ? ids : undefined
}

/**
 * The jobs a settled result tells (NotificationContext.settledJobIds), taken in turn from each marketplace: a bulk send lists one
 * store's jobs after another, and the first toldJobLimit then still reach every store. A result that has not settled (the follow
 * gave up) tells none: the server tells those sends.
 */
export function settledSendJobs(jobs: ReadonlyArray<{ jobId: string; platformName: string }>, settled: boolean): string[] | undefined {
  if (!settled) return undefined
  const turn = new Map<string, number>()
  return toldJobIds(jobs.map(job => {
    const index = turn.get(job.platformName) ?? 0
    turn.set(job.platformName, index + 1)
    return [index, job.jobId] as const
  }).sort((left, right) => left[0] - right[0]).map(([, jobId]) => jobId))
}

/**
 * The history newest first, each kind cut at its own 20. A kind over its limit gives up its oldest read entries first and
 * only then its oldest unread ones, so an entry nobody has seen is not dropped while a read one stays.
 * The job alerts of stopped invoices (one per invoice, JobFailureAlertPolicy.InvoiceKeyPart) are a kind of their own: they push no other job's out.
 * So are this browser's own errors and warnings: twenty finished pieces of work never push a problem out. */
export function capNotificationHistory(history: AppNotification[]) {
  const kindOf = (notification: AppNotification) => /^job-alert:\d{8}:invoice:/u.test(notification.id) ? 'job-alert-invoice'
    : serverNoticePrefixes.find(prefix => notification.id.startsWith(prefix)) ?? (notification.kind === 'error' || notification.kind === 'warning' ? 'problem' : '')
  const byKind = new Map<string, AppNotification[]>()
  for (const notification of history) byKind.set(kindOf(notification), [...(byKind.get(kindOf(notification)) ?? []), notification])
  const dropped = new Set<AppNotification>()
  for (const entries of byKind.values()) {
    let excess = entries.length - historyLimit
    if (excess <= 0) continue
    // Oldest first: read entries, then unread ones.
    for (const read of [true, false]) {
      for (let index = entries.length - 1; index >= 0 && excess > 0; index--) {
        if (entries[index].read === read && !dropped.has(entries[index])) { dropped.add(entries[index]); excess-- }
      }
    }
  }
  return dropped.size === 0 ? history : history.filter(notification => !dropped.has(notification))
}
// Identical notifications closer than this collapse into one (17 failed refreshes of one click burst are one notice).
const burstWindowMs = 5 * 60_000

export function normalizeNotificationKind(message: string, kind: AppNotification['kind']): AppNotification['kind'] {
  // A producer that calls its result a warning (partly done, action needed) knows more than the wording does.
  if (kind === 'warning') return kind
  // A count of none ("3 başarılı, 0 başarısız") reports no failure, nor does a sentence about marking failures as seen.
  const normalized = message.toLocaleLowerCase('tr-TR')
    .replace(/(?<![\d.,])0\s+(?:başarısız|hatalı|hata|reddedildi)|hata\s+(?:yok|kalmadı|görüldü|sayımından|yeniden\s+sayılır)/gu, '')
  if (/(hata|başarısız|kaydedilemedi|güncellenemedi|silinemedi|oluşturulamadı|alınamadı|bulunamadı|geçersiz|uygulanamadı|okunamadı|yenilenemedi|eşlenemedi|sorgulanamadı|aktarılamadı|gönderilemedi|inceleme bekliyor|reddi|reddedildi|yayın uyarısı|eşlemesi (?:yok|gerek)|zorunlu özellik)/u.test(normalized)) return 'error'
  if (/(kuyruğa\s+alındı|sıraya\s+alındı|aktarım\s+(?:başladı|sürüyor|sırada)|gönderiliyor|sonucu?\s+henüz\s+bilinmiyor|kuyrukta|işleniyor|sonucu\s+(?:henüz\s+)?bekleniyor|incelemesi\s+bekleniyor|onayı\s+bekleniyor|yeniden\s+kuyruğa|waiting(?:fraudcheck|[_\s-]*approval)|pending|processing|salt-okunur)/u.test(normalized)) return 'info'
  return kind
}

function readNotificationDetails(value: unknown): NotificationDetail[] | undefined {
  if (!Array.isArray(value)) return undefined
  const details = value.flatMap(item => {
    if (!item || typeof item !== 'object') return []
    const entry = item as Record<string, unknown>
    if (typeof entry.label !== 'string' || typeof entry.value !== 'string') return []
    return [{ label: entry.label.slice(0, 60), value: entry.value.slice(0, 240), tone: entry.tone === 'success' || entry.tone === 'error' ? entry.tone : undefined } satisfies NotificationDetail]
  }).slice(0, 40)
  return details.length > 0 ? details : undefined
}

const subjectKinds = new Set<string>(Object.keys(subjectActions))

function readSubject(value: unknown): NotificationSubject | undefined {
  if (!value || typeof value !== 'object') return undefined
  const entry = value as Record<string, unknown>
  if (typeof entry.kind !== 'string' || !subjectKinds.has(entry.kind) || typeof entry.label !== 'string' || !entry.label.trim()) return undefined
  return {
    kind: entry.kind as NotificationSubjectKind,
    label: entry.label.slice(0, 160),
    result: entry.result === 'success' || entry.result === 'skipped' || entry.result === 'error' ? entry.result : undefined,
    reason: typeof entry.reason === 'string' && entry.reason.trim() ? entry.reason.trim().slice(0, 200) : undefined, colour: typeof entry.colour === 'string' && entry.colour.trim() ? entry.colour.trim().slice(0, 60) : undefined,
    id: typeof entry.id === 'string' ? entry.id.slice(0, 80) : undefined,
    href: typeof entry.href === 'string' && entry.href.startsWith('/') ? entry.href.slice(0, 300) : undefined
  }
}

function readSubjects(value: unknown): NotificationSubject[] | undefined {
  if (!Array.isArray(value)) return undefined
  const items = value.map(readSubject).filter((item): item is NotificationSubject => !!item).slice(0, 50)
  return items.length > 0 ? items : undefined
}

function readStatusChange(value: unknown): NotificationStatusChange | undefined {
  if (!value || typeof value !== 'object') return undefined
  const entry = value as Record<string, unknown>
  if (typeof entry.to !== 'string' || !entry.to.trim()) return undefined
  return { to: entry.to.trim().slice(0, 80), from: typeof entry.from === 'string' && entry.from.trim() ? entry.from.trim().slice(0, 80) : undefined }
}

const text = (value: unknown, max: number) => typeof value === 'string' && value.trim() ? value.trim().slice(0, max) : undefined

export function readNotificationOutcome(value: unknown): NotificationOutcome | undefined {
  if (!value || typeof value !== 'object') return undefined
  const entry = value as Record<string, unknown>
  const outcome = text(entry.value, 160)
  return outcome ? { value: outcome, tone: entry.tone === 'success' || entry.tone === 'error' ? entry.tone : undefined } : undefined
}

const units = (value: unknown) => typeof value === 'number' && Number.isFinite(value) && value >= 0 ? value : undefined

/** The stored list as far as it is well formed: at most 40 lines in all, a line without a name or quantity left out. */
export function readStockReturns(value: unknown): StockReturnOrder[] | undefined {
  if (!Array.isArray(value)) return undefined
  let budget = 40
  const orders = value.flatMap(item => {
    if (!item || typeof item !== 'object' || budget <= 0) return []
    const entry = item as Record<string, unknown>
    const orderNumber = text(entry.orderNumber, 80)
    if (!orderNumber || !Array.isArray(entry.lines)) return []
    const lines = entry.lines.flatMap(raw => {
      if (!raw || typeof raw !== 'object' || budget <= 0) return []
      const line = raw as Record<string, unknown>
      const name = text(line.name, 160)
      const quantity = units(line.quantity)
      const returned = units(line.returned)
      if (!name || quantity === undefined || returned === undefined) return []
      budget--
      return [{ quantity, returned, name, modelCode: text(line.modelCode, 60), variant: text(line.variant, 80), barcode: text(line.barcode, 60), note: text(line.note, 80) } satisfies StockReturnLine]
    })
    return lines.length > 0 ? [{ orderNumber, lines }] : []
  })
  return orders.length > 0 ? orders : undefined
}

// What deserves a place in the history, decided once for every producer.
//   Recorded:  failures of real operations, and successes that change something outside the screen
//              (decisions sent to a marketplace, invoices, labels, stock, publishing, destructive cleanups,
//              security changes) so they can be looked up after the toast is gone.
//   Toast only: form validation, local preview/selection/copy feedback, "queued" and progress messages
//              (their outcome is what matters) and routine saves.
const validationOrLocal = /(boş olamaz|en az bir|seçin\b|yazın|doldurun|girin\b|geçersiz veya|önizleme|kopyalandı|seçildi|seçimi|ayarları hesabınıza kaydedildi|eşleştirmesi kaydedildi|değer güncellendi|değer kaldırıldı)/u
const progressOnly = /(kuyruğa alındı|kuyruğa alınıyor|kuyrukta|eşitleniyor|güncelleniyor|yükleniyor|işleniyor|hazırlanıyor|sorgulanıyor|sonucu\s+(?:henüz\s+)?(?:bekleniyor|kesinleşmedi)|read-back ile doğrulanacak)/u
const consequential = /(a gönderildi|pazar yerine gönderildi|iade (?:kabul|ret|red)|fatura|etiket|kargo|paket|stok|stoğa|yayın|sonlandırıldı|oturum|temizlik tamamlandı|ürün oluşturuldu|silindi|dış yazma|yazma anahtar|eşitleme(?:si)? tamamlandı|aktarım tamamlandı)/u

export function shouldRecordNotification(message: string, kind: AppNotification['kind']): boolean {
  const text = message.toLocaleLowerCase('tr-TR')
  if (validationOrLocal.test(text)) return false
  if (kind === 'error') return true
  if (progressOnly.test(text)) return false
  return kind === 'success' && consequential.test(text)
}

/**
 * D-8: whether a screen's notice is kept in the history. An explicit choice wins (true for a final result, false for an
 * interim note, which the wording policy then decides). Unset, a finished warning about the work (a skipped card, a
 * partial result, a marketplace's warning) is kept; a persistent one is work in progress, and validation or local
 * feedback stays a toast.
 */
export function noticeRecord(record: boolean | undefined, message: string, kind: AppNotification['kind'], persistent?: boolean): boolean | undefined {
  if (record !== undefined) return record
  return kind === 'warning' && !persistent && !validationOrLocal.test(message.toLocaleLowerCase('tr-TR')) ? true : undefined
}

// Failures caused by a closed external-write switch are fixed on the integration, not on the page that failed.
export function isExternalWriteMessage(message: string): boolean {
  return /(dış yazma|yazma anahtar|yazma kapı|yetenek kanıtı|external_write)/iu.test(message)
}

export function integrationNotificationTarget(connectionId: string | null | undefined, platformName: string): NotificationTarget {
  return connectionId ? { href: notificationLinks.connection(connectionId), label: `${platformName} Entegrasyonuna Git` } : { href: '/integrations', label: 'Entegrasyonlara Git' }
}

// The shell knows the connections it has loaded; a producer that names only a connection gets its store name from it.
type ConnectionIdentity = { platformCode: string; displayName?: string }
let connectionResolver: ((connectionId: string) => ConnectionIdentity | null) | null = null
export function registerNotificationConnectionResolver(resolver: ((connectionId: string) => ConnectionIdentity | null) | null) {
  connectionResolver = resolver
}

// The notification center (shared/notification-center.ts) keeps a server copy of every notification the bell shows for a
// week (İşlem Takibi › Bildirimler). The bell tells it what it saved, read and removed; removing from the bell only
// dismisses it there. The shell registers the sink once; without one (tests, signed out) the bell works alone.
export type NotificationSink = {
  saved: (notification: AppNotification) => void
  read: (ids: string[]) => void
  unread: (ids: string[]) => void
  dismissed: (ids: string[]) => void
}
let notificationSink: NotificationSink | null = null
export function registerNotificationSink(sink: NotificationSink | null) {
  notificationSink = sink
  return () => { if (notificationSink === sink) notificationSink = null }
}
function sinkCall(call: (sink: NotificationSink) => void) {
  // The center is a copy: a failure there never breaks the bell or the operation that raised the notification.
  try { if (notificationSink) call(notificationSink) } catch { /* the bell keeps working on its own */ }
}

/** The code and message of a failed request, for a notification's Kod row. */
export function notificationError(reason: unknown, fallback: string): { message: string; code?: string } {
  if (!(reason instanceof Error)) return { message: fallback }
  const code = (reason as { code?: unknown }).code
  return { message: reason.message || fallback, code: typeof code === 'string' && code ? code : undefined }
}

const titleCaseLowerWords = new Set(['ve', 'veya', 'ile', 'için', 'ya', 'da', 'de'])

/** A short failure sentence ("Bağlantı pasife alınamadı.") as a Title Case title; a long or compound one gives none. */
export function sentenceTitle(sentence: string): string | undefined {
  const clean = sentence.trim().replace(/[.…!]+$/u, '')
  const words = clean.split(/\s+/u).filter(Boolean)
  if (!clean || words.length > 7 || /[:;—,]/u.test(clean)) return undefined
  return words.map((word, index) => index > 0 && titleCaseLowerWords.has(word.toLocaleLowerCase('tr-TR'))
    ? word.toLocaleLowerCase('tr-TR')
    : word.charAt(0).toLocaleUpperCase('tr-TR') + word.slice(1)).join(' ')
}

/**
 * A failed request as a notice: the fallback sentence names the operation ("Bağlantı pasife alınamadı."), so it becomes
 * the title while the server's own message is the body and its code goes to the Ayrıntı rows.
 */
export function failureNotice(reason: unknown, fallback: string) {
  const failure = notificationError(reason, fallback)
  // "Still running" (409 IDEMPOTENCY_IN_PROGRESS) is not a failure: it is told in an information tone.
  if (isStillRunning(reason)) return { kind: 'info' as const, title: stillRunningTitle, message: failure.message, context: { code: failure.code } }
  // Neither is "done, answer not kept": the action finished.
  if (isFinishedEarlier(reason)) return { kind: 'info' as const, title: finishedEarlierTitle, message: failure.message, context: { code: failure.code } }
  return { kind: 'error' as const, title: sentenceTitle(fallback), message: failure.message, context: { code: failure.code } }
}

export function notificationGroupKey(notification: Pick<AppNotification, 'groupKey' | 'kind' | 'title' | 'platformCode' | 'connectionId' | 'message'>) {
  return notification.groupKey ?? [notification.kind, notification.title ?? '', notification.platformCode ?? '', notification.connectionId ?? '', notification.message].join('|')
}

function sameSubject(left: NotificationSubject, right: NotificationSubject) {
  return left.kind === right.kind && (left.id && right.id ? left.id === right.id : left.label === right.label)
}

function subjectsOf(notification: AppNotification): NotificationSubject[] {
  return notification.items ?? (notification.subject ? [notification.subject] : [])
}

function mergeSubjects(newer: NotificationSubject[], older: NotificationSubject[]) {
  const merged = [...newer]
  for (const item of older) if (!merged.some(existing => sameSubject(existing, item))) merged.push(item)
  return merged.slice(0, 50)
}

// The newer notification of a burst takes the older one's place: its text and time, the sum of both counts and every
// record either touched. The id stays the older one's so an open Ayrıntı stays open.
function mergeBurst(newer: AppNotification, older: AppNotification): AppNotification {
  const items = mergeSubjects(subjectsOf(newer), subjectsOf(older))
  return {
    ...newer,
    id: older.id,
    read: newer.read && older.read,
    count: (newer.count ?? 1) + (older.count ?? 1),
    firstAt: older.firstAt ?? older.createdAt,
    items: items.length > 1 ? items : undefined,
    groupMessage: newer.groupMessage ?? older.groupMessage,
    // A burst of results tells every send either told.
    settledJobIds: toldJobIds([...newer.settledJobIds ?? [], ...older.settledJobIds ?? []])
  }
}

function withinBurst(newer: AppNotification, older: AppNotification) {
  const newest = Date.parse(newer.firstAt ?? newer.createdAt)
  const previous = Date.parse(older.createdAt)
  return Number.isFinite(newest) && Number.isFinite(previous) && Math.abs(newest - previous) <= burstWindowMs
}

function collapseBursts(history: AppNotification[]) {
  const collapsed: AppNotification[] = []
  for (const notification of history) {
    const previous = collapsed[collapsed.length - 1]
    if (previous && notificationGroupKey(previous) === notificationGroupKey(notification) && withinBurst(previous, notification)) {
      // History is newest first: the entry already kept is the newer one.
      const merged = mergeBurst(previous, notification)
      collapsed[collapsed.length - 1] = { ...merged, id: previous.id, firstAt: notification.firstAt ?? notification.createdAt }
    } else collapsed.push(notification)
  }
  return collapsed
}

// The server's backup is managed in the Admin Paneli alone. Its notices reach whoever has no open one: with the right to it they lead there
// (it says what is missing); anybody else can only pass them on. A kept notice may still name the page's address before 30 Dec 2026.
const backupNoticeKey = /^(?:attention:)?offsite-backup/u
const backupNoticeAdvice = 'Kurulumun yöneticisine haber verin.'
let installationAdministrator = false
export function setInstallationAdministrator(value: boolean) { installationAdministrator = value }

/** A notice as this person may use it: a backup's leads to its page or, without the Admin Paneli, nowhere; any other as it is. */
export function noticeForPerson<T extends { message: string; href?: string | null; actionLabel?: string | null }>(key: string, notice: T): T {
  if (!backupNoticeKey.test(key)) return notice
  if (installationAdministrator) return { ...notice, href: '/admin/sunucu?bolum=yedek', actionLabel: 'Ayarlara Git' }
  const text = notice.message.trimEnd()
  const told = key.startsWith('offsite-backup:recovered') || text.includes(backupNoticeAdvice)
  return { ...notice, message: told ? notice.message : `${text}${/[.!?…]$/u.test(text) ? '' : '.'} ${backupNoticeAdvice}`, href: undefined, actionLabel: undefined }
}

export function readNotificationHistory(): AppNotification[] {
  try {
    const raw = localStorage.getItem(scopedStorageKey(notificationStorageKey))
    if (!raw) return []
    const parsed = JSON.parse(raw) as unknown
    if (!Array.isArray(parsed)) return []
    // One entry per id: two tabs that merged at the same moment (localStorage is not atomic) may both have written one; the first (newest) is kept.
    const ids = new Set<string>()
    const entries = parsed.flatMap(item => {
      if (!item || typeof item !== 'object') return []
      const value = item as Record<string, unknown>
      if (typeof value.id !== 'string' || typeof value.message !== 'string' || typeof value.createdAt !== 'string'
        || (value.kind !== 'success' && value.kind !== 'error' && value.kind !== 'info' && value.kind !== 'warning')) return []
      if (ids.has(value.id)) return []
      // Notices of the Admin Paneli stood in this bell until 30 Dec 2026; they have a bell of their own (app/AdminNotices.tsx).
      if (value.id.startsWith('platform:')) return []
      ids.add(value.id)
      const title = text(value.title, 80)
      const kind = normalizeNotificationKind(value.message, value.kind as AppNotification['kind'])
      // History saved before the recording policy existed may hold routine messages; drop them on read. A notification
      // a producer recorded on purpose (it carries its own title) stays.
      if (value.recorded !== true && !shouldRecordNotification(title ? `${title}: ${value.message}` : value.message, kind)) return []
      // A destination derived from the message follows the current rules: entries marked as inferred, entries
      // without one, and connection notices saved before they led to Integrations (they linked to Returns).
      const current = inferNotificationTarget(value.message)
      const inferred = typeof value.href !== 'string' || value.targetInferred === true || (current?.href === '/integrations' && /bağlantısında/u.test(value.message.toLocaleLowerCase('tr-TR'))) ? current : null
      const count = typeof value.count === 'number' && Number.isInteger(value.count) && value.count > 1 ? Math.min(value.count, 9999) : undefined
      return [noticeForPerson<AppNotification>(value.id, {
        id: value.id,
        message: value.message,
        kind,
        createdAt: value.createdAt,
        read: value.read === true,
        keptUnread: value.keptUnread === true || typeof value.keptUnread === 'number' ? value.keptUnread : undefined,
        href: inferred ? inferred.href : typeof value.href === 'string' ? value.href : undefined,
        actionLabel: inferred ? inferred.label : typeof value.actionLabel === 'string' ? value.actionLabel : undefined,
        targetInferred: inferred ? true : undefined,
        details: readNotificationDetails(value.details), changes: readChangeTable(value.changes),
        title,
        operation: text(value.operation, 80),
        platformCode: text(value.platformCode, 40),
        connectionId: text(value.connectionId, 80),
        storeName: text(value.storeName, 120),
        subject: readSubject(value.subject),
        code: text(value.code, 120),
        jobId: text(value.jobId, 80),
        settledJobIds: toldJobIds(value.settledJobIds),
        groupKey: text(value.groupKey, 200),
        groupMessage: text(value.groupMessage, 240),
        count,
        firstAt: typeof value.firstAt === 'string' ? value.firstAt : undefined,
        items: readSubjects(value.items),
        recorded: value.recorded === true ? true : undefined,
        actor: text(value.actor, 120),
        source: text(value.source, 80),
        durationMs: typeof value.durationMs === 'number' && value.durationMs >= 0 ? Math.round(value.durationMs) : undefined,
        statusChange: readStatusChange(value.statusChange),
        outcome: readNotificationOutcome(value.outcome),
        stockReturns: readStockReturns(value.stockReturns), report: readToastReport(value.report)
      })]
    })
    return capNotificationHistory(collapseBursts(entries))
  } catch {
    return []
  }
}

function writeHistory(history: AppNotification[]) {
  try {
    localStorage.setItem(scopedStorageKey(notificationStorageKey), JSON.stringify(history))
  } catch {
    // A full or restricted browser store must not break the operation that produced the notification.
    return false
  }
  return true
}

function normalizeInput(input: string | NotificationInput, kind: AppNotification['kind'], target?: NotificationTarget | null, details?: NotificationDetail[]): NotificationInput {
  return typeof input === 'string' ? { message: input, kind, target, details } : { ...input, kind: input.kind ?? kind }
}

/**
 * Adds a notification to the history (or to the burst it repeats). A plain sentence still works; a producer that knows
 * more passes the title, the marketplace and store, the record it is about and the failure's code.
 */
export function appendNotification(input: string | NotificationInput, kind: AppNotification['kind'] = 'info', target?: NotificationTarget | null, details?: NotificationDetail[]) {
  const value = normalizeInput(input, kind, target, details)
  const message = value.message.trim()
  if (!message || value.toastOnly) return null
  const title = value.title?.trim() || undefined
  const normalizedKind = normalizeNotificationKind(`${title ? `${title}: ` : ''}${message}`, value.kind ?? 'info')
  // An explicit kind from a producer that knows the outcome wins over the wording, except an error stays an error.
  const resolvedKind = value.kind === 'error' || (normalizedKind === 'error' && !(value.kind === 'warning' && title)) ? 'error' : title && value.kind ? value.kind : normalizedKind
  if (!value.record && !shouldRecordNotification(title ? `${title}: ${message}` : message, resolvedKind)) return null
  const connection = value.connectionId && (!value.storeName || !value.platformCode) ? connectionResolver?.(value.connectionId) ?? null : null
  const subject = value.subject ?? undefined
  const subjectTarget = subject?.href ? { href: subject.href, label: subjectActions[subject.kind] } : null
  const explicitTarget = value.target === undefined ? subjectTarget : value.target
  const destination = explicitTarget === null ? null : explicitTarget ?? inferNotificationTarget(message)
  const now = new Date().toISOString()
  const notification: AppNotification = {
    id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
    message,
    kind: resolvedKind,
    createdAt: now,
    read: false,
    href: destination?.href,
    actionLabel: destination?.label,
    targetInferred: value.target === undefined && !subjectTarget && destination ? true : undefined,
    details: value.details && value.details.length > 0 ? value.details.slice(0, 40) : undefined, changes: readChangeTable(value.changes),
    title,
    operation: value.operation?.trim() || undefined,
    platformCode: value.platformCode?.trim().toUpperCase() || connection?.platformCode || undefined,
    connectionId: value.connectionId ?? undefined,
    storeName: value.storeName?.trim() || connection?.displayName || undefined,
    subject,
    code: value.code?.trim() || undefined,
    jobId: value.jobId ?? undefined,
    settledJobIds: toldJobIds(value.settledJobIds),
    groupKey: value.groupKey,
    groupMessage: value.groupMessage,
    items: value.items && value.items.length > 0 ? value.items.slice(0, 50) : undefined,
    actor: value.actor?.trim() || actorResolver?.() || undefined,
    // A notice the panel raises on its own says so; a user's action says which page it was done on.
    source: value.source?.trim() || (value.groupKey?.startsWith('attention:') ? 'Otomatik' : notificationArea(typeof window === 'undefined' ? null : window.location.pathname) ?? undefined),
    durationMs: value.durationMs,
    statusChange: value.statusChange, report: readToastReport(value.report)
  }
  if (value.record) notification.recorded = true
  const history = readNotificationHistory()
  const latestSame = history.findIndex(existing => notificationGroupKey(existing) === notificationGroupKey(notification) && withinBurst(notification, existing))
  const next = latestSame >= 0
    ? [mergeBurst(notification, history[latestSame]), ...history.filter((_, index) => index !== latestSame)]
    : [notification, ...history]
  writeHistory(capNotificationHistory(next))
  window.dispatchEvent(new CustomEvent(notificationChangeEvent))
  const saved = latestSame >= 0 ? next[0] : notification
  sinkCall(sink => sink.saved(saved))
  return saved
}

// Changes the read state of the entries it picks.
function setRead(picked: (notification: AppNotification) => boolean, read: boolean, local?: boolean) {
  const history = readNotificationHistory()
  const ids = new Set(history.filter(notification => notification.read !== read && picked(notification)).map(notification => notification.id))
  if (ids.size === 0 || !writeHistory(history.map(entry => ids.has(entry.id) ? { ...entry, read, keptUnread: read ? undefined : true } : entry))) return
  window.dispatchEvent(new CustomEvent(notificationChangeEvent))
  if (!local) sinkCall(sink => read ? sink.read([...ids]) : sink.unread([...ids]))
}

/** Marks one bell entry read; local: the center already marked it (only this browser's bell follows). */
export const markNotificationRead = (notificationId: string, options?: { local?: boolean }) => setRead(({ id }) => id === notificationId, true, options?.local)
export const markNotificationsRead = (ids: readonly string[]) => setRead(({ id }) => ids.includes(id), true)
export const markAllNotificationsRead = (options?: { local?: boolean }) => setRead(() => true, true, options?.local)
/** "Okunmadı Yap": here at once, and for this person on the server too, so the next read of the notices does not turn it read. */
export const markNotificationsUnread = (ids: readonly string[]) => setRead(({ id }) => ids.includes(id), false)

/** The server holds the unread marks (the sink's request succeeded). */
export function confirmNotificationsUnread(ids: readonly string[]) {
  const waiting = ({ id, keptUnread }: AppNotification) => keptUnread === true && ids.includes(id)
  const history = readNotificationHistory()
  if (history.some(waiting)) writeHistory(history.map(entry => waiting(entry) ? { ...entry, keptUnread: Date.now() } : entry))
}

// Placed by when it was raised (the history is newest first).
function placedByTime(history: AppNotification[], notification: AppNotification) {
  const created = Date.parse(notification.createdAt)
  const position = history.findIndex(existing => Date.parse(existing.createdAt) < created)
  return position < 0 ? [...history, notification] : [...history.slice(0, position), notification, ...history.slice(position)]
}

export type NotificationRemoval = { count: number; undo: () => void; commit: () => void }
/**
 * Takes entries out of the bell at once, in every tab of this browser. The center hears of it only with commit, so undo has
 * nothing to take back there: it puts the same entries in their places. Whichever is called first counts.
 */
export function removeNotifications(ids: readonly string[]): NotificationRemoval | null {
  const history = readNotificationHistory()
  const removed = history.filter(notification => ids.includes(notification.id))
  if (removed.length === 0 || !writeHistory(history.filter(notification => !removed.includes(notification)))) return null
  window.dispatchEvent(new CustomEvent(notificationChangeEvent))
  let open = true
  const once = (run: () => void) => () => { if (open) { open = false; run() } }
  return {
    count: removed.length,
    commit: once(() => sinkCall(sink => sink.dismissed(removed.map(({ id }) => id)))),
    undo: once(() => {
      const current = readNotificationHistory()
      const back = removed.filter(({ id }) => !current.some(notification => notification.id === id))
      writeHistory(capNotificationHistory(back.reduce(placedByTime, current)))
      window.dispatchEvent(new CustomEvent(notificationChangeEvent))
    })
  }
}

/** Empties the bell. The notification center keeps every entry (dismissed from the bell) until its week is over. */
export function clearNotificationHistory() {
  const cleared = readNotificationHistory().map(notification => notification.id)
  if (cleared.length > 0) sinkCall(sink => sink.dismissed(cleared))
  try {
    localStorage.removeItem(scopedStorageKey(notificationStorageKey))
  } catch {
    return
  }
  window.dispatchEvent(new CustomEvent(notificationChangeEvent))
}

export function subscribeNotificationHistory(listener: () => void) {
  const refresh = () => listener()
  window.addEventListener(notificationChangeEvent, refresh)
  window.addEventListener('storage', refresh)
  return () => {
    window.removeEventListener(notificationChangeEvent, refresh)
    window.removeEventListener('storage', refresh)
  }
}

// Background notices from GET /jobs/attention (AttentionNoticeView): a read failing run after run, product approvals
// whose check ran out of time. One entry per notice key: raised (unread) when a new revision comes, updated in place
// while it lasts, and removed once the server stops listing it (the read succeeded, the card was settled).
export type AttentionNoticeItem = { productId?: string | null; label: string; barcodes: string[] }
export type AttentionNotice = {
  key: string
  revision: string
  code: string
  title: string
  message: string
  connectionId: string
  platformCode: string
  storeName: string
  resourceType?: string | null
  failureCount: number
  lastAttemptAt?: string | null
  sinceAt?: string | null
  lastError?: string | null
  items: AttentionNoticeItem[]
}

const attentionPrefix = 'attention:'
const attentionSeenStorageKey = 'ravencia.attention-notices'

function readAttentionSeen(): Record<string, string> {
  try {
    const parsed = JSON.parse(localStorage.getItem(scopedStorageKey(attentionSeenStorageKey)) ?? '{}') as unknown
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}
    return Object.fromEntries(Object.entries(parsed as Record<string, unknown>).filter((entry): entry is [string, string] => typeof entry[1] === 'string'))
  } catch {
    return {}
  }
}

function writeAttentionSeen(seen: Record<string, string>) {
  try { localStorage.setItem(scopedStorageKey(attentionSeenStorageKey), JSON.stringify(seen)) } catch { /* a full store only means the notice may be raised again */ }
}

function attentionNotification(notice: AttentionNotice, previous?: AppNotification): AppNotification {
  const expired = notice.code === 'PRODUCT_APPROVAL_DEADLINE_EXPIRED'
  // The Google Drive backup copy has stopped (Admin Paneli › Sunucu › Yedek): not a connection's notice.
  const backup = notice.code === 'OFFSITE_BACKUP_FAILING'
  const details: NotificationDetail[] = [
    { label: expired ? 'Süresi Dolan Kontrol' : 'Art Arda Hata', value: String(notice.failureCount), tone: 'error' },
    ...(notice.lastAttemptAt ? [{ label: 'Son Deneme', value: formatDateTime(notice.lastAttemptAt) }] : []),
    ...(!expired && notice.sinceAt ? [{ label: 'Son Başarılı', value: formatDateTime(notice.sinceAt) }] : []),
    ...(!expired && notice.lastError ? [{ label: 'Son Hata', value: notice.lastError }] : [])
  ]
  const items: NotificationSubject[] = notice.items.slice(0, 50).map(item => ({
    kind: 'product',
    id: item.productId ?? undefined,
    label: `${item.label}${item.barcodes.length > 0 ? ` (${item.barcodes.join(', ')})` : ''}`.slice(0, 160),
    href: item.productId ? notificationLinks.product(item.productId) : undefined
  }))
  const target = expired
    ? items.length === 1 && items[0].href ? { href: items[0].href, label: 'Ürüne Git' } : { href: notificationLinks.job('PRODUCT_APPROVAL_DEADLINE_EXPIRED'), label: 'İşlem Takibine Git' }
    : backup ? null : { href: notificationLinks.connection(notice.connectionId, 'akis'), label: 'Entegrasyona Git' }
  return noticeForPerson<AppNotification>(notice.key, {
    // One id per notice and revision: every browser of the tenant names it alike, so the center keeps it once.
    id: previous?.id ?? `attention:${notice.key}:${notice.revision}`.slice(0, 120),
    message: notice.message,
    kind: 'error',
    createdAt: previous?.createdAt ?? new Date().toISOString(),
    read: previous?.read ?? false,
    href: target?.href,
    actionLabel: target?.label,
    details,
    title: notice.title.slice(0, 80),
    operation: expired ? 'Ürün onay kontrolü' : backup ? 'Google Drive Yedeği' : 'Senkronizasyon',
    platformCode: backup ? undefined : notice.platformCode.toUpperCase(),
    connectionId: backup ? undefined : notice.connectionId,
    storeName: backup ? undefined : notice.storeName,
    subject: items.length === 1 ? items[0] : undefined,
    code: notice.code,
    groupKey: `${attentionPrefix}${notice.key}`,
    items: items.length > 1 ? items : undefined,
    recorded: true
  })
}

// What a notice shows: an update that leaves it the same is not written (the history is not rewritten on every poll).
function attentionSignature(notification: AppNotification) {
  return JSON.stringify([notification.title, notification.message, notification.href,
    (notification.details ?? []).map(detail => [detail.label, detail.value]),
    subjectsOf(notification).map(subject => [subject.label, subject.href ?? ''])])
}

// "Yeni Sipariş" (owner, 27 Nov 2026): the server records one shared notification per store for each order read that
// stored new orders (NewOrderNoticePolicy, GET /notifications/new-orders, newest 20 of the week). Each browser pulls them
// into its bell by their server key: added once (also orders that arrived while no tab was open), never twice across
// tabs, devices or reloads, read where the server already has them read, and not raised again once cleared: here (the
// seen list) or in any bell of this person (the server's dismissedAt for this person, B14B-I04: one person's marks never reach a
// colleague's bell; it also holds after a sign-out wiped the seen list, and on a new device). Marking one read goes to the server
// like any bell entry (the sink sends its key), so every device of this person sees it read.
// The same list carries the job alerts (queue phase 1A, JobFailureAlertPolicy, key "job-alert:"): a background job that ended
// dead, went to review or has been blocked for a day, one per store, job type, cause and day. They behave like the order
// notices (added once, read and cleared across devices) but read as errors or warnings and lead to the job.
export type NewOrderNoticeRow = {
  clientKey: string
  severity?: string | null
  title: string
  message: string
  href?: string | null
  actionLabel?: string | null
  platformCode?: string | null
  storeName?: string | null
  payload?: string | null
  createdAt: string
  updatedAt: string
  readAt?: string | null
  dismissedAt?: string | null
}

// "Sipariş İptal Edildi" (CancelledOrderNoticePolicy, key "cancelled-orders:") comes the same way: an order the owner
// already had as work that the marketplace cancelled, whole or in part, read as a warning and leading to the İptal tab.
// "Fatura İletilemedi" and its kin (InvoiceProblemNoticePolicy, key "invoice-problem:") come the same way: an invoice that
// went wrong in the background, read as an error or a warning by its severity, and as a success once the server closed it
// (stored data proved it settled), leading to the invoice list filtered on its order.
export const isServerNoticeKey = (key: string) => serverNoticePrefixes.some(prefix => key.startsWith(prefix))
const severityKind = (severity: string | null | undefined): AppNotification['kind'] => {
  const value = severity?.toUpperCase()
  return value === 'ERROR' ? 'error' : value === 'SUCCESS' ? 'success' : value === 'INFO' ? 'info' : 'warning'
}
const newOrderSeenStorageKey = 'ravencia.new-order-notices'

function readNewOrderSeen(): Record<string, string> {
  try {
    const parsed = JSON.parse(localStorage.getItem(scopedStorageKey(newOrderSeenStorageKey)) ?? '{}') as unknown
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {}
    return Object.fromEntries(Object.entries(parsed as Record<string, unknown>).filter((entry): entry is [string, string] => typeof entry[1] === 'string'))
  } catch {
    return {}
  }
}

function writeNewOrderSeen(seen: Record<string, string>) {
  try { localStorage.setItem(scopedStorageKey(newOrderSeenStorageKey), JSON.stringify(seen)) } catch { /* a full store only means a cleared notice may come back */ }
}

function newOrderCard(payload: string | null | undefined): Record<string, unknown> {
  if (!payload) return {}
  try {
    const value = JSON.parse(payload) as unknown
    return value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : {}
  } catch {
    return {}
  }
}

// No answer to a poll sent before the server took the unread mark comes later than this (api/client.ts: a read gives up after 90 s).
const lateAnswerMs = 90_000

/**
 * Read on the server (another device) is read here; a notice that grew since this browser read it is new again. One marked unread
 * here stays unread while an answer may still carry the old mark: until the server took the unread mark, and a little after.
 */
function serverRead(row: NewOrderNoticeRow, previous?: AppNotification): Pick<AppNotification, 'read' | 'keptUnread'> {
  const kept = previous?.keptUnread
  if (row.readAt && kept && (kept === true || Date.now() - kept < lateAnswerMs)) return { read: false, keptUnread: kept }
  return { read: row.readAt ? true : previous ? previous.read && previous.message === row.message : false, keptUnread: row.readAt ? undefined : kept }
}

function newOrderNotification(row: NewOrderNoticeRow, previous?: AppNotification): AppNotification {
  const card = newOrderCard(row.payload)
  const alert = row.clientKey.startsWith(jobAlertPrefix)
  const cancelled = row.clientKey.startsWith(cancelledOrderNoticePrefix)
  if (row.clientKey.startsWith(catchUpNoticePrefix)) return catchUpNotification(row, card, previous)
  const invoice = row.clientKey.startsWith(invoiceProblemPrefix)
  const quarantined = row.clientKey.startsWith(orderQuarantinePrefix)
  const fallbackHref = alert ? '/jobs' : invoice ? '/invoices?tab=REVIEW' : quarantined ? '/orders/unreadable' : cancelled ? '/orders?status=CANCELLED' : '/orders?status=NEW'
  const href = typeof row.href === 'string' && row.href.startsWith('/') && !row.href.startsWith('//') ? row.href.slice(0, 300) : fallbackHref
  return {
    id: row.clientKey.slice(0, 120),
    message: row.message,
    // A cancellation reads as a warning (its own tone and edge), never as a "Yeni Sipariş" notice.
    kind: cancelled ? 'warning' : row.clientKey.startsWith(newOrderNoticePrefix) ? 'info' : severityKind(row.severity),
    createdAt: row.createdAt,
    ...serverRead(row, previous),
    href,
    actionLabel: text(row.actionLabel, 80) ?? (alert ? 'İşe Git' : invoice ? 'Faturaya Git' : quarantined ? 'Okunamayan Siparişler' : cancelled ? 'İptallere Git' : 'Siparişlere Git'),
    title: text(row.title, 80) ?? (alert ? 'Arka Plan İşi Durdu' : invoice ? 'Fatura Sorunu' : quarantined ? 'Sipariş İçeri Alınamadı' : cancelled ? 'Sipariş İptal Edildi' : 'Yeni Sipariş'),
    operation: alert ? text(card.operation, 80) ?? 'İşlem Takibi' : invoice ? text(card.operation, 80) ?? 'Fatura takibi' : text(card.operation, 80) ?? 'Sipariş okuma',
    code: alert || invoice || quarantined ? text(card.code, 80) : undefined,
    platformCode: text(row.platformCode, 40)?.toUpperCase(),
    connectionId: text(card.connectionId, 80),
    storeName: text(row.storeName, 120),
    subject: readSubject(card.subject),
    items: readSubjects(card.items), details: readNotificationDetails(card.details),
    groupKey: row.clientKey.slice(0, 200),
    recorded: true,
    source: 'Otomatik',
    outcome: cancelled ? readNotificationOutcome(card.outcome) : undefined,
    stockReturns: cancelled ? readStockReturns(card.stockReturns) : undefined
  }
}

// The catch-up note after a passive connection was made active again: a warning when a period could not be read or write
// jobs were stopped meanwhile (it then leads to İşlem Takibi filtered to them), otherwise information leading to the
// connection.
function catchUpNotification(row: NewOrderNoticeRow, card: Record<string, unknown>, previous?: AppNotification): AppNotification {
  const href = typeof row.href === 'string' && row.href.startsWith('/') && !row.href.startsWith('//') ? row.href.slice(0, 300) : '/integrations'
  return {
    id: row.clientKey.slice(0, 120),
    message: row.message,
    kind: row.severity?.toUpperCase() === 'WARNING' ? 'warning' : 'info',
    createdAt: row.createdAt,
    ...serverRead(row, previous),
    href,
    actionLabel: text(row.actionLabel, 80) ?? 'Entegrasyona Git',
    title: text(row.title, 80) ?? 'Pasif Dönem Okuması Tamamlandı',
    operation: 'Bağlantı',
    platformCode: text(row.platformCode, 40)?.toUpperCase(),
    connectionId: text(card.connectionId, 80),
    storeName: text(row.storeName, 120),
    groupKey: row.clientKey.slice(0, 200),
    recorded: true,
    source: 'Otomatik'
  }
}

const newOrderSignature = (notification: AppNotification) => JSON.stringify([notification.kind, notification.message, notification.href, notification.read, notification.storeName, subjectsOf(notification).map(subject => subject.label)])

/** Brings the server's new-order notifications into the history; returns whether the history changed. */
export function syncNewOrderNotices(rows: NewOrderNoticeRow[]) {
  const history = readNotificationHistory()
  const seen = readNewOrderSeen()
  const nextSeen: Record<string, string> = {}
  let next = history
  let changed = false
  const listed = rows.filter(row => typeof row.clientKey === 'string' && isServerNoticeKey(row.clientKey) && typeof row.message === 'string' && typeof row.createdAt === 'string')
    .sort((left, right) => Date.parse(left.createdAt) - Date.parse(right.createdAt))
  // A marketplace that refuses the whole server is told in the Admin Paneli's bell: a row of it from before goes once the server lists it here no more.
  const kept = history.filter(({ id }) => !(id.startsWith('job-alert:platform-block:') && id.endsWith(':all')) || listed.some(row => row.clientKey === id))
  if (kept.length < history.length) { next = kept; changed = true }
  for (const row of listed) {
    nextSeen[row.clientKey] = row.updatedAt
    // A row raised again after this browser saw it (ServerNotices.Renew gives it a new time) is a new one, also where it was cleared.
    const raisedAgain = row.clientKey in seen && Date.parse(row.createdAt) > Date.parse(seen[row.clientKey])
    const index = raisedAgain ? -1 : next.findIndex(notification => notification.id === row.clientKey)
    if (index >= 0) {
      const updated = newOrderNotification(row, next[index])
      if (newOrderSignature(updated) !== newOrderSignature(next[index])) {
        next = next.map((notification, position) => position === index ? { ...updated, createdAt: notification.createdAt } : notification)
        changed = true
      }
    } else if ((raisedAgain || !(row.clientKey in seen)) && !row.dismissedAt) {
      // New to this browser: placed by when it was raised among the entries (newest first).
      next = placedByTime(next.filter(notification => notification.id !== row.clientKey), newOrderNotification(row))
      changed = true
    }
    // Seen and no longer in the history: the person cleared it; it is not raised again.
  }
  if (JSON.stringify(seen) !== JSON.stringify(nextSeen)) writeNewOrderSeen(nextSeen)
  if (!changed) return false
  if (!writeHistory(capNotificationHistory(next))) return false
  window.dispatchEvent(new CustomEvent(notificationChangeEvent))
  return true
}

/** Brings the history in line with the server's open notices; returns whether the history changed. */
export function syncAttentionNotices(notices: AttentionNotice[]) {
  const history = readNotificationHistory()
  const seen = readAttentionSeen()
  const listed = new Set(notices.map(notice => notice.key))
  let next = history.filter(notification => !notification.groupKey?.startsWith(attentionPrefix) || listed.has(notification.groupKey.slice(attentionPrefix.length)))
  let changed = next.length !== history.length
  const nextSeen: Record<string, string> = {}
  for (const notice of notices) {
    nextSeen[notice.key] = notice.revision
    const groupKey = `${attentionPrefix}${notice.key}`
    const index = next.findIndex(notification => notification.groupKey === groupKey)
    if (seen[notice.key] !== notice.revision) {
      // A new notice, or a new revision of one (a new failure streak, another expired card): raised again, unread.
      const notification = attentionNotification(notice)
      next = [notification, ...next.filter((_, position) => position !== index)]
      changed = true
    } else if (index >= 0) {
      const updated = attentionNotification(notice, next[index])
      if (attentionSignature(updated) !== attentionSignature(next[index])) {
        next = next.map((notification, position) => position === index ? updated : notification)
        changed = true
      }
    }
    // Seen and no longer in the history: the person cleared it; it is not raised again until its revision changes.
  }
  if (JSON.stringify(seen) !== JSON.stringify(nextSeen)) writeAttentionSeen(nextSeen)
  if (!changed) return false
  if (!writeHistory(capNotificationHistory(next))) return false
  window.dispatchEvent(new CustomEvent(notificationChangeEvent))
  // A notice for the whole tenant: the server records it in the center (one shared row per notice and revision, GET
  // /jobs/attention); a browser may not write attention keys.
  return true
}
