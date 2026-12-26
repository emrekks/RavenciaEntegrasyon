import { QueryClient, QueryClientProvider, QueryObserver } from '@tanstack/react-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { cleanup, flush, render } from '../../test/render'

const hub = vi.hoisted(() => ({ connections: [] as Array<{ start: ReturnType<typeof vi.fn>; stop: ReturnType<typeof vi.fn>; state: string }>, startResult: null as null | (() => Promise<void>) }))

vi.mock('@microsoft/signalr', () => {
  class HttpError extends Error { constructor(message: string, public statusCode: number) { super(message) } }
  class HubConnectionBuilder {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() {
      const connection = { state: 'Disconnected', start: vi.fn(() => hub.startResult?.() ?? Promise.resolve()), stop: vi.fn(async () => {}), on: vi.fn(), onreconnecting: vi.fn(), onreconnected: vi.fn(), onclose: vi.fn() }
      hub.connections.push(connection)
      return connection
    }
  }
  return { HttpError, HubConnectionBuilder, LogLevel: { Warning: 3 } }
})

import { HttpError } from '@microsoft/signalr'
import { setUnauthorizedHandler } from '../../shared/api/client'
import { newOrderNoticeDelayMs, realtimeRetryDelayMs, useOperationsRealtime } from './useOperationsRealtime'
import { catchUpWaitMs, realtimeBackedPollKeys, shortAbsenceMs } from '../realtime-catch-up'
import { isRealtimeConnected, setRealtimeConnected } from '../../shared/realtime-connection'
import { pendingOrdersQuery } from '../../shared/order-navigation-count'
import { realtimeReconnectQueryKeys } from '../realtime-query-keys'
import { queryKeys } from '../../shared/api/query-keys'

function Probe({ enabled }: { enabled: boolean }) { useOperationsRealtime(enabled); return null }
const view = (enabled: boolean, client = new QueryClient()) => <QueryClientProvider client={client}><Probe enabled={enabled} /></QueryClientProvider>

/** A query on screen that counts its reads; `answer` can hold a read back. */
function watch(client: QueryClient, queryKey: readonly unknown[], options: Record<string, unknown> = {}, answer: () => Promise<unknown> = async () => ({})) {
  const seen = { count: 0, data: undefined as unknown }
  const observer = new QueryObserver(client, { queryKey: [...queryKey], staleTime: 60_000, ...options, queryFn: async () => { seen.count++; return await answer() } })
  observer.subscribe(result => { seen.data = result.data })
  return seen
}

beforeEach(() => { hub.connections = []; hub.startResult = null; vi.useFakeTimers() })
afterEach(() => { cleanup(); vi.useRealTimers() })

