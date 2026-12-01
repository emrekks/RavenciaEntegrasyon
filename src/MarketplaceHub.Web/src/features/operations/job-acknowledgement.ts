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

/** A job that can be marked as seen: one in a failed final state. */
export const isAcknowledgeable = (job: AckState) => failedStatuses.has(job.status)

/** A failed job nobody marked as seen yet. */
export const isUnseenFailure = (job: AckState) => isAcknowledgeable(job) && !job.acknowledgedAt

/** "Görüldü · Emre Kaya, 01.12.2026 10:05": who marked the job and when. */
export function acknowledgedTitle(job: AckState) {
  if (!job.acknowledgedAt) return ''
  const when = formatIstanbul(job.acknowledgedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })
  return `Görüldü · ${job.acknowledgedBy ? `${job.acknowledgedBy}, ` : ''}${when}`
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
