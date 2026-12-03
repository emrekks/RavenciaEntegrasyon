import { noticeSentences } from '../../../shared/notice-copy'
import { queryKeys } from '../../../shared/api/query-keys'
import type { ApiAnswer } from '../../../shared/api/api-answer'
// Small pure pieces of the integrations pages, kept here so they can be tested on their own.

/** Owner decision B: what switching the automatic writes (or the master switch) on means for the changes made while off. */
export const automaticWritesBaselineWarning = 'Açıldığı anda hiçbir şey gönderilmez. Kapalıyken değişen fiyatlar kendiliğinden gönderilmez; bir bedenin geçerli fiyatı, açıldıktan sonraki ilk stok hareketinde stokla birlikte gider.'

export function automaticWritesBaselineMessage(externalWriteTo: string) {
  return `${automaticWritesBaselineWarning} Bundan sonraki stok ve fiyat değişiklikleri ${externalWriteTo} otomatik gönderilir.`
}

/** The query of GET /price-stock-monitor (API Sağlık); a change to the master switch or a write flow reads it again. */
export const priceStockMonitorQueryKey = queryKeys.priceStockMonitor()

/** One connection of GET /price-stock-monitor (PriceStockConnectionMonitorView). */
export type PriceStockConnectionMonitor = {
  connectionId: string
  platformCode: string
  displayName: string
  status: string
  masterSwitchOn: boolean
  priceWriteEnabled: boolean
  stockWriteEnabled: boolean
  automaticWritesOpen: boolean
  lastSuccessfulPushAt: string | null
  queuedJobs: number
  waitingForOrderRead: number
  failedPushes7d: number
  manualReviewPushes: number
  invalidOffers: number
  notFoundLinks: number
  rejectedLinks: number
  latestFailure: { jobId: string; errorCode: string | null; errorSummary: string | null; status: string; at: string | null } | null
  invalidOfferSamples: Array<{ code: string; summary: string; lastSeenAt: string }>
  /** The panel products behind notFoundLinks / rejectedLinks, most broken variants first (absent from an older API). */
  lostListings?: PriceStockLostListing[]
  /** Where new orders come from: WEBHOOK (notifications), WEBHOOK_FALLBACK (notifications unhealthy, read on the short cadence) or POLLING. */
  orderSource?: 'WEBHOOK' | 'WEBHOOK_FALLBACK' | 'POLLING' | string
  lastNotificationAt?: string | null
  /** The cadence the scheduled order read actually runs at; null when the order read is off. */
  orderReadIntervalSeconds?: number | null
  /** Open problems the owner marked "Görüldü": in none of the counts above; the Sorun cell shows them calmly (absent from an older API). */
  seenFailedPushes?: number
  seenManualReviewPushes?: number
  seenLinks?: number
  /** Links the owner removed ("Eşleştirmeyi Kaldır"): never a problem; listed for "Eşleştirmeyi Geri Al". */
  unlinkedLinks?: number
}

/** The open problems of a connection marked "Görüldü" (never counted, never coloured). */
export const priceStockSeenProblems = (row: Pick<PriceStockConnectionMonitor, 'seenFailedPushes' | 'seenManualReviewPushes' | 'seenLinks'>) =>
  (row.seenFailedPushes ?? 0) + (row.seenManualReviewPushes ?? 0) + (row.seenLinks ?? 0)

/** One panel product whose linked codes the marketplace no longer holds (NOT_FOUND) or refused (REJECTED). */
export type PriceStockLostListing = { productId: string; title: string; healthStatus: 'NOT_FOUND' | 'REJECTED' | string; variants: number; skus: string[]; since: string | null }

function cadenceText(seconds: number | null | undefined) {
  if (seconds == null) return null
  return seconds % 60 === 0 ? `${seconds / 60} dk` : `${seconds} sn`
}

