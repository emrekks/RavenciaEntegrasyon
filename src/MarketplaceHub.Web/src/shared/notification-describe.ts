import { notificationPlatformName, notificationSubjectLabels, type AppNotification, type NotificationOutcome, type NotificationSubject, type StockReturnLine, type StockReturnOrder } from './notifications'
import { formatDateTime } from './format-date'
import { notificationArea } from './notifications'
import { composeNotice, defaultNoticeTitles } from './notice-copy'

// stockReturns: the row is drawn as a list (NotificationStockReturns); value is the same as plain text.
export type NotificationFact = { label: string; value: string; tone?: 'success' | 'error'; href?: string; stockReturns?: StockReturnOrder[] }

// Titles of notifications whose producer did not name one (and of every notification saved before titles existed):
// the operation and its outcome, read from the sentence. The first match wins, so the specific ones come first.
const titleRules: Array<[RegExp, string, string, string]> = [
  // pattern, title on success, title on failure, title otherwise
  [/yayın uyarısı/u, 'Yayın Uyarısı', 'Yayın Uyarısı', 'Yayın Uyarısı'],
  [/yayın durum/u, 'Yayın Durumu Güncellendi', 'Yayın Durumu Sorgulanamadı', 'Yayın Durumu Sorgulanıyor'],
  [/bağlantı testi/u, 'Bağlantı Testi Başarılı', 'Bağlantı Testi Başarısız', 'Bağlantı Testi'],
  [/iade kabul/u, 'İade Kabul Kararı İletildi', 'İade Kabul Kararı İletilemedi', 'İade Kabul Kararı'],
  [/iade (?:ret\b|reddi|reddedil)/u, 'İade Ret Kararı İletildi', 'İade Ret Kararı İletilemedi', 'İade Ret Kararı'],
  [/iade.*(?:eşitle|senkron)|(?:eşitle|senkron).*iade/u, 'İadeler Eşitlendi', 'İadeler Eşitlenemedi', 'İade Eşitlemesi'],
  [/dış yazma|yazma anahtar|yazma grubu/u, 'Pazaryerine Yazma Ayarı Değişti', 'Pazaryerine Yazma Kapalı', 'Pazaryerine Yazma Ayarı'],
  [/sıfırlandı/u, 'Bağlantı Verileri Sıfırlandı', 'Bağlantı Verileri Sıfırlanamadı', 'Bağlantı Verileri'],
  [/etiket/u, 'Kargo Etiketi Hazır', 'Kargo Etiketi Alınamadı', 'Kargo Etiketi'],
  [/e-?arşiv|e-?fatura|fatura/u, 'Fatura İşlemi Tamamlandı', 'Fatura İşlemi Başarısız', 'Fatura İşlemi'],
  [/paket|kargo/u, 'Paket Güncellendi', 'Paket İşlemi Başarısız', 'Paket İşlemi'],
  [/fiyat.*stok|stok.*fiyat/u, 'Fiyat ve Stok Güncellendi', 'Fiyat ve Stok Güncellenemedi', 'Fiyat ve Stok'],
  [/stok|stoğa/u, 'Stok Güncellendi', 'Stok Güncellenemedi', 'Stok Güncelleme'],
  [/fiyat/u, 'Fiyat Güncellendi', 'Fiyat Güncellenemedi', 'Fiyat Güncelleme'],
  [/yayın|yayına/u, 'Ürün Yayına Gönderildi', 'Ürün Yayınlanamadı', 'Ürün Yayını'],
  [/ürün oluşturuldu/u, 'Ürün Oluşturuldu', 'Ürün Oluşturulamadı', 'Ürün Oluşturma'],
  [/oturum|parola|doğrulama kodu/u, 'Hesap Güvenliği Güncellendi', 'Hesap Güvenliği İşlemi Başarısız', 'Hesap Güvenliği'],
  [/silindi|temizlik/u, 'Kayıtlar Silindi', 'Kayıtlar Silinemedi', 'Kayıt Silme'],
  [/görsel/u, 'Görseller Güncellendi', 'Görsel İşlemi Başarısız', 'Görsel İşlemi'],
  [/sipariş/u, 'Sipariş Güncellendi', 'Sipariş İşlemi Başarısız', 'Sipariş İşlemi'],
  [/eşleş|kategori|marka|özellik/u, 'Eşleştirme Güncellendi', 'Eşleştirme Başarısız', 'Eşleştirme'],
  [/yüklenemedi/u, 'Veriler Yüklenemedi', 'Veriler Yüklenemedi', 'Veriler Yüklenemedi'],
  [/eşitle|senkron/u, 'Eşitleme Tamamlandı', 'Eşitleme Başarısız', 'Eşitleme']
]

