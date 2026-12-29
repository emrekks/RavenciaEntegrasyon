import { beforeEach, describe, expect, it } from 'vitest'
import { ApiRequestError } from './api/client'
import { answeredUnderKey, failedWithHttpAnswer, idempotencyKeyForAttempt, isFinishedEarlier, isStillRunning, newIdempotencyKey, resendLeftOpen, resetAnsweredIdempotencyKeys, sendWindowRequest, sendWithVersionedIdempotencyKey, versionedIdempotencyKey } from './idempotency'
import { httpsUrlProblem, safeExternalUrl } from './safe-url'

describe("a window's submit (scan O-5)", () => {
  beforeEach(() => resetAnsweredIdempotencyKeys())
  const body = (connections: string[]) => JSON.stringify({ connectionIds: connections, fields: ['STOCK'] })

  async function press(window: string, sent: string, outcome: 'ok' | 'network' | number) {
    let used = ''
    await sendWindowRequest('marketplace-comparison', window, sent, async key => {
      used = key
      if (outcome === 'network') throw new TypeError('Failed to fetch')
      if (typeof outcome === 'number') throw new ApiRequestError('Karşılaştırma zaten sürüyor', outcome, 'MARKETPLACE_COMPARISON_RUNNING')
      return 'started'
    }).catch(() => undefined)
    return used
  }

  it('starts once for a double click or a lost answer, and asks anew after a refusal or a changed choice', async () => {
    const first = await press('w1', body(['ty']), 'network')
    // The same press again (no answer came): the same key, so the server starts it once.
    expect(await press('w1', body(['ty']), 'network')).toBe(first)
    // Refused (a run under way): the next press is a new request, never the stored 409 again.
    expect(await press('w1', body(['ty']), 409)).toBe(first)
    const retry = await press('w1', body(['ty']), 'ok')
    expect(retry).not.toBe(first)
    // A changed choice is another request (never "key reused with another body").
    expect(await press('w1', body(['hb']), 'ok')).not.toBe(first)
    // Another opening of the window is another request.
    expect(await press('w2', body(['ty']), 'network')).not.toBe(first)
  })
})

