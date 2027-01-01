// Ayarlar › Veri › Pazaryerleri: several marketplace connections get their Tam Sıfırlama one after the other, with the
// page's own "Verileri sil" confirmation as the gate. The server runs each reset as a job; this follows the job.
import { resendLeftOpen } from '../../shared/idempotency'
import { connectionFullResetRunning, type ConnectionFullResetView } from '../marketplace/connection-data-reset'
import { messageOf } from '../../shared/message-of'

export type BulkResetConnection = { id: string; displayName: string; version: number }
export type BulkResetProgress =
  | { state: 'waiting' }
  | { state: 'running'; label: string | null; percent: number | null }
  | { state: 'done' }
  | { state: 'failed'; message: string }
  // The job was started but its state could not be read, or the start itself got no answer: the reset may be running (or done) on the server.
  | { state: 'unknown'; message: string }

const mayStillRun = 'silme arka planda sürüyor olabilir'
const checkInJobs = ' İşlem Takibi’nden denetleyin.'
export const resetUnwatchedText = `Durum okunamadı; ${mayStillRun}.${checkInJobs}`

// A start whose end is not known: no answer at all (a network error, the panel's own time limit), a server error (the job is
// saved before the answer's counts are read, so a 5xx may follow a queued job) or a repeat of a request that is still open
// (IDEMPOTENCY_IN_PROGRESS / IDEMPOTENCY_RESULT_UNKNOWN), or the client's own resend stopped by the rate limit or the sign-in
// check after a first attempt without an answer (resendLeftOpen). Only a refusal the server wrote (another 4xx) is a reset that did
// not start. The rule of a Fatura Kes request (confirmOutcomeUnknown in invoicing), kept here so that Ayarlar does not load a
// part of Faturalar for it.
function startUnanswered(reason: unknown) {
  const { status, code } = (reason ?? {}) as { status?: unknown; code?: unknown }
  return typeof status !== 'number' || status < 400 || status >= 500 || code === 'IDEMPOTENCY_IN_PROGRESS' || code === 'IDEMPOTENCY_RESULT_UNKNOWN' || resendLeftOpen(reason)
}

// What a connection's full reset removes: the counts of its view; product links name products that are already
// counted (removed) or kept, so they are not added.
export function marketplaceResetCount(view: Pick<ConnectionFullResetView, 'items'> | undefined) {
  return view ? view.items.filter(entry => entry.scope !== 'PRODUCT_LINKS').reduce((sum, entry) => sum + entry.count, 0) : undefined
}

// The total of the receipt: the catalog counts and every chosen connection's count; unknown while one is still loading.
export function marketplaceResetTotal(chosen: string[], counts: Record<string, number | undefined>) {
  let total = 0
  for (const id of chosen) {
    const value = counts[id]
    if (value === undefined) return undefined
    total += value
  }
  return total
}

export function progressText(progress: BulkResetProgress | undefined) {
  if (!progress) return null
  if (progress.state === 'waiting') return 'Sırada bekliyor'
  if (progress.state === 'running') return `${progress.label ?? 'Sıfırlama başlatıldı'}${progress.percent !== null ? ` (%${progress.percent})` : ''}`
  if (progress.state === 'done') return 'Tamamlandı'
  return progress.message
}

export type BulkResetDeps = {
  request: (connection: BulkResetConnection) => Promise<ConnectionFullResetView>
  poll: (connection: BulkResetConnection) => Promise<ConnectionFullResetView>
  sleep: (ms: number) => Promise<void>
  onProgress: (connectionId: string, progress: BulkResetProgress) => void
  isCancelled?: () => boolean
  pollMs?: number
}

