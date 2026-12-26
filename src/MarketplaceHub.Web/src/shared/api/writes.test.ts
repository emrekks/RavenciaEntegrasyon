import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { clientTimeoutCode, clientTimeoutMessage, hubApi, setWriteTimeoutHandler } from './client'
import { onWriteEnded, writesEnded } from './writes'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const answering = (reply: () => Promise<Response>) => vi.fn((url: string, _init?: RequestInit) => url.endsWith('/auth/csrf') ? Promise.resolve(json({ token: 't' })) : reply())

beforeEach(() => { vi.stubGlobal('fetch', answering(async () => json({}))) })
afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers() })

// The publish windows ask the send's check again after every write (publication-server-readiness.ts, use-send-check.tsx), so a save path
// cannot forget to say that it changed what the check answers: these tests keep every write on that one road.
describe('the writes the panel counts', () => {
  it('are every hubApi write, saved or refused, never a read', async () => {
    const heard = vi.fn()
    const stop = onWriteEnded(heard)
    const start = writesEnded()
    await hubApi('/products/p1')
    await hubApi('/products/publication-readiness', { method: 'POST', body: '{}', read: true })
    expect(writesEnded()).toBe(start)
    await hubApi('/products/p1', { method: 'PUT', body: '{}' })
    vi.stubGlobal('fetch', answering(async () => json({ title: 'Olmaz' }, 422)))
    await hubApi('/products/p1/offers', { method: 'PATCH', body: '{}' }).catch(() => undefined)
    await hubApi('/mappings/brands/b', { method: 'DELETE' }).catch(() => undefined)
    expect(writesEnded()).toBe(start + 3)
    expect(heard).toHaveBeenCalledTimes(3)
    stop()
  })

  // Every save path goes through hubApi: nothing else in the app sends a request that writes.
  it('no file but the client talks to the server itself', () => {
    const sources = import.meta.glob<string>(['../../**/*.ts', '../../**/*.tsx', '!../../**/*.test.ts', '!../../**/*.test.tsx'], { query: '?raw', import: 'default', eager: true })
    expect(Object.keys(sources).length).toBeGreaterThan(50)
    const direct = Object.entries(sources).filter(([file, text]) => file !== './client.ts' && file !== '../boot.ts' && /(?<![\w.'])fetch\(|XMLHttpRequest|sendBeacon/.test(text.replace(/\/\/.*$/gm, '')))
    expect(direct.map(([file]) => file)).toEqual([])
  })

  // A POST called a read is left out of the count and never told as "sonucu bilinmiyor": only those the server marks
  // WriteReasons.ReadOnly may be. A new one goes on this list with the server's own mark.
  it('only the server’s read-only POSTs are called reads', () => {
    const readOnly = [
      '/catalog/variant-codes/taken', '/connections/full-stock-reconcile/preview', '/invoice-workspace/preview', '/products/bulk-field/preview', '/products/delete-preview',
      '/products/publication-readiness', '/products/sale-status/preview', '/products/stock-resend/preview', '/products/update-preview', '/products/update-readiness',
      '/products/views'
    ]
    const sources = import.meta.glob<string>(['../../**/*.ts', '../../**/*.tsx', '!../../**/*.test.ts', '!../../**/*.test.tsx', '!./client.ts'], { query: '?raw', import: 'default', eager: true })
    const marked = Object.values(sources).flatMap(text => [...text.matchAll(/method: 'POST', read: true/g)].map(match => [...text.slice(0, match.index).matchAll(/hubApi<[^\n]*?\('([^']+)'/g)].at(-1)?.[1] ?? 'unknown'))
    expect(marked.sort()).toEqual(readOnly)
  })
})

describe('a read-only POST with no answer', () => {
  it('is told as a read: nothing was written, so nothing is unknown', async () => {
    vi.useFakeTimers()
    const refresh = vi.fn()
    const release = setWriteTimeoutHandler(refresh)
    const fetch = vi.fn((url: string, init?: RequestInit) => url.endsWith('/auth/csrf') ? Promise.resolve(json({ token: 't' }))
      : new Promise<Response>((_resolve, reject) => init?.signal?.addEventListener('abort', () => reject(init.signal!.reason))))
    vi.stubGlobal('fetch', fetch)
    const asked = hubApi('/products/publication-readiness', { method: 'POST', body: '{}', read: true, timeoutMs: 1000 }).catch((reason: unknown) => reason)
    await vi.advanceTimersByTimeAsync(1000)
    expect(await asked).toMatchObject({ code: clientTimeoutCode, message: clientTimeoutMessage })
    expect(refresh).not.toHaveBeenCalled()
    expect(fetch.mock.calls.at(-1)?.[1]).not.toHaveProperty('read')
    release()
  })
})