/** How the connection's new orders reach the panel, in words, with a warning tone while notifications are unhealthy. */
export function orderSourceState(row: Pick<PriceStockConnectionMonitor, 'orderSource' | 'orderReadIntervalSeconds'>): { label: string; detail: string | null; tone: 'on' | 'partial' | 'off' } {
  const cadence = cadenceText(row.orderReadIntervalSeconds)
  if (row.orderSource === 'WEBHOOK') return { label: 'Webhook', detail: cadence ? `Yedek okuma ${cadence}` : null, tone: 'on' }
  if (row.orderSource === 'WEBHOOK_FALLBACK') return { label: 'Webhook Sorunlu', detail: cadence ? `Sık okuma ${cadence}` : 'Sipariş okuması kapalı', tone: 'partial' }
  if (row.orderSource === 'POLLING') return { label: 'Düzenli Okuma', detail: cadence ? `Her ${cadence}` : 'Sipariş okuması kapalı', tone: 'off' }
  // A source the API did not report stays unknown; it is not taken for polling.
  return { label: 'Bilinmiyor', detail: null, tone: 'off' }
}

function cadenceLong(seconds: number | null | undefined) {
  if (seconds == null) return null
  return seconds % 60 === 0 ? `${seconds / 60} dakikada bir` : `${seconds} saniyede bir`
}

/** The details the order-source cell keeps out of sight: where orders come from, the read cadence, the last notification. */
export function orderSourceHint(row: Pick<PriceStockConnectionMonitor, 'orderSource' | 'orderReadIntervalSeconds' | 'lastNotificationAt'>, now = Date.now()): string {
  const cadence = cadenceLong(row.orderReadIntervalSeconds)
  const age = relativeAgeText(row.lastNotificationAt, now)?.replace(/ dk önce$/, ' dakika önce').replace(/ sa önce$/, ' saat önce').toLocaleLowerCase('tr-TR')
  const parts: string[] = []
  if (row.orderSource === 'WEBHOOK') parts.push('Yeni siparişler bildirimle gelir', cadence ? `yedek okuma ${cadence}` : '')
  else if (row.orderSource === 'WEBHOOK_FALLBACK') parts.push('Pazaryeri bildirimleri sağlıklı görünmüyor', cadence ? `siparişler ${cadence} okunuyor` : 'sipariş okuması kapalı')
  else if (row.orderSource === 'POLLING') parts.push('Bu bağlantıda bildirim yok', cadence ? `siparişler ${cadence} okunuyor` : 'sipariş okuması kapalı')
  else return 'Sipariş kaynağı bildirilmedi.'
  if (age) parts.push(`son bildirim ${age}`)
  return parts.filter(Boolean).join(' · ')
}

export type PriceStockMonitor = { generatedAt: string; connections: PriceStockConnectionMonitor[] }

/** How a count of the monitor reads: zero is muted, a failure is bad, anything else waiting or held back is a warning. */
export type PriceStockMetricTone = 'muted' | 'warn' | 'bad'
export function priceStockMetricTone(value: number, kind: 'queue' | 'failed' | 'invalid' | 'lost'): PriceStockMetricTone {
  if (!(value > 0)) return 'muted'
  return kind === 'failed' ? 'bad' : 'warn'
}

/** A connection needs a look when a push failed or waits for review, an offer is held back, a listing is lost, or the
 *  webhook is unhealthy. A queue alone is ordinary work in progress. */
export function priceStockNeedsAttention(row: Pick<PriceStockConnectionMonitor, 'failedPushes7d' | 'manualReviewPushes' | 'invalidOffers' | 'notFoundLinks' | 'rejectedLinks' | 'orderSource'>) {
  return row.failedPushes7d + row.manualReviewPushes + row.invalidOffers + row.notFoundLinks + row.rejectedLinks > 0 || row.orderSource === 'WEBHOOK_FALLBACK'
}

/** The strip above the connections: how many there are, writes open/held/off, where orders come from, how many need a look. */
export function priceStockMonitorSummary(rows: PriceStockConnectionMonitor[]) {
  const summary = { connections: rows.length, writesOpen: 0, writesHeld: 0, writesOff: 0, webhook: 0, webhookTrouble: 0, polling: 0, unknownSource: 0, needsAttention: 0 }
  for (const row of rows) {
    const write = priceStockWriteState(row).tone
    if (write === 'on') summary.writesOpen++
    else if (write === 'partial') summary.writesHeld++
    else summary.writesOff++
    if (row.orderSource === 'WEBHOOK') summary.webhook++
    else if (row.orderSource === 'WEBHOOK_FALLBACK') summary.webhookTrouble++
    else if (row.orderSource === 'POLLING') summary.polling++
    else summary.unknownSource++
    if (priceStockNeedsAttention(row)) summary.needsAttention++
  }
  return summary
}

