export type SessionState = 'PASSWORD_CHANGE_REQUIRED' | 'MFA_CHALLENGE' | 'ACTIVE' | 'REVOKED'
// hostWorkspace: the installation's own workspace (features/host-workspace).
// twoFactorEnabled and mfaRequired: the panel's reminder for an owner or administrator without an authenticator (MfaReminder).
export type Me = { id: string; email: string; displayName: string; role: string | null; state: SessionState; tenantId: string | null; workspaceName?: string | null; twoFactorEnabled?: boolean; mfaRequired?: boolean; platformAdministrator?: boolean;
  hostWorkspace?: boolean
  /** Set while the installation's administrator looks at this firm's panel (shared/support-view.ts); endsAt: the hour limit, UTC. */
  support?: SupportView | null }
export type TenantOption = { id: string; displayName: string }
import { readSuccessJson } from './read-success-json'
import { noteRead, takeEarlyResponse, touchSessionHint } from '../boot'
import { noteWriteEnded } from './writes'
import { screenAccount } from '../storage-scope'
import { inSupportView, isSupportSetting, supportEndedCode, supportViewOnlyCode, supportViewOnlyTitle, tellViewOnly, type SupportView } from '../support-view'

let csrfToken: string | null = null

// The session ended while the panel was open (idle timeout, revoked elsewhere, server restart). The app registers one
// handler that swaps the workspace for the sign-in screen; every request that hears 401 reports it once.
// elsewhere: the browser is signed in, as another account or in another workspace than this screen shows (screenAccountHeader, below).
// supportEnded: the browser still holds a support session that is over (shared/support-view.ts).
type UnauthorizedHandler = (elsewhere: boolean, supportEnded: boolean) => void
let unauthorizedHandler: UnauthorizedHandler | null = null
export function setUnauthorizedHandler(handler: UnauthorizedHandler | null) {
  unauthorizedHandler = handler
  return () => { if (unauthorizedHandler === handler) unauthorizedHandler = null }
}
// While the Oturum Doldu window is open (D-7) the panel sends nothing to the API: no poll, no read and no write may reach
// it, since another tab may have signed this browser into another account meanwhile. Only the window's own sign-in
// requests (under /auth, through api()) go out; the hold is lifted once the same person is signed in again.
let sessionHold = false
export function setSessionHold(held: boolean) { sessionHold = held }
const sessionHeldError = () => new ApiRequestError('Oturum doldu; yeniden giriş yapın.', 401, 'AUTHENTICATION_REQUIRED')

export function onUnauthorized(code?: string) {
  csrfToken = null
  unauthorizedHandler?.(code === otherAccountCode, code === supportEndedCode)
}

// The browser's tabs share one session cookie. A tab left open as A would go on reading and writing in B's workspace once B signs in
// in another tab, so every request says whose screen it comes from; the server (ScreenAccount) refuses a session of anyone else before
// it reads or writes. The question who is signed in and a new sign-in belong to no screen.
export const screenAccountHeader = 'X-Screen-Account'
export const otherAccountCode = 'SESSION_OF_ANOTHER_ACCOUNT'
const accountlessRequests = new Set(['/api/v1/auth/me', '/api/v1/auth/login', '/api/v1/auth/support/end'])

// In a firm's panel (support view) nothing that writes is sent: refused here in the server's words, and the strip says it.
const supportWrites = new Set(['/support/end', '/logout'])
function refuseInSupport() {
  if (!inSupportView()) return
  tellViewOnly()
  throw new ApiRequestError(supportViewOnlyTitle, 403, supportViewOnlyCode)
}

// Client errors that a repeat of the same request cannot fix: signed out, not allowed, gone, stale version, invalid.
const permanentStatuses = new Set([401, 403, 404, 412, 422])
export function isPermanentRequestError(error: unknown) {
  return error instanceof ApiRequestError && permanentStatuses.has(error.status)
}

