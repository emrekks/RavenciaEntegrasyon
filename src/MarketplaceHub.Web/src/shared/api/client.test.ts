import { afterEach, describe, expect, it, vi } from 'vitest'
import { api, ApiRequestError, backgroundPollInit, clientTimeoutCode, clientTimeoutMessage, fileTimeoutMs, hubApi, hubFile, hubPoll, onUnauthorized, isPermanentRequestError, isSignedOutProblem, isUserRecentlyActive, noteUserActivity, setUnauthorizedHandler, stillRunningMessage, trackUserActivity } from './client'
import { setStorageScope } from '../storage-scope'

const respond = (status: number, body: unknown = {}) => vi.fn(async () => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }))

afterEach(() => { vi.unstubAllGlobals() })

// The independent trial (29 Dec 2026): a tab left open as A read and wrote in B's workspace after B signed in in another tab.
describe('the account on the screen', () => {
  const sentAs = (fetchMock: ReturnType<typeof respond>) => (fetchMock.mock.calls as unknown as Array<[string, RequestInit?]>).map(([url, init]) => [url, new Headers(init?.headers).get('X-Screen-Account')])
  afterEach(() => setStorageScope(null, null))

  it('goes with every read, write and file, and with neither the sign-in nor the question who is signed in', async () => {
    const fetchMock = respond(200, { token: 't' })
    vi.stubGlobal('fetch', fetchMock)
    onUnauthorized()
    await hubApi('/before')
    setStorageScope('tenant-a', 'user-a')
    await hubApi('/orders')
    await hubApi('/settings/shipping-label', { method: 'PUT', body: '{}' })
    await hubFile('/reports/export')
    await api('/logout', { method: 'POST' })
    await api('/me')
    await api('/login', { method: 'POST', body: '{}' })
    await api('/mfa/challenge', { method: 'POST', body: '{}' })
    // A sign-in step (a password to change, an invitation) has no workspace yet: it names the person.
    setStorageScope(null, 'user-a')
    await api('/logout', { method: 'POST' })
    const own = 'tenant-a:user-a'
    expect(sentAs(fetchMock)).toEqual([['/api/v1/before', null], ['/api/v1/orders', own], ['/api/v1/auth/csrf', null], ['/api/v1/settings/shipping-label', own], ['/api/v1/reports/export', own],
      ['/api/v1/auth/logout', own], ['/api/v1/auth/me', null], ['/api/v1/auth/login', null], ['/api/v1/auth/mfa/challenge', own], ['/api/v1/auth/logout', ':user-a']])
  })

  it('tells the app that the browser is signed in as someone else, and never sends the write again', async () => {
    const fetchMock = respond(401, { code: 'SESSION_OF_ANOTHER_ACCOUNT', title: 'Başka hesap.' })
    fetchMock.mockImplementationOnce(async () => new Response(JSON.stringify({ token: 't' })))
    vi.stubGlobal('fetch', fetchMock)
    onUnauthorized()
    setStorageScope('tenant-a', 'user-a')
    const handler = vi.fn()
    const release = setUnauthorizedHandler(handler)
    await expect(hubApi('/settings/shipping-label', { method: 'PUT', body: '{}', headers: { 'Idempotency-Key': 'k' } })).rejects.toMatchObject({ status: 401, code: 'SESSION_OF_ANOTHER_ACCOUNT' })
    expect(handler.mock.calls).toEqual([[true, false]])
    expect(fetchMock).toHaveBeenCalledTimes(2)
    onUnauthorized('AUTHENTICATION_REQUIRED')
    expect(handler).toHaveBeenLastCalledWith(false, false)
    release()
  })
})

describe('hubApi and an ended session', () => {
  it('reports a 401 to the app once per request and still rejects the call', async () => {
    vi.stubGlobal('fetch', respond(401, { title: 'Oturum gerekli.' }))
    const handler = vi.fn()
    const release = setUnauthorizedHandler(handler)
    await expect(hubApi('/orders')).rejects.toMatchObject({ status: 401 })
    expect(handler).toHaveBeenCalledTimes(1)
    release()
  })

  it('leaves other failures to the screen that asked', async () => {
    vi.stubGlobal('fetch', respond(502))
    const handler = vi.fn()
    const release = setUnauthorizedHandler(handler)
    await expect(hubApi('/orders')).rejects.toMatchObject({ status: 502 })
    expect(handler).not.toHaveBeenCalled()
    release()
  })

  it('forgets a handler that was released', async () => {
    vi.stubGlobal('fetch', respond(401))
    const handler = vi.fn()
    setUnauthorizedHandler(handler)()
    await expect(hubApi('/orders')).rejects.toBeInstanceOf(ApiRequestError)
    expect(handler).not.toHaveBeenCalled()
  })
})