describe('versioned key attempts (G4)', () => {
  const versioned = versionedIdempotencyKey('return-approve', 'claim-1', 7)
  beforeEach(() => resetAnsweredIdempotencyKeys())

  async function attempt(outcome: 'ok' | 'network' | number) {
    const used: string[] = []
    await sendWithVersionedIdempotencyKey(versioned, async key => {
      used.push(key)
      if (outcome === 'network') throw new TypeError('Failed to fetch')
      if (typeof outcome === 'number') throw new ApiRequestError('Sunucu hatası', outcome, 'MARKETPLACE_UNAVAILABLE')
      return 'done'
    }).catch(() => undefined)
    return used[0]
  }

  it('reuses the versioned key for a resend after a network error with no answer', async () => {
    expect(await attempt('network')).toBe(versioned)
    expect(await attempt('network')).toBe(versioned)
  })

  it('switches to a fresh key after a 5xx answer so the next click is not refused with 409 UNKNOWN', async () => {
    expect(await attempt(503)).toBe(versioned)
    const retry = await attempt('ok')
    expect(retry).not.toBe(versioned)
    expect(retry).toMatch(/^return-approve:[0-9a-f-]{36}$/)
  })

  it('switches to a fresh key after a 4xx answer so the stored refusal is not replayed', async () => {
    expect(await attempt(422)).toBe(versioned)
    const second = await attempt(429)
    expect(second).not.toBe(versioned)
    // Every answered key is replaced again.
    expect(await attempt('ok')).not.toBe(second)
  })

  it('remembers an answered key past a reload, so the old refusal is not replayed after the page opens again', async () => {
    await attempt(422)
    const stored = new Map(JSON.parse(localStorage.getItem('rv-answered-idempotency-keys') ?? '[]') as Array<[string, string]>)
    expect(stored.get(versioned)).toBe(idempotencyKeyForAttempt(versioned))
    expect(stored.get(versioned)).not.toBe(versioned)
  })

  it('keeps the key that succeeded, so a repeat on the same version replays instead of acting twice', async () => {
    expect(await attempt('ok')).toBe(versioned)
    expect(idempotencyKeyForAttempt(versioned)).toBe(versioned)
    await attempt(500)
    const fresh = await attempt('ok')
    expect(idempotencyKeyForAttempt(versioned)).toBe(fresh)
  })

  it('tells an HTTP answer from a network error', () => {
    expect(failedWithHttpAnswer(new ApiRequestError('x', 500))).toBe(true)
    expect(failedWithHttpAnswer(new TypeError('Failed to fetch'))).toBe(false)
    expect(failedWithHttpAnswer('boom')).toBe(false)
  })

  it('keeps a create form’s key across lost answers and renews it only after the server answered (W-F8)', async () => {
    const formKey = newIdempotencyKey('product-create')
    const used: string[] = []
    const send = (outcome: 'ok' | 'network' | number) => sendWithVersionedIdempotencyKey(formKey, async key => {
      used.push(key)
      if (outcome === 'network') throw new TypeError('Failed to fetch')
      if (typeof outcome === 'number') throw new ApiRequestError('SKU zaten var', outcome, 'SKU_CONFLICT')
      return 'created'
    }).catch(() => undefined)
    await send('network')
    await send('network')
    await send(409)
    await send('ok')
    expect(used[0]).toBe(formKey)
    expect(used[1]).toBe(formKey)
    expect(used[2]).toBe(formKey)
    expect(used[3]).not.toBe(formKey)
    expect(used[3]).toMatch(/^product-create:[0-9a-f-]{36}$/)
  })

  it('keeps the key while the server says the same request is still running (409 IDEMPOTENCY_IN_PROGRESS)', async () => {
    const formKey = newIdempotencyKey('product-create')
    const used: string[] = []
    const send = (outcome: 'ok' | 'network' | 'running') => sendWithVersionedIdempotencyKey(formKey, async key => {
      used.push(key)
      if (outcome === 'network') throw new TypeError('Failed to fetch')
      if (outcome === 'running') throw new ApiRequestError('Bu işlem hâlâ sürüyor.', 409, 'IDEMPOTENCY_IN_PROGRESS')
      return 'created'
    }).catch(() => undefined)
    await send('network')
    await send('running')
    await send('running')
    await send('ok')
    expect(used).toEqual([formKey, formKey, formKey, formKey])
    expect(idempotencyKeyForAttempt(formKey)).toBe(formKey)
  })

  // The first attempt is written, its answer lost, and the client's own resend is stopped before the server looks at the key.
  it.each([[429, 'RATE_LIMITED'], [401, 'AUTHENTICATION_REQUIRED'], [401, 'SESSION_OF_ANOTHER_ACCOUNT'], [403, 'PERMISSION_DENIED'], [502, undefined], [500, 'INTERNAL_ERROR']] as const)('keeps the key when its resend is refused with %i %s, also when the next press is', async (status, code) => {
    const used: string[] = []
    const send = (outcome?: Error) => sendWithVersionedIdempotencyKey(versioned, async key => { used.push(key); if (outcome) throw outcome; return 'done' }).catch(() => undefined)
    await send(Object.assign(new ApiRequestError('x', status, code), { resent: true as const }))
    // Alone, a 403 or a coded 500 belongs to the key: only the resend leaves it open.
    if (status !== 403 && status !== 500) await send(new ApiRequestError('x', status, code))
    await send()
    expect(new Set(used)).toEqual(new Set([versioned]))
  })

  it('takes a fresh key after an answer stored under the key, also when the resend brought it', () => {
    const resent = (status: number, code: string) => Object.assign(new ApiRequestError('x', status, code), { resent: true as const })
    for (const error of [resent(422, 'VALIDATION_FAILED'), resent(401, 'REAUTHENTICATION_FAILED'), resent(429, 'AI_BUSY'), new ApiRequestError('x', 403, 'PERMISSION_DENIED')]) {
      expect(answeredUnderKey(error)).toBe(true)
      expect(resendLeftOpen(error)).toBe(false)
    }
    expect(resendLeftOpen(resent(429, 'RATE_LIMITED'))).toBe(true)
    // Not a resend: the only attempt was refused, nothing was started.
    expect(resendLeftOpen(new ApiRequestError('x', 429, 'RATE_LIMITED'))).toBe(false)
  })

  it.each(['IDEMPOTENCY_RESPONSE_NOT_KEPT', 'IDEMPOTENCY_RESPONSE_WITHHELD'])('keeps the key of a finished action (409 %s): a fresh one would do it twice', async code => {
    const formKey = newIdempotencyKey('product-create')
    const error = new ApiRequestError('İşlem daha önce tamamlandı.', 409, code)
    await expect(sendWithVersionedIdempotencyKey(formKey, async () => { throw error })).rejects.toBe(error)
    expect(idempotencyKeyForAttempt(formKey)).toBe(formKey)
    expect(isFinishedEarlier(error)).toBe(true)
    expect(isFinishedEarlier(new ApiRequestError('x', 409, 'IDEMPOTENCY_RESULT_UNKNOWN'))).toBe(false)
  })

  it('tells a still-running answer from other refusals', () => {
    expect(isStillRunning(new ApiRequestError('x', 409, 'IDEMPOTENCY_IN_PROGRESS'))).toBe(true)
    expect(isStillRunning(new ApiRequestError('x', 409, 'IDEMPOTENCY_RESULT_UNKNOWN'))).toBe(false)
    expect(isStillRunning(new ApiRequestError('x', 409, 'SKU_CONFLICT'))).toBe(false)
    expect(isStillRunning(new TypeError('Failed to fetch'))).toBe(false)
  })
})

