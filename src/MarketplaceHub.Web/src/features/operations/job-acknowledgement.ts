// İşlem Takibi › "Görüldü Olarak İşaretle" (owner, 1 Dec 2026): a failed job (dead, blocked, awaiting review) the owner has
// seen. The job itself never changes and stays listed; the mark only takes it out of "Görülmemiş Hatalar", the Hata count
// and Genel Bakış's Entegrasyon Durumu (server: JobAcknowledgements). A model group's row marks all its unseen failed cards.
import { formatIstanbul } from '../../shared/format-date'
import { jobAlertPrefix, markNotificationRead, readNotificationHistory } from '../../shared/notifications'

/** A marked job notifies no more: this browser's bell reads its job alert at once (the server already read its row,
 * which other browsers pick up with the next notice pull). */
export function readJobAlertsInBell(jobIds: readonly string[]) {
  const hrefs = new Set(jobIds.map(id => `/jobs?ara=${id}`))
  for (const notification of readNotificationHistory())
    if (!notification.read && notification.id.startsWith(jobAlertPrefix) && notification.href && hrefs.has(notification.href)) markNotificationRead(notification.id, { local: true })
}

type AckState = { id: string; status: string; acknowledgedAt?: string | null; acknowledgedBy?: string | null }

const failedStatuses: ReadonlySet<string> = new Set(['BLOCKED', 'MANUAL_REVIEW', 'DEAD'])

/** A failed final state (dead, blocked, awaiting review): the statuses a mark is for. */
export const isFailedStatus = (status: string) => failedStatuses.has(status)

/** A job that can be marked as seen: one in a failed final state. */
export const isAcknowledgeable = (job: AckState) => failedStatuses.has(job.status)

/** A failed job nobody marked as seen yet. */
export const isUnseenFailure = (job: AckState) => isAcknowledgeable(job) && !job.acknowledgedAt

/** "Görüldü · Emre Kaya, 01.12.2026 10:05": who marked the job and when. */
export function acknowledgedTitle(job: AckState) {
  if (!job.acknowledgedAt) return ''
  const when = formatIstanbul(job.acknowledgedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
  return `Görüldü: ${job.acknowledgedBy ? `${job.acknowledgedBy}, ` : ''}${when}`
}

/** A group's cards to mark (its unseen failures) and to take back (its marked ones). */
export function groupAcknowledgement(jobs: readonly AckState[]) {
  return {
    unseen: jobs.filter(isUnseenFailure).map(job => job.id),
    seen: jobs.filter(job => isAcknowledgeable(job) && job.acknowledgedAt).map(job => job.id)
  }
}

/** The Hata count above the list: the unseen failures, and the seen ones apart (counts carry `acknowledged`). */
export function errorCounts(rows: ReadonlyArray<{ status: string; count: number; acknowledged?: boolean }>) {
  let unseen = 0
  let seen = 0
  for (const row of rows) {
    if (!failedStatuses.has(row.status)) continue
    if (row.acknowledged) seen += row.count
    else unseen += row.count
  }
  return { unseen, seen }
}

/** "21.12 03:59, Ravencia Admin": the seen row's short line (when, then who; a narrow cell cuts the name, the title has it all). */
export function acknowledgedLine(job: AckState) {
  if (!job.acknowledgedAt) return ''
  // The title's date without its year ("21.12.2026 03:59" → "21.12 03:59"; a month-day format alone writes 21/12).
  const when = formatIstanbul(job.acknowledgedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' }).replace(/\.\d{4}/, '')
  return job.acknowledgedBy ? `${when}, ${job.acknowledgedBy}` : when
}

/** A failed job carrying a holding mark: the "Görülenleri Gizle" switch leaves it out of the list. */
export const isSeenFailure = (job: AckState) => isAcknowledgeable(job) && Boolean(job.acknowledgedAt)

// The mark shown at once, before the server answers (owner, 21 Dec 2026: "işaretli feedbacki yok"): the cached list
// pages, a looked-up page and a job's detail get the mark (or lose it), and the Hata count moves the jobs between its
// unseen and seen parts. The refetch that follows puts the server's own answer in their place.
export type AckMark = { at: string; by: string | null } | null

type AckJob = AckState & { modelGroup?: { cards: Array<{ job: AckState }> } | null }

function withMarkOnJob<Job extends AckState>(job: Job, ids: ReadonlySet<string>, mark: AckMark): Job {
  if (!ids.has(job.id) || !isAcknowledgeable(job)) return job
  return { ...job, acknowledgedAt: mark?.at ?? null, acknowledgedBy: mark ? mark.by : null }
}

function withMarkOnRow<Row extends AckJob>(row: Row, ids: ReadonlySet<string>, mark: AckMark): Row {
  const marked = withMarkOnJob(row, ids, mark)
  if (!row.modelGroup) return marked
  return { ...marked, modelGroup: { ...row.modelGroup, cards: row.modelGroup.cards.map(card => ({ ...card, job: withMarkOnJob(card.job, ids, mark) })) } }
}

/** A cached page (`{ items }`), an infinite list (`{ pages }`) or a job detail (`{ job }`) with the jobs marked or cleared. */
export function withJobMark<Data>(data: Data, jobIds: readonly string[], mark: AckMark): Data {
  if (!data || typeof data !== 'object') return data
  const ids = new Set(jobIds)
  const value = data as { pages?: Array<{ items: AckJob[] }>; items?: AckJob[]; job?: AckJob }
  if (Array.isArray(value.pages)) return { ...data, pages: value.pages.map(page => ({ ...page, items: page.items.map(row => withMarkOnRow(row, ids, mark)) })) }
  if (Array.isArray(value.items)) return { ...data, items: value.items.map(row => withMarkOnRow(row, ids, mark)) }
  if (value.job && typeof value.job === 'object') return { ...data, job: withMarkOnJob(value.job, ids, mark) }
  return data
}

type CountRow = { status: string; jobType: string; count: number; acknowledged?: boolean }

/** The status counts with the given failed jobs moved to the seen part (toSeen) or back to the unseen one. */
export function withCountsMoved<Row extends CountRow>(rows: readonly Row[], jobs: ReadonlyArray<{ status: string; jobType: string }>, toSeen: boolean): Row[] {
  const next = rows.map(row => ({ ...row }))
  for (const job of jobs) {
    if (!failedStatuses.has(job.status)) continue
    const from = next.find(row => row.status === job.status && row.jobType === job.jobType && Boolean(row.acknowledged) === !toSeen && row.count > 0)
    if (!from) continue
    from.count -= 1
    const to = next.find(row => row.status === job.status && row.jobType === job.jobType && Boolean(row.acknowledged) === toSeen)
    if (to) to.count += 1
    else next.push({ ...from, count: 1, acknowledged: toSeen })
  }
  return next.filter(row => row.count > 0)
}

/** The unseen failures "Tümü Görüldü" would mark: those the server's filters hold (the tab's job types, the status filter
 * or the status chips), from the same counts as the Hata number. None while a search narrows the list in the browser only:
 * the button would mark more than is shown. */
export function bulkSeenCount(rows: readonly CountRow[], matchesCategory: (jobType: string) => boolean, filters: { search: string; status: string; chips: readonly string[] }) {
  if (filters.search.trim()) return 0
  return rows.reduce((total, row) => {
    if (row.acknowledged || !failedStatuses.has(row.status) || !matchesCategory(row.jobType)) return total
    if (filters.status ? row.status !== filters.status : filters.chips.length > 0 && !filters.chips.includes('error')) return total
    return total + row.count
  }, 0)
}