/** "Az önce", "12 dk önce", "5 sa önce", "3 gün önce"; null when the time is unknown or unreadable. */
export function relativeAgeText(value: string | null | undefined, now = Date.now()) {
  if (!value) return null
  const at = new Date(value).getTime()
  if (Number.isNaN(at)) return null
  const minutes = Math.max(0, Math.floor((now - at) / 60_000))
  if (minutes < 1) return 'Az önce'
  if (minutes < 60) return `${minutes} dk önce`
  const hours = Math.floor(minutes / 60)
  return hours < 48 ? `${hours} sa önce` : `${Math.floor(hours / 24)} gün önce`
}

/** The automatic write state of a connection in words: open, held (one policy on) or off, and why. */
export function priceStockWriteState(row: Pick<PriceStockConnectionMonitor, 'masterSwitchOn' | 'priceWriteEnabled' | 'stockWriteEnabled' | 'automaticWritesOpen'>): { label: string; tone: 'on' | 'partial' | 'off' } {
  if (row.automaticWritesOpen) return { label: 'Açık', tone: 'on' }
  if (!row.masterSwitchOn) return { label: 'Kapalı · Ana Anahtar', tone: 'off' }
  if (row.priceWriteEnabled !== row.stockWriteEnabled) return { label: row.stockWriteEnabled ? 'Bekletiliyor · Fiyat Kapalı' : 'Bekletiliyor · Stok Kapalı', tone: 'partial' }
  return { label: 'Kapalı', tone: 'off' }
}

const notifiedShape = 'v2:'

/**
 * Whether the browser's "Fiyat-Stok Gönderiminde Sorun" notice is raised for a connection, and what is remembered after it.
 * Counts are not part of it (owner, 2 Dec 2026): a count going down (a failure seen, recovered or a week old) or up
 * within the same failure raises nothing. It is raised when problems appear after none, and when a failure newer than
 * the last one notified comes (the server's latestFailure already leaves out seen and recovered jobs, so an older failure
 * becoming the latest again raises nothing). A value remembered in the earlier shape counts as already notified.
 */
export function priceStockNotifyStep(previous: string | null | undefined, row: Pick<PriceStockConnectionMonitor, 'failedPushes7d' | 'manualReviewPushes' | 'invalidOffers' | 'latestFailure'>): { notify: boolean; next: string | null } {
  if (row.failedPushes7d + row.manualReviewPushes + row.invalidOffers === 0) return { notify: false, next: null }
  const failure = row.latestFailure ? `${row.latestFailure.at ?? ''}|${row.latestFailure.jobId}` : ''
  const current = `${notifiedShape}${failure}`
  if (!previous) return { notify: true, next: current }
  if (!previous.startsWith(notifiedShape)) return { notify: false, next: current }
  const known = previous.slice(notifiedShape.length)
  if (!failure || failure === known) return { notify: false, next: previous }
  const [knownAt, knownJob] = known.split('|')
  const at = row.latestFailure?.at ? Date.parse(row.latestFailure.at) : NaN
  const before = knownAt ? Date.parse(knownAt) : NaN
  const newer = !known || (Number.isFinite(at) && Number.isFinite(before) ? at > before : row.latestFailure?.jobId !== knownJob)
  return newer ? { notify: true, next: current } : { notify: false, next: previous }
}

/** The body of PUT /connections/{id}/credential for the platform's credential form. */
export function credentialRequestBody(platformCode: string, data: FormData) {
  if (platformCode === 'TRENDYOL_EFATURAM') return { email: data.get('email') || null, password: data.get('password') || null }
  if (platformCode === 'SHOPIFY') return { shopifyAccessToken: data.get('shopifyAccessToken') }
  if (platformCode === 'HEPSIBURADA') return { hepsiburadaIntegratorUsername: data.get('hepsiburadaIntegratorUsername'), hepsiburadaServiceKey: data.get('hepsiburadaServiceKey') }
  // PttAVM: the API user name and password of the seller panel’s Entegrasyon Bilgileri screen (the Mağaza ID is the store field).
  if (platformCode === 'PTTAVM') return { pttAvmUsername: data.get('apiKey'), pttAvmPassword: data.get('apiSecret') }
  return { apiKey: data.get('apiKey'), apiSecret: data.get('apiSecret') }
}