// UX-012: a reply without a Turkish title never shows its raw code on its own.
describe('an error reply without a title', () => {
  it('says the operation was not completed and names the code (or the status) in brackets', async () => {
    vi.stubGlobal('fetch', respond(404, { code: 'PRODUCT_NOT_FOUND' }))
    await expect(hubApi('/products/x')).rejects.toMatchObject({ status: 404, code: 'PRODUCT_NOT_FOUND', message: 'İşlem tamamlanamadı (PRODUCT_NOT_FOUND).' })
    vi.stubGlobal('fetch', respond(502))
    await expect(hubApi('/orders')).rejects.toMatchObject({ status: 502, message: 'İşlem tamamlanamadı (502).' })
  })
})

describe('a wrong password in a confirmation', () => {
  it('does not sign the person out (G5)', async () => {
    vi.stubGlobal('fetch', respond(401, { code: 'REAUTHENTICATION_FAILED', title: 'Parola doğrulanamadı.' }))
    const handler = vi.fn()
    const release = setUnauthorizedHandler(handler)
    await expect(hubApi('/invoices/1/documents/latest')).rejects.toMatchObject({ status: 401, code: 'REAUTHENTICATION_FAILED' })
    expect(handler).not.toHaveBeenCalled()
    release()
  })

  it('signs out only on an ended session', () => {
    expect(isSignedOutProblem(401, 'AUTHENTICATION_REQUIRED')).toBe(true)
    expect(isSignedOutProblem(401, 'MFA_ATTEMPTS_EXCEEDED')).toBe(true)
    expect(isSignedOutProblem(401, undefined)).toBe(true)
    expect(isSignedOutProblem(401, 'SECOND_FACTOR_FAILED')).toBe(false)
    expect(isSignedOutProblem(403, 'AUTHENTICATION_REQUIRED')).toBe(false)
  })
})

describe('irreversible work (no step-up re-authentication)', () => {
  it('sends the request once and answers with its result: being signed in is enough', async () => {
    let resets = 0
    const fetchMock = vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return new Response(JSON.stringify({ token: 't' }), { status: 200 })
      resets++
      return new Response(JSON.stringify({ done: true }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    })
    vi.stubGlobal('fetch', fetchMock)
    await expect(hubApi('/settings/factory-reset', { method: 'POST', body: '{"scopes":["ORDERS"]}' })).resolves.toEqual({ done: true })
    expect(resets).toBe(1)
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes('/reauthenticate'))).toBe(false)
  })

  it('reports a refusal to the screen that asked without sending it again', async () => {
    let sent = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return new Response(JSON.stringify({ token: 't' }), { status: 200 })
      sent++
      return new Response(JSON.stringify({ code: 'FORBIDDEN', title: 'Bu işlem için yetkiniz yok.' }), { status: 403, headers: { 'Content-Type': 'application/json' } })
    }))
    await expect(hubApi('/settings/factory-reset', { method: 'POST', body: '{}' })).rejects.toMatchObject({ status: 403, code: 'FORBIDDEN' })
    expect(sent).toBe(1)
  })
})