describe('idempotency keys', () => {
  it('gives a double click on the same version and request the same key', () => {
    const body = JSON.stringify({ action: 'PICKING', payloadJson: '{}' })
    expect(versionedIdempotencyKey('shipment/actions', 'p1', 4, body)).toBe(versionedIdempotencyKey('shipment/actions', 'p1', 4, body))
  })

  it('changes the key once the record moved on or the request differs', () => {
    const body = JSON.stringify({ action: 'PICKING' })
    const key = versionedIdempotencyKey('shipment/actions', 'p1', 4, body)
    expect(versionedIdempotencyKey('shipment/actions', 'p1', 5, body)).not.toBe(key)
    expect(versionedIdempotencyKey('shipment/actions', 'p1', 4, JSON.stringify({ action: 'UNPACK' }))).not.toBe(key)
    expect(versionedIdempotencyKey('shipment/actions', 'p2', 4, body)).not.toBe(key)
  })

  it('stays well inside the 256-character limit', () => {
    expect(versionedIdempotencyKey('return-stock-disposition', crypto.randomUUID(), 12, 'x'.repeat(5000)).length).toBeLessThan(120)
  })

  it('makes a new key for every attempt otherwise', () => {
    expect(newIdempotencyKey('sync')).not.toBe(newIdempotencyKey('sync'))
    expect(newIdempotencyKey('sync')).toMatch(/^sync:[0-9a-f-]{36}$/)
  })
})

describe('addresses', () => {
  it('links only web addresses from records', () => {
    expect(safeExternalUrl('https://www.trendyol.com/x')).toBe('https://www.trendyol.com/x')
    expect(safeExternalUrl('http://example.com')).toBe('http://example.com')
    expect(safeExternalUrl('javascript:alert(1)')).toBeNull()
    expect(safeExternalUrl('data:text/html,hi')).toBeNull()
    expect(safeExternalUrl('//evil.example')).toBeNull()
    expect(safeExternalUrl(null)).toBeNull()
  })

  it('accepts only https addresses for content that will be published', () => {
    expect(httpsUrlProblem('https://cdn.example.com/a.jpg')).toBeNull()
    expect(httpsUrlProblem('http://cdn.example.com/a.jpg')).toBe('Adres https:// ile başlamalı.')
    expect(httpsUrlProblem('https://')).toBe('Geçerli bir https adresi girin.')
    expect(httpsUrlProblem('')).toBe('Adres girin.')
  })
})

it('keeps what another tab answered meanwhile (L37-08)', async () => {
  resetAnsweredIdempotencyKeys()
  const store = 'rv-answered-idempotency-keys'
  localStorage.setItem(store, JSON.stringify([['theirs:1:v1', 'theirs:fresh']]))
  expect(idempotencyKeyForAttempt('theirs:1:v1')).toBe('theirs:fresh')
  localStorage.setItem(store, JSON.stringify([['theirs:2:v1', 'theirs:fresh-2']]))
  await sendWithVersionedIdempotencyKey('ours:1:v1', () => Promise.reject(new ApiRequestError('Olmaz', 422, 'REFUSED'))).catch(() => undefined)
  expect(localStorage.getItem(store)).toContain('theirs:2:v1')
  expect(localStorage.getItem(store)).toContain('ours:1:v1')
})