/** The environment in Turkish; Shopify, N11, Pazarama and PttAVM connect only to the live store. */
export function connectionEnvironmentLabel(platformCode: string, environment: string | null | undefined) {
  if (platformCode === 'SHOPIFY' || platformCode === 'N11' || platformCode === 'PAZARAMA' || platformCode === 'PTTAVM') return 'Canlı'
  return environment === 'PRODUCTION' ? 'Canlı' : 'Test Ortamı'
}

/**
 * Whether the connection offers a test-environment order. Only test (STAGE) connections of Trendyol and Hepsiburada
 * do; which Trendyol test store may really create one is the server's rule (it refuses any other), so the page no
 * longer carries a store number of its own.
 */
export function stageTestOrderAvailable(item: { platformCode: string; environment: string | null | undefined }) {
  return (item.platformCode === 'TRENDYOL' || item.platformCode === 'HEPSIBURADA') && item.environment === 'STAGE'
}

// The integrations list's filters live in the address (W16):
//   ?gorunum=bagli&durum=dikkat&platform=hepsiburada
export type IntegrationView = 'ALL' | 'ACTIVE'
export type IntegrationStatusFilter = 'ALL' | 'ACTIVE' | 'ATTENTION'
export type IntegrationPlatformFilter = 'ALL' | 'TRENDYOL' | 'TRENDYOL_EFATURAM' | 'SHOPIFY' | 'HEPSIBURADA' | 'N11' | 'PAZARAMA' | 'PTTAVM'
export type IntegrationListState = { view: IntegrationView; filter: IntegrationStatusFilter; platform: IntegrationPlatformFilter }

export const integrationPlatformFilters: readonly IntegrationPlatformFilter[] = ['ALL', 'TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY', 'TRENDYOL_EFATURAM']
const statusSlugs: Record<IntegrationStatusFilter, string> = { ALL: '', ACTIVE: 'aktif', ATTENTION: 'dikkat' }

export function readIntegrationListState(params: URLSearchParams): IntegrationListState {
  const platform = (params.get('platform') ?? '').toUpperCase()
  const filter = (Object.keys(statusSlugs) as IntegrationStatusFilter[]).find(key => statusSlugs[key] && statusSlugs[key] === params.get('durum')) ?? 'ALL'
  return {
    view: params.get('gorunum') === 'bagli' ? 'ACTIVE' : 'ALL',
    filter,
    platform: (integrationPlatformFilters as readonly string[]).includes(platform) ? platform as IntegrationPlatformFilter : 'ALL'
  }
}

export function writeIntegrationListState(current: URLSearchParams, patch: Partial<IntegrationListState>) {
  const next = { ...readIntegrationListState(current), ...patch }
  const params = new URLSearchParams(current)
  const set = (name: string, value: string) => { if (value) params.set(name, value); else params.delete(name) }
  set('gorunum', next.view === 'ACTIVE' ? 'bagli' : '')
  set('durum', statusSlugs[next.filter])
  set('platform', next.platform === 'ALL' ? '' : next.platform.toLowerCase())
  return params
}

// Trendyol asks for "User-Agent: {sellerId} - {IntegratorName}" (name: up to 30 ASCII letters or digits). The
// worker only logs a warning for another format, so this is advice; a non-ASCII identity cannot be sent at all, so
// that 'error' blocks the new-connection form (the server refuses it on save as well).
export function trendyolUserAgentNotice(identity: string, sellerId: string): { kind: 'warning' | 'error', message: string } | null {
  const value = identity.trim()
  if (!value) return null
  if (![...value].every(character => character >= ' ' && character <= '~')) return { kind: 'error', message: 'Türkçe karakter ve özel işaret kullanılamaz; bu kimlikle Trendyol’a istek gönderilemez.' }
  const seller = sellerId.trim()
  const match = /^([0-9]+) - [A-Za-z0-9]{1,30}$/.exec(value)
  if (match && (!seller || match[1] === seller)) return null
  return { kind: 'warning', message: `Trendyol “${seller || 'SatıcıID'} - FirmaAdı” biçimini istiyor (firma adı en çok 30 harf/rakam, boşluksuz). Bağlantı yine kaydedilir.` }
}

/**
 * The notice of a connection test in the seller's words: which store was reached and that nothing was changed there (a
 * test only reads). A failure keeps the marketplace's own reason in the sentence and its code for the Ayrıntı rows.
 */
