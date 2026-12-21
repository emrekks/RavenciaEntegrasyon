// İşlem Takibi's "Görüldü" actions (owner, 21 Dec 2026, from live: "işaretli feedbacki yok ve toplu görüldü
// işaretlenmiyor"): a row's, a model group's or the drawer's mark and its Geri Al, shown at once and confirmed by a toast
// with Geri Al, and "Tümü Görüldü", the server's mark of every unseen failure the list's filters hold.
import { useMutation, useQueryClient } from '@tanstack/react-query'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { useConfirmDialog } from '../../shared/components'
import { newIdempotencyKey } from '../../shared/idempotency'
import { notificationError, type NotificationContext } from '../../shared/notifications'
import type { ToastAction } from '../../shared/toast-stack'
import { isSeenFailure, isUnseenFailure, readJobAlertsInBell, withCountsMoved, withJobMark } from './job-acknowledgement'
import { rowJobs } from './job-model-rows'
import { jobTitle } from './job-presentation'
import type { JobAckActions } from './JobModelGroupRows'

/** The page's toast: its message, tone, the bell entry's context and an optional button (the "Görüldü" toast's Geri Al). */
export type JobsFeedback = { message: string; tone: 'success' | 'danger' | 'info' | 'warning'; context?: NotificationContext; action?: ToastAction }

type AckJob = { id: string; status: string; jobType: string; marketplace: string; resource?: string | null; acknowledgedAt?: string | null; modelGroup?: { cards: ReadonlyArray<{ job: unknown }> } | null }
type CountRow = { status: string; jobType: string; count: number; acknowledged?: boolean }

type Options = {
  /** Who marks: the optimistic row names them until the server answers. */
  userName: string | null
  allowed: boolean
  /** The counts query's key parts (the period and the platforms), so the Hata count moves at once. */
  timeRange: string
  platform: string | null
  /** The list's own filters as /jobs/page reads them, for "Tümü Görüldü". */
  matchingQuery: string
  /** The rows the list holds now (read when a mark starts). */
  rows: () => readonly AckJob[]
  setFeedback: (feedback: JobsFeedback) => void
}

