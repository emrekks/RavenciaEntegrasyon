// Entegrasyonlar › bağlantı › Pazaryerine Yazma › "Stok ve Fiyat Kontrolü" (owner, 2 Dec 2026: "Stok fiyat bir
// olsun"): the words and numbers the panel shows for a run, its schedule, its flow row on Veri Eşitleme and the confirmation
// (FullStockReconcileService on the server computes them). Text only.
import type { ApiAnswer } from '../../../shared/api/api-answer'

export type FullStockOverview = ApiAnswer<'getConnectionsFullStockReconcile'>[number]
export type FullStockRun = NonNullable<FullStockOverview['run']>
export type FullStockPreview = ApiAnswer<'postConnectionsFullStockReconcilePreview'>
export type FullStockSummary = FullStockPreview['connections'][number]

// A run started by hand or a window with no schedule at hand carries the name without the schedule.
export const fullStockRunTitle = 'Stok ve Fiyat Kontrolü'

/** The flow's name carries no schedule (owner, 6 Dec 2026); the schedule is the row's sub-line (scheduleText). */
export const fullStockTitleFor = (_frequency?: string | null) => fullStockRunTitle

/** The window's info hint (the hint beside its title). */
export const fullStockHint = (platformCode: string) => `Paneldeki stoğu ve geçerli fiyatı, kaldığı yere bakmadan bu mağazadaki bütün bağlı tekliflere yeniden yazar; her satır otomatik gönderimin oluşturduğu satırın aynısıdır. Önce stoğu 0 olanlar gider.${platformCode === 'PTTAVM' ? ' PttAVM’ye fiyat stokla birlikte, ürün düzeyinde ve varyant farklarıyla yazılır.' : ''} Partiler normal gönderimle aynı yoldan gider; sonraki parti öncekinin sonucu kaydedilince, sipariş okuması ve kota beklenerek başlar.`
export const fullStockStartLabel = 'Stok ve Fiyat Kontrolünü Başlat'

const count = (value: number) => value.toLocaleString('tr-TR')

export const frequencyOptions: Array<{ value: string; label: string }> = [
  { value: 'OFF', label: 'Kapalı' },
  { value: 'HOURLY', label: 'Saatlik' },
  { value: 'EVERY_2_HOURS', label: '2 Saatte Bir' },
  { value: 'EVERY_4_HOURS', label: '4 Saatte Bir' },
  { value: 'DAILY', label: 'Günde Bir' },
  { value: 'WEEKLY', label: 'Haftada Bir' }
]

// Hourly checking (plan of 5 Dec 2026, S1): every 1, 2 or 4 hours at the chosen minute; the slot at the chosen hour is the
// day's deep run (its Yöntem as before); the hourly cycles have their own method (Saatlik Tur Yöntemi: Gölge, the default,
// or Yalnız Farkı Gönder; never Tam Gönderim). The server refuses sub-daily on PttAVM (its stock cannot be read).
const intervalHours: Record<string, number> = { HOURLY: 1, EVERY_2_HOURS: 2, EVERY_4_HOURS: 4 }
export const subDaily = (frequency?: string | null) => frequency != null && frequency in intervalHours

/** The Zamanlama options of a connection: no sub-daily one on PttAVM. */
export function frequencyOptionsFor(platformCode?: string | null): Array<{ value: string; label: string; disabled?: boolean }> {
  return platformCode === 'PTTAVM' ? frequencyOptions.filter(option => !subDaily(option.value)) : frequencyOptions
}

export const cycleModeOptions: Array<{ value: string; label: string }> = [
  { value: 'SHADOW', label: 'Gölge (Yalnız Ölç)' },
  { value: 'DIFF', label: 'Yalnız Farkı Gönder' }
]

export const defaultCycleMode = 'SHADOW'

