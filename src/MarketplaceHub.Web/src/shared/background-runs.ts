// Background runs (owner, 17 Dec 2026: "arka planda yapsın; bildirimlerde Çalışanlar gibi bir sekme olsun"): work the owner
// started that goes on on the server (a bulk return decision first). The top bar's Çalışanlar button, right of the bell,
// counts and lists the running ones (GET /notifications/background-runs); a run leaves it as it ends, and its end comes as the server's own notice
// ("background-run:{id}"), which this browser shows as a toast only for the runs it started.
import { hubPoll } from './api'
import type { ApiAnswer } from './api/api-answer'
import { queryKeys } from './api/query-keys'
import { scopedStorageKey } from './storage-scope'
import { runningSendsPath, startedSendIds } from './started-sends'
// The end notice's key (BackgroundRunPolicy.NoticeKeyPrefix), defined with the server's other notice keys.
import { backgroundRunPrefix } from './notifications'
export { backgroundRunPrefix }

export type BackgroundRun = ApiAnswer<'getNotificationsBackgroundRuns'>[number]
export type BackgroundRunDetail = ApiAnswer<'getNotificationsBackgroundRunsById'>

/** Fired when a screen started a run: the Çalışanlar button reads the runs again. */
export const startedRunsEvent = 'ravencia:runs-started'
/**
 * An invoice press is answered only after its first invoices ran, while its row exists as soon as they are queued: the runs are read
 * a moment after the press, and once more. Called with the answer it is the same.
 */
export function readRunsSoon() {
  for (const delay of [1_500, 6_000]) window.setTimeout(() => window.dispatchEvent(new Event(startedRunsEvent)), delay)
}

/** A run of invoices (InvoiceRunPolicy): the owner's confirmation or resend, followed to the marketplace. */
export const isInvoiceRun = (run: Pick<BackgroundRun, 'kind'>) => run.kind === 'INVOICE_ISSUE' || run.kind === 'INVOICE_DELIVERY'

export const backgroundRunsQuery = {
  queryKey: queryKeys.backgroundRuns(),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<BackgroundRun[]>('/notifications/background-runs', { signal })
}

export type RunningSend = ApiAnswer<'getNotificationsRunningSends'>[number]

/**
 * The marketplace sends a person started that have not ended (owner, 19 Dec 2026: a product's publication, update or picture
 * send, a "Stok ve Fiyatı Gönder", a "Satışa Aç / Kapat"; GET /notifications/running-sends, RunningSendPolicy), with the jobs
 * this browser's screens follow (an automatic job a send got back: shared/started-sends.ts). Under the jobs root: a job's
 * change announced in realtime reads them again, and so does any refresh of the job screens.
 */
export const runningSendsQuery = {
  queryKey: queryKeys.jobs('running-sends'),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<RunningSend[]>(runningSendsPath(startedSendIds()), { signal })
}

/** The sends listed; a failed or odd answer (anything but a list) is none. */
export function runningSendList(sends: unknown): readonly RunningSend[] {
  return Array.isArray(sends) ? sends.filter((send): send is RunningSend => typeof send === 'object' && send !== null && typeof (send as RunningSend).key === 'string') : []
}

/**
 * The runs that are going on now (owner, 20 Dec 2026: a run that ended leaves Çalışanlar at once, its result is the bell's
 * notice); a failed or odd answer (anything but a list) is none.
 */
export function runningRuns(runs: unknown): readonly BackgroundRun[] {
  return Array.isArray(runs) ? runs.filter((run: BackgroundRun | null): run is BackgroundRun => run?.status === 'RUNNING') : []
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