describe('polls on a timer (W1)', () => {
  it('say they are automatic unless the person was just active', () => {
    noteUserActivity(Date.now() - 120_000)
    expect(new Headers(backgroundPollInit()?.headers).get('X-Background-Poll')).toBe('1')
    expect(new Headers(backgroundPollInit({ headers: { Accept: 'application/json' } })?.headers).get('Accept')).toBe('application/json')
    noteUserActivity()
    expect(new Headers(backgroundPollInit()?.headers).get('X-Background-Poll')).toBeNull()
  })

  it('notice key presses and clicks', () => {
    noteUserActivity(0)
    const release = trackUserActivity(window)
    window.dispatchEvent(new Event('keydown'))
    expect(isUserRecentlyActive()).toBe(true)
    release()
  })

  it('go through hubPoll with the header when nobody is there', async () => {
    noteUserActivity(0)
    const fetchMock = respond(200, { totalCount: 1 })
    vi.stubGlobal('fetch', fetchMock)
    await hubPoll('/orders/summary')
    const init = (fetchMock.mock.calls[0] as unknown[])[1] as RequestInit
    expect(new Headers(init.headers).get('X-Background-Poll')).toBe('1')
  })

  // O6: a timer or a realtime invalidation that reads through plain hubApi must not keep an idle session alive either.
  it('mark every plain hubApi read as automatic while nobody is there, but never a write or a read the person just asked for', async () => {
    const fetchMock = vi.fn(async (url: string) => new Response(JSON.stringify(url.endsWith('/auth/csrf') ? { token: 'csrf' } : { ok: true }), { status: 200, headers: { 'Content-Type': 'application/json' } }))
    vi.stubGlobal('fetch', fetchMock)
    const header = (url: string) => {
      const call = [...fetchMock.mock.calls].reverse().find(([called]) => called === `/api/v1${url}`) as unknown[]
      return new Headers((call[1] as RequestInit).headers).get('X-Background-Poll')
    }

    noteUserActivity(0)
    await hubApi('/returns?limit=50')
    await hubApi('/questions/sync-state', { cache: 'no-store' })
    await hubApi('/jobs/1/retry', { method: 'POST' })
    expect(header('/returns?limit=50')).toBe('1')
    expect(header('/questions/sync-state')).toBe('1')
    expect(header('/jobs/1/retry')).toBeNull()

    noteUserActivity()
    await hubApi('/returns?limit=50')
    expect(header('/returns?limit=50')).toBeNull()
  })
})

describe('errors a repeat cannot fix', () => {
  it('are the signed-out, forbidden, missing, stale and invalid answers', () => {
    for (const status of [401, 403, 404, 412, 422]) expect(isPermanentRequestError(new ApiRequestError('x', status))).toBe(true)
    for (const status of [400, 408, 409, 429, 500, 502, 503]) expect(isPermanentRequestError(new ApiRequestError('x', status))).toBe(false)
    expect(isPermanentRequestError(new TypeError('Failed to fetch'))).toBe(false)
  })
})

describe('an expired security token', () => {
  it('is renewed once for requests refused together, so their retries match the one cookie the server holds', async () => {
    // The server keeps the last token it issued (the cookie) and refuses any other.
    let issued = 0
    let cookie = 'expired'
    const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
      if (url === '/api/v1/auth/csrf') { cookie = `fresh-${++issued}`; return new Response(JSON.stringify({ token: cookie }), { status: 200 }) }
      const sent = new Headers(init?.headers).get('X-CSRF-TOKEN')
      if (sent !== cookie) return new Response(JSON.stringify({ code: 'REQUEST_VERIFICATION_FAILED' }), { status: 400, headers: { 'Content-Type': 'application/json' } })
      return new Response(JSON.stringify({ jobId: url }), { status: 202, headers: { 'Content-Type': 'application/json' } })
    })
    vi.stubGlobal('fetch', fetchMock)

    const jobs = await Promise.all(['a', 'b', 'c'].map(id => hubApi<{ jobId: string }>(`/connections/${id}/product-sync-jobs`, { method: 'POST', body: '{}' })))

    expect(jobs.map(job => job.jobId)).toEqual(['/api/v1/connections/a/product-sync-jobs', '/api/v1/connections/b/product-sync-jobs', '/api/v1/connections/c/product-sync-jobs'])
    expect(issued).toBe(1)
  })
})