/** What an hourly cycle does with its method, in one sentence. */
export const cycleModeHint = (mode?: string | null) => mode === 'DIFF'
  ? 'Saatlik tur pazaryerini okur ve yalnız güvenle gönderebileceği farkları gönderir; ayrı kanıt okuması yapmaz.'
  : 'Saatlik tur pazaryerini okur, karşılaştırır ve ne göndereceğini kaydeder; hiçbir şey göndermez.'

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
  const every = intervalHours[schedule.frequency]
  if (every) {
    const turns = every === 1 ? `Her saat :${String(schedule.minute ?? 0).padStart(2, '0')}` : `${every} saatte bir`
    const sub = `${turns}, derin kontrol ${time}`
    return automaticWritesOpen ? sub : `${sub}; otomatik fiyat-stok yazması açılınca çalışır.`
  }
  const when = schedule.frequency === 'WEEKLY' ? `Her ${weekdayOptions.find(day => day.value === schedule.dayOfWeek)?.label ?? ''} ${time}` : `Her gün ${time}`
  return automaticWritesOpen ? when : `${when}; otomatik fiyat-stok yazması açılınca çalışır.`
}

export type FlowGlyph = 'done' | 'partial' | 'none'

// issue: needs the owner, counted in Dikkat İsteyenler, the tab badges and the Dikkat chip. ownerWaits marks the ones that
// cannot go on until he approves or decides (ownerAction says how, where the panel has the button); waiting is only a
// flow with nothing to do yet (its first run not due).
export type FullStockFlow = { label: string; detail: string; glyph: FlowGlyph; issue: boolean; waiting: boolean; closed: boolean; enabled: boolean; lastSuccessAt: string | null; ownerWaits?: boolean; ownerAction?: string }

/** The glyph a flow row draws and its spoken name: a waiting flow shows the pause glyph, never "Eşlenmedi" or a warning. */
export function fullStockFlowGlyph(flow: Pick<FullStockFlow, 'glyph' | 'issue' | 'waiting' | 'closed' | 'label' | 'ownerWaits'>): { state: FlowGlyph | 'waiting'; label: string } {
  if (flow.issue) return { state: 'partial', label: flow.ownerWaits ? 'Kararınızı bekliyor' : 'Dikkat gerekiyor' }
  if (flow.closed) return { state: 'none', label: 'Kapalı' }
  if (flow.waiting) return { state: 'waiting', label: 'Beklemede' }
  return { state: flow.glyph, label: flow.label }
}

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
  if (run?.status === 'RUNNING') return { ...base, label: phaseText(run) || `Sürüyor ${count(run.processed)}/${count(run.planned)}`, glyph: 'done', detail: 'Kontrol sürüyor.' }
  if (run?.status === 'INCOMPLETE' || run?.status === 'COMPLETED' && (run.missing ?? 0) > 0) return { ...base, label: 'Eksik Bitti', glyph: 'partial', issue: true, detail: `${count(run.missing ?? 0)} teklif gönderilemedi; Eksikleri Gönder ile yalnız onlar gönderilir.` }
  if (run?.status === 'PAUSED') return { ...base, label: 'Duraklatıldı', glyph: 'partial', issue: true, ownerWaits: true, ownerAction: 'Devam Et ya da Çalışmayı Bitir ile karar verin.', detail: run.pauseReason ?? 'Kontrol duraklatıldı.' }
  if (run?.status === 'CANCELLED' && run.trigger === 'SCHEDULED' && (!lastSuccessAt || Date.parse(run.createdAt) > Date.parse(lastSuccessAt)))
    return { ...base, label: 'İptal Edildi', glyph: 'partial', issue: true, detail: run.pauseReason ?? 'Zamanlanmış kontrol iptal edildi.' }
  // An hourly cycle a breaker stopped (K7) sent nothing: the cap waits for the owner, any other stop says why.
  if (run?.nightly?.breaker)
    return { ...base, label: run.nightly.awaitingApproval ? 'Onay Bekliyor' : 'Tur Durduruldu', glyph: 'partial', issue: true, ownerWaits: run.nightly.awaitingApproval === true, detail: [run.nightly.breakerLabel, run.pauseReason].filter(Boolean).join(': ') }
  if (schedule.lastSkipReason && schedule.lastSkippedAt && (!lastSuccessAt || Date.parse(schedule.lastSkippedAt) > Date.parse(lastSuccessAt)))
    return { ...base, label: 'Atlandı', glyph: 'partial', issue: true, detail: schedule.lastSkipReason }
  // A scheduled run holds prices: all of them when the guard tripped (the owner decides), first-ever ones every night until
  // the owner starts a run by hand (no bell; the row says how many wait). Both wait for him, so both ask for attention
  // on the connection's own screens (coordinator, 6 Dec 2026); the bell stays silent.
  // PTT AVM takes no stock without its price: there a held product was not sent at all.
  const ptt = item.platformCode === 'PTTAVM'
  const held = run?.trigger === 'SCHEDULED' ? run.priceHeld ?? 0 : 0
  if (held > 0 && run?.priceHeldReason === 'PRICE_GUARD')
    return { ...base, label: 'Fiyat Onayı Bekliyor', glyph: 'partial', issue: true, ownerWaits: true, lastSuccessAt, detail: ptt ? `Fiyat değişikliği beklenenden fazla, onayınız gerekiyor; ${count(held)} teklif onay bekliyor, bu ürünler gönderilmedi.` : 'Fiyat değişikliği beklenenden fazla, onayınız gerekiyor; stoklar gönderildi, fiyatlar bekletildi.' }
  if (held > 0 && run?.priceHeldReason === 'FIRST_PRICE') return { ...base, label: 'Fiyat Onayı Bekliyor', glyph: 'partial', issue: true, ownerWaits: true, ownerAction: 'Başlat ile elle çalıştırırsanız fiyatlar da gider.', detail: ptt ? `${count(held)} teklif onay bekliyor; fiyatı ilk kez gideceği için bu ürünler gönderilmedi.` : `${count(held)} teklifin fiyatı ilk gönderim için onayınızı bekliyor; stokları gönderildi.` }
  // The morning summary (phase A4): the last night's line, and the open problem record "Gece Kontrolünde Kapanmayan Fark" with
  // its own count (the one Sorunlar shows). A late run still says so first.
  const nightlyLine = run?.nightly?.phase === 'DONE' ? run.nightly.line ?? null : null
  const openLines = item.openDiffProblem ?? 0
  const hourly = run?.nightly?.cycle === 'HOURLY'
  const detail = nightlyLine ? `${hourly ? 'Son tur' : 'Son gece'}: ${nightlyLine}` : 'Son çalışma tamamlandı.'
  if (!lastSuccessAt && !openLines) return { ...base, label: 'İlk Çalışma Bekleniyor', waiting: true, detail: 'İlk çalışma zamanlamadaki saatte.' }
  const period = (schedule.frequency === 'WEEKLY' ? 7 * 24 : intervalHours[schedule.frequency] ?? 24) * 3_600_000
  if (lastSuccessAt && now - Date.parse(lastSuccessAt) > period + 3 * 3_600_000) return { ...base, label: 'Gecikiyor', glyph: 'partial', issue: true, detail: 'Son başarılı çalışma beklenenden eski.' }
  if (openLines > 0) return { ...base, label: `${count(openLines)} Kapanmadı`, glyph: 'partial', issue: true, detail }
  return { ...base, label: 'Güncel', glyph: 'done', detail }
}

