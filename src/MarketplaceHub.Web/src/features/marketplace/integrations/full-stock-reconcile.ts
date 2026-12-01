// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Tam Stok Uzlaştırma": the words and numbers the panel shows for a run,
// its schedule and the confirmation (FullStockReconcileService on the server computes them). Text only.
import type { ApiAnswer } from '../../../shared/api/api-answer'

export type FullStockOverview = ApiAnswer<'getConnectionsFullStockReconcile'>[number]
export type FullStockRun = NonNullable<FullStockOverview['run']>
export type FullStockPreview = ApiAnswer<'postConnectionsFullStockReconcilePreview'>
export type FullStockSummary = FullStockPreview['connections'][number]

export const fullStockStartLabel = 'Tam Stok Uzlaştırmayı Başlat'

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

export function scheduleText(schedule: FullStockOverview['schedule']): string {
  const hour = `${String(schedule.hour).padStart(2, '0')}:00`
  if (schedule.frequency === 'DAILY') return `Her gün ${hour}`
  if (schedule.frequency === 'WEEKLY') return `Her ${weekdayOptions.find(day => day.value === schedule.dayOfWeek)?.label ?? ''} ${hour}`
  return 'Kapalı: yalnız siz başlatınca çalışır.'
}

export function runStatusText(run: Pick<FullStockRun, 'status' | 'trigger'>): string {
  const how = run.trigger === 'SCHEDULED' ? 'Zamanlanmış' : 'Elle başlatılan'
  switch (run.status) {
    case 'RUNNING': return `${how} uzlaştırma sürüyor`
    case 'PAUSED': return 'Duraklatıldı; Devam Et ile sürer'
    case 'CANCELLED': return 'İptal Edildi'
    case 'COMPLETED': return 'Tamamlandı'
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

export function summaryFigures(summary: FullStockSummary): Array<{ label: string; value: string; tone?: 'warn' }> {
  return [
    { label: 'Gönderilecek Teklif', value: count(summary.toSend) },
    { label: '0 Yazılacak', value: count(summary.zero), tone: summary.zero > 0 ? 'warn' : undefined },
    { label: '0’dan Büyük', value: count(summary.positive) },
    { label: 'Hiç Gönderilmemiş', value: count(summary.neverSent) },
    { label: 'Tahmini Süre', value: durationText(summary.expectedMinutes) }
  ]
}

/** What Devam Et will still send: the run's remaining offers, from the run itself. */
export function resumeText(run: Pick<FullStockRun, 'planned' | 'processed' | 'remainingMinutes'>): string {
  const left = Math.max(0, run.planned - run.processed)
  return `Kalan ${count(left)} teklifin panel stoğu gönderilecek (yaklaşık ${durationText(run.remainingMinutes)}). Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.`
}

/** "Her 15 dakikada 500 teklif" (PTT AVM: ürün). */
export function paceText(summary: Pick<FullStockSummary, 'batchSize' | 'platformCode'>): string {
  return `Her turda en çok ${count(summary.batchSize)} ${summary.platformCode === 'PTTAVM' ? 'PttAVM ürünü' : 'teklif'}; turlar 15 dakikada bir.`
}

/** What Çalışmayı Bitir leaves: the run is cancelled for good and its unsent offers wait for a new run. */
export function endText(run: Pick<FullStockRun, 'planned' | 'processed' | 'sent'>): string {
  const left = Math.max(0, run.planned - run.processed)
  return `Uzlaştırma bitirilir ve sürdürülemez. ${run.sent.toLocaleString('tr-TR')} teklif gönderildi; ${left.toLocaleString('tr-TR')} teklif gönderilmeden kalır. Onları göndermek için yeni bir tam stok uzlaştırması başlatın.`
}