export function connectionTestFeedback(platformName: string, result: { succeeded?: boolean; errorCode?: string | null; errorSummary?: string | null }) {
  const context = { operation: 'Bağlantı testi', record: true, code: result.errorCode || undefined }
  if (result.succeeded === true) {
    return { kind: 'success' as const, title: 'Bağlantı Testi Başarılı', message: `${platformName} mağazasına erişim doğrulandı. Mağazada hiçbir ürün, stok, fiyat veya sipariş değiştirilmedi.`, details: [{ label: 'Kontrol', value: 'Bağlantının yapabildiği işlemler yeniden doğrulandı' }], context }
  }
  const reason = result.errorSummary?.trim()
  return { kind: 'error' as const, title: 'Bağlantı Testi Başarısız', message: reason ? `${platformName} mağazasına erişilemedi: ${reason}` : `${platformName} mağazasına erişilemedi. Kimlik bilgilerini ve mağaza kimliğini kontrol edin.`, context }
}

/** The cadence the scheduler keeps for a sync flow (SyncCadenceView): this pass's interval, the bounds and the idle rule. */
// CONTRACT: the API declares idleKind as a string; SynchronizationPolicies writes IdleWebhook, IdleQuiet or IdleReturns.
export type SyncCadence = Omit<NonNullable<ApiAnswer<'getConnectionsByIdSyncPolicies'>[number]['cadence']>, 'idleKind'> & { idleKind: 'WEBHOOK' | 'QUIET' | 'RETURNS' | null }

/** A short interval for the flow table: "2 dk", "1 sa", "1 gün". */
export function cadenceShortText(seconds: number) {
  if (seconds >= 86400 && seconds % 86400 === 0) return `${seconds / 86400} gün`
  if (seconds >= 3600 && seconds % 3600 === 0) return `${seconds / 3600} sa`
  if (seconds >= 60 && seconds % 60 === 0) return `${seconds / 60} dk`
  return `${seconds} sn`
}

/** The choices of a cadence select within the flow's bounds; the current value stays listed even when outside them. */
export function cadenceChoices(intervals: Array<[number, string]>, minimum: number, maximum: number, current: number) {
  const choices = intervals.filter(([seconds]) => seconds >= minimum && seconds <= maximum)
  return choices.some(([seconds]) => seconds === current) ? choices : [...choices, [current, `${cadenceShortText(current)} (sınır dışı)`] as [number, string]].sort((a, b) => a[0] - b[0])
}

/** Why the flow runs at a different interval than its own this pass, or null. */
export function cadenceNote(cadence: SyncCadence) {
  if (cadence.idleActive) return cadence.idleKind === 'WEBHOOK' ? 'Bildirimler sağlıklı; seyrek okunuyor' : cadence.idleKind === 'RETURNS' ? 'İadeler sakin; seyrek okunuyor' : 'Yeni soru yok; seyrek okunuyor'
  if (cadence.stageFloor) return 'Test ortamı en çok 10 dakikada bir okunur'
  return null
}

/** What the idle rule of a flow does, for the editor. */
export function idleRuleText(kind: SyncCadence['idleKind'], platformCode?: string) {
  if (kind === 'RETURNS') return platformCode === 'HEPSIBURADA'
    ? 'Bildirimler sağlıklıyken açık iade varsa en çok 30 dakikada, yoksa seyrek okunur. Bildirimler aksarsa açık iade yokken bir gün sonra 20, bir hafta sonra 30 dakikaya uzar; açık iade varken kendi sıklığında okunur.'
    : 'Açık iade varken kendi sıklığında okunur. Açık iade yokken bir gün yeni iade gelmezse 20 dakikaya, bir hafta gelmezse seyrek sıklığa uzar; yeni iade gelince eski sıklığa döner.'
  return kind === 'WEBHOOK'
    ? 'Bildirimler sağlıklı geldikçe bu okuma yalnız yedektir ve seyrek çalışır; bildirim aksarsa hemen kendi sıklığına döner.'
    : 'Yeni soru gelmedikçe aralık her yarım saatte ikiye katlanır, seyrek sıklıkta durur; yeni soru gelince kendi sıklığına döner.'
}

