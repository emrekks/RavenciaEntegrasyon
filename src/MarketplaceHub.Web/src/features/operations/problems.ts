import type { ApiAnswer } from '../../shared/api/api-answer'
import { formatDate } from '../../shared/format-date'
import { jobTitle } from './job-presentation'

// İşlem Takibi › Sorunlar (plan 2 Dec 2026, stages 4 and 5): how a problem record reads in the list (the count is problem-counts.ts).

export type ProblemsPage = ApiAnswer<'getOperationalIssues'>
export type Problem = ProblemsPage['items'][number]
export type ProblemTab = 'open' | 'seen' | 'history'

export const PROBLEM_KINDS = [
  'JOB_FAILED', 'JOB_PARTIAL', 'LISTING_MISSING', 'OFFER_UNSENDABLE', 'SYNC_FAILING', 'READ_STALLED',
  'RECONCILE_STALLED', 'RECONCILE_CAPPED', 'INVOICE_READ_FAILING', 'INVOICE_RESEND_FAILED', 'RECONCILE_OPEN_DIFF', 'STOCK_SHORTFALL',
  'ORDER_LINE_UNMATCHED'
] as const
/** "Diğer": the older writers' open records, listed on request and never counted. */
export const OTHER_KIND = 'OTHER'
/** The marketplace's listings the panel has no product for: information with a list of its own, counted nowhere (owner, 1 Jan 2027). */
export const UNMATCHED_KIND = 'UNMATCHED_LISTING'
/** A record nothing is done on in this list: its writer keeps its state. */
export const isListedOnly = (kind: string) => kind === OTHER_KIND || kind === UNMATCHED_KIND
const KIND_NAMES: Record<string, string> = {
  JOB_FAILED: 'Tamamlanamayan İş',
  JOB_PARTIAL: 'İnceleme Bekleyen İş',
  LISTING_MISSING: 'Bulunamayan İlan',
  OFFER_UNSENDABLE: 'Gönderilemeyen Teklif',
  SYNC_FAILING: 'Okuma Hatası',
  // An active store's new-order read that has not completed for longer than its limit (nothing fails, nothing runs).
  READ_STALLED: 'Duran Sipariş Okuması',
  // A store's stock and price check that paused, was closed while waiting, or stopped completing.
  RECONCILE_STALLED: 'Duran Stok ve Fiyat Kontrolü',
  // A store's hourly check that found more differences than its cap and sent nothing.
  RECONCILE_CAPPED: 'Fark Sınırında Duran Kontrol',
  // The order invoice check's orders it keeps failing to read: one record per store (the orders' own records are "Diğer").
  INVOICE_READ_FAILING: 'Okunamayan Fatura Durumu',
  // A Hepsiburada exchange whose delivered invoice could not be sent again: one record per claim, its subject the order number.
  INVOICE_RESEND_FAILED: 'Yeniden Gönderilemeyen Fatura',
  // The nightly stock and price check's lines that did not close or were not proven: one record per store.
  RECONCILE_OPEN_DIFF: 'Gece Kontrolünde Kapanmayan Fark',
  // An order the panel's stock could not give: one record per model, its subject the model code.
  STOCK_SHORTFALL: 'Stok',
  // A sale whose code no panel variant answers, so nothing left the stock: one record per code of a store, its subject the code.
  ORDER_LINE_UNMATCHED: 'Eşleşmeyen Satış',
  UNMATCHED_LISTING: 'Eşleşmeyen Ürün',
  OTHER: 'Diğer'
}
export const problemKindName = (kind: string) => KIND_NAMES[kind] ?? 'Sorun'

const SYNC_RESOURCES: Record<string, string> = {
  ORDERS_HOT: 'Sipariş Çekimi', ORDERS_RECOVERY: 'Sipariş Geçmişi Taraması', ORDER_LIFECYCLE: 'Açık Sipariş Takibi', ORDER_RECONCILIATION: 'Sipariş Kontrolü',
  ORDER_CARGO_INFO_RECONCILIATION: 'Kargo Bilgisi Takibi', ORDER_INVOICE_RECONCILIATION: 'Fatura Durumu Takibi', RETURNS: 'İade Çekimi', RETURN_LIFECYCLE: 'Açık İade Takibi',
  RETURN_RECONCILIATION: 'İade Kontrolü',
  ORDER_RECONCILE_SHORT: 'Güncel Sipariş Kontrolü',
  ORDER_RECONCILE_DAILY: 'Geniş Sipariş Kontrolü',
  RETURN_RECONCILE_SHORT: 'Güncel İade Kontrolü',
  RETURN_RECONCILE_DAILY: 'Geniş İade Kontrolü',
  QUESTIONS: 'Müşteri Soruları',
  REFERENCE_DATA: 'Kategori ve Marka Listeleri'
}

