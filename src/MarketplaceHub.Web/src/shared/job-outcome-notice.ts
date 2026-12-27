import { useMemo } from 'react'
import { useToastStack } from './components/toast-stack-context'
import { followJobOutcomes, outcomeTarget, type FollowOptions, type FollowedJob, type JobOutcomeFeedback } from './job-outcome'
import { appendNotification, settledSendJobs, type NotificationContext, type NotificationInput } from './notifications'
import { rememberStartedSends } from './started-sends'
import { readRunsSoon } from './background-runs'

/** How a followed result is shown: a toast in the shell's column (no owner, so it outlives the screen) and its notification. */
export function jobOutcomeToast(feedback: JobOutcomeFeedback, interim: boolean) {
  return {
    kind: feedback.kind,
    title: feedback.title,
    message: feedback.lines.join(' '),
    lines: feedback.lines,
    // A failure stays until it is read; a running or finished transfer closes by itself.
    durationMs: feedback.kind === 'error' ? undefined : interim ? 8000 : 6000
  } as const
}

/** A followed job's final result (not a "still running" note, not a plain info) is kept in the notification history. */
export function recordsJobOutcome(kind: JobOutcomeFeedback['kind'], interim: boolean, unconfirmed?: boolean): true | undefined {
  // A result nobody learnt is final though it reads as information.
  return !interim && (kind !== 'info' || unconfirmed) ? true : undefined
}

/**
 * A followed result as a screen's notice (Toplu Yayın, Toplu Güncelleme). An interim one ("Kısmen Aktarıldı" while jobs
 * still run) says record: false, so only the final result is kept and the history gets one entry, not two.
 */
export function followedOutcomeNotice(outcome: JobOutcomeFeedback, interim: boolean, jobs: readonly FollowedJob[] = []) {
  return {
    title: outcome.title,
    message: outcome.lines.join(' '),
    lines: outcome.lines,
    kind: outcome.kind,
    persistent: outcome.kind === 'error',
    record: interim ? false : recordsJobOutcome(outcome.kind, false, outcome.unconfirmed),
    // A settled result names the sends it tells, so the server does not tell them a second time (owner, 20 Dec 2026).
    settledJobIds: settledSendJobs(jobs, !interim && outcome.settled)
  }
}

/**
 * The notification of a followed result. A final result (aktarıldı, Kısmen Aktarıldı, İnceleme Bekliyor, aktarılamadı)
 * is kept in the history whatever its wording; a "still running" note stays a toast.
 */
export function jobOutcomeNotification(feedback: JobOutcomeFeedback, interim: boolean, jobs: readonly FollowedJob[], context: NotificationContext = {}): NotificationInput {
  const toast = jobOutcomeToast(feedback, interim)
  return {
    ...context,
    title: toast.title,
    message: toast.message,
    kind: toast.kind,
    jobId: jobs.length === 1 ? jobs[0].jobId : context.jobId,
    settledJobIds: settledSendJobs(jobs, !interim && feedback.settled) ?? context.settledJobIds,
    record: recordsJobOutcome(feedback.kind, interim, feedback.unconfirmed)
  }
}

/**
 * A followed send's "still running" note (owner, 19 Dec 2026: "çalışanlarda olduğu için bunlar gereksiz oldu artık"): a send
 * the top bar's Çalışanlar lists (a product's publication or update, a price/stock send, a sale status change; listInCalisanlar)
 * shows nothing while it runs. A result is shown as before, one that comes while other jobs still run too ("Kısmen
 * Aktarıldı", a refusal).
 */
export function isRunningNote(feedback: JobOutcomeFeedback, interim: boolean) {
  return interim && !feedback.settled && feedback.kind === 'info'
}

/**
 * An invoice's submission or delivery the owner started: the server follows it as a run (InvoiceRunPolicy), so Çalışanlar lists it
 * and the bell gets the server's one notice; what the followed job says stays on screen.
 */
export const invoiceRunFollow = { listedInCalisanlar: true, invoiceRun: true } as const

const noOptions = {}

/** Lists the followed sends in Çalışanlar at once: its count goes up as the send starts (shared/started-sends.ts). */
export function listInCalisanlar(jobs: readonly FollowedJob[]) {
  rememberStartedSends(jobs.map(job => job.jobId))
}

/**
 * Follows jobs a screen started (a store-wide price-stock push, a sale status change, an invoice resend) to their
 * real result: the screen first says the transfer started, this then says aktarıldı / aktarılamadı with the reason, or
 * that it is still running. The result goes to the notification center too, so it reaches the owner after leaving.
 */
export function useJobOutcomeNotice(defaults: FollowOptions & { listedInCalisanlar?: boolean; invoiceRun?: boolean } = noOptions) {
  const stack = useToastStack()
  return useMemo(() => (jobs: readonly FollowedJob[], context: NotificationContext = {}, options: typeof defaults = defaults) => {
    if (!jobs.length) return
    // Çalışanlar lists them while they run, an automatic job a send got back too (shared/started-sends.ts).
    listInCalisanlar(jobs)
    if (options.invoiceRun) readRunsSoon()
    void followJobOutcomes(jobs, outcomeTarget(jobs), (feedback, interim) => {
      // A send Çalışanlar lists says nothing while it runs (isRunningNote); an invoice job still does.
      if (options.listedInCalisanlar && isRunningNote(feedback, interim)) return
      appendNotification({ ...jobOutcomeNotification(feedback, interim, jobs, context), toastOnly: options.invoiceRun })
      stack.show(jobOutcomeToast(feedback, interim))
    }, options)
  }, [stack, defaults])
}
