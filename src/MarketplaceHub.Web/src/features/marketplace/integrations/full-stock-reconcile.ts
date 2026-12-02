// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Tam Stok ve Fiyat Uzlaştırma" (owner, 2 Dec 2026: "Stok fiyat bir
// olsun"): the words and numbers the panel shows for a run, its schedule, its flow row on Veri Eşitleme and the confirmation
// (FullStockReconcileService on the server computes them). Text only.
import type { ApiAnswer } from '../../../shared/api/api-answer'

export type FullStockOverview = ApiAnswer<'getConnectionsFullStockReconcile'>[number]
export type FullStockRun = NonNullable<FullStockOverview['run']>
export type FullStockPreview = ApiAnswer<'postConnectionsFullStockReconcilePreview'>
export type FullStockSummary = FullStockPreview['connections'][number]

export const fullStockTitle = 'Tam Stok ve Fiyat Uzlaştırma'

/** The window's info hint (the hint beside its title). */
export const fullStockHint = (platformCode: string) => `Paneldeki stoğu ve geçerli fiyatı, kaldığı yere bakmadan bu mağazadaki bütün bağlı tekliflere yeniden yazar; her satır otomatik gönderimin oluşturduğu satırın aynısıdır. Önce stoğu 0 olanlar gider.${platformCode === 'PTTAVM' ? ' PttAVM’ye fiyat stokla birlikte, ürün düzeyinde ve varyant farklarıyla yazılır.' : ''} Partiler normal gönderimle aynı yoldan gider; sonraki parti öncekinin sonucu kaydedilince, sipariş okuması ve kota beklenerek başlar.`
export const fullStockStartLabel = 'Tam Stok ve Fiyat Uzlaştırmayı Başlat'

const count = (value: number) => value.toLocaleString('tr-TR')

export const frequencyOptions: Array<{ value: string; label: string }> = [
  { value: 'OFF', label: 'Kapalı' },
  { value: 'DAILY', label: 'Günde Bir' },
  { value: 'WEEKLY', label: 'Haftada Bir' }
]

export const weekdayOptions: Array<{ value: number; label: string }> = [
  { value: 1, label: 'Pazartesi' }, { value: 2, label: 'Salı' }, { value: 3, label: 'Çarşamba' }, { value: 4, label: 'Perşembe' },
  { value: 5, label: 'Cuma' }, { value: 6, label: 'Cumartesi' }, { value: 0, label: 'Pazar' }
]

/** "1 saat 45 dakika", "15 dakika", "—". */
export function durationText(minutes: number): string {
  if (minutes <= 0) return '—'
  const hours = Math.floor(minutes / 60)
  const rest = minutes % 60
  return [hours ? `${hours} saat` : '', rest ? `${rest} dakika` : ''].filter(Boolean).join(' ')
}

/** "01:10". */
export function clockText(hour: number, minute = 0): string {
  return `${String(hour).padStart(2, '0')}:${String(minute).padStart(2, '0')}`
}

/** The schedule as it really stands: its time, or why it does not run by itself. */
export function scheduleText(schedule: FullStockOverview['schedule'], automaticWritesOpen = true): string {
  const time = clockText(schedule.hour, schedule.minute ?? 0)
  if (schedule.frequency === 'OFF') return 'Kapalı: yalnız siz başlatınca çalışır.'
  const when = schedule.frequency === 'WEEKLY' ? `Her ${weekdayOptions.find(day => day.value === schedule.dayOfWeek)?.label ?? ''} ${time}` : `Her gün ${time}`
  return automaticWritesOpen ? when : `${when}; otomatik fiyat-stok yazması açılınca çalışır.`
}

export type FlowGlyph = 'done' | 'partial' | 'none'

export type FullStockFlow = { label: string; detail: string; glyph: FlowGlyph; issue: boolean; waiting: boolean; closed: boolean; enabled: boolean; lastSuccessAt: string | null }

/**
 * The flow row on Veri Eşitleme (owner, 2 Dec 2026): Kapalı, Sürüyor n/N, Duraklatıldı, İptal Edildi, Atlandı, Gecikiyor,
 * İlk Çalışma Bekleniyor or Güncel. A paused or cancelled scheduled run, a skipped slot and a late run need attention.
 */
