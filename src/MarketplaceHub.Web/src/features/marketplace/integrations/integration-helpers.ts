import { noticeSentences, titleFromSentence } from '../../../shared/notice-copy'
import { queryKeys } from '../../../shared/api/query-keys'
import { withContact } from '../../../shared/platform-contact'
import type { ApiAnswer } from '../../../shared/api/api-answer'
// Small pure pieces of the integrations pages, kept here so they can be tested on their own.

/** What switching the automatic writes (or the master switch) on sends: nothing at that moment; the next scheduled check sends what differs, without asking. */
export const automaticWritesBaselineWarning = 'Açıldığı anda hiçbir şey gönderilmez. İlk zamanlanmış Stok ve Fiyat Kontrolü, pazaryerinde farklı olan stok ve fiyatı onay beklemeden paneldekine çevirir.'

// The master switch leaves Otomatik Dış Yazmalar closed when they are closed: nothing goes out by itself then.
export function automaticWritesBaselineMessage(externalWriteTo: string, automaticClosed = false) {
  if (automaticClosed) return `Açıldığı anda hiçbir şey gönderilmez. Otomatik Dış Yazmalar kapalı kalır; siz onu açana kadar fiyat ve stok değişiklikleri ${externalWriteTo} kendiliğinden gönderilmez.`
  return `${automaticWritesBaselineWarning} Bundan sonraki stok ve fiyat değişiklikleri ${externalWriteTo} otomatik gönderilir.`
}

export type ClosedPriceStockFlow = 'Fiyat' | 'Stok' | 'Fiyat ve stok'