export function runStatusText(run: Pick<FullStockRun, 'status' | 'trigger'> & { nightly?: FullStockNightly | null }): string {
  const how = run.trigger === 'SCHEDULED' ? 'Zamanlanmış' : 'Elle başlatılan'
  if (run.status === 'COMPLETED' && run.nightly?.breaker) return run.nightly.awaitingApproval ? 'Onay Bekliyor' : 'Tur Durduruldu'
  switch (run.status) {
    case 'RUNNING': return `${how} kontrol sürüyor`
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
  return `Kontrol bitirilir ve sürdürülemez. ${run.sent.toLocaleString('tr-TR')} teklif gönderildi; ${left.toLocaleString('tr-TR')} teklif gönderilmeden kalır. Onları göndermek için yeni bir kontrol başlatın.`
}

/** True while the owner has something to watch or do: a running, a paused or an incompletely finished run. */
export function fullStockNeedsOwner(item: FullStockOverview): boolean {
  const run = item.run
  return run?.status === 'RUNNING' || run?.status === 'PAUSED' || (run?.status === 'INCOMPLETE' && !run.recoveryRunId)
}

// Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, §6.1): the way a run works (Yöntem), its phase,
// its read and proof figures and A3's gate. The server computes every number; these are its words.
export type FullStockNightly = NonNullable<FullStockRun['nightly']>
export type FullStockGate = NonNullable<FullStockOverview['gate']>

export const modeOptions: Array<{ value: string; label: string }> = [
  { value: 'FULL', label: 'Tam Gönderim' },
  { value: 'SHADOW', label: 'Gölge (Yalnız Ölç)' },
  { value: 'DIFF', label: 'Yalnız Farkı Gönder' }
]

export const modeLabel = (mode?: string | null) => modeOptions.find(option => option.value === mode)?.label ?? 'Tam Gönderim'

/** What a way does, in one sentence. */
export function modeHint(mode?: string | null): string {
  if (mode === 'SHADOW') return 'Önce pazaryeri okunur ve farklar sayılır; gönderim yine tamdır. Sonra kanıt okumasıyla neyin kapandığı ölçülür.'
  if (mode === 'DIFF') return 'Önce pazaryeri okunur; yalnız farklı ya da okunamayan teklifler gönderilir, sonra kanıt okumasıyla kapandığı denetlenir. Okuma başarısız olursa tam gönderime döner.'
  return 'Bütün bağlı tekliflerin stoğu ve geçerli fiyatı gönderilir.'
}

/** The phase of a SHADOW or DIFF run that is under way, in the panel's words; empty for a FULL run. */
export function phaseText(run: Pick<FullStockRun, 'status' | 'processed' | 'planned'> & { nightly?: FullStockNightly | null }): string {
  const nightly = run.nightly
  if (!nightly || (run.status !== 'RUNNING' && run.status !== 'PAUSED')) return ''
  switch (nightly.phase) {
    case 'READ': return nightly.readPages != null ? `Okunuyor · ${count(nightly.readPages)} sayfa` : 'Okunuyor'
    case 'SEND': return `Gönderiliyor · ${count(run.processed)}/${count(run.planned)}`
    case 'VERIFY_WAIT': return nightly.verifyDueAt ? `Kanıt Bekleniyor · ${new Date(nightly.verifyDueAt).toLocaleTimeString('tr-TR', { hour: '2-digit', minute: '2-digit' })}` : 'Kanıt Bekleniyor'
    case 'VERIFY': return nightly.readPages != null ? `Kanıt Okunuyor · ${count(nightly.readPages)} sayfa` : 'Kanıt Okunuyor'
    default: return ''
  }
}

const maybe = (value?: number | null) => value == null ? '—' : count(value)

/** The summary of a SHADOW or DIFF run: read, same, different (stock / price), sent, closed, not closed, unknown, held. */
export function nightlyFigures(run: Pick<FullStockRun, 'sent' | 'mode'>, nightly: FullStockNightly): Array<{ label: string; value: string; tone?: 'warn' }> {
  return [
    { label: 'Okunan', value: maybe(nightly.listingsRead) },
    { label: 'Aynı', value: maybe(nightly.same) },
    { label: 'Fark (Stok / Fiyat)', value: nightly.diff == null ? '—' : `${count(nightly.diff)} (${maybe(nightly.diffStock)} / ${maybe(nightly.diffPrice)})` },
    { label: run.mode === 'SHADOW' ? 'Gönderilen (Tam)' : 'Gönderilen', value: count(run.sent) },
    { label: run.mode === 'SHADOW' ? 'Farkla Gidecekti' : 'Fark Planı', value: maybe(nightly.wouldSend) },
    { label: 'Kapandı', value: maybe(nightly.closed) },
    // The lines that really did not close (the problem record's count); older runs carry only the wider count.
    { label: 'Kapanmadı', value: maybe(nightly.problemCount ?? nightly.openDiff), tone: (nightly.problemCount ?? nightly.openDiff ?? 0) > 0 ? 'warn' : undefined },
    { label: 'Okunamadı (Giden / Gidemeyen)', value: `${maybe(nightly.unreadableSent)} / ${maybe(nightly.unreadableNotSendable)}` },
    // Of the prices the run held (first-ever or the guard), those the read found different on the marketplace (§4.3 PRICE_HELD_*).
    { label: 'Fiyatı Farklı Olup Tutulan', value: maybe(nightly.heldPriceDiff) },
    { label: 'Kanıtlanamadı', value: maybe(nightly.notProven), tone: (nightly.notProven ?? 0) > 0 ? 'warn' : undefined },
    // SHADOW's gate figure (A3): planned offers DIFF would leave out, and of them those the full send changed (must be 0).
    ...(run.mode === 'SHADOW' && nightly.missedByDiff != null ? [{ label: 'Fark Dışı / Kaçak', value: `${maybe(nightly.outsideDiff)} / ${count(nightly.missedByDiff)}`, tone: nightly.missedByDiff > 0 ? 'warn' as const : undefined }] : [])
  ]
}

/**
 * The summary of an hourly cycle (plan of 5 Dec 2026, S1): read, same, different (stock / price), sent (Saatlik Gölge: what
 * it would have sent), and the differences it held back: waiting for confirmation (K2), on their way (K3), shown otherwise
 * by the marketplace three times (K5), unreadable (K6, never sent hourly).
 */
export function hourlyFigures(run: Pick<FullStockRun, 'sent' | 'mode'>, nightly: FullStockNightly): Array<{ label: string; value: string; tone?: 'warn' }> {
  const shadow = run.mode === 'SHADOW'
  return [
    { label: 'Okunan', value: maybe(nightly.listingsRead) },
    { label: 'Aynı', value: maybe(nightly.same) },
    { label: 'Fark (Stok / Fiyat)', value: nightly.diff == null ? '—' : `${count(nightly.diff)} (${maybe(nightly.diffStock)} / ${maybe(nightly.diffPrice)})` },
    shadow ? { label: 'Gönderilirdi (Gölge)', value: maybe(nightly.wouldSend) } : { label: 'Gönderilen', value: count(run.sent) },
    { label: 'Doğrulama Bekliyor', value: maybe(nightly.waitingConfirmation) },
    { label: 'Yolda', value: maybe(nightly.inFlight) },
    { label: 'Pazaryeri Farklı Gösteriyor', value: maybe(nightly.damped), tone: (nightly.damped ?? 0) > 0 ? 'warn' : undefined },
    { label: 'Okunamadı', value: maybe(nightly.unreadableHeld) }
  ]
}

export const cycleLabel = (nightly?: FullStockNightly | null) => nightly?.cycle === 'HOURLY' ? 'Saatlik Tur' : ''

/** A3's gate in one line. */
export function gateText(gate: FullStockGate): string {
  const share = `%${(Math.round(gate.unreadableShare * 1000) / 10).toLocaleString('tr-TR')}`
  return `Gölge geceleri: ${count(gate.nights)} · yalnız farkta gitmeyip tam gönderimin değiştirdiği: ${count(gate.missedByDiff)} · okunamayan: ${share} · tam gönderime dönen: ${count(gate.fallbacks)}`
}

/** PttAVM gives no stock or price per colour and size combination: Yalnız Farkı Gönder is shut there (FULL or SHADOW only). */
export const pttDiffNote = 'PttAVM renk ve beden başına stok ve fiyatı okutmadığı için Yalnız Farkı Gönder kullanılamaz; her zaman bütün ürün ve fiyatıyla gönderilir.'

export function modeOptionsFor(platformCode?: string | null): Array<{ value: string; label: string; disabled?: boolean }> {
  return platformCode === 'PTTAVM' ? modeOptions.map(option => option.value === 'DIFF' ? { ...option, label: `${option.label} (PttAVM’de yok)`, disabled: true } : option) : modeOptions
}

/** The way a connection may take: a DIFF stored for PttAVM reads as Gölge, as the server runs it. */
export const allowedMode = (platformCode: string | null | undefined, mode: string) => platformCode === 'PTTAVM' && mode === 'DIFF' ? 'SHADOW' : mode

/** A3's gate as one short status line, its figures and reasons in the title. */
export function gateStatus(gate: FullStockGate, platformCode?: string | null): { text: string; title: string; warn: boolean } {
  const title = [gateText(gate), ...gate.reasons].join('\n')
  if (platformCode === 'PTTAVM') return { text: 'Fark Moduna Geçiş: PttAVM’de Yok', title: pttDiffNote, warn: false }
  const nights = `${count(Math.min(gate.nights, 3))} / 3 Gece`
  return { text: gate.ready ? `Fark Moduna Geçiş: Hazır (${nights})` : `Fark Moduna Geçiş: ${nights}`, title, warn: gate.missedByDiff > 0 || gate.fallbacks > 0 }
}

/** The schedule in a few words for the Pazaryerine Yazma block: "Saatte Bir · :00", "Günde Bir · 00:00". */
export function scheduleWords(schedule: FullStockOverview['schedule']): string {
  const minute = `:${String(schedule.minute ?? 0).padStart(2, '0')}`
  const time = clockText(schedule.hour, schedule.minute ?? 0)
  switch (schedule.frequency) {
    case 'HOURLY': return `Saatte Bir · ${minute}`
    case 'EVERY_2_HOURS': return `2 Saatte Bir · ${minute}`
    case 'EVERY_4_HOURS': return `4 Saatte Bir · ${minute}`
    case 'DAILY': return `Günde Bir · ${time}`
    case 'WEEKLY': return `Haftada Bir · ${weekdayOptions.find(day => day.value === schedule.dayOfWeek)?.label ?? ''} ${time}`
    default: return 'Kapalı'
  }
}

/** PttAVM cannot read its stock back, so it is checked once a night: all its offers are sent again. */
export const pttScheduleSentence = 'PttAVM stok değerini okutmadığı için saatlik kontrol yapılamıyor; her gece bütün teklifler yeniden gönderilir.'

/** The method in words: one name while the day's deep run and the hourly cycles work alike, both named while they differ. */
export function methodWords(item: Pick<FullStockOverview, 'platformCode' | 'schedule'>): string {
  const schedule = item.schedule
  if (item.platformCode === 'PTTAVM') return 'Tam Gönderim'
  const mode = allowedMode(item.platformCode, schedule.mode ?? 'FULL')
  if (!subDaily(schedule.frequency)) return modeLabel(mode)
  const cycle = schedule.cycleMode ?? defaultCycleMode
  return mode === cycle ? modeLabel(mode) : `Günlük Tur: ${modeLabel(mode)} · Saatlik Tur: ${modeLabel(cycle)}`
}

/** True while the day's deep run and the hourly cycles use different methods (the window then shows two selects). */
export const methodsDiffer = (frequency: string, mode: string, cycleMode: string) => subDaily(frequency) && mode !== cycleMode

const stamp = (value: string) => new Date(value).toLocaleString('tr-TR', { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' })

/** The last turn in one line: time · read · different · sent, or why it stopped or was skipped. */
export function lastCycleLine(item: FullStockOverview): string {
  const run = item.run ?? item.lastNightly ?? null
  const skippedAt = item.schedule.lastSkippedAt
  if (item.schedule.lastSkipReason && skippedAt && (!run || Date.parse(skippedAt) > Date.parse(run.completedAt ?? run.createdAt)))
    return `${stamp(skippedAt)} · Atlandı: ${item.schedule.lastSkipReason}`
  if (!run) return 'Henüz çalışmadı'
  const at = stamp(run.completedAt ?? run.createdAt)
  if (run.status === 'RUNNING') return `${at} · ${phaseText(run) || 'Sürüyor'}`
  const nightly = run.nightly
  if (nightly?.breaker) return `${at} · ${nightly.awaitingApproval ? 'Onay Bekliyor' : 'Tur Durduruldu'}${nightly.breakerLabel ? `: ${nightly.breakerLabel}` : ''}`
  if (run.status === 'PAUSED' || run.status === 'CANCELLED' || run.status === 'INCOMPLETE') return `${at} · ${runStatusText(run)}${run.pauseReason ? `: ${run.pauseReason}` : ''}`
  if (nightly && nightly.listingsRead != null) {
    const sent = run.mode === 'SHADOW' && nightly.cycle === 'HOURLY' ? `${maybe(nightly.wouldSend)} gönderilirdi` : `${count(run.sent)} gönderildi`
    return `${at} · ${count(nightly.listingsRead)} okundu · ${maybe(nightly.diff)} fark · ${sent}`
  }
  // No read (a full send, PttAVM): what went out and what the marketplace confirmed.
  return `${at} · ${count(run.sent)} gönderildi · ${count(run.applied)} uygulandı${nightly?.notProven != null ? ` · ${count(nightly.notProven)} kanıtlanamadı` : ''}`
}