// A 401 means "signed out" only when the server says so. A wrong password or code in an authenticator change
// (REAUTHENTICATION_FAILED, SECOND_FACTOR_FAILED) is a 401 too, but the session is still valid and the screen that asked
// shows the error.
const signedOutCodes = new Set(['AUTHENTICATION_REQUIRED', 'MFA_ATTEMPTS_EXCEEDED', otherAccountCode, supportEndedCode])
export function isSignedOutProblem(status: number, code: string | undefined) {
  return status === 401 && (code === undefined || signedOutCodes.has(code))
}

// Automatic polls that should not count as the person using the panel: the server can leave the session's idle clock alone.
export const backgroundPollHeaders = { 'X-Background-Poll': '1' } as const

// The last time the person pressed a key, clicked, touched or scrolled. A poll made right after (opening a page, the first
// fetch of a list) counts as use; a poll on a timer while nobody touches the panel does not, so an open tab still reaches the
// idle sign-out.
const userActiveWindowMs = 60_000
// Opening (or reloading) the panel is the person using it.
let lastUserActivityAt = Date.now()
export function noteUserActivity(at = Date.now()) { lastUserActivityAt = at }
export function isUserRecentlyActive(now = Date.now()) { return now - lastUserActivityAt < userActiveWindowMs }
export function trackUserActivity(target: Pick<Window, 'addEventListener' | 'removeEventListener'> = window) {
  const note = () => noteUserActivity()
  const events = ['pointerdown', 'keydown', 'wheel', 'touchstart'] as const
  events.forEach(name => target.addEventListener(name, note, { capture: true, passive: true }))
  return () => events.forEach(name => target.removeEventListener(name, note, { capture: true }))
}

/** Request options for a query that refetches on an interval: marked as a background poll unless the person was just active. */
export function backgroundPollInit(init?: RequestInit): RequestInit | undefined {
  if (isUserRecentlyActive()) return init
  const headers = new Headers(init?.headers)
  Object.entries(backgroundPollHeaders).forEach(([name, value]) => headers.set(name, value))
  return { ...init, headers }
}

/** hubApi for queries with a refetchInterval (see backgroundPollInit). Every polling query should read through this. */
export function hubPoll<T>(path: string, init?: RequestInit): Promise<T> {
  return hubApi<T>(path, backgroundPollInit(init))
}
// Every fetch of a token sets a new cookie, so several requests renewing at once (a product import sends one per
// store) would each overwrite the cookie the others' tokens match. One renewal is shared, and a request refused with
// a token that was already replaced takes the new one instead of renewing again.
const csrfTimeoutMs = 30_000
let csrfRenewal: Promise<string> | null = null
async function csrf(refusedToken?: string) {
  if (csrfToken && csrfToken !== refusedToken) return csrfToken
  csrfRenewal ??= (async () => {
    // Every write of the tab waits for this one answer, so it may not wait forever; the write itself was not sent.
    const response = await fetch('/api/v1/auth/csrf', { credentials: 'same-origin', cache: 'no-store', signal: AbortSignal.timeout(csrfTimeoutMs) }).catch((error: unknown) => {
      throw (error as { name?: string }).name === 'TimeoutError' ? new ApiRequestError(clientTimeoutMessage, 0, clientTimeoutCode) : error
    })
    if (!response.ok) throw new Error('Güvenlik anahtarı alınamadı.')
    csrfToken = (await response.json() as { token: string }).token
    return csrfToken
  })().finally(() => { csrfRenewal = null })
  return csrfRenewal
}

// A changed password gives this session a new token (AuthEndpoints.ChangePasswordAsync): a read that left with the old one hears 401
// although the session lives. It waits for the change to be answered and is asked once more; the second answer stands (F2-1).
let passwordChange: Promise<void> | undefined
let passwordChanges = 0

