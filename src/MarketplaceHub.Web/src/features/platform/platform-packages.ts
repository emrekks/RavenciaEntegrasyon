import type { ApiAnswer } from '../../shared/api/api-answer'

// A package: what a workspace may use at most, and how often its marketplaces are read. The installation's own workspace has none.
type Answer = ApiAnswer<'getPlatformPackages'>
type AnsweredPackage = Answer['items'][number]
export type LimitKey = keyof AnsweredPackage['limits']
// The save sends these two records back, and the contract lets a request write a number as text; an answer never does.
export type PackageCadence = Omit<AnsweredPackage['cadences'][number], 'seconds'> & { seconds: number }
export type Package = Omit<AnsweredPackage, 'limits' | 'cadences'> & { limits: Record<LimitKey, number>; cadences: PackageCadence[] }
export type PackageList = Omit<Answer, 'items'> & { items: Package[] }
/** What a marketplace allows for one read: the shortest and longest interval, what a run costs and how many requests a minute the store has. */
export type CadenceRule = Answer['cadenceRules'][number]

export const limitRows: ReadonlyArray<{ key: LimitKey; label: string; shortLabel?: string; unit?: string; hint: string }> = [
  { key: 'stores', label: 'Mağaza', hint: 'Bağlayabileceği mağaza sayısı; fatura sağlayıcısı da sayılır.' },
  { key: 'products', label: 'Ürün', hint: 'Bir renk kartı bir üründür. Ürün aktarımı sınıra sığmıyorsa hiç başlamaz.' },
  { key: 'users', label: 'Kullanıcı', hint: 'Sahibi dahil, çalışma alanına girebilen kişi sayısı.' },
  { key: 'storageGb', label: 'Dosya Alanı', unit: 'GB', hint: 'Dolunca yalnız yeni görsel eklenemez; fatura, etiket ve iade kanıtı her zaman kaydedilir.' },
  { key: 'jobs', label: 'Aynı Anda Çalışan İş', hint: 'Fazlası sırada bekler, hiçbiri silinmez. Son yer hep sipariş, iade, müşteri sorusu, stok ve fiyata kalır.' },
  { key: 'catalogRequests', label: 'Hepsiburada Katalog İsteği', shortLabel: 'Hepsiburada İsteği', unit: 'dakikada', hint: 'Hepsiburada bu isteği bütün firmalar için birlikte sayar; bu, firmanın payıdır.' },
  { key: 'panelRequests', label: 'Aynı Anda Panel İsteği', hint: 'Fazlası hata almaz, kısa süre sırada bekler.' },
  { key: 'querySeconds', label: 'Ekran Sorgusu Süresi', shortLabel: 'Ekran Sorgusu', unit: 'saniye', hint: 'Excel, PDF ve arka plan işleri bunun dışındadır.' }
]
export const limitText = (row: (typeof limitRows)[number], value: number) => {
  const number = value.toLocaleString('tr-TR')
  return row.unit === 'dakikada' ? `dakikada ${number}` : row.unit ? `${number} ${row.unit}` : number
}

export const cadenceRows = [
  { type: 'ORDERS', label: 'Yeni Siparişler' }, { type: 'ORDER_LIFECYCLE', label: 'Açık Siparişler' }, { type: 'RETURNS', label: 'İadeler' }, { type: 'QUESTIONS', label: 'Sorular' }
] as const
/** The slower reads behind them: only the package's own window shows them. */
export const backgroundCadenceRows = [
  { type: 'ORDER_RECOVERY', label: 'Sipariş Geçmişi' }, { type: 'ORDER_CARGO_INFO', label: 'Kargo Bilgisi' },
  { type: 'ORDER_RECONCILE_SHORT', label: 'Sipariş, Son 24 Saat' }, { type: 'ORDER_RECONCILE_DAILY', label: 'Sipariş, Son 90 Gün' },
  { type: 'RETURN_LIFECYCLE', label: 'Açık İadeler' }, { type: 'RETURN_RECONCILE_SHORT', label: 'İade, Son 24 Saat' }, { type: 'RETURN_RECONCILE_DAILY', label: 'İade, Son 90 Gün' },
  { type: 'ORDER_INVOICE_RECONCILIATION', label: 'Fatura Durumu' }, { type: 'FINANCE', label: 'Hakediş ve Masraf' }, { type: 'REFERENCE_DATA', label: 'Kategori Listesi' }
] as const
export const cadenceLabel = (type: string) => [...cadenceRows, ...backgroundCadenceRows].find(row => row.type === type)?.label
export const cadencePlatforms = ['TRENDYOL', 'HEPSIBURADA', 'N11', 'PAZARAMA', 'PTTAVM', 'SHOPIFY'] as const

const steps = [60, 120, 180, 300, 480, 600, 900, 1200, 1500, 1800, 2700, 3600, 5400, 7200, 14_400, 21_600, 28_800, 43_200, 86_400, 172_800, 259_200]
export const secondsText = (seconds: number) => seconds % 86_400 === 0 ? `${seconds / 86_400} gün`
  : seconds >= 3600 && seconds % 1800 === 0 ? `${(seconds / 3600).toLocaleString('tr-TR')} saat` : `${(seconds / 60).toLocaleString('tr-TR')} dk`
/** The intervals the marketplace allows for the read, the saved one among them. */
export const cadenceChoices = (rule: CadenceRule, saved: number) =>
  [...new Set([...steps.filter(step => step >= rule.minimumSeconds && step <= rule.maximumSeconds), saved])].sort((left, right) => left - right)

/** One text for a read over every marketplace: "2 dk", or "2–5 dk" where they differ. */
export function cadenceSummary(cadences: readonly PackageCadence[], type: string) {
  const values = cadences.filter(entry => entry.resourceType === type).map(entry => entry.seconds)
  if (values.length === 0) return '—'
  const [least, most] = [Math.min(...values), Math.max(...values)]
  return least === most ? secondsText(least) : most < 3600 ? `${least / 60}–${most / 60} dk` : `${secondsText(least)} – ${secondsText(most)}`
}

export const fullStockChoices = [
  { value: 'HOURLY', label: 'Saatte Bir' }, { value: 'EVERY_2_HOURS', label: '2 Saatte Bir' }, { value: 'EVERY_4_HOURS', label: '4 Saatte Bir' }, { value: 'DAILY', label: 'Günde Bir' }, { value: 'WEEKLY', label: 'Haftada Bir' }
]
export const fullStockLabel = (value: string) => fullStockChoices.find(choice => choice.value === value)?.label ?? value