describe('a request that lands while a new version starts', () => {
  const jsonResponse = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

  it('sends a write with an Idempotency-Key again after the proxy answered 502, and returns the real answer', async () => {
    vi.useFakeTimers()
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return jsonResponse(200, { token: 'gw' })
      calls += 1
      return calls === 1 ? new Response('Bad Gateway', { status: 502 }) : jsonResponse(202, { jobId: 'j1' })
    }))
    const result = hubApi<{ jobId: string }>('/products/p1/publication-jobs', { method: 'POST', headers: { 'Idempotency-Key': 'k1' }, body: '{}' })
    await vi.advanceTimersByTimeAsync(2000)
    await expect(result).resolves.toEqual({ jobId: 'j1' })
    expect(calls).toBe(2)
    vi.useRealTimers()
  })

  it.each([401, 429])('marks a refusal (%i) of its own resend: the first attempt may have been handled', async status => {
    vi.useFakeTimers()
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return jsonResponse(200, { token: 'gw' })
      calls += 1
      if (calls === 1) throw new TypeError('Failed to fetch')
      return jsonResponse(status, { code: 'REFUSED' })
    }))
    const send = () => hubApi('/variants/bulk-writes', { method: 'POST', headers: { 'Idempotency-Key': 'k1' }, body: '{}' }).catch((error: unknown) => error)
    const first = send()
    await vi.advanceTimersByTimeAsync(2000)
    expect(await first).toMatchObject({ status, resent: true })
    expect(calls).toBe(2)
    expect(await send()).not.toHaveProperty('resent', true)
    vi.useRealTimers()
  })

  it('waits for the outcome of a write whose answer was lost while the server still handles it', async () => {
    vi.useFakeTimers()
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return jsonResponse(200, { token: 'gw' })
      calls += 1
      if (calls === 1) throw new TypeError('Failed to fetch')
      return calls === 2 ? jsonResponse(409, { code: 'IDEMPOTENCY_IN_PROGRESS', title: 'Aynı istek hâlâ işleniyor.' }) : jsonResponse(200, { status: 'QUEUED' })
    }))
    const result = hubApi<{ status: string }>('/invoice-workspace/confirm', { method: 'POST', headers: { 'Idempotency-Key': 'k1' }, body: '{}' })
    await vi.advanceTimersByTimeAsync(6000)
    await expect(result).resolves.toEqual({ status: 'QUEUED' })
    expect(calls).toBe(3)
    vi.useRealTimers()
  })

  it('answers "still running" at once when the first send itself is told so', async () => {
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return jsonResponse(200, { token: 'gw' })
      calls += 1
      return jsonResponse(409, { code: 'IDEMPOTENCY_IN_PROGRESS', title: 'Aynı istek hâlâ işleniyor.' })
    }))
    await expect(hubApi('/invoice-workspace/confirm', { method: 'POST', headers: { 'Idempotency-Key': 'k1' }, body: '{}' })).rejects.toMatchObject({ code: 'IDEMPOTENCY_IN_PROGRESS', message: stillRunningMessage })
    expect(calls).toBe(1)
  })

  it('does not send a write again when the API itself answered 502 with a problem (the key is held as unknown)', async () => {
    vi.useFakeTimers()
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return jsonResponse(200, { token: 'gw' })
      calls += 1
      return new Response(JSON.stringify({ code: 'AI_RENDERER_MISSING', title: 'Claude görsel dosyası üretmedi; görsel eklenmedi.' }), { status: 502, headers: { 'Content-Type': 'application/problem+json; charset=utf-8' } })
    }))
    const result = hubApi('/products/p1/size-chart/generate', { method: 'POST', headers: { 'Idempotency-Key': 'k1' }, body: '{}' })
    const settled = expect(result).rejects.toMatchObject({ status: 502, code: 'AI_RENDERER_MISSING', message: 'Claude görsel dosyası üretmedi; görsel eklenmedi.' })
    await vi.advanceTimersByTimeAsync(12000)
    await settled
    expect(calls).toBe(1)
    vi.useRealTimers()
  })

  it('does not send a write without an Idempotency-Key again', async () => {
    let calls = 0
    vi.stubGlobal('fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/auth/csrf') return jsonResponse(200, { token: 'gw' })
      calls += 1
      return new Response('Bad Gateway', { status: 502 })
    }))
    await expect(hubApi('/products/p1', { method: 'PUT', body: '{}' })).rejects.toMatchObject({ status: 502 })
    expect(calls).toBe(1)
  })
})

