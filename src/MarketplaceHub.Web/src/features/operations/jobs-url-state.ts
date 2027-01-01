import { storedPageSize } from '../../shared/sticky-sort'
import type { JobCategory } from './job-categories'
import type { JobListTimeRange } from './job-list-query'
import type { JobDirection } from './job-presentation'

// İşlem Takibi's filters and page live in the address (W16), so Back, a refresh or a shared link opens the same view.
//   ?kategori=siparis&yon=yazma&durum=hata,bekliyor&statu=DEAD&aralik=7g&ara=corr&sayfa=2&adet=50&platform=trendyol&gorulen=gizle
// Every default is left out of the address. `platform` keeps its own reader (job-list-query.ts).

export type JobStatusChip = 'success' | 'running' | 'waiting' | 'error' | 'cancelled'
export type JobStatusCode = 'PENDING' | 'LEASED' | 'RETRY_SCHEDULED' | 'CONTINUING' | 'BLOCKED' | 'MANUAL_REVIEW' | 'SUCCEEDED' | 'DEAD' | 'CANCELLED'

export type JobsViewState = {
  category: JobCategory
  direction: '' | JobDirection
  chips: JobStatusChip[]
  status: '' | JobStatusCode
  timeRange: JobListTimeRange
  search: string
  /** "Görülenleri Gizle" (?gorulen=gizle): failed jobs marked as seen are left out; off by default (everything listed). */
  hideSeen: boolean
  page: number
  pageSize: number
}

const categorySlugs: Record<JobCategory, string> = { ALL: '', ORDERS: 'siparis', PRICE_INVENTORY: 'fiyat-stok', CATALOG: 'urun', LISTS: 'liste', QUESTIONS: 'soru', INVOICES: 'fatura', FINANCE: 'finans', RETURNS: 'iade', SYSTEM: 'sistem' }
const directionSlugs: Record<JobDirection, string> = { Okuma: 'okuma', Yazma: 'yazma', Bildirim: 'bildirim', 'Panel İçi': 'panel' }
const chipSlugs: Record<JobStatusChip, string> = { success: 'basarili', running: 'calisiyor', waiting: 'bekliyor', error: 'hata', cancelled: 'iptal' }
const rangeSlugs: Record<JobListTimeRange, string> = { '24h': '', '7d': '7g', today: 'bugun', week: 'hafta', month: 'ay', '30d': '30g', year: 'yil', all: 'tum' }
const statusCodes: readonly JobStatusCode[] = ['PENDING', 'LEASED', 'RETRY_SCHEDULED', 'CONTINUING', 'BLOCKED', 'MANUAL_REVIEW', 'SUCCEEDED', 'DEAD', 'CANCELLED']
export const jobPageSizes = [20, 50, 100, 200] as const
const defaultPageSize = 20

function fromSlug<T extends string>(slugs: Record<T, string>, value: string | null, fallback: T): T {
  if (!value) return fallback
  return (Object.keys(slugs) as T[]).find(key => slugs[key] === value) ?? fallback
}

export function readJobsViewState(params: URLSearchParams): JobsViewState {
  const chipKeys = Object.keys(chipSlugs) as JobStatusChip[]
  const chips = (params.get('durum') ?? '').split(',').flatMap(value => chipKeys.filter(chip => chipSlugs[chip] === value))
  const status = (params.get('statu') ?? '').toUpperCase()
  const page = Number(params.get('sayfa'))
  const pageSize = Number(params.get('adet'))
  const category = fromSlug<JobCategory>(categorySlugs, params.get('kategori'), 'ALL')
  return {
    category,
    direction: (Object.keys(directionSlugs) as JobDirection[]).find(key => directionSlugs[key] === params.get('yon')) ?? '',
    chips: [...new Set(chips)],
    status: (statusCodes as readonly string[]).includes(status) ? status as JobStatusCode : '',
    timeRange: fromSlug(rangeSlugs, params.get('aralik'), '24h'),
    search: (params.get('ara') ?? '').slice(0, 200),
    hideSeen: params.get('gorulen') === 'gizle',
    page: Number.isInteger(page) && page > 1 ? page : 1,
    pageSize: (jobPageSizes as readonly number[]).includes(pageSize) ? pageSize : storedPageSize('jobs', jobPageSizes, defaultPageSize)
  }
}

/**
 * Writes a change into the address, keeping unrelated parameters (platform). Any filter change takes the list back to
 * its first page unless the change itself names the page.
 */
export function writeJobsViewState(current: URLSearchParams, patch: Partial<JobsViewState>): URLSearchParams {
  const next = { ...readJobsViewState(current), ...patch }
  if (patch.page === undefined && Object.keys(patch).length > 0) next.page = 1
  const params = new URLSearchParams(current)
  const set = (name: string, value: string) => { if (value) params.set(name, value); else params.delete(name) }
  set('kategori', categorySlugs[next.category])
  set('yon', next.direction ? directionSlugs[next.direction] : '')
  set('durum', next.chips.map(chip => chipSlugs[chip]).join(','))
  set('statu', next.status)
  set('aralik', rangeSlugs[next.timeRange])
  set('ara', next.search)
  set('gorulen', next.hideSeen ? 'gizle' : '')
  set('sayfa', next.page > 1 ? String(next.page) : '')
  set('adet', next.pageSize !== defaultPageSize ? String(next.pageSize) : '')
  return params
}