export function useJobAcknowledgement({ userName, allowed, timeRange, platform, matchingQuery, rows, setFeedback }: Options) {
  const client = useQueryClient()
  // After a mark: the list, the counts, Genel Bakış's matrix and the marked jobs' details read the server again.
  const refresh = (ids: readonly string[]) => Promise.all([client.invalidateQueries({ queryKey: queryKeys.jobs() }), client.invalidateQueries({ queryKey: queryKeys.dashboard('integration-matrix') }),
    ...ids.map(id => client.invalidateQueries({ queryKey: queryKeys.job(id) }))])
  const jobs = () => rows().flatMap(row => rowJobs(row))
  const failed = (title: string, error: unknown, fallback: string) => {
    const failure = notificationError(error, fallback)
    setFeedback({ message: failure.message, tone: 'danger', context: { title, code: failure.code, operation: 'İşlem Takibi' } })
  }

  // The row turns to its seen state and the Hata count moves at once; a refused request puts the server's state back.
  const acknowledge = useMutation({
    mutationFn: ({ ids, clear }: { ids: string[]; clear: boolean }) => hubApi<ApiAnswer<'postJobsAcknowledgements'> | ApiAnswer<'postJobsAcknowledgementsClear'>>(
      clear ? '/jobs/acknowledgements/clear' : '/jobs/acknowledgements', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(clear ? 'job-ack-clear' : 'job-ack') }, body: JSON.stringify({ jobIds: ids }) }),
    onMutate: async ({ ids, clear }) => {
      await client.cancelQueries({ queryKey: queryKeys.jobs() })
      const known = new Map(jobs().map(job => [job.id, job]))
      const moved = ids.map(id => known.get(id)).filter((job): job is AckJob => Boolean(job) && (clear ? isSeenFailure(job!) : isUnseenFailure(job!)))
      const mark = clear ? null : { at: new Date().toISOString(), by: userName }
      client.setQueriesData({ queryKey: queryKeys.jobs() }, (data: unknown) => Array.isArray(data) ? data : withJobMark(data, ids, mark))
      client.setQueryData<CountRow[]>(queryKeys.jobs('counts', timeRange, platform), counts => counts ? withCountsMoved(counts, moved, !clear) : counts)
      for (const id of ids) client.setQueryData(queryKeys.job(id), (data: unknown) => withJobMark(data, [id], mark))
    },
    onSuccess: async (result, { ids, clear }) => {
      if (!clear) readJobAlertsInBell(ids)
      const one = ids.length === 1 ? jobs().find(job => job.id === ids[0]) : undefined
      const what = one ? jobTitle(one.jobType, one.marketplace, one.resource) : `${ids.length} iş`
      const marked = 'marked' in result ? result.marked : 0
      const context = { title: clear ? 'İşaret Kaldırıldı' : 'Görüldü Olarak İşaretlendi', operation: 'İşlem Takibi' }
      setFeedback(clear
        ? { message: `${what}: görüldü işareti kaldırıldı, hata yeniden sayılır.`, tone: 'info', context }
        : { message: marked === 0 ? `${what} zaten görüldü olarak işaretliydi.` : `${what} görüldü olarak işaretlendi. İş değişmez ve listede kalır; hata sayımından çıkar.`, tone: 'success', context,
          action: { label: 'Geri Al', run: () => acknowledge.mutate({ ids, clear: true }) } })
      await refresh(ids)
    },
    onError: async (error, { ids, clear }) => {
      failed(clear ? 'İşaret Kaldırılamadı' : 'İşaretlenemedi', error, clear ? 'İşaret kaldırılamadı.' : 'İşler görüldü olarak işaretlenemedi.')
      await refresh(ids)
    }
  })

  // "Tümü Görüldü": the server marks in batches; the answer says how many. Asked first, like the page's other actions.
  const [confirmBulk, confirmBulkDialog] = useConfirmDialog()
  const acknowledgeMatching = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postJobsAcknowledgementsMatching'>>(`/jobs/acknowledgements/matching${matchingQuery}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('job-ack-matching') } }),
    onSuccess: async result => {
      const context = { title: result.marked === 0 ? 'İşaretlenecek Hata Yok' : 'Görüldü Olarak İşaretlendi', operation: 'İşlem Takibi' }
      setFeedback(result.marked === 0
        ? { message: 'Bu filtrelerde görülmemiş hata kalmadı.', tone: 'info', context }
        : { message: `${result.marked.toLocaleString('tr-TR')} hata görüldü olarak işaretlendi.${result.more ? ' Kalanlar için yeniden basın.' : ''} İşler değişmez ve listede kalır.`, tone: 'success', context })
      await refresh([])
    },
    onError: error => failed('İşaretlenemedi', error, 'Hatalar görüldü olarak işaretlenemedi.')
  })
  const markMatching = async (count: number) => {
    const accepted = await confirmBulk({ title: 'Hatalar Görüldü Olarak İşaretlensin mi?', confirmLabel: 'Görüldü İşaretle',
      message: `Seçili filtrelerdeki ${count.toLocaleString('tr-TR')} görülmemiş hata görüldü olarak işaretlenir. İşler değişmez ve listede kalır; hata sayımından çıkar. Tek tek Geri Al ile geri alınabilir.` })
    if (accepted) acknowledgeMatching.mutate()
  }

  const ackActions: JobAckActions = { allowed, pending: acknowledge.isPending || acknowledgeMatching.isPending,
    onMark: ids => acknowledge.mutate({ ids, clear: false }), onClear: ids => acknowledge.mutate({ ids, clear: true }) }
  return { ackActions, markMatching, confirmBulkDialog }
}
