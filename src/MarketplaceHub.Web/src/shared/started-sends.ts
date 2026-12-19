// The jobs this browser was answered with by a price/stock send (the product editor, the bulk platform update, every send
// followed through useJobOutcomeNotice): Çalışanlar asks the server for them too
// (GET /notifications/running-sends?jobIds=…). A price/stock send whose values an automatic job already waits to send gets
// that job back, which the server does not count as a person's send (its trigger stays the system's); naming it here lists it
// for the person who pressed the button until it ends (coordinator, 19 Dec 2026). A job not open, or not a send, is left out
// by the server.
import { scopedStorageKey } from './storage-scope'

const storage = 'rv-started-sends'
// The newest ids kept (the server reads at most 50), each for a day: a send that has not ended by then is İşlem Takibi's.
export const startedSendLimit = 30
export const startedSendKeptMs = 24 * 60 * 60_000
/** Raised when a job is remembered, so Çalışanlar reads the sends again at once. */
export const startedSendsEvent = 'rv-started-sends'

type StartedSend = { id: string; at: number }

function read(now: number): StartedSend[] {
  try {
    const stored = JSON.parse(localStorage.getItem(scopedStorageKey(storage)) ?? '[]') as unknown
    return Array.isArray(stored)
      ? stored.filter((entry): entry is StartedSend => typeof entry?.id === 'string' && typeof entry?.at === 'number' && now - entry.at < startedSendKeptMs)
      : []
  } catch {
    return []
  }
}

/** Notes the jobs a screen started and follows; the newest startedSendLimit are kept. */
export function rememberStartedSends(jobIds: readonly string[], now = Date.now()) {
  const ids = jobIds.filter(id => typeof id === 'string' && id.length > 0)
  if (!ids.length) return
  const kept = read(now).filter(entry => !ids.includes(entry.id))
  try { localStorage.setItem(scopedStorageKey(storage), JSON.stringify([...kept, ...ids.map(id => ({ id, at: now }))].slice(-startedSendLimit))) } catch { /* a full store only loses the listing of a reused job */ }
  if (typeof window !== 'undefined') window.dispatchEvent(new Event(startedSendsEvent))
}

/** The ids remembered within the last day, newest last. */
export function startedSendIds(now = Date.now()): string[] {
  return read(now).map(entry => entry.id)
}

/** The running sends' address with the remembered jobs. */
export function runningSendsPath(ids: readonly string[]) {
  return ids.length ? `/notifications/running-sends?jobIds=${ids.map(encodeURIComponent).join(',')}` : '/notifications/running-sends'
}