// F2-1: a changed password gives the session a new token. A read that left with the old one while the change was being answered
// hears 401 although the session lives.
describe('a read that crosses a password change', () => {
  const json = (status: number, body: unknown) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
  const signedOut = () => json(401, { code: 'AUTHENTICATION_REQUIRED', title: 'Oturum bulunamadı.' })

  /** Each request's answer is given by the test, in the order it chooses. */
  function server() {
    const waiting: { url: string; answer: (response: Response) => void }[] = []
    vi.stubGlobal('fetch', vi.fn((url: string) => url.endsWith('/auth/csrf')
      ? Promise.resolve(json(200, { token: 't' }))
      : new Promise<Response>(resolve => { waiting.push({ url, answer: resolve }) })))
    const next = (part: string) => vi.waitFor(() => {
      const at = waiting.findIndex(request => request.url.includes(part))
      if (at < 0) throw new Error(`No request to ${part}`)
      return waiting.splice(at, 1)[0]
    })
    return { next, waiting }
  }
  const changePassword = () => hubApi('/auth/change-password', { method: 'POST', body: '{}' })

  it('is asked once more when the change is answered, and no Oturum Doldu window opens', async () => {
    const { next, waiting } = server()
    const handler = vi.fn()
    const release = setUnauthorizedHandler(handler)
    const change = changePassword()
    const pending = await next('/auth/change-password')
    const during = hubApi('/orders')
    ;(await next('/orders')).answer(signedOut())
    await new Promise(resolve => setTimeout(resolve, 20))
    expect(waiting).toHaveLength(0)
    const late = hubApi('/questions')
    const lateRequest = await next('/questions')
    pending.answer(json(200, { state: 'ACTIVE' }))
    await change
    ;(await next('/orders')).answer(json(200, { done: 1 }))
    lateRequest.answer(signedOut())
    ;(await next('/questions')).answer(json(200, { done: 2 }))
    await expect(during).resolves.toEqual({ done: 1 })
    await expect(late).resolves.toEqual({ done: 2 })
    expect(handler).not.toHaveBeenCalled()
    release()
  })

  it('still reports an ended session: the second 401 counts, and a read sent after the change is not repeated', async () => {
    const { next, waiting } = server()
    const handler = vi.fn()
    const release = setUnauthorizedHandler(handler)
    const change = changePassword()
    const pending = await next('/auth/change-password')
    const during = hubApi('/orders')
    const duringRequest = await next('/orders')
    pending.answer(json(200, { state: 'ACTIVE' }))
    await change
    duringRequest.answer(signedOut())
    ;(await next('/orders')).answer(signedOut())
    await expect(during).rejects.toMatchObject({ status: 401 })
    expect(handler).toHaveBeenCalledTimes(1)
    const after = hubApi('/orders')
    ;(await next('/orders')).answer(signedOut())
    await expect(after).rejects.toMatchObject({ status: 401 })
    expect(waiting).toHaveLength(0)
    expect(handler).toHaveBeenCalledTimes(2)
    release()
  })
})

describe('a request that gets no answer', () => {
  // Answers only when the request is given up.
  const hang = (init?: RequestInit) => new Promise<Response>((_resolve, reject) => { init?.signal?.addEventListener('abort', () => reject(init.signal!.reason as Error)) })

  it('ends a write whose security token never comes (L37-05)', async () => {
    onUnauthorized()
    const limit = vi.spyOn(AbortSignal, 'timeout').mockImplementation(() => AbortSignal.abort(new DOMException('signal timed out', 'TimeoutError')))
    const urls: string[] = []
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => { urls.push(url); init?.signal?.throwIfAborted(); return Response.json({}) }))
    await expect(hubApi('/products/p1', { method: 'PATCH', body: '{}' })).rejects.toMatchObject({ status: 0, code: clientTimeoutCode, message: clientTimeoutMessage })
    expect(urls).toEqual(['/api/v1/auth/csrf'])
    limit.mockRestore()
  })

  it('ends a file download after five minutes (L37-07)', async () => {
    vi.useFakeTimers()
    vi.stubGlobal('fetch', vi.fn((_url: string, init?: RequestInit) => hang(init)))
    const failure = hubFile('/jobs/j1/export').catch((error: unknown) => error)
    await vi.advanceTimersByTimeAsync(fileTimeoutMs)
    expect(await failure).toMatchObject({ status: 0, code: clientTimeoutCode })
    vi.useRealTimers()
  })
})
