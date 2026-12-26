import { QueryClient, QueryObserver, MutationObserver } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { badgesAfterQuery, installMenuBadgeRefresh, menuBadgeKeys, menuBadgeRefetchInterval, menuBadgeRefreshThrottleMs } from './menu-badge-refresh'
import { setRealtimeConnected } from '../shared/realtime-connection'

let client: QueryClient
let stop: () => void
let unsubscribe: () => void
let reads: number

// The badge as the menu holds it: an active observer on the İadeler badge's query that counts its reads.
function watchReturnsBadge() {
  reads = 0
  const observer = new QueryObserver(client, { queryKey: menuBadgeKeys.returns, queryFn: async () => ++reads, staleTime: 30_000 })
  unsubscribe = observer.subscribe(() => {})
}
const pageRead = (key: readonly unknown[]) => client.fetchQuery({ queryKey: key, queryFn: async () => 'rows' })
const flush = () => vi.advanceTimersByTimeAsync(0)

beforeEach(async () => {
  vi.useFakeTimers()
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  stop = installMenuBadgeRefresh(client)
  watchReturnsBadge()
  await flush()
  // The badge was read a while before the page reads below.
  await vi.advanceTimersByTimeAsync(10_000)
})
afterEach(() => { unsubscribe(); stop(); client.clear(); vi.useRealTimers(); vi.restoreAllMocks() })

describe('the menu badges follow their page', () => {
  it('reads the badge again in the same round in which its page read again', async () => {
    expect(reads).toBe(1)
    await pageRead(['returns', 'summary', { status: 'ALL' }])
    await flush()
    expect(reads).toBe(2)
  })

  it('does not read a badge a second time when it was read together with the page that just opened', async () => {
    await pageRead(['returns', 'summary', {}])
    await flush()
    expect(reads).toBe(2)
    await pageRead(['returns', 'page', {}])
    await flush()
    expect(reads).toBe(2)
  })

  it('reads at most once per throttle window however many page reads arrive, and once more at its end', async () => {
    await pageRead(['returns', 'a'])
    await vi.advanceTimersByTimeAsync(menuBadgeRefreshThrottleMs + 3_000)
    const before = reads
    await Promise.all([1, 2, 3, 4].map(n => pageRead(['returns', 'b', n])))
    await flush()
    expect(reads - before).toBe(1)
    await vi.advanceTimersByTimeAsync(menuBadgeRefreshThrottleMs)
    expect(reads - before).toBe(2)
  })

  it('reads every badge again after a mutation succeeds', async () => {
    const mutation = new MutationObserver(client, { mutationFn: async () => 'ok' })
    await mutation.mutate()
    await flush()
    expect(reads).toBe(2)
  })

  it('leaves the badge alone when a mutation fails or the page read belongs to another screen', async () => {
    await new MutationObserver(client, { mutationFn: async () => { throw new Error('no') } }).mutate().catch(() => undefined)
    await pageRead(['products', 'page'])
    await flush()
    expect(reads).toBe(1)
  })

  it('does not read in a hidden tab; it only marks the badge old so the return to the tab reads it', async () => {
    vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')
    await pageRead(['returns', 'summary'])
    await flush()
    expect(reads).toBe(1)
    expect(client.getQueryState(menuBadgeKeys.returns)?.isInvalidated).toBe(true)
  })

  it('does not loop on the badge own read', async () => {
    await client.fetchQuery({ queryKey: menuBadgeKeys.returns, queryFn: async () => ++reads, staleTime: 0 })
    await vi.advanceTimersByTimeAsync(10_000)
    expect(reads).toBe(2)
  })
})

describe('what a page read asks for', () => {
  it('maps each page root to its badges and none for a badge query', () => {
    expect(badgesAfterQuery(['returns', 'page'])).toEqual([menuBadgeKeys.returns])
    expect(badgesAfterQuery(['orders', 'page'])).toEqual([menuBadgeKeys.orders, menuBadgeKeys.invoices])
    expect(badgesAfterQuery(['invoice-workspace-page'])).toEqual([menuBadgeKeys.invoices])
    expect(badgesAfterQuery(['questions', 'list'])).toEqual([menuBadgeKeys.questions])
    expect(badgesAfterQuery(['operational-issues', 'list'])).toEqual([menuBadgeKeys.problems])
    expect(badgesAfterQuery(['products', 'page'])).toEqual([])
    for (const key of Object.values(menuBadgeKeys)) expect(badgesAfterQuery(key)).toEqual([])
  })

  it('polls a badge within a minute while the realtime channel is down, and only as a backup while it is up', async () => {
    let polls = 0
    const stop = new QueryObserver(client, { queryKey: menuBadgeKeys.returns, queryFn: async () => ++polls, refetchInterval: menuBadgeRefetchInterval }).subscribe(() => {})
    await flush()
    const first = polls
    await vi.advanceTimersByTimeAsync(60_000)
    expect(polls - first).toBeGreaterThanOrEqual(1)
    expect(polls - first).toBeLessThanOrEqual(2)
    setRealtimeConnected(true)
    await client.invalidateQueries({ queryKey: menuBadgeKeys.returns })
    const up = polls
    await vi.advanceTimersByTimeAsync(60_000)
    expect(polls).toBe(up)
    await vi.advanceTimersByTimeAsync(60_000)
    expect(polls).toBe(up + 1)
    setRealtimeConnected(false)
    stop()
  })
})