export function fullStockFlow(item: FullStockOverview, now = Date.now()): FullStockFlow {
  const schedule = item.schedule
  const lastSuccessAt = item.lastCompletedAt ?? null
  const enabled = schedule.frequency !== 'OFF'
  const base = { lastSuccessAt, enabled, issue: false, waiting: false, closed: false, glyph: 'none' as FlowGlyph, detail: '' }
  if (!enabled) return { ...base, label: 'Kapalı', closed: true, detail: 'Zamanlama kapalı; yalnız siz başlatınca çalışır.' }
  if (!item.automaticWritesOpen) return { ...base, label: 'Kapalı', closed: true, detail: 'Otomatik fiyat-stok yazması kapalı; açılınca kendi saatinde çalışır.' }
  const run = item.run
  if (run?.status === 'RUNNING') return { ...base, label: `Sürüyor ${count(run.processed)}/${count(run.planned)}`, glyph: 'done', detail: 'Uzlaştırma sürüyor.' }
  if (run?.status === 'INCOMPLETE' || run?.status === 'COMPLETED' && (run.missing ?? 0) > 0) return { ...base, label: 'Eksik Bitti', glyph: 'partial', issue: true, detail: `${count(run.missing ?? 0)} teklif gönderilemedi; Eksikleri Gönder ile yalnız onlar gönderilir.` }
  if (run?.status === 'PAUSED') return { ...base, label: 'Duraklatıldı', glyph: 'partial', issue: true, detail: run.pauseReason ?? 'Uzlaştırma duraklatıldı.' }
  if (run?.status === 'CANCELLED' && run.trigger === 'SCHEDULED' && (!lastSuccessAt || Date.parse(run.createdAt) > Date.parse(lastSuccessAt)))
    return { ...base, label: 'İptal Edildi', glyph: 'partial', issue: true, detail: run.pauseReason ?? 'Zamanlanmış uzlaştırma iptal edildi.' }
  if (schedule.lastSkipReason && schedule.lastSkippedAt && (!lastSuccessAt || Date.parse(schedule.lastSkippedAt) > Date.parse(lastSuccessAt)))
    return { ...base, label: 'Atlandı', glyph: 'partial', issue: true, detail: schedule.lastSkipReason }
  // A scheduled run holds prices: all of them when the guard tripped (the owner decides), first-ever ones every night until
  // the owner starts a run by hand (no bell; the row says how many wait).
  // PTT AVM takes no stock without its price: there a held product was not sent at all.
  const ptt = item.platformCode === 'PTTAVM'
  const held = run?.trigger === 'SCHEDULED' ? run.priceHeld ?? 0 : 0
  if (held > 0 && run?.priceHeldReason === 'PRICE_GUARD')
    return { ...base, label: 'Fiyatlar Bekletildi', glyph: 'partial', issue: true, lastSuccessAt, detail: ptt ? `Fiyat değişikliği beklenenden fazla, onayınız gerekiyor; ${count(held)} teklif onay bekliyor, bu ürünler gönderilmedi.` : 'Fiyat değişikliği beklenenden fazla, onayınız gerekiyor; stoklar gönderildi, fiyatlar bekletildi.' }
  if (held > 0 && run?.priceHeldReason === 'FIRST_PRICE') return { ...base, label: 'Fiyat Onayı Bekliyor', glyph: 'partial', waiting: true, detail: ptt ? `${count(held)} teklif onay bekliyor; fiyatı ilk kez gideceği için bu ürünler gönderilmedi.` : `${count(held)} teklifin fiyatı ilk gönderim için onayınızı bekliyor; stokları gönderildi.` }
  if (!lastSuccessAt) return { ...base, label: 'İlk Çalışma Bekleniyor', waiting: true, detail: 'İlk çalışma zamanlamadaki saatte.' }
  const period = (schedule.frequency === 'WEEKLY' ? 7 * 24 : 24) * 3_600_000
  if (now - Date.parse(lastSuccessAt) > period + 3 * 3_600_000) return { ...base, label: 'Gecikiyor', glyph: 'partial', issue: true, detail: 'Son başarılı çalışma beklenenden eski.' }
  return { ...base, label: 'Güncel', glyph: 'done', detail: 'Son çalışma tamamlandı.' }
}

export function runStatusText(run: Pick<FullStockRun, 'status' | 'trigger'>): string {
  const how = run.trigger === 'SCHEDULED' ? 'Zamanlanmış' : 'Elle başlatılan'
  switch (run.status) {
    case 'RUNNING': return `${how} uzlaştırma sürüyor`
    case 'PAUSED': return 'Duraklatıldı; Devam Et ile sürer'
    case 'CANCELLED': return 'İptal Edildi'
    case 'COMPLETED': return 'Tamamlandı'
    case 'INCOMPLETE': return 'Eksik Bitti'
    default: return run.status
  }
}

/** Processed share of the run, 0-100. */
export function runPercent(run: Pick<FullStockRun, 'processed' | 'planned'>): number {
  return run.planned <= 0 ? 0 : Math.min(100, Math.round((run.processed / run.planned) * 100))
}