describe('operations realtime connection', () => {
  it('waits longer after each failed start and settles at one minute', () => {
    expect([0, 1, 2, 3, 4, 8].map(realtimeRetryDelayMs)).toEqual([3000, 6000, 12_000, 24_000, 48_000, 60_000])
  })

  it('tries again later when the server cannot be reached', async () => {
    hub.startResult = () => Promise.reject(new Error('Failed to fetch'))
    render(view(true))
    await flush()
    expect(hub.connections[0].start).toHaveBeenCalledTimes(1)
    await vi.advanceTimersByTimeAsync(3000)
    expect(hub.connections[0].start).toHaveBeenCalledTimes(2)
  })

  it.each([401, 403])('stops and reports the ended session when the hub answers %i', async status => {
    const unauthorized = vi.fn()
    const release = setUnauthorizedHandler(unauthorized)
    hub.startResult = () => Promise.reject(new HttpError('Unauthorized', status))
    render(view(true))
    await flush()
    await vi.advanceTimersByTimeAsync(120_000)
    expect(hub.connections[0].start).toHaveBeenCalledTimes(1)
    expect(unauthorized).toHaveBeenCalledTimes(1)
    release()
  })

  it('looks for the bell’s new-order notice again a moment after an order change', async () => {
    const client = new QueryClient()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    render(view(true, client))
    await flush()
    const connection = hub.connections[0] as unknown as { on: ReturnType<typeof vi.fn> }
    const handler = connection.on.mock.calls.find(([name]) => name === 'operationsChanged')![1] as (message: unknown) => void
    const noticeRefreshes = () => invalidate.mock.calls.filter(([filters]) => (filters?.queryKey as unknown[] | undefined)?.[0] === 'new-order-notices').length
    handler({ resources: ['orders'], events: [{ eventId: 'o1', resource: 'orders', aggregateType: 'Order', aggregateId: 'o1' }] })
    await vi.advanceTimersByTimeAsync(300)
    const atOnce = noticeRefreshes()
    await vi.advanceTimersByTimeAsync(newOrderNoticeDelayMs)
    expect(noticeRefreshes()).toBe(atOnce + 1)
    // A product change does not look for it.
    handler({ resources: ['products'], events: [{ eventId: 'p1', resource: 'products' }] })
    await vi.advanceTimersByTimeAsync(newOrderNoticeDelayMs + 6000)
    expect(noticeRefreshes()).toBe(atOnce + 1)
  })

  it('loads the SignalR client after rendering and throttles routine job refreshes', async () => {
    const client = new QueryClient()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    render(view(true, client))
    await flush()
    const connection = hub.connections[0] as unknown as { on: ReturnType<typeof vi.fn> }
    const handler = connection.on.mock.calls.find(([name]) => name === 'operationsChanged')![1] as (message: unknown) => void
    const jobRefreshes = () => invalidate.mock.calls.filter(([filters]) => (filters?.queryKey as unknown[] | undefined)?.[0] === 'jobs').length
    let id = 0
    const routine = () => handler({ resources: ['jobs'], events: [{ eventId: `e${id++}`, resource: 'jobs', aggregateType: 'IntegrationJob', aggregateId: 'j1', status: 'LEASED' }] })
    routine()
    await vi.advanceTimersByTimeAsync(300)
    expect(jobRefreshes()).toBe(1)
    for (let step = 0; step < 10; step++) { routine(); await vi.advanceTimersByTimeAsync(1000) }
    expect(jobRefreshes()).toBe(1)
    await vi.advanceTimersByTimeAsync(5000)
    expect(jobRefreshes()).toBe(2)
    // A failed job is shown at once.
    handler({ resources: ['jobs'], events: [{ eventId: 'dead', resource: 'jobs', aggregateType: 'IntegrationJob', aggregateId: 'j2', status: 'DEAD' }] })
    await vi.advanceTimersByTimeAsync(300)
    expect(jobRefreshes()).toBe(3)
  })

  it('refreshes every realtime root after it starts again following a closed connection, but not on the first start', async () => {
    const client = new QueryClient()
    const reads = realtimeReconnectQueryKeys.map(queryKey => watch(client, queryKey))
    render(view(true, client))
    await flush()
    expect(reads.map(read => read.count)).toEqual(reads.map(() => 1))
    const connection = hub.connections[0] as unknown as { onclose: ReturnType<typeof vi.fn>; start: ReturnType<typeof vi.fn> }
    ;(connection.onclose.mock.calls[0][0] as () => void)()
    await vi.advanceTimersByTimeAsync(3000)
    expect(connection.start).toHaveBeenCalledTimes(2)
    // The counts whose drop was noticed 3 s before were read then too; everything else exactly once more.
    const backed = new Set(realtimeBackedPollKeys.map(key => key.join('/')))
    realtimeReconnectQueryKeys.forEach((key, index) => expect(reads[index].count, key.join('/')).toBe(backed.has(key.join('/')) ? 3 : 2))
  })

  // WEB-ALTYAPI-2 step 3: back on a visible tab with the connection down, it tries at once instead of waiting out the
  // backoff, and refreshes the lists once it is up; a visible tab with a live connection does nothing.
  it('tries at once when the tab becomes visible with the connection down', async () => {
    const client = new QueryClient()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    hub.startResult = () => Promise.reject(new Error('Failed to fetch'))
    render(view(true, client))
    await flush()
    // Several failures: the next try is 24 s away.
    for (const wait of [3000, 6000, 12_000]) await vi.advanceTimersByTimeAsync(wait)
    const connection = hub.connections[0]
    expect(connection.start).toHaveBeenCalledTimes(4)
    hub.startResult = null
    // The tab comes back. (No connection ever stood here, so its first start refreshes nothing; the refresh after a
    // gap is the test above.)
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' })
    document.dispatchEvent(new Event('visibilitychange'))
    await flush()
    expect(connection.start).toHaveBeenCalledTimes(5)
    // The scheduled try was cancelled: nothing more after the old backoff.
    await vi.advanceTimersByTimeAsync(30_000)
    expect(connection.start).toHaveBeenCalledTimes(5)
    // Up: a hidden-then-visible tab with the connection up does not start again.
    connection.state = 'Connected'
    document.dispatchEvent(new Event('visibilitychange'))
    await flush()
    expect(connection.start).toHaveBeenCalledTimes(5)
    expect(invalidate).not.toHaveBeenCalled()
  })

  it('connects again when it is switched off and on (signing in after the session ended)', async () => {
    const client = new QueryClient()
    const { rerender } = render(view(true, client))
    await flush()
    rerender(view(false, client))
    expect(hub.connections[0].stop).toHaveBeenCalled()
    rerender(view(true, client))
    await flush()
    expect(hub.connections).toHaveLength(2)
    expect(hub.connections[1].start).toHaveBeenCalledTimes(1)
  })
})