// One request at a time, each followed until its job ends. A connection whose reset fails stops the run: whatever
// would follow (the other connections, the catalog cleanup) is left alone; so does one whose start was not answered or
// whose state can no longer be read, reported as unknown rather than failed. Returns whether every reset succeeded.
export async function runMarketplaceResets(connections: BulkResetConnection[], deps: BulkResetDeps) {
  for (const connection of connections) deps.onProgress(connection.id, { state: 'waiting' })
  for (const connection of connections) {
    let outcomeUnknown = false
    try {
      let view: ConnectionFullResetView
      try { view = await deps.request(connection) } catch (reason) { outcomeUnknown = startUnanswered(reason); throw reason }
      const jobId = view.job?.jobId
      if (!jobId) throw new Error('Sıfırlama işi başlatılamadı.')
      for (;;) {
        const job = view.job
        if (job && job.jobId === jobId) {
          if (!connectionFullResetRunning(job.status)) {
            if (job.status === 'SUCCEEDED') { deps.onProgress(connection.id, { state: 'done' }); break }
            throw new Error(job.status === 'CANCELLED' ? 'Sıfırlama iptal edildi.' : `Sıfırlama tamamlanamadı${job.progressLabel ? `: ${job.progressLabel}` : '.'}`)
          }
          deps.onProgress(connection.id, { state: 'running', label: job.progressLabel, percent: job.progressPercent })
        } else deps.onProgress(connection.id, { state: 'running', label: 'Sırada bekliyor', percent: null })
        if (deps.isCancelled?.()) return false
        await deps.sleep(deps.pollMs ?? 2500)
        if (deps.isCancelled?.()) return false
        try { view = await deps.poll(connection) } catch (reason) { outcomeUnknown = true; throw reason }
      }
    } catch (reason) {
      // A read that failed, or a start without an answer, says nothing about the reset itself.
      if (outcomeUnknown) deps.onProgress(connection.id, { state: 'unknown', message: resetUnwatchedText })
      else deps.onProgress(connection.id, { state: 'failed', message: messageOf(reason, 'Sıfırlama tamamlanamadı.') })
      return false
    }
  }
  return true
}

// The server's refusals of the password or the authenticator code on a reset (AuthEndpoints.ReauthenticateForResetAsync).
const reauthRefusalCodes = new Set(['REAUTHENTICATION_REQUIRED', 'REAUTHENTICATION_FAILED', 'SECOND_FACTOR_FAILED'])
export function isReauthRefusal(reason: unknown) {
  const code = (reason as { code?: unknown } | null)?.code
  return reason instanceof Error && typeof code === 'string' && reauthRefusalCodes.has(code)
}

/**
 * What a run that stopped part-way did and did not reset, in one notice. An authenticator code works once, so when a
 * later step of the run is refused for it the person is asked for a fresh code; pressing the button again resets only
 * what is left (the reset ones are taken off the choice). A connection whose start was not answered, or whose
 * job could not be watched, is neither: its reset may still be running.
 */
export function partialResetMessage({ reset, notReset, unwatched = [], panelLeft, reason }: { reset: string[]; notReset: string[]; unwatched?: string[]; panelLeft: boolean; reason: unknown }) {
  const list = (names: string[]) => names.join(', ')
  const left = [...(notReset.length ? [`${list(notReset)} pazaryeri ${notReset.length > 1 ? 'bağlantıları' : 'bağlantısı'}`] : []), ...(panelLeft ? ['seçilen panel verileri'] : [])]
  const done = reset.length ? `${list(reset)} sıfırlandı. ` : ''
  const leftText = left.join(' ve ')
  const notDone = left.length ? `${leftText.charAt(0).toLocaleUpperCase('tr-TR')}${leftText.slice(1)} sıfırlanmadı` : ''
  if (unwatched.length) return `${done}${list(unwatched)} sıfırlamasının durumu okunamadı; ${mayStillRun},${checkInJobs}${notDone ? ` ${notDone}.` : ''}`
  if (isReauthRefusal(reason)) return `${done}${notDone || 'Kalan adım başlatılamadı'}: doğrulama kabul edilmedi. Doğrulama kodu bir kez kullanılabilir; yeni kodu girip Sıfırla'ya yeniden basın, yalnız kalanlar sıfırlanır.`
  const why = reason instanceof Error && reason.message ? reason.message : 'Sıfırlama tamamlanamadı.'
  return `${done}${notDone ? `${notDone}: ` : ''}${why}`
}