export function runFigures(run: FullStockRun): Array<{ label: string; value: string }> {
  return [
    { label: 'Gönderilen', value: `${count(run.sent)} / ${count(run.planned)}` },
    { label: 'Uygulanan', value: count(run.applied) },
    { label: 'Reddedilen', value: count(run.rejected) },
    { label: 'Belirsiz', value: count(run.unknown) },
    { label: 'Atlanan', value: count(run.skipped) },
    { label: 'Kalan Süre', value: run.status === 'RUNNING' ? durationText(run.remainingMinutes) : '—' }
  ]
}

const money = (value: number) => `${value.toLocaleString('tr-TR', { minimumFractionDigits: 0, maximumFractionDigits: 2 })} TL`

export function summaryFigures(summary: FullStockSummary): Array<{ label: string; value: string; tone?: 'warn' }> {
  return [
    { label: 'Gönderilecek Teklif', value: count(summary.toSend) },
    { label: '0 Yazılacak', value: count(summary.zero), tone: summary.zero > 0 ? 'warn' : undefined },
    { label: '0’dan Büyük', value: count(summary.positive) },
    { label: 'Hiç Gönderilmemiş', value: count(summary.neverSent) },
    { label: 'Tahmini Süre', value: durationText(summary.expectedMinutes) }
  ]
}

/** Owner, 2 Dec 2026: "Panel doğru". Where prices go, in one plain sentence; empty when no price changes. */
export function priceSentence(summary: FullStockSummary): string {
  const parts = [
    (summary.priceUp ?? 0) > 0 ? `${count(summary.priceUp)} teklifin fiyatı panel fiyatına çıkacak` : '',
    (summary.priceDown ?? 0) > 0 ? `${count(summary.priceDown)} teklifin fiyatı panel fiyatına inecek` : '',
    (summary.priceUnknown ?? 0) > 0 ? `${count(summary.priceUnknown)} teklifin fiyatı ilk kez gönderilecek` : ''
  ].filter(Boolean)
  return parts.length ? `${parts.join(', ')}. Panel fiyatı doğru kabul edilir; pazaryeri ona göre güncellenir.` : ''
}

/** The prices the plan sends against the price the marketplace last confirmed. */
export function priceFigures(summary: FullStockSummary): Array<{ label: string; value: string; tone?: 'warn' }> {
  const changes = summary.priceChanges ?? 0
  const share = Math.round((summary.priceChangeLargestShare ?? 0) * 100)
  return [
    { label: 'Fiyatı Değişecek', value: count(changes), tone: changes > 0 ? 'warn' : undefined },
    { label: 'Artan / Azalan', value: `${count(summary.priceUp ?? 0)} / ${count(summary.priceDown ?? 0)}` },
    { label: 'Toplam Değişim', value: money(summary.priceChangeTotal ?? 0) },
    { label: 'En Büyük Değişim', value: changes > 0 ? `${money(summary.priceChangeLargest ?? 0)} · %${share}` : '—' },
    { label: 'Fiyatı İlk Kez Gidecek', value: count(summary.priceUnknown ?? 0), tone: (summary.priceUnknown ?? 0) > 0 ? 'warn' : undefined }
  ]
}

/** What Devam Et will still send: the run's remaining offers, from the run itself. */
export function resumeText(run: Pick<FullStockRun, 'planned' | 'processed' | 'remainingMinutes'>): string {
  const left = Math.max(0, run.planned - run.processed)
  return `Kalan ${count(left)} teklifin panel stoğu ve geçerli fiyatı gönderilecek, yaklaşık ${durationText(run.remainingMinutes)} sürer. Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.`
}

/** "Her partide en çok 500 teklif; …", PttAVM: ürün. */
export function paceText(summary: Pick<FullStockSummary, 'batchSize' | 'platformCode'>): string {
  return `Her partide en çok ${count(summary.batchSize)} ${summary.platformCode === 'PTTAVM' ? 'PttAVM ürünü' : 'teklif'}; sonraki parti öncekinin sonucu gelince gider.`
}

/** What Çalışmayı Bitir leaves: the run is cancelled for good and its unsent offers wait for a new run. */
export function endText(run: Pick<FullStockRun, 'planned' | 'processed' | 'sent'>): string {
  const left = Math.max(0, run.planned - run.processed)
  return `Uzlaştırma bitirilir ve sürdürülemez. ${run.sent.toLocaleString('tr-TR')} teklif gönderildi; ${left.toLocaleString('tr-TR')} teklif gönderilmeden kalır. Onları göndermek için yeni bir uzlaştırma başlatın.`
}

/** True while the owner has something to watch or do: a running, a paused or an incompletely finished run. */
export function fullStockNeedsOwner(item: FullStockOverview): boolean {
  const run = item.run
  return run?.status === 'RUNNING' || run?.status === 'PAUSED' || (run?.status === 'INCOMPLETE' && !run.recoveryRunId)
}