describe('announcements through the connection', () => {
  const listen = async (client: QueryClient) => {
    const mounted = render(view(true, client))
    await flush()
    const connection = hub.connections[0] as unknown as { on: ReturnType<typeof vi.fn> }
    const announce = connection.on.mock.calls.find(([name]) => name === 'operationsChanged')![1] as (message: unknown) => void
    return { announce, rerender: mounted.rerender }
  }
  const jobEvent = (eventId: string, status: string) => ({ resources: ['jobs'], events: [{ eventId, resource: 'jobs', aggregateType: 'IntegrationJob', aggregateId: 'j1', status }] })

  it('ignores an announcement it has already handled', async () => {
    const client = new QueryClient()
    const counts = watch(client, ['jobs', 'counts'])
    const attention = watch(client, ['jobs', 'attention'])
    const { announce } = await listen(client)
    announce(jobEvent('same', 'DEAD'))
    await vi.advanceTimersByTimeAsync(300)
    expect(counts.count).toBe(2)
    announce(jobEvent('same', 'DEAD'))
    await vi.advanceTimersByTimeAsync(300)
    expect(counts.count).toBe(2)
    // L52-4: the bell's background notices follow no job event; they keep their own poll.
    expect(attention.count).toBe(1)
  })

  it('refreshes the job a screen has open at every change, without the 15 s wait', async () => {
    const client = new QueryClient()
    const open = watch(client, queryKeys.job('j1'))
    const { announce } = await listen(client)
    announce(jobEvent('a', 'LEASED'))
    await vi.advanceTimersByTimeAsync(300)
    announce(jobEvent('b', 'LEASED'))
    await vi.advanceTimersByTimeAsync(300)
    expect(open.count).toBe(3)
  })

  it('leaves a job list with older pages loaded to its first-page read', async () => {
    const client = new QueryClient()
    const paged = watch(client, ['jobs', 'page'], {}, async () => ({ pages: [{}, {}] }))
    const single = watch(client, ['jobs', 'page', 'single'], {}, async () => ({ pages: [{}] }))
    const { announce } = await listen(client)
    announce(jobEvent('a', 'DEAD'))
    await vi.advanceTimersByTimeAsync(300)
    expect(single.count).toBe(2)
    expect(paged.count).toBe(1)
  })

  it('drops the refreshes still waiting and says the connection is down when it is switched off', async () => {
    const client = new QueryClient()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    const { announce, rerender } = await listen(client)
    const change = (eventId: string, resource: string) => announce({ resources: [resource], events: [{ eventId, resource }] })
    change('a', 'products')
    await vi.advanceTimersByTimeAsync(300)
    // Waiting now: the products refresh in the throttle, the bell's second look, and (next) a batch not yet flushed.
    change('b', 'products')
    change('c', 'orders')
    await vi.advanceTimersByTimeAsync(300)
    change('d', 'returns')
    rerender(view(false, client))
    const made = invalidate.mock.calls.length
    await vi.advanceTimersByTimeAsync(20_000)
    expect(invalidate.mock.calls.length).toBe(made)
    expect(isRealtimeConnected()).toBe(false)
  })
})