// The Loglar tab (the price/stock send log) is a view of its own beside the job categories: ?sekme=loglar. The job
// filters stay in the address while it is open, so going back to a category finds them as they were.
const logsTabParam = 'sekme'
const logsTabSlug = 'loglar'

// The main tabs of İşlem Takibi: the job list (no ?sekme), Loglar (?sekme=loglar), Sorunlar (?sekme=sorunlar), API Sağlık
// (?sekme=api-saglik, the price/stock sending health per connection), Bildirimler (?sekme=bildirimler, the notification center) and
// Pazaryeri Karşılaştırması (?sekme=pazaryeri-karsilastirma, the owner's manual comparisons).
// An unknown value opens the job list.
export type JobsMainTab = 'jobs' | 'logs' | 'problems' | 'health' | 'notifications' | 'comparison'
const mainTabSlugs: Record<Exclude<JobsMainTab, 'jobs'>, string> = { logs: logsTabSlug, problems: 'sorunlar', health: 'api-saglik', notifications: 'bildirimler', comparison: 'pazaryeri-karsilastirma' }

export function jobsMainTab(params: URLSearchParams): JobsMainTab {
  const slug = params.get(logsTabParam)
  return (Object.keys(mainTabSlugs) as Array<keyof typeof mainTabSlugs>).find(tab => mainTabSlugs[tab] === slug) ?? 'jobs'
}

// Kuyruk ve Kota was a main tab here (?sekme=kuyruk-kota); it is the Kuyruk ve Kota tab of Admin Paneli › Sunucu.
export const adminQueueAddress = '/admin/sunucu?bolum=kuyruk'
export const isOldQueueAddress = (params: URLSearchParams) => params.get(logsTabParam) === 'kuyruk-kota'

export function withJobsMainTab(current: URLSearchParams, tab: JobsMainTab): URLSearchParams {
  const params = new URLSearchParams(current)
  if (tab === 'jobs') params.delete(logsTabParam)
  else params.set(logsTabParam, mainTabSlugs[tab])
  if (tab !== 'logs') { params.delete(logViewParam); dropStanding(params) }
  params.delete(problemKindParam); params.delete(problemPlatformParam)
  return params
}

// ?sekme=sorunlar&tur=eslesmeyen&pazaryeri=N11: the bell's "N11: 12 Ürün Eşleşmedi" opens Sorunlar on that store's list
// (UnmatchedListingNoticePolicy.Href); the person's own filters are not written here.
const problemKindParam = 'tur', problemPlatformParam = 'pazaryeri'
export const problemsStart = (params: URLSearchParams) =>
  params.get(problemKindParam) === 'eslesmeyen' ? { kind: 'UNMATCHED_LISTING', platform: params.get(problemPlatformParam) ?? '' } : undefined

// Loglar has two views: Ürün Hareketleri (what changed on the products; the default, no parameter) and Pazaryeri
// Gönderimleri (the price/stock send log, ?kayit=gonderimler).
const logViewParam = 'kayit'
const sendsLogSlug = 'gonderimler'
// ?ret=STOCK_REJECTED&magaza=<connection>: the send log holds only the refusals one problem line counts, those of that store that still stand.
const standingParam = 'ret', standingStoreParam = 'magaza'
export type JobsLogView = 'activity' | 'sends'

export function jobsLogView(params: URLSearchParams): JobsLogView {
  return params.get(logViewParam) === sendsLogSlug ? 'sends' : 'activity'
}

export function withJobsLogView(current: URLSearchParams, view: JobsLogView): URLSearchParams {
  const params = new URLSearchParams(current)
  if (view === 'sends') params.set(logViewParam, sendsLogSlug)
  else { params.delete(logViewParam); dropStanding(params) }
  return params
}

const dropStanding = (params: URLSearchParams) => { params.delete(standingParam); params.delete(standingStoreParam) }

/** Which refusals the send log shows, a problem's kind and its store; null for the whole log. */
export function standingRefusals(params: URLSearchParams): { kind: string; connectionId: string } | null {
  const kind = params.get(standingParam) ?? '', connectionId = params.get(standingStoreParam) ?? ''
  return ['PRICE_REJECTED', 'STOCK_REJECTED', 'PRICE_STOCK_REJECTED'].includes(kind) && /^[0-9a-f-]{36}$/i.test(connectionId) ? { kind, connectionId } : null
}

export function withoutStandingRefusals(current: URLSearchParams): URLSearchParams {
  const params = new URLSearchParams(current)
  dropStanding(params)
  return params
}