const operationRules: Array<[RegExp, string]> = [
  [/yayın durum/u, 'Yayın durumu sorgulama'],
  [/bağlantı testi/u, 'Bağlantı testi'],
  [/iade kabul/u, 'İade kabul kararı'],
  [/iade (?:ret\b|reddi|reddedil)/u, 'İade ret kararı'],
  [/iade.*(?:eşitle|senkron)|(?:eşitle|senkron).*iade/u, 'İade senkronizasyonu'],
  [/(?:kategori|marka|özellik|değer|renk).*(?:eşitle|senkron)/u, 'Referans verisi eşitleme'],
  [/dış yazma|yazma anahtar|yazma grubu/u, 'Pazaryerine yazma ayarı'],
  [/etiket/u, 'Kargo etiketi'],
  [/fatura/u, 'Fatura işlemi'],
  [/paket|kargo/u, 'Paket işlemi'],
  [/stok|stoğa/u, 'Stok güncelleme'],
  [/yayın/u, 'Ürün yayını'],
  [/oturum|parola|doğrulama kodu/u, 'Hesap güvenliği'],
  [/ürün|katalog|varyant/u, 'Katalog işlemi'],
  [/sipariş/u, 'Sipariş işlemi'],
  [/eşleş|kategori|marka/u, 'Eşleştirme işlemi']
]

const platformPatterns: Array<[RegExp, string]> = [[/trendyol/u, 'TRENDYOL'], [/hepsiburada/u, 'HEPSIBURADA'], [/shopify/u, 'SHOPIFY'], [/\bn11\b/u, 'N11'], [/pazarama/u, 'PAZARAMA'], [/ptt ?avm/u, 'PTTAVM']]

// The marketplace a sentence names, when it names exactly one ("Pazarama: …"); a list of several names none.
export function platformNamedIn(message: string): string | null {
  const text = message.toLocaleLowerCase('tr-TR')
  const named = platformPatterns.filter(([pattern]) => pattern.test(text)).map(([, code]) => code)
  return named.length === 1 ? named[0] : null
}

// Notifications saved by the old toast bridge start with the toast title ("Durum Sorgulanamadı: …"): a few Title Case words.
function splitLegacyTitle(message: string): { title: string; rest: string } | null {
  const match = /^([^:·]{3,48}):\s+(.+)$/su.exec(message)
  if (!match) return null
  const words = match[1].trim().split(/\s+/u)
  if (words.length > 5 || !words.every(word => /^[A-ZÇĞİÖŞÜ0-9]/u.test(word))) return null
  if (platformNamedIn(match[1]) && words.length === 1) return null
  return { title: match[1].trim(), rest: match[2].trim() }
}

export function deriveNotificationTitle(message: string, kind: AppNotification['kind']) {
  const text = message.toLocaleLowerCase('tr-TR')
  const rule = titleRules.find(([pattern]) => pattern.test(text))
  if (rule) return kind === 'success' ? rule[1] : kind === 'error' ? rule[2] : rule[3]
  return defaultNoticeTitles[kind]
}

export function formatDuration(ms: number) {
  if (ms < 1000) return `${ms} ms`
  const seconds = Math.round(ms / 100) / 10
  if (seconds < 60) return `${seconds.toLocaleString('tr-TR')} sn`
  const minutes = Math.floor(seconds / 60)
  return `${minutes} dk ${Math.round(seconds - minutes * 60)} sn`
}