// PRF-002: while the connection is up the menu counts and the bell poll only as a backup; when it drops they are read at
// once and go back to their own short intervals, so a count is never older than it was with the short polls alone.
describe('the backup polls follow the connection', () => {
  afterEach(() => setRealtimeConnected(false))

  it('says the connection is up once it started, and reads the counts again when it drops and does not come back at once', async () => {
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' })
    const client = new QueryClient()
    const counts = realtimeBackedPollKeys.map(queryKey => watch(client, queryKey))
    const other = watch(client, ['jobs', 'page'])
    render(view(true, client))
    await flush()
    expect(isRealtimeConnected()).toBe(true)
    const connection = hub.connections[0] as unknown as { onreconnecting: ReturnType<typeof vi.fn>; onreconnected: ReturnType<typeof vi.fn> }
    ;(connection.onreconnecting.mock.calls[0][0] as () => void)()
    expect(isRealtimeConnected()).toBe(false)
    await vi.advanceTimersByTimeAsync(catchUpWaitMs - 10)
    expect(counts.map(read => read.count)).toEqual(counts.map(() => 1))
    await vi.advanceTimersByTimeAsync(20)
    expect(counts.map(read => read.count)).toEqual(counts.map(() => 2))
    expect(other.count).toBe(1)
    ;(connection.onreconnected.mock.calls[0][0] as () => void)()
    expect(isRealtimeConnected()).toBe(true)
  })

  it('backs up the orders badge every 2 minutes while connected and every 15 s again from the moment it drops', async () => {
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => 'visible' })
    const client = new QueryClient()
    let reads = 0
    const observer = new QueryObserver(client, { ...pendingOrdersQuery, queryFn: async () => ({ new: ++reads, processing: 0 }) })
    const stop = observer.subscribe(() => {})
    render(view(true, client))
    await flush()
    await vi.advanceTimersByTimeAsync(16_000)
    const connectedReads = reads
    // Connected: no poll for two minutes (an order change would refresh it through its announcement).
    await vi.advanceTimersByTimeAsync(100_000)
    expect(reads).toBe(connectedReads)
    await vi.advanceTimersByTimeAsync(20_000)
    expect(reads).toBe(connectedReads + 1)
    // The connection drops and stays away: read after the short wait, then every 15 s.
    const connection = hub.connections[0] as unknown as { onreconnecting: ReturnType<typeof vi.fn> }
    ;(connection.onreconnecting.mock.calls[0][0] as () => void)()
    await vi.advanceTimersByTimeAsync(catchUpWaitMs)
    expect(reads).toBe(connectedReads + 2)
    await vi.advanceTimersByTimeAsync(15_100)
    expect(reads).toBe(connectedReads + 3)
    // The menu badge and the overview card read the one query: both always hold the same number.
    const card = new QueryObserver(client, { ...pendingOrdersQuery, queryFn: async () => ({ new: -1, processing: 0 }) })
    expect(card.getCurrentResult().data).toEqual(observer.getCurrentResult().data)
    stop()
  })
})