async function fetchWithCsrf(url: string, init?: RequestInit, refusedToken?: string): Promise<Response> {
  const method = init?.method?.toUpperCase() ?? 'GET'
  const mutating = !['GET', 'HEAD', 'OPTIONS'].includes(method)
  const headers = new Headers(init?.headers)
  // A plain read may already have its answer: the boot script asked for it while the scripts loaded (shared/boot.ts).
  const pending = method === 'GET' && !init?.body && [...headers.keys()].every(name => name === 'x-background-poll') ? takeEarlyResponse(url, init?.signal) : null
  const early = pending ? await pending : null
  if (early) return early
  const token = mutating ? await csrf(refusedToken) : undefined
  if (token) headers.set('X-CSRF-TOKEN', token)
  const account = accountlessRequests.has(url) ? null : screenAccount()
  if (account) headers.set(screenAccountHeader, account)
  if (init?.body && !(init.body instanceof FormData)) headers.set('Content-Type', 'application/json')
  const changesBefore = passwordChanges
  const sent = fetch(url, { ...init, headers, credentials: 'same-origin' })
  const answered = () => { passwordChanges++ }
  if (url === '/api/v1/auth/change-password') passwordChange = sent.then(answered, answered)
  const response = await sent
  if (response.status === 401 && !mutating) {
    await passwordChange
    if (passwordChanges !== changesBefore) return fetch(url, { ...init, headers, credentials: 'same-origin' })
  }
  if (response.status === 400 && refusedToken === undefined && mutating) {
    const problem = await response.clone().json().catch(() => ({})) as ApiProblem
    if (problem.code === 'REQUEST_VERIFICATION_FAILED' || problem.type?.endsWith('/request-verification')) {
      return fetchWithCsrf(url, init, token ?? '')
    }
  }
  return response
}

/**
 * The panel's own page ("/", a static file) as the server has it now, past every cache (shared/new-build.ts). It is sent without the
 * session, so a look at it from an open tab never keeps an idle session alive; a redirect is an error.
 */
export function fetchPanelShell(): Promise<Response> {
  return fetch('/', { cache: 'no-store', credentials: 'omit', redirect: 'error', signal: AbortSignal.timeout(10_000) })
}

/**
 * The release notes of the build the server runs now, past every cache (the Sürüm Notları window). They are behind the session: only the
 * installation's own workspace gets them (ReleaseNotesEndpoints on the server).
 */
export function fetchReleaseNotes(): Promise<Response> {
  return fetch('/owner/release-notes.json', { cache: 'no-store', credentials: 'same-origin', redirect: 'error', signal: AbortSignal.timeout(10_000) })
}

/** A data file the build emitted under /assets with a content hash (the sales map outlines): no session, the browser's cache kept. */
export function fetchBuildAsset(url: string): Promise<Response> {
  return fetch(url, { credentials: 'omit', redirect: 'error', signal: AbortSignal.timeout(30_000) })
}

export async function api<T>(path: string, init?: RequestInit): Promise<T> {
  if (isWrite(init) && !supportWrites.has(path)) refuseInSupport()
  const response = await fetchWithCsrf(`/api/v1/auth${path}`, init)
  if (!response.ok) {
    if (response.status === 401) csrfToken = null
    const problem = await response.json().catch(() => ({})) as ApiProblem
    // A wrong password is the form's to tell; someone else's session, or a support session that is over, is the app's.
    if (response.status === 401 && (problem.code === otherAccountCode || problem.code === supportEndedCode)) onUnauthorized(problem.code)
    const message = response.status === 401
      ? 'Oturum açılamadı.'
      : response.status === 429
        ? 'Çok fazla istek gönderildi. Kısa süre sonra yeniden deneyin.'
        : problemMessage(problem, response.status)
    throw new ApiRequestError(message, response.status, problem.code, problem.fieldErrors, problem.tenants)
  }
  if (response.status === 204) return undefined as T
  return readSuccessJson<T>(response)
}

export type ApiProblem = { type?: string; title?: string; code?: string; fieldErrors?: Record<string, string[]>; tenants?: TenantOption[] }

// The server words every problem in Turkish (ApiErrorCatalog title); when a reply has no title the raw code is not shown on its own: "İşlem tamamlanamadı (KOD)".
export function problemMessage(problem: ApiProblem, status: number) {
  return problem.title ?? `İşlem tamamlanamadı (${problem.code ?? status}).`
}

export class ApiRequestError extends Error {
  /** The client had already sent this request and got no clear answer (fetchThroughRestart): this refusal tells nothing about that attempt. */
  resent?: true
  constructor(message: string, public readonly status: number, public readonly code?: string, public readonly fieldErrors?: Record<string, string[]>, public readonly tenants?: TenantOption[]) {
    super(message)
    this.name = 'ApiRequestError'
  }
}