const resultWords = { success: 'Başarılı', skipped: 'Atlandı', error: 'Hata' } as const
export const NOTIFICATION_ITEMS_SHOWN = 10

/** The records a notification touched: the first ten with their result ("Başarılı", "Atlandı", "Hata: reason") and the rest as a count. */
export function notificationItemList(notification: AppNotification) {
  const items = notification.items ?? []
  return {
    total: items.length,
    shown: items.slice(0, NOTIFICATION_ITEMS_SHOWN).map(item => ({
      ...item,
      note: item.result ? `${resultWords[item.result]}${item.reason ? `: ${item.reason.replace(/[.\s]+$/u, '')}` : ''}` : null
    })),
    more: Math.max(0, items.length - NOTIFICATION_ITEMS_SHOWN)
  }
}

export type NotificationItemEntry = NotificationSubject & { note: string | null }
/** One row of "Etkilenen Kayıtlar": records that share a label (a model's colour cards) as one row. */
export type NotificationItemGroup = { key: string; name: string; code: string | null; entries: NotificationItemEntry[]; colours: string[] | null }

/** "Kadın Bluz (SLR007VCD)" as its name and model code; a label without a trailing (code) is all name. */
function splitItemLabel(label: string) {
  const match = /^(.*\S)\s+\(([^()]+)\)$/u.exec(label)
  return match ? { name: match[1], code: match[2] } : { name: label, code: null }
}

/**
 * The records a notification touched, one row per label: the colour cards of one model share their label, so seven colours
 * are one row. `colours` lists them when every entry of a multi-entry row has one; a notification saved before colours
 * were kept has none, and its row says only how many records it is ("7 kayıt"). A row with a record that failed comes first.
 */
export function notificationItemGroups(notification: AppNotification, limit = NOTIFICATION_ITEMS_SHOWN) {
  const items = notification.items ?? []
  const groups = new Map<string, NotificationItemGroup>()
  for (const item of items) {
    const key = `${item.kind}:${item.label}`
    const entry: NotificationItemEntry = { ...item, note: item.result ? `${resultWords[item.result]}${item.reason ? `: ${item.reason.replace(/[.\s]+$/u, '')}` : ''}` : null }
    const group = groups.get(key)
    if (group) group.entries.push(entry)
    else groups.set(key, { key, ...splitItemLabel(item.label), entries: [entry], colours: null })
  }
  const all = Array.from(groups.values()).map(group => ({ ...group, colours: group.entries.length > 1 && group.entries.every(entry => entry.colour) ? group.entries.map(entry => entry.colour!) : null }))
  const failed = (group: NotificationItemGroup) => group.entries.some(entry => entry.result === 'error')
  all.sort((left, right) => Number(failed(right)) - Number(failed(left)))
  return { total: items.length, groups: all.slice(0, limit), more: Math.max(0, all.length - limit) }
}

export type NotificationPresentation = {
  title: string
  summary: string
  platformCode: string | null
  platformName: string | null
  storeName: string | null
  area: string | null
  subject: NotificationSubject | null
  count: number
  items: NotificationSubject[]
}

export function presentNotification(notification: AppNotification): NotificationPresentation {
  const legacy = notification.title ? null : splitLegacyTitle(notification.message)
  const sentence = legacy?.rest ?? notification.message
  const summaryText = sentence.split(' · ').map(part => part.trim()).filter(Boolean)[0] ?? sentence
  const count = notification.count ?? 1
  const title = notification.title ?? legacy?.title ?? deriveNotificationTitle(sentence, notification.kind)
  const platformCode = notification.platformCode ?? platformNamedIn(`${legacy?.title ?? ''} ${sentence}`)
  const platformName = notificationPlatformName(platformCode)
  const storeName = notification.storeName && notification.storeName.toLocaleLowerCase('tr-TR') !== platformName?.toLocaleLowerCase('tr-TR') ? notification.storeName : null
  const path = notification.href?.split('?')[0] ?? ''
  const area = notificationArea(path)
  const items = notification.items ?? []
  // "{count} ürün için …" counts the records a burst touched; repeats of one record keep the sentence and the count badge.
  // The summary is the part of the sentence the title does not already say (notice-copy.ts).
  const body = composeNotice(notification.kind, title, summaryText).body
  const summary = items.length > 1 && notification.groupMessage ? notification.groupMessage.replaceAll('{count}', String(items.length)) : body
  return { title, summary, platformCode, platformName, storeName, area, subject: notification.subject ?? null, count, items }
}