// realtime-catch-up.ts: one wave of reads after the background or a dropped connection, and nothing missed.
describe('coming back from the background', () => {
  let visibility: DocumentVisibilityState = 'visible'
  const show = (state: DocumentVisibilityState) => { visibility = state; document.dispatchEvent(new Event('visibilitychange', { bubbles: true })) }
  type Handlers = Record<'onreconnecting' | 'onreconnected' | 'onclose', ReturnType<typeof vi.fn>>
  const connection = (event: keyof Handlers) => {
    hub.connections[0].state = { onreconnecting: 'Reconnecting', onreconnected: 'Connected', onclose: 'Disconnected' }[event]
    ;((hub.connections[0] as unknown as Handlers)[event].mock.calls[0][0] as () => void)()
  }
  const connect = async (client: QueryClient) => { const mounted = render(view(true, client)); await flush(); hub.connections[0].state = 'Connected'; return mounted }
  const focusRead = { staleTime: 30_000, refetchOnWindowFocus: true }
  // The overview as it stands: the queries of the live roots that read on focus, the counts, and one with no announcements.
  const overview = (client: QueryClient) => ({
    live: [['dashboard', 'performance'], ['dashboard', 'integration-matrix'], ['dashboard', 'cancellations'], ['products', 'summary'], ['jobs', 'counts'], ...realtimeBackedPollKeys].map(key => watch(client, key, focusRead)),
    payouts: watch(client, ['reports-payouts', ''], focusRead),
  })
  const start = async () => {
    const client = new QueryClient()
    const page = overview(client)
    await connect(client)
    return { client, ...page }
  }
  const counts = (reads: Array<{ count: number }>) => reads.map(read => read.count)
  const each = (reads: unknown[], count: number) => reads.map(() => count)

  beforeEach(() => { visibility = 'visible'; Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => visibility }) })
  afterEach(() => setRealtimeConnected(false))

  it('makes each focus read once after 10 s away with the connection up, and only for answers over 30 s old', async () => {
    const { client, live, payouts } = await start()
    await vi.advanceTimersByTimeAsync(25_000)
    const fresh = watch(client, ['orders', 'page'], focusRead)
    await flush()
    show('hidden')
    await vi.advanceTimersByTimeAsync(10_000)
    show('visible')
    await flush()
    // At once, the revenue panel with the counts beside it: none of these is announced in full.
    expect(counts([...live, payouts])).toEqual(each([...live, payouts], 2))
    await vi.advanceTimersByTimeAsync(5_000)
    expect(counts([...live, payouts])).toEqual(each([...live, payouts], 2))
    expect(fresh.count).toBe(1)
  })

  it('has the order list read once when the connection turns out dead just after a short absence and stays away', async () => {
    const client = new QueryClient()
    const orders = watch(client, ['orders', 'page'], focusRead)
    await connect(client)
    await vi.advanceTimersByTimeAsync(40_000)
    show('hidden')
    await vi.advanceTimersByTimeAsync(10_000)
    hub.startResult = () => Promise.reject(new Error('Failed to fetch'))
    show('visible')
    await vi.advanceTimersByTimeAsync(2_000)
    connection('onreconnecting')
    await vi.advanceTimersByTimeAsync(catchUpWaitMs + 10)
    expect(orders.count).toBe(2)
    connection('onclose')
    await vi.advanceTimersByTimeAsync(20_000)
    expect(orders.count).toBe(2)
  })

  it.each([['the events come first', false], ['the tick wakes first', true]])('takes "hidden" and "visible" delivered together after hours for a long absence (%s)', async (_name, tickFirst) => {
    const { live } = await start()
    await vi.advanceTimersByTimeAsync(10_000)
    // Suspended: the clock goes on, no timer runs and no event came.
    vi.setSystemTime(Date.now() + 3 * 3_600_000)
    if (tickFirst) await vi.advanceTimersByTimeAsync(5_000)
    show('hidden')
    show('visible')
    await vi.advanceTimersByTimeAsync(300)
    // Held for the connection instead of read now and again when it is back.
    expect(counts(live)).toEqual(each(live, 1))
    connection('onreconnecting')
    connection('onreconnected')
    await vi.advanceTimersByTimeAsync(5_000)
    expect(counts(live)).toEqual(each(live, 2))
    // The next short absence is short again.
    await vi.advanceTimersByTimeAsync(40_000)
    show('hidden')
    await vi.advanceTimersByTimeAsync(2_000)
    show('visible')
    await flush()
    expect(counts(live)).toEqual(each(live, 3))
  })

  it('reads a count that was marked old while hidden, also after a short absence', async () => {
    const { client, live } = await start()
    show('hidden')
    void client.invalidateQueries({ queryKey: [...realtimeBackedPollKeys[0]], refetchType: 'none' })
    await vi.advanceTimersByTimeAsync(5_000)
    show('visible')
    await vi.advanceTimersByTimeAsync(5_000)
    expect(counts(live).reduce((sum, count) => sum + count, 0)).toBe(live.length + 1)
  })

  it('reads everything exactly once when the connection dropped in the background and a change was missed', async () => {
    const client = new QueryClient()
    let stored = 1
    const orders = watch(client, ['orders', 'page'], focusRead, async () => stored)
    const { live } = overview(client)
    await connect(client)
    show('hidden')
    await vi.advanceTimersByTimeAsync(300_000)
    stored = 2
    show('visible')
    await vi.advanceTimersByTimeAsync(300)
    connection('onreconnecting')
    await vi.advanceTimersByTimeAsync(300)
    expect(orders.count).toBe(1)
    connection('onreconnected')
    await vi.advanceTimersByTimeAsync(10_000)
    expect(orders).toMatchObject({ count: 2, data: 2 })
    expect(counts(live)).toEqual(each(live, 2))
  })

  it('does not let polls that ran out in the background read ahead of that one wave', async () => {
    const client = new QueryClient()
    const matrix = watch(client, ['dashboard', 'integration-matrix'], { ...focusRead, refetchInterval: 60_000 })
    await connect(client)
    show('hidden')
    await vi.advanceTimersByTimeAsync(119_500)
    show('visible')
    connection('onreconnecting')
    // The poll's own turn comes 500 ms after the return, the connection after 1 s.
    await vi.advanceTimersByTimeAsync(1_000)
    expect(matrix.count).toBe(1)
    connection('onreconnected')
    await vi.advanceTimersByTimeAsync(1_000)
    expect(matrix.count).toBe(2)
    await vi.advanceTimersByTimeAsync(60_000)
    expect(matrix.count).toBe(3)
  })

  it('reads a query again that was read during the gap', async () => {
    const client = new QueryClient()
    let stored = 1
    const orders = watch(client, ['orders', 'page'], {}, async () => stored)
    await connect(client)
    connection('onreconnecting')
    await vi.advanceTimersByTimeAsync(200)
    void client.refetchQueries({ queryKey: ['orders', 'page'] })
    await flush()
    expect(orders.count).toBe(2)
    stored = 2
    connection('onreconnected')
    await flush()
    expect(orders).toMatchObject({ count: 3, data: 2 })
  })

  it('lets a read under way finish, shows it, and reads that query once more', async () => {
    const client = new QueryClient()
    const answers: Array<(value: string) => void> = []
    const orders = watch(client, ['orders', 'page'], {}, () => new Promise(resolve => { answers.push(resolve as (value: string) => void) }))
    await connect(client)
    connection('onreconnecting')
    connection('onreconnected')
    await flush()
    expect(orders.count).toBe(1)
    answers[0]('gap')
    await flush()
    expect(orders).toMatchObject({ count: 2, data: 'gap' })
    answers[1]('now')
    await flush()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(orders).toMatchObject({ count: 2, data: 'now' })
  })

  it('does not wait for a connection that stays away: read after 1.5 s, and once more when it is back', async () => {
    const { live } = await start()
    hub.startResult = () => Promise.reject(new Error('Failed to fetch'))
    show('hidden')
    connection('onclose')
    await vi.advanceTimersByTimeAsync(60_000)
    expect(counts(live)).toEqual(each(live, 1))
    show('visible')
    await vi.advanceTimersByTimeAsync(catchUpWaitMs + 10)
    expect(counts(live)).toEqual(each(live, 2))
    hub.startResult = null
    await vi.advanceTimersByTimeAsync(60_000)
    expect(counts(live)).toEqual(each(live, 3))
  })

  it('reads the old answers once after a long absence with the connection still up', async () => {
    const { live } = await start()
    show('hidden')
    await vi.advanceTimersByTimeAsync(shortAbsenceMs + 5_000)
    show('visible')
    await flush()
    // Away again before the reads were made, and back a second later: they are still owed.
    show('hidden')
    await vi.advanceTimersByTimeAsync(1_000)
    show('visible')
    await vi.advanceTimersByTimeAsync(catchUpWaitMs + 1_000)
    expect(counts(live)).toEqual(each(live, 2))
  })

  describe('announcements while the tab is hidden (C-07)', () => {
    let id = 0
    const announce = (...resources: string[]) => {
      const on = (hub.connections[0] as unknown as { on: ReturnType<typeof vi.fn> }).on
      const handler = on.mock.calls.find(([name]) => name === 'operationsChanged')![1] as (message: unknown) => void
      handler({ resources, events: resources.map(resource => ({ eventId: `hidden-${id++}`, resource, aggregateType: resource === 'jobs' ? 'IntegrationJob' : 'Order', aggregateId: 'x', status: resource === 'jobs' ? 'DEAD' : null })) })
    }
    const busyMinutes = async (minutes: number) => {
      for (let step = 0; step < minutes * 6; step++) { announce('orders', 'jobs'); await vi.advanceTimersByTimeAsync(10_000) }
    }
    // The job list and an order list as their screens ask for them: neither reads on focus by itself (the panel's default).
    const startWithLists = async () => {
      const client = new QueryClient({ defaultOptions: { queries: { refetchOnWindowFocus: false } } })
      const lists = [['jobs', 'page'], ['jobs', 'running-sends'], ['orders', 'page'], queryKeys.newOrderNotices()].map(key => watch(client, key))
      const returns = watch(client, ['returns', 'list'])
      const { unmount } = await connect(client)
      return { lists, returns, unmount }
    }

    it('reads nothing for ten busy minutes, and each announced root once at the moment the tab is shown', async () => {
      const { lists, returns } = await startWithLists()
      show('hidden')
      await busyMinutes(10)
      expect(counts(lists)).toEqual(each(lists, 1))
      show('visible')
      // No timer runs here: the reads leave with the event itself, not after the wait for the connection.
      await flush()
      expect(counts(lists)).toEqual(each(lists, 2))
      await vi.advanceTimersByTimeAsync(30_000)
      expect(counts(lists)).toEqual(each(lists, 2))
      // Nothing was announced for the returns: they are not read.
      expect(returns.count).toBe(1)
    })

    it('reads a count once, not twice, when its focus read is due at the same moment', async () => {
      const client = new QueryClient()
      const count = watch(client, pendingOrdersQuery.queryKey, focusRead)
      await connect(client)
      show('hidden')
      announce('orders')
      await vi.advanceTimersByTimeAsync(10_000)
      show('visible')
      await flush()
      await vi.advanceTimersByTimeAsync(4_000)
      expect(count.count).toBe(2)
    })

    it('reads at once on an announcement again after the return', async () => {
      const { lists } = await startWithLists()
      show('hidden')
      await busyMinutes(1)
      show('visible')
      await vi.advanceTimersByTimeAsync(20_000)
      announce('jobs')
      await vi.advanceTimersByTimeAsync(300)
      expect(lists[0].count).toBe(3)
    })

    it('reads every announced root once when the connection comes back while hidden, and not again when the tab is shown', async () => {
      const { lists, returns } = await startWithLists()
      show('hidden')
      connection('onreconnecting')
      await vi.advanceTimersByTimeAsync(60_000)
      // The drop alone reads nothing in a hidden tab.
      expect(counts([...lists, returns])).toEqual(each([...lists, returns], 1))
      connection('onreconnected')
      await flush()
      expect(counts([...lists, returns])).toEqual(each([...lists, returns], 2))
      await vi.advanceTimersByTimeAsync(10 * 60_000)
      expect(counts([...lists, returns])).toEqual(each([...lists, returns], 2))
      show('visible')
      await vi.advanceTimersByTimeAsync(30_000)
      expect(counts([...lists, returns])).toEqual(each([...lists, returns], 2))
    })

    it('reads nothing when the tab is shown after the hook was unmounted', async () => {
      const { lists, unmount } = await startWithLists()
      show('hidden')
      await busyMinutes(1)
      unmount()
      show('visible')
      await vi.advanceTimersByTimeAsync(30_000)
      expect(counts(lists)).toEqual(each(lists, 1))
    })
  })
})

it('builds one connection when the tab is shown while the client still loads (99-1)', async () => {
  render(view(true))
  document.dispatchEvent(new Event('visibilitychange'))
  await flush()
  expect(hub.connections).toHaveLength(1)
})