/**
 * A read made while nobody has touched the panel for a minute was not asked for by the person: a refetch interval, a
 * realtime invalidation (useOperationsRealtime) or a refetch on focus. Every hubApi GET is marked as a background poll
 * then, whichever helper made it, so no forgotten timer can keep an idle session alive (W1, O6). Writes never are.
 */
export function automaticReadInit(init?: RequestInit): RequestInit | undefined {
  const method = init?.method?.toUpperCase() ?? 'GET'
  return method === 'GET' || method === 'HEAD' ? backgroundPollInit(init) : init
}

// A new version replaces the API in a few seconds; a request that lands in that gap gets 502/503/504 from the proxy (or
// no answer at all) and was never handled. A write carrying an Idempotency-Key is safe to send again, so it is, after
// 2, 4 and 6 seconds; the server answers a repeat of a request it did handle with the first result.
// A 5xx the API wrote itself (application/problem+json, e.g. 502 "Claude görsel dosyası üretmedi") was handled: the
// server holds its key as an unknown outcome and a repeat only gets IDEMPOTENCY_RESULT_UNKNOWN, so it is returned as is.
const restartRetryDelaysMs = [2000, 4000, 6000]
const restartStatuses = new Set([502, 503, 504])
export function isProxyRestartResponse(response: Response) {
  return restartStatuses.has(response.status) && !(response.headers.get('Content-Type') ?? '').toLowerCase().startsWith('application/problem+json')
}
// The first send of this key is still being handled, though its answer was lost on the way.
async function isStillHandled(response: Response) {
  if (response.status !== 409) return false
  const problem = await response.clone().json().catch(() => null) as ApiProblem | null
  return problem?.code === 'IDEMPOTENCY_IN_PROGRESS'
}
// resent: an earlier attempt went out without a clear answer and may have been handled all the same. The rate limit and the
// sign-in check run before the server looks at the key, so a refusal of the repeat does not mean nothing was written.
async function fetchThroughRestart(url: string, init?: RequestInit): Promise<{ response: Response; resent: boolean }> {
  const repeatable = new Headers(init?.headers).has('Idempotency-Key')
  for (let attempt = 0; ; attempt++) {
    const last = !repeatable || attempt >= restartRetryDelaysMs.length
    try {
      const response = await fetchWithCsrf(url, init)
      // A repeat waits for the first send's outcome too, so the person sees what became of it rather than "still running".
      if (last || !(isProxyRestartResponse(response) || (attempt > 0 && await isStillHandled(response)))) return { response, resent: attempt > 0 }
    } catch (error) {
      if (last || !(error instanceof TypeError)) throw error
    }
    await new Promise(resolve => setTimeout(resolve, restartRetryDelaysMs[attempt]))
  }
}

// 409 IDEMPOTENCY_IN_PROGRESS: the first attempt with the same key is still being handled. Not a failure; the person is
// told calmly that the result will show up, and the key is kept (shared/idempotency.ts isStillRunning).
export const stillRunningMessage = 'Bu işlem hâlâ sürüyor; birkaç saniye sonra sonucu listede göreceksiniz.'

/** hubApi's options: fetch's own, and how long the request may wait for its answer. */
export type HubRequestInit = RequestInit & {
  /** Give up after this many ms (default defaultReadTimeoutMs for a read, defaultWriteTimeoutMs for a write; 0: no limit). */
  timeoutMs?: number
  /** A POST that only reads (its question goes in the body; the server marks it WriteReasons.ReadOnly): it is told and counted as a read. */
  read?: boolean
  /** A read of something the address does not open with (a period prefetched or picked): not asked for ahead on the next load (shared/boot.ts). */
  notForNextLoad?: boolean
}

const isWrite = (init: HubRequestInit | undefined) => !init?.read && !['GET', 'HEAD'].includes(init?.method?.toUpperCase() ?? 'GET')