const cancelledOrderNoticePrefix = 'cancelled-orders:'

// A "Sipariş İptal Edildi" notice saved before it carried its own outcome: its warning tone is the bell's attention colour,
// not a partly done job (the read that stored the cancellation succeeded), so the "Sonuç" says the cancellation was taken
// in, and that an invoice waits for the owner when the sentence says so.
function cancellationOutcome(notification: AppNotification): NotificationOutcome | null {
  if (!notification.id.startsWith(cancelledOrderNoticePrefix) && !notification.groupKey?.startsWith(cancelledOrderNoticePrefix)) return null
  return { value: /fatura/u.test(notification.message.toLocaleLowerCase('tr-TR')) ? 'İptal işlendi; fatura için işlem gerekiyor' : 'İptal işlendi' }
}

/** A cancelled line as the panel names a variant: model code, colour/size, then the name (cut with an ellipsis on screen). */
export function stockReturnLabel(line: StockReturnLine) {
  return [line.modelCode, line.variant, line.name].filter(Boolean).join(', ')
}

const units = (value: number) => value.toLocaleString('tr-TR', { maximumFractionDigits: 2 })

/** Under a line that gave back fewer units than were cancelled: what was not added and, when known, why. */
export function stockReturnNote(line: StockReturnLine) {
  if (line.returned >= line.quantity) return null
  const head = line.returned > 0 ? `${units(line.quantity - line.returned)} adet stoğa eklenmedi` : 'Stoğa eklenmedi'
  return line.note ? `${head}: ${line.note}` : head
}

/** One line per cancelled variant ("1 × MZ030 · Hardal / XL · Bluz"), led by its order number when the notice has several. */
export function stockReturnLines(orders: StockReturnOrder[]) {
  const grouped = orders.length > 1
  return orders.flatMap(order => [
    ...(grouped ? [{ kind: 'order' as const, key: `o:${order.orderNumber}`, text: order.orderNumber }] : []),
    ...order.lines.map((line, index) => ({
      kind: 'line' as const,
      key: `l:${order.orderNumber}:${index}`,
      quantity: `${units(line.returned > 0 ? line.returned : line.quantity)} ×`,
      text: stockReturnLabel(line),
      title: [stockReturnLabel(line), line.barcode].filter(Boolean).join(', '),
      note: stockReturnNote(line)
    }))
  ])
}

function stockReturnsFact(orders: StockReturnOrder[]): NotificationFact {
  const lines = orders.flatMap(order => order.lines)
  // "Stoğa Dönen" when every listed unit came back; otherwise the row lists what was cancelled and says per line what did not.
  const label = lines.every(line => line.returned >= line.quantity) ? 'Stoğa Dönen' : 'İptal Edilen'
  return { label, value: lines.map(line => `${units(line.returned > 0 ? line.returned : line.quantity)} × ${stockReturnLabel(line)}`).join('; '), stockReturns: orders }
}