/** The model code, unless the row says it already (a stock code usually opens with it). */
export const unsaidModelCode = (code: string | null | undefined, ...said: Array<string | null>) =>
  code && !said.some(text => text?.toLocaleUpperCase('tr-TR').includes(code.toLocaleUpperCase('tr-TR'))) ? code : null

/** What the problem is about: the job, the product of a missing listing, or the read that fails. */
export function problemSubject(problem: Pick<Problem, 'kind' | 'subject' | 'productTitle' | 'variantLabel' | 'sku'> & { modelCode?: string | null }) {
  if (problem.kind === 'JOB_FAILED' || problem.kind === 'JOB_PARTIAL') return problem.subject ? jobTitle(problem.subject) : 'Arka Plan İşi'
  if (problem.kind === UNMATCHED_KIND && !problem.sku) return problem.productTitle ?? 'Ürün'
  if (problem.productTitle || problem.kind === 'LISTING_MISSING' || problem.kind === 'OFFER_UNSENDABLE') {
    const model = unsaidModelCode(problem.modelCode, problem.productTitle, problem.sku)
    return [problem.productTitle ?? 'Ürün', model, problem.variantLabel, problem.sku].filter(Boolean).join(', ')
  }
  if (problem.kind === 'SYNC_FAILING') return (problem.subject && SYNC_RESOURCES[problem.subject]) ?? 'Okuma'
  if (problem.kind === 'READ_STALLED') return 'Sipariş Çekimi'
  if (problem.kind === 'INVOICE_READ_FAILING') return 'Sipariş Fatura Kontrolü'
  if (problem.kind.startsWith('RECONCILE_')) return 'Stok ve Fiyat Kontrolü'
  return problem.kind === OTHER_KIND ? 'Operasyon Kaydı' : problem.subject ?? ''
}

/** An open problem this many days old or older says how long it has waited (audit QA-005/QA-006, 6 Dec 2026). */
export const PROBLEM_AGE_DAYS = 3

/** How many and since when: "3 kez · 01.12.2026'den beri" (a reopened problem counts from its reopening); with `now`, an
 * open one older than PROBLEM_AGE_DAYS adds "· 6 gündür açık". */
export function problemSpan(problem: Pick<Problem, 'kind' | 'occurrenceCount' | 'firstSeenAt' | 'reopenedAt'> & { status?: string }, now?: number) {
  const since = problem.reopenedAt ?? problem.firstSeenAt
  const days = now !== undefined && problem.status !== undefined && problem.status !== 'Resolved' ? Math.floor((now - Date.parse(since)) / 86_400_000) : 0
  const age = days >= PROBLEM_AGE_DAYS ? `${days.toLocaleString('tr-TR')} gündür açık` : null
  const count =
    problem.kind === 'SYNC_FAILING'
    ? `art arda ${problem.occurrenceCount.toLocaleString('tr-TR')} kez`
    : problem.kind === 'RECONCILE_OPEN_DIFF' || problem.kind === 'RECONCILE_CAPPED'
    ? `${problem.occurrenceCount.toLocaleString('tr-TR')} teklif`
    : ['LISTING_MISSING', 'OFFER_UNSENDABLE', 'READ_STALLED', 'RECONCILE_STALLED', 'STOCK_SHORTFALL', 'ORDER_LINE_UNMATCHED', OTHER_KIND, UNMATCHED_KIND].includes(problem.kind)
    ? null
    : `${problem.occurrenceCount.toLocaleString('tr-TR')} kez`
  return [count, `${formatDate(since)} tarihinden beri`, age].filter(Boolean).join(', ')
}

/** The row's state word: open (new or reopened), seen, or how it closed. */
export function problemState(problem: Pick<Problem, 'status' | 'acknowledgedAt' | 'reopenedAt' | 'resolutionKind'> & { kind?: string }): { label: string; tone: 'danger' | 'warning' | 'neutral' | 'success' } {
  if (
    problem.status === 'Resolved'
  ) return problem.resolutionKind === 'USER' ? {
    label: 'Çözüldü İşaretlendi',
    tone: 'success'
  } : problem.resolutionKind === 'STALE' ? {
    label: 'Kapandı (Görülmedi)',
    tone: 'neutral'
  } : {
    label: 'Kendiliğinden Kapandı',
    tone: 'success'
  }
  if (problem.kind === UNMATCHED_KIND) return { label: 'Eşleşmedi', tone: 'neutral' }
  if (problem.acknowledgedAt) return { label: 'Görüldü', tone: 'neutral' }
  return problem.reopenedAt ? { label: 'Yeniden Açıldı', tone: 'danger' } : { label: 'Açık', tone: 'warning' }
}