// A request that gets no answer at all (a stuck proxy, a half-open connection) used to wait forever with the screen on
// "yükleniyor" or "Kaydediliyor…". Reads and writes give up after a generous limit, well above the slowest report read
// and the slowest inline write (WEB-ALTYAPI-11). A write that runs out of time is never sent again by the panel:
// stopping the wait does not stop the server, so the person is told the result is unknown and the lists are read again
// (setWriteTimeoutHandler); the idempotency rules in shared/idempotency.ts decide what a resend does (a timeout is not an
// HTTP answer, so a resend may reuse the key and replays the first answer).
export const defaultReadTimeoutMs = 90_000
export const defaultWriteTimeoutMs = 90_000
export const clientTimeoutCode = 'CLIENT_TIMEOUT'
export const clientTimeoutMessage = 'Sunucu zamanında yanıt vermedi. Bağlantınızı kontrol edip yeniden deneyin.'
export const clientWriteTimeoutMessage = 'Sunucu 90 saniye içinde yanıt vermedi; işlemin sonucu bilinmiyor. Liste yenileniyor; yeniden göndermeden önce sonucu kontrol edin.'

// The app registers what a timed-out write triggers: reading the lists again, so the screen shows what the server holds.
type WriteTimeoutHandler = () => void
let writeTimeoutHandler: WriteTimeoutHandler | null = null
export function setWriteTimeoutHandler(handler: WriteTimeoutHandler | null) {
  writeTimeoutHandler = handler
  return () => { if (writeTimeoutHandler === handler) writeTimeoutHandler = null }
}

// The signal a request goes out with: the caller's (TanStack Query's, so a query that left the screen is aborted) joined
// with the request's time limit. Built by hand rather than with AbortSignal.any/timeout, which older Safari lacks.
function requestDeadline(init: HubRequestInit | undefined) {
  const write = isWrite(init)
  const limit = init?.timeoutMs ?? (write ? defaultWriteTimeoutMs : defaultReadTimeoutMs)
  if (!(limit > 0)) return null
  const controller = new AbortController()
  const outer = init?.signal ?? null
  let timedOut = false
  const forward = () => controller.abort(outer?.reason)
  if (outer?.aborted) forward()
  else outer?.addEventListener('abort', forward, { once: true })
  const timer = setTimeout(() => { timedOut = true; controller.abort(new DOMException('İstek süresi doldu.', 'TimeoutError')) }, limit)
  return {
    signal: controller.signal,
    write,
    timedOut: () => timedOut,
    dispose: () => { clearTimeout(timer); outer?.removeEventListener('abort', forward) },
  }
}

export async function hubApi<T>(path: string, init?: HubRequestInit): Promise<T> {
  if (isWrite(init) && !isSupportSetting(init?.method ?? 'GET', path)) refuseInSupport()
  const deadline = requestDeadline(init)
  let requestInit: RequestInit | undefined = init
  if (init && ('timeoutMs' in init || 'read' in init || 'notForNextLoad' in init)) { const { timeoutMs: _timeoutMs, read: _read, notForNextLoad: _notForNextLoad, ...rest } = init; requestInit = rest }
  if (deadline) requestInit = { ...requestInit, signal: deadline.signal }
  if (sessionHold) { deadline?.dispose(); throw sessionHeldError() }
  // The reads an address makes as it opens are asked for at once on its next load (shared/boot.ts).
  if ((init?.method?.toUpperCase() ?? 'GET') === 'GET' && !init?.notForNextLoad) noteRead(`/api/v1${path}`)
  try {
    const { response, resent } = await fetchThroughRestart(`/api/v1${path}`, automaticReadInit(requestInit))
    if (!response.ok) {
      const problem = await response.json().catch(() => ({})) as ApiProblem
      if (isSignedOutProblem(response.status, problem.code)) onUnauthorized(problem.code)
      const message = response.status === 409 && problem.code === 'IDEMPOTENCY_IN_PROGRESS' ? stillRunningMessage : problemMessage(problem, response.status)
      const refusal = new ApiRequestError(message, response.status, problem.code, problem.fieldErrors, problem.tenants)
      if (resent) refusal.resent = true
      throw refusal
    }
    // The person is using the panel and the session answered: the next load may ask for its answers at once. The sign-in's own
    // addresses also answer a session without a workspace, which has nothing to ask for.
    if (isUserRecentlyActive() && !path.startsWith('/auth/')) touchSessionHint()
    if (response.status === 204) return undefined as T
    return await readSuccessJson<T>(response)
  } catch (error) {
    // Status 0: no HTTP answer came (failedWithHttpAnswer is false), so a resend may reuse the request's key.
    if (deadline?.timedOut()) {
      if (!deadline.write) throw new ApiRequestError(clientTimeoutMessage, 0, clientTimeoutCode)
      // A write's result is unknown: the lists are read again, nothing is sent again.
      writeTimeoutHandler?.()
      throw new ApiRequestError(clientWriteTimeoutMessage, 0, clientTimeoutCode)
    }
    throw error
  } finally {
    deadline?.dispose()
    if (isWrite(init)) noteWriteEnded()
  }
}

