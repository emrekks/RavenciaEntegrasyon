// Idempotency-Key values. The server replays the stored answer of any finished request (below 500) that comes again
// with the same key and the same body, and refuses the same key with a different body.

/**
 * One id for every request of one user action (Yayınla, Platformlarda Güncelle, a bulk publish), sent as X-Correlation-ID:
 * the jobs it queues share it, so İşlem Takibi shows a model's cards of that send as one row (JobModelGroupPolicy).
 */
export function newSendCorrelationId() {
  return crypto.randomUUID().replace(/-/g, '')
}

export function sendCorrelationHeader(correlationId: string) {
  return { 'X-Correlation-ID': correlationId }
}

/** A fresh key for one attempt; `scope` only helps reading server logs. */
export function newIdempotencyKey(scope?: string) {
  const id = crypto.randomUUID()
  return scope ? `${scope}:${id}` : id
}

// FNV-1a: a short, stable fingerprint of the request body (not a security measure).
function fingerprint(text: string) {
  let hash = 0x811c9dc5
  for (let index = 0; index < text.length; index += 1) {
    hash ^= text.charCodeAt(index)
    hash = Math.imul(hash, 0x01000193)
  }
  return (hash >>> 0).toString(16).padStart(8, '0')
}

/**
 * The same key for the same request on the same record version: a double click or a resend after a lost answer
 * reaches the marketplace once. A new version (after the change went through) or a different body gives a new key.
 */
export function versionedIdempotencyKey(scope: string, id: string, version: number | string, body = '') {
  return `${scope}:${id}:v${version}${body ? `:${fingerprint(body)}` : ''}`
}

// Versioned keys that already received an HTTP answer, mapped to the fresh key that replaces them. The server stores
// every answered key (a 4xx is replayed, a 5xx leaves it UNKNOWN and later uses get 409), so only a resend after a
// network error with no answer may reuse the versioned key. Kept in localStorage so a reload or another tab does not
// send the answered key again and get the old refusal replayed; bounded so it cannot grow without limit.
const answeredVersionedKeyStorage = 'rv-answered-idempotency-keys'
const answeredVersionedKeys = readAnsweredVersionedKeys()
const answeredVersionedKeyLimit = 200

function readAnsweredVersionedKeys() {
  try {
    const stored = JSON.parse(localStorage.getItem(answeredVersionedKeyStorage) ?? '[]') as unknown
    return new Map(Array.isArray(stored) ? stored.filter((pair): pair is [string, string] => Array.isArray(pair) && typeof pair[0] === 'string' && typeof pair[1] === 'string') : [])
  } catch {
    return new Map<string, string>()
  }
}

// What other tabs answered since: a tab that only knew its own list wrote theirs away and saw an old refusal once more.
function takeOtherTabsAnswers() {
  for (const [versionedKey, fresh] of readAnsweredVersionedKeys()) answeredVersionedKeys.set(versionedKey, fresh)
}

function writeAnsweredVersionedKeys() {
  try { localStorage.setItem(answeredVersionedKeyStorage, JSON.stringify([...answeredVersionedKeys])) } catch { /* storage unavailable: the in-memory map still covers this page */ }
}

/**
 * True when the failed request reached the server and got an HTTP answer (any status); false for a network error, an
 * abort, or a read that ran out of time on the panel's side (status 0, CLIENT_TIMEOUT in shared/api/client.ts).
 */
export function failedWithHttpAnswer(error: unknown) {
  const status = (error as { status?: unknown } | null)?.status
  return error instanceof Error && typeof status === 'number' && status > 0
}

/** Title of the information notice shown for a still-running answer. */
export const stillRunningTitle = 'İşlem Sürüyor'

/**
 * True when the server is still working on the same key (409 IDEMPOTENCY_IN_PROGRESS): the first attempt has not
 * finished, so the key must stay. A fresh key would let a third click start the same work a second time.
 */
export function isStillRunning(error: unknown) {
  // Read by shape like failedWithHttpAnswer: tests that mock the API client replace the ApiRequestError class.
  return failedWithHttpAnswer(error) && (error as { status: number }).status === 409 && (error as { code?: unknown }).code === 'IDEMPOTENCY_IN_PROGRESS'
}

// Refusals the server writes before it looks at the key (Program.cs: the rate limit, the session, the role and the two-step gate
// run before IdempotencyMiddleware): nothing is stored under the key and nothing is said about an earlier attempt with it.
const refusedBeforeKeyCodes = new Set(['RATE_LIMITED', 'AUTHENTICATION_REQUIRED', 'SESSION_OF_ANOTHER_ACCOUNT', 'REQUEST_VERIFICATION_FAILED', 'SESSION_STATE_FORBIDDEN', 'MFA_ENROLLMENT_REQUIRED'])
// Without a code the answer is not the API's own: the proxy's, while the API was away.
const proxyStatuses = new Set([401, 429, 502, 503, 504])