/**
 * The toast after the Faturalama switch is saved. It follows what the server stored; when that is not what was asked
 * for it says so instead of a "kapatıldı" success (N11 used to accept "on" and keep "off").
 */
export function invoiceCreationFeedback(requested: boolean, saved: boolean) {
  if (requested !== saved)
    return { kind: 'error' as const, message: requested ? 'Fatura oluşturma açılamadı: ayar sunucuda kapalı kaldı. Sayfayı yenileyip tekrar deneyin; sorun sürerse destek ekibine bildirin.' : 'Fatura oluşturma kapatılamadı: ayar sunucuda açık kaldı. Sayfayı yenileyip tekrar deneyin.' }
  return { kind: 'success' as const, message: saved ? 'Bu bağlantı için fatura oluşturma açıldı.' : 'Bu bağlantı için fatura oluşturma kapatıldı; mevcut belgeler ve fatura kayıtları korunuyor.' }
}

// One name per connection state on every screen (the card and the settings window): a connection turned off is
// "Pasif", as Bağlantıyı Pasife Al says, and one not tested since it was made or its keys changed (DRAFT) is
// "Test Edilmedi". Null leaves the other states to the shared status labels.
export function connectionStatusLabel(status: string | null | undefined): string | null {
  const normalized = status?.trim().toUpperCase()
  return normalized === 'DRAFT' ? 'Test Edilmedi' : normalized === 'DISABLED' ? 'Pasif' : null
}

// Bağlantıyı Pasife Al sets the order webhook passive at Trendyol (the same registration opens again on activation) and
// removes Shopify's subscriptions (Shopify has no passive state; activation makes them again); Hepsiburada's webhook is
// set up by hand at Hepsiburada and stays as it is.
export function disconnectDialogDescription(platformCode: string): string {
  const platform = platformCode.trim().toUpperCase()
  if (platform === 'TRENDYOL')
    return 'Bağlantı pasife alınır ve veri akışı durur. Açık webhook Trendyol’da da pasife alınır; bağlantı yeniden aktifleşince panel aynı webhook’u kendiliğinden açar ve aradaki siparişleri okur.'
  if (platform === 'SHOPIFY')
    return 'Bağlantı pasife alınır ve veri akışı durur. Shopify’da pasif durum olmadığı için açık webhook abonelikleri silinir; bağlantı yeniden aktifleşince panel webhook’u kendiliğinden açar ve aradaki siparişleri okur.'
  if (platform === 'HEPSIBURADA')
    return 'Bağlantı pasife alınır ve veri akışı durur. Hepsiburada webhook’u elle tanımlandığı için kapatılmaz; gelen bildirimler bağlantı yeniden aktifleşene dek işlenmez.'
  return 'Bağlantı pasife alınır ve veri akışı durur.'
}

// The message after Pasife Al or activation: a webhook that could not follow (or Hepsiburada's note) is shown with it.
// A webhook that could not follow is a warning: the connection itself did change, so the title says both.
export function connectionActiveFeedback(active: boolean, webhookNotice: string | null | undefined, platformName?: string | null) {
  const platform = platformName?.trim() || 'Bağlantı'
  const note = webhookNotice?.trim()
  if (!note) {
    return active
      ? { kind: 'success' as const, title: `${platform} Etkinleştirildi`, message: 'Bağlantı yeniden kullanıma açıldı; veri çekimi düzenli kontrolle devam eder.' }
      : { kind: 'success' as const, title: `${platform} Pasife Alındı`, message: 'Pasifken bu bağlantıdan bildirim işlenmez; dilediğiniz zaman yeniden etkinleştirebilirsiniz.' }
  }
  const failed = /(açılamadı|kapatılamadı|pasife alınamadı)/u.test(note)
  if (!failed) return { kind: 'info' as const, title: `${platform} Pasife Alındı`, message: note }
  // The first sentence only repeats what the title says ("Trendyol webhook'u yeniden açılamadı."); the rest is why and what to do.
  const [first, ...rest] = noticeSentences(note)
  const reason = rest.length && /(açılamadı|kapatılamadı|pasife alınamadı)/u.test(first) ? rest.join(' ') : note
  return active
    ? { kind: 'warning' as const, title: `${platform} Etkin, Webhook Açılamadı`, message: reason }
    : { kind: 'warning' as const, title: `${platform} Pasif, Webhook Kapatılamadı`, message: reason }
}