/** How long a file may take, its download included: a large export is written while the person waits. */
export const fileTimeoutMs = 5 * 60_000

// A file the server writes (an Excel export), refused the way hubApi refuses: its bytes and the name it gives.
export async function hubFile(path: string, init?: RequestInit): Promise<{ blob: Blob; fileName: string | null; headers: Headers }> {
  if (isWrite(init)) refuseInSupport()
  if (sessionHold) throw sessionHeldError()
  const deadline = requestDeadline({ ...init, timeoutMs: fileTimeoutMs })!
  try { return await readFile(path, { ...init, signal: deadline.signal }) } catch (error) {
    throw deadline.timedOut() ? new ApiRequestError(clientTimeoutMessage, 0, clientTimeoutCode) : error
  } finally { deadline.dispose() }
}

async function readFile(path: string, init: RequestInit) {
  const response = await fetchWithCsrf(`/api/v1${path}`, automaticReadInit(init))
  if (!response.ok) {
    const problem = await response.json().catch(() => ({})) as ApiProblem
    if (isSignedOutProblem(response.status, problem.code)) onUnauthorized(problem.code)
    throw new ApiRequestError(problemMessage(problem, response.status), response.status, problem.code, problem.fieldErrors, problem.tenants)
  }
  const disposition = response.headers.get('Content-Disposition') ?? ''
  const name = /filename\*=UTF-8''([^;]+)/i.exec(disposition)?.[1] ?? /filename="?([^";]+)"?/i.exec(disposition)?.[1] ?? null
  return { blob: await response.blob(), fileName: name ? decodeURIComponent(name) : null, headers: response.headers }
}

// Settings answer with the strong ETag "v{version}" and the same version in their envelope; a save sends it back so a
// change made meanwhile in another tab or session is refused (412) instead of overwritten. Version 0 = never saved.
export function settingsIfMatch(version: number | null | undefined): Record<string, string> {
  return version && version > 0 ? { 'If-Match': `"v${version}"` } : {}
}

export type CursorPage<T> = { items: T[]; nextCursor: string | null; hasMore: boolean; totalCount?: number | null }

/**
 * Reads every cursor page. The server still keeps each individual request bounded. The second argument is the page size,
 * or the page size and the query's signal (a query that leaves the screen stops reading further pages).
 */
export async function loadAllPages<T>(path: string, options: number | { limit?: number; signal?: AbortSignal } = {}): Promise<CursorPage<T>> {
  const { limit = 200, signal = undefined } = typeof options === 'number' ? { limit: options, signal: undefined } : options
  const items: T[] = []
  const seenCursors = new Set<string>()
  let after: string | null = null

  while (true) {
    const [basePath, queryString = ''] = path.split('?')
    const params = new URLSearchParams(queryString)
    params.set('limit', String(limit))
    if (after) params.set('after', after)
    else params.delete('after')

    const page = await hubApi<CursorPage<T>>(`${basePath}?${params.toString()}`, signal ? { signal } : undefined)
    items.push(...page.items)
    if (!page.hasMore) return { items, nextCursor: null, hasMore: false }
    if (!page.nextCursor || seenCursors.has(page.nextCursor)) throw new Error('Listenin devam sayfası güvenli biçimde alınamadı.')
    seenCursors.add(page.nextCursor)
    after = page.nextCursor
  }
}