/**
 * True when the server's answer belongs to the key, so the next attempt needs a fresh one: it is stored (a 4xx is replayed) or
 * leaves the key unknown (a 5xx of the only attempt). False while the outcome of an attempt with the key may still be open: no HTTP answer, still
 * running, or refused before the key was looked at; and after "done, answer not kept" (isFinishedEarlier). The refusal before the key is what a resend after a lost answer gets when the rate limit
 * or the sign-in check stops it, or a server error does: the first attempt may be written, and a fresh key would do the work a second time.
 */
export function answeredUnderKey(error: unknown) {
  if (!failedWithHttpAnswer(error) || isStillRunning(error) || isFinishedEarlier(error)) return false
  const { status, code, resent } = error as { status: number; code?: string; resent?: boolean }
  if (code === undefined) return !proxyStatuses.has(status)
  // The session check reads the database before the key is looked at: a server error of the client's own resend may come from there.
  // Were the key itself unknown, the next press is told so (409 IDEMPOTENCY_RESULT_UNKNOWN) and only then takes a fresh one.
  if (resent && status >= 500) return false
  // PERMISSION_DENIED is written by the role gate and by endpoints alike: on the client's own resend it says nothing certain.
  return !refusedBeforeKeyCodes.has(code) && !(resent && code === 'PERMISSION_DENIED')
}

/** True when the client's own resend was refused before the key was looked at: the first attempt may have been done all the same. */
export function resendLeftOpen(error: unknown) {
  return (error as { resent?: unknown } | null)?.resent === true && !answeredUnderKey(error) && !isFinishedEarlier(error)
}

/** Title of the information notice shown for a finished action whose answer cannot be shown again. */
export const finishedEarlierTitle = 'İşlem Tamamlandı'

const finishedCodes = ['IDEMPOTENCY_RESPONSE_NOT_KEPT', 'IDEMPOTENCY_RESPONSE_WITHHELD']

/**
 * True when the server says the action under this key is done but its answer cannot be sent again (409, not kept or shown
 * once). It is no refusal: it is told as done, and the key stays, because a fresh key would do the same work a second time.
 */
export function isFinishedEarlier(error: unknown) {
  return failedWithHttpAnswer(error) && (error as { status: number }).status === 409 && finishedCodes.includes(String((error as { code?: unknown }).code))
}

/** The key for the next attempt of a versioned request: the versioned key until the server answered it with an error. */
export function idempotencyKeyForAttempt(versionedKey: string) {
  takeOtherTabsAnswers()
  return answeredVersionedKeys.get(versionedKey) ?? versionedKey
}

/**
 * Sends a versioned request with the right key for this attempt. A double click or a resend after a lost answer
 * (network error, no HTTP answer), "still running" (409 IDEMPOTENCY_IN_PROGRESS), "done, answer not kept" (isFinishedEarlier) or a
 * refusal written before the key was looked at (answeredUnderKey) reuses the key; after any other HTTP error the next attempt gets a fresh key, so a stored
 * 4xx is not replayed and a 5xx cannot lock the action behind 409 IDEMPOTENCY_RESULT_UNKNOWN for 24 hours. After a
 * success the key in use is kept, so a repeat on the same version replays the success instead of acting twice.
 */
export async function sendWithVersionedIdempotencyKey<T>(versionedKey: string, send: (key: string) => Promise<T>): Promise<T> {
  const key = idempotencyKeyForAttempt(versionedKey)
  try {
    return await send(key)
  } catch (error) {
    if (answeredUnderKey(error)) {
      takeOtherTabsAnswers()
      answeredVersionedKeys.delete(versionedKey)
      answeredVersionedKeys.set(versionedKey, newIdempotencyKey(versionedKey.split(':')[0] || undefined))
      while (answeredVersionedKeys.size > answeredVersionedKeyLimit) {
        const oldest = answeredVersionedKeys.keys().next().value
        if (oldest === undefined) break
        answeredVersionedKeys.delete(oldest)
      }
      writeAnsweredVersionedKeys()
    }
    throw error
  }
}

/**
 * A window's submit (scan O-5, 1 Dec 2026): one opening of the window (windowId) and this body keep one key while no HTTP
 * answer came, so a double click or a resend after a lost answer starts it once; a changed body (the user changed a choice)
 * is a new key, and after a refusal the next press gets a fresh key, so the stored 4xx is not replayed for 24 hours.
 */
export function sendWindowRequest<T>(scope: string, windowId: string, body: string, send: (key: string) => Promise<T>): Promise<T> {
  return sendWithVersionedIdempotencyKey(versionedIdempotencyKey(scope, windowId, 1, body), send)
}

/** Test hook: forgets which versioned keys were answered. */
export function resetAnsweredIdempotencyKeys() {
  answeredVersionedKeys.clear()
  writeAnsweredVersionedKeys()
}