/** The price/stock flows switched off on the connection, or null. A flow without a row counts as on, as on the server. */
export function closedPriceStockFlow(policies: ReadonlyArray<{ resourceType: string; enabled: boolean }> | undefined): ClosedPriceStockFlow | null {
  const closed = (resourceType: string) => policies?.some(policy => policy.resourceType === resourceType && !policy.enabled) === true
  const price = closed('PRICE_WRITE')
  const stock = closed('STOCK_WRITE')
  return price && stock ? 'Fiyat ve stok' : price ? 'Fiyat' : stock ? 'Stok' : null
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
  /** The automatic writes of a new store wait for its first read (absent from an older API). */
  firstSendWaits?: boolean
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
  return parts.filter(Boolean).join(', ')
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
export function priceStockWriteState(row: Pick<PriceStockConnectionMonitor, 'masterSwitchOn' | 'priceWriteEnabled' | 'stockWriteEnabled' | 'automaticWritesOpen' | 'firstSendWaits'>): { label: string; tone: 'on' | 'partial' | 'off' } {
  if (row.automaticWritesOpen) return { label: 'Açık', tone: 'on' }
  if (!row.masterSwitchOn) return { label: 'Kapalı (Ana Anahtar)', tone: 'off' }
  if (row.firstSendWaits) return { label: 'Bekletiliyor (İlk Gönderim)', tone: 'partial' }
  if (row.priceWriteEnabled !== row.stockWriteEnabled) return { label: row.stockWriteEnabled ? 'Bekletiliyor (Fiyat Kapalı)' : 'Bekletiliyor (Stok Kapalı)', tone: 'partial' }
  return { label: 'Kapalı', tone: 'off' }
}

/** The body of PUT /connections/{id}/credential for the platform's credential form. */
export function credentialRequestBody(platformCode: string, data: FormData) {
  if (platformCode === 'TRENDYOL_EFATURAM') return { email: data.get('email') || null, password: data.get('password') || null }
  if (platformCode === 'SHOPIFY') return { shopifyAccessToken: data.get('shopifyAccessToken'), shopifyClientId: data.get('shopifyClientId'), shopifyClientSecret: data.get('shopifyClientSecret') }
  if (platformCode === 'HEPSIBURADA') return { hepsiburadaServiceKey: data.get('hepsiburadaServiceKey') }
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

/**
 * The notice of a connection test in the seller's words: which store was reached and that nothing was changed there (a
 * test only reads). A failure keeps the marketplace's own reason in the sentence and its code for the Ayrıntı rows.
 */
export function connectionTestFeedback(platformName: string, result: { succeeded?: boolean; errorCode?: string | null; errorSummary?: string | null }, opensItself = false) {
  const context = { operation: 'Bağlantı testi', record: true, code: result.errorCode || undefined }
  if (result.succeeded === true) {
    return {
      kind: 'success' as const,
      title: 'Bağlantı Testi Başarılı',
      message: opensItself ? `${platformName} mağazasına erişim doğrulandı; bağlantı kendiliğinden açılıyor.` : `${platformName} mağazasına erişim doğrulandı. Mağazada hiçbir ürün, stok, fiyat veya sipariş değiştirilmedi.`,
      details: [{ label: 'Kontrol', value: 'Bağlantının yapabildiği işlemler yeniden doğrulandı' }],
      context
    }
  }
  const reason = result.errorSummary?.trim()
  // The store was not asked: another job holds the connection and this test was cancelled, so nothing is known about its access.
  if (result.errorCode === 'CONNECTION_OPERATION_BUSY') {
    return { kind: 'warning' as const, title: 'Bağlantı Testi Yapılmadı', message: reason || 'Bu bağlantıda başka bir işlem sürüyor. Süren işlem bitince yeniden deneyin.', context }
  }
  return { kind: 'error' as const, title: 'Bağlantı Testi Başarısız', message: reason ? `${platformName} mağazasına erişilemedi: ${reason}` : `${platformName} mağazasına erişilemedi. Kimlik bilgilerini ve mağaza kimliğini kontrol edin.`, context }
}

/**
 * Kaydet in Mağaza ve Kimlik is one step (owner, 5 Dec 2026): the server checks the new keys with the connection test
 * and keeps the connection's state, so the notice follows the state it returns. An active store says it is active; no
 * "Aktifleştir" step is left on that path; a new store opens with it.
 */
export function credentialSaveFeedback(platformName: string, status: string | null | undefined, opensItself = false) {
  const state = status?.trim().toUpperCase()
  const message = state === 'ACTIVE'
    ? `${platformName} yeni kimlik bilgilerini doğruladı; bilgiler şifreli kaydedildi ve bağlantı aktif.`
    : state === 'DISABLED'
      ? `${platformName} yeni kimlik bilgilerini doğruladı; bilgiler şifreli kaydedildi. Bağlantı siz açana kadar pasif kalır.`
      : state === 'HIDDEN'
        ? `${platformName} yeni kimlik bilgilerini doğruladı; bilgiler şifreli kaydedildi. Bağlantının verileri gizli kalır.`
        : `${platformName} yeni kimlik bilgilerini doğruladı; bilgiler şifreli kaydedildi. ${opensItself ? 'Mağaza birazdan kendiliğinden açılır.' : 'Veri çekimini başlatmak için Bağlantıyı Aktifleştir’e basın.'}`
  return { kind: 'success' as const, title: state === 'ACTIVE' ? 'Kaydedildi, Bağlantı Aktif' : 'Kimlik Bilgisi Kaydedildi', message: `${message} Değerler tekrar gösterilmez.` }
}

/** The codes the credential save answers with when the check did not pass; the message carries the marketplace's reason. */
export const credentialSavedUnverifiedCode = 'CREDENTIAL_SAVED_UNVERIFIED'
const credentialCheckTitles: Record<string, string> = {
  CREDENTIAL_CHECK_REFUSED: 'Kimlik Bilgisi Kabul Edilmedi',
  CREDENTIAL_CHECK_UNKNOWN: 'Kimlik Bilgisi Doğrulanamadı',
  [credentialSavedUnverifiedCode]: 'Kaydedildi, Bağlantı Aktif Değil'
}
export function credentialSaveFailureTitle(code: string | undefined) {
  return code ? credentialCheckTitles[code] : undefined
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
export function invoiceCreationFeedback(requested: boolean, saved: boolean, contact: string | null = null) {
  if (requested !== saved)
    return {
      kind: 'error' as const,
      message: requested
        ? withContact('Fatura oluşturma açılamadı: ayar sunucuda kapalı kaldı. Sayfayı yenileyip tekrar deneyin; sorun sürerse destek ekibine bildirin.', contact)
        : 'Fatura oluşturma kapatılamadı: ayar sunucuda açık kaldı. Sayfayı yenileyip tekrar deneyin.'
    }
  return { kind: 'success' as const, message: saved ? 'Bu bağlantı için fatura oluşturma açıldı.' : 'Bu bağlantı için fatura oluşturma kapatıldı; mevcut belgeler ve fatura kayıtları korunuyor.' }
}

/** The toast after the Fatura Takibi switch is saved, by what the server stored (as invoiceCreationFeedback). */
export function invoiceTrackingFeedback(requested: boolean, saved: boolean) {
  if (requested !== saved)
    return { kind: 'error' as const, message: `Fatura takibi ${requested ? 'açılamadı' : 'kapatılamadı'}: ayar sunucuda ${saved ? 'açık' : 'kapalı'} kaldı. Sayfayı yenileyip tekrar deneyin.` }
  return { kind: 'success' as const, message: saved
    ? 'Fatura takibi açıldı; bu mağazanın faturasız siparişleri yeniden fatura bekleyen sayılır.'
    : 'Fatura takibi kapatıldı; bu mağazanın faturasız siparişleri artık fatura bekleyen sayılmaz.' }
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
  const stops = 'Bağlantı pasife alınır ve veri akışı durur.'
  const catchesUp = 'Bağlantı aktifleşince panel aradaki siparişleri okur.'
  if (platform === 'TRENDYOL')
    return `${stops} Dış yazma açıksa açık webhook Trendyol’da da pasife alınır ve bağlantı yeniden aktifleşince kendiliğinden açılır; `
      + `kapalıysa Trendyol’da açık kalır, gelen bildirimler işlenmez. ${catchesUp}`
  if (platform === 'SHOPIFY')
    return `${stops} Dış yazma açıksa webhook abonelikleri Shopify’dan silinir (Shopify’da pasif durum yok) ve bağlantı yeniden aktifleşince `
      + `kendiliğinden kurulur; kapalıysa Shopify’da kalır, gelen bildirimler işlenmez. ${catchesUp}`
  if (platform === 'HEPSIBURADA')
    return `${stops} Hepsiburada webhook’u elle tanımlandığı için kapatılmaz; gelen bildirimler bağlantı yeniden aktifleşene dek işlenmez.`
  return stops
}

// The message after Pasife Al or activation. The title follows what the server answers: the connection's own state, and in
// webhookNoticeCode whether its webhook followed (a warning when it did not); the note itself is only shown, never read.
export function connectionActiveFeedback(connection: { status: string; webhookNotice?: string | null; webhookNoticeCode?: string | null }, platformName?: string | null) {
  const platform = platformName?.trim() || 'Bağlantı'
  const active = connection.status !== 'DISABLED'
  const message = connection.webhookNotice?.trim()
  if (!message) {
    return active
      ? { kind: 'success' as const, title: `${platform} Etkinleştirildi`, message: 'Bağlantı yeniden kullanıma açıldı; veri çekimi düzenli kontrolle devam eder.' }
      : { kind: 'success' as const, title: `${platform} Pasife Alındı`, message: 'Pasifken bu bağlantıdan bildirim işlenmez; dilediğiniz zaman yeniden etkinleştirebilirsiniz.' }
  }
  if (connection.webhookNoticeCode === 'WEBHOOK_NOT_OPENED' || connection.webhookNoticeCode === 'WEBHOOK_NOT_CLOSED') {
    // A first sentence that is only an outcome ("Shopify webhook'u yeniden açılamadı.") says the title again.
    const [first, ...rest] = noticeSentences(message)
    const body = rest.length && titleFromSentence(first) ? rest.join(' ') : message
    return { kind: 'warning' as const, title: active ? `${platform} Etkin, Webhook Açılmadı` : `${platform} Pasif, Webhook Kapatılmadı`, message: body }
  }
  return { kind: 'info' as const, title: active ? `${platform} Etkinleştirildi` : `${platform} Pasife Alındı`, message }
}