// The structured Ayrıntı rows: where, what, which record, the outcome, the code and when. The sentence itself is
// already shown above them, so only the text after its first part is repeated here.
export function describeNotification(notification: AppNotification): NotificationFact[] {
  const presentation = presentNotification(notification)
  const text = notification.message.toLocaleLowerCase('tr-TR')
  const facts: NotificationFact[] = []
  if (presentation.platformName) facts.push({ label: 'Platform', value: presentation.platformName })
  if (presentation.storeName) facts.push({ label: 'Mağaza', value: presentation.storeName })
  else if (!presentation.platformName && presentation.area) facts.push({ label: 'Bölüm', value: presentation.area })
  const operation = notification.operation ?? operationRules.find(([pattern]) => pattern.test(text))?.[1]
  if (operation) facts.push({ label: 'İşlem', value: operation })
  // Who did it and from where: the user and the page, or "Otomatik" for the panel's own work.
  if (notification.source === 'Otomatik') facts.push({ label: 'Başlatan', value: 'Otomatik (panelin kendi işi)' })
  else {
    if (notification.actor) facts.push({ label: 'Kullanıcı', value: notification.actor })
    if (notification.source) facts.push({ label: 'Kaynak', value: `${notification.source} Sayfası` })
  }
  const records = notification.items?.length ?? 0
  if (records > 1) {
    const words = { success: 'başarılı', skipped: 'atlandı', error: 'hatalı' } as const
    const counts = (['success', 'skipped', 'error'] as const).map(result => [result, notification.items!.filter(item => item.result === result).length] as const).filter(([, count]) => count > 0)
    const kindLabel = notificationSubjectLabels[notification.items![0].kind].toLocaleLowerCase('tr-TR')
    facts.push({ label: 'Etkilenen Kayıt', value: `${records} ${kindLabel}${counts.length ? ` (${counts.map(([result, count]) => `${count} ${words[result]}`).join(', ')})` : ''}` })
  }
  if (notification.statusChange) facts.push({ label: 'Durum', value: notification.statusChange.from ? `${notification.statusChange.from} → ${notification.statusChange.to}` : notification.statusChange.to })
  // The subject (a product, an order…) is the card's own row with the page's button under it: Ayrıntı does not repeat it.
  if (notification.stockReturns?.length) facts.push(stockReturnsFact(notification.stockReturns))
  const queued = /kuyruğa alındı|sıraya alındı|kuyrukta|aktarım (?:başladı|sürüyor|sırada)|gönderiliyor/u.test(text)
  const outcome = notification.outcome ?? cancellationOutcome(notification)
  facts.push(outcome ? { label: 'Sonuç', value: outcome.value, tone: outcome.tone } : {
    label: 'Sonuç',
    value: notification.kind === 'error'
      ? 'Başarısız, inceleme gerekiyor'
      : notification.kind === 'warning'
      ? 'Kısmen tamamlandı, dikkat gerekiyor'
      : queued
      ? 'Kuyruğa alındı, İşlem Takibi’nden izlenebilir'
      : notification.kind === 'success'
      ? 'Tamamlandı'
      : 'Bilgi',
    tone: notification.kind === 'error' ? 'error' : notification.kind === 'success' ? 'success' : undefined
  })
  if (notification.code) facts.push({ label: 'Kod', value: notification.code })
  const sentence = splitLegacyTitle(notification.message)?.rest ?? notification.message
  const extra = sentence.split(' · ').map(part => part.trim()).filter(Boolean).slice(1).join(', ')
  if (extra) facts.push({ label: 'Açıklama', value: extra })
  if (presentation.count > 1) {
    facts.push({ label: 'Tekrar', value: `${presentation.count} kez tekrarlandı` })
    // The full sentence of the latest one, when the summary shows the collapsed count instead.
    if (notification.groupMessage && presentation.items.length > 1) facts.push({ label: 'Son Bildirim', value: sentence })
  }
  if (notification.jobId) facts.push({ label: 'İlgili İş', value: 'İşlem Takibi’nde Aç', href: `/jobs?ara=${encodeURIComponent(notification.jobId)}` })
  if (notification.durationMs !== undefined) facts.push({ label: 'Süre', value: formatDuration(notification.durationMs) })
  facts.push({
    label: 'Zaman',
    value: presentation.count > 1 && notification.firstAt && notification.firstAt !== notification.createdAt
      ? `${formatDateTime(notification.firstAt)} – ${formatDateTime(notification.createdAt)}`
      : formatDateTime(notification.createdAt)
  })
  return facts
}
