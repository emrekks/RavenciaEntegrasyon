// Background runs (owner, 17 Dec 2026: "arka planda yapsın; bildirimlerde Çalışanlar gibi bir sekme olsun"): work the owner
// started that goes on on the server (a bulk return decision first). The top bar's Çalışanlar button, right of the bell,
// counts and lists the running ones (GET /notifications/background-runs); the run's end comes as the server's own notice ("background-run:{id}"), and this
// browser shows it as a toast only for the runs it started.
import { hubPoll } from './api'
import type { ApiAnswer } from './api/api-answer'
import { queryKeys } from './api/query-keys'
import { scopedStorageKey } from './storage-scope'
// The end notice's key (BackgroundRunPolicy.NoticeKeyPrefix), defined with the server's other notice keys.
import { backgroundRunPrefix } from './notifications'
export { backgroundRunPrefix }

export type BackgroundRun = ApiAnswer<'getNotificationsBackgroundRuns'>[number]
export type BackgroundRunDetail = ApiAnswer<'getNotificationsBackgroundRunsById'>


export const backgroundRunsQuery = {
  queryKey: queryKeys.backgroundRuns(),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<BackgroundRun[]>('/notifications/background-runs', { signal })
}

/** The runs that are going on now; a failed or odd answer (anything but a list) counts none. */
export function runningRunCount(runs: unknown): number {
  return Array.isArray(runs) ? runs.filter((run: Pick<BackgroundRun, 'status'> | null) => run?.status === 'RUNNING').length : 0
}

/** The returns held by a running bulk decision: the returns list marks them "Sırada" and takes no second decision for them. */
export const backgroundRunSubjectsQuery = {
  queryKey: queryKeys.backgroundRuns('subjects'),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<string[]>('/notifications/background-runs/subjects', { signal })
}

export function backgroundRunDetailQuery(runId: string) {
  return {
    queryKey: queryKeys.backgroundRuns('detail', runId),
    queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<BackgroundRunDetail>(`/notifications/background-runs/${runId}`, { signal })
  }
}

/** A run's progress: the items that have their result, of all. */
export function backgroundRunProgress(run: Pick<BackgroundRun, 'total' | 'succeeded' | 'failed' | 'unknown'>) {
  const done = run.succeeded + run.failed + run.unknown
  return { done, total: run.total, percent: run.total > 0 ? Math.round(done / run.total * 100) : 0 }
}

const startedStorage = 'rv-started-background-runs'
const startedLimit = 50
const compact = (runId: string) => runId.replace(/-/gu, '').toLowerCase()

function readStarted(): string[] {
  try {
    const stored = JSON.parse(localStorage.getItem(scopedStorageKey(startedStorage)) ?? '[]') as unknown
    return Array.isArray(stored) ? stored.filter((value): value is string => typeof value === 'string') : []
  } catch {
    return []
  }
}

function writeStarted(ids: readonly string[]) {
  try { localStorage.setItem(scopedStorageKey(startedStorage), JSON.stringify(ids.slice(-startedLimit))) } catch { /* a full store only loses the end toast; the bell keeps the notice */ }
}

/** Notes a run this browser started, so its end notice also comes as a toast here. */
export function rememberStartedRun(runId: string) {
  const id = compact(runId)
  writeStarted([...readStarted().filter(value => value !== id), id])
}

/** Whether the notice (by its id, "background-run:{run}") ends a run this browser started; it is forgotten once asked. */
export function takeStartedRun(noticeId: string): boolean {
  if (!noticeId.startsWith(backgroundRunPrefix)) return false
  const id = compact(noticeId.slice(backgroundRunPrefix.length))
  const started = readStarted()
  if (!started.includes(id)) return false
  writeStarted(started.filter(value => value !== id))
  return true
}
