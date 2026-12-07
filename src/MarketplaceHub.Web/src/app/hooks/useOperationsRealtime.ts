import { useEffect } from 'react'
import { useQueryClient, type Query } from '@tanstack/react-query'
import type { HubConnection } from '@microsoft/signalr'
import { RecentOperationEventIds } from '../operations-event-deduplication'
import { RealtimeInvalidationThrottle, realtimeInvalidationsFor, realtimeReconnectQueryKeys, skipsRealtimeRefetch, type RealtimeEvent } from '../realtime-query-keys'
import { onUnauthorized } from '../../shared/api/client'
import { queryKeys } from '../../shared/api/query-keys'
import { isRealtimeConnected, setRealtimeConnected } from '../../shared/realtime-connection'
import { menuBadgeKeys } from '../menu-badge-refresh'

// The polls that run as a backup while the connection is up (pollUnlessRealtime): the menu counts a realtime announcement
// refreshes and the bell. The problem counts poll on their own interval whatever the connection does.
export const realtimeBackedPollKeys: readonly (readonly string[])[] = [menuBadgeKeys.orders, menuBadgeKeys.returns, menuBadgeKeys.invoices, menuBadgeKeys.questions, queryKeys.newOrderNotices()]

/** How long after an order change the bell looks again for its "Yeni Sipariş" notice (written when the read ends). */
export const newOrderNoticeDelayMs = 1500

// Seconds before the next connection try: 3, 6, 12, 24, then every 60.
export function realtimeRetryDelayMs(attempt: number) {
  return Math.min(60_000, 3000 * 2 ** Math.max(0, attempt))
}

// The SignalR client (~84 KB) is not part of the first load: it is read after the first screen has rendered. A failed
// read (a deploy replaced the chunk, the network dropped) is tried again with the same backoff as a failed start.
const loadSignalR = () => import('@microsoft/signalr')

export function useOperationsRealtime(enabled: boolean) {
  const client = useQueryClient()
  useEffect(() => {
    if (!enabled) return
    let stopped = false
    let failures = 0
    let retryTimer: number | null = null
    let flushTimer: number | null = null
    let connection: HubConnection | null = null
    let signedOut: (error: unknown) => boolean = () => false
    const seenEvents = new RecentOperationEventIds()
    const pendingResources = new Set<string>()
    const pendingEvents: RealtimeEvent[] = []
    const refetchable = (query: Query) => !skipsRealtimeRefetch(query.queryKey, query.state.data)
    const throttle = new RealtimeInvalidationThrottle(queryKey => { void client.invalidateQueries({ queryKey, predicate: refetchable }) })
    // The job a screen has open (İşlem Takibi's detail) follows its own changes at once.
    const isWatchedJob = (jobId: string) => client.getQueryCache().findAll({ queryKey: queryKeys.job(jobId), exact: true, type: 'active' }).length > 0
    // The bell's "Yeni Sipariş" row is written when the order read ends, after its orders were announced here: an order
    // change looks for it once more a moment later (the 60 s poll is the backstop).
    let noticeTimer: number | null = null
    const refreshNewOrderNoticesSoon = () => {
      if (noticeTimer !== null) window.clearTimeout(noticeTimer)
      noticeTimer = window.setTimeout(() => { noticeTimer = null; void client.invalidateQueries({ queryKey: queryKeys.newOrderNotices() }) }, newOrderNoticeDelayMs)
    }
    const flush = () => {
      flushTimer = null
      const resources = [...pendingResources]
      const events = pendingEvents.splice(0)
      pendingResources.clear()
      for (const invalidation of realtimeInvalidationsFor(resources, events, isWatchedJob)) throttle.request(invalidation)
      if (resources.some(resource => resource.toLowerCase() === 'orders')) refreshNewOrderNoticesSoon()
    }
    // After the connection comes back, by SignalR's own reconnect or by a new start, anything may have changed meanwhile.
    let hadConnection = false
    const refreshAfterGap = () => {
      for (const queryKey of realtimeReconnectQueryKeys) void client.invalidateQueries({ queryKey, predicate: refetchable })
    }
    // While the connection is up the menu counts and the bell poll only as a backup (shared/realtime-connection.ts). When
    // it drops they are read at once, which also puts their polls back on their own short intervals (a query recomputes
    // its interval on every change); a hidden tab only marks them old and reads them when it is shown again.
    const connectedNow = () => setRealtimeConnected(true)
    const dropped = () => {
      if (!isRealtimeConnected()) return
      setRealtimeConnected(false)
      const refetchType = document.visibilityState === 'hidden' ? 'none' : 'active'
      for (const queryKey of realtimeBackedPollKeys) void client.invalidateQueries({ queryKey, exact: true, refetchType })
    }
    const scheduleStart = () => {
      if (stopped || retryTimer !== null) return
      retryTimer = window.setTimeout(() => { retryTimer = null; void start() }, realtimeRetryDelayMs(failures))
      failures += 1
    }
    const build = async () => {
      const signalR = await loadSignalR()
      signedOut = error => error instanceof signalR.HttpError && (error.statusCode === 401 || error.statusCode === 403)
      const built = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/operations')
        .withAutomaticReconnect([0, 1000, 3000, 10_000])
        .configureLogging(signalR.LogLevel.Warning)
        .build()
      built.on('operationsChanged', ({ resources, events }: { resources?: string[]; events?: RealtimeEvent[] }) => {
        if (!seenEvents.shouldProcess((events ?? []).map(event => event.eventId))) return
        for (const resource of resources ?? []) pendingResources.add(resource)
        pendingEvents.push(...(events ?? []))
        if (flushTimer === null) flushTimer = window.setTimeout(flush, 250)
      })
      built.onreconnecting(dropped)
      built.onreconnected(() => { connectedNow(); refreshAfterGap() })
      built.onclose(() => { dropped(); scheduleStart() })
      return built
    }
    const start = async () => {
      if (stopped) return
      try {
        connection ??= await build()
        if (stopped || connection.state !== 'Disconnected') return
        await connection.start()
        failures = 0
        connectedNow()
        // Started again after the connection closed (a gap longer than the automatic reconnect: a deploy, sleep, a
        // network change): changes announced meanwhile were missed, as after an automatic reconnect.
        if (hadConnection) refreshAfterGap()
        hadConnection = true
      } catch (error) {
        // The session is gone: trying again cannot help; the app shows the sign-in screen and a new sign-in starts over.
        if (signedOut(error)) { stopped = true; onUnauthorized(); return }
        scheduleStart()
      }
    }
    void start()
    // WEB-ALTYAPI-2 step 3: a tab that becomes visible again (back from sleep, another tab) with the connection down does
    // not wait out the backoff (up to 60 s): it tries at once, and a successful start refreshes the lists.
    const reconnectWhenVisible = () => {
      if (stopped || document.visibilityState !== 'visible') return
      if (connection && connection.state !== 'Disconnected') return
      if (retryTimer !== null) { window.clearTimeout(retryTimer); retryTimer = null }
      void start()
    }
    document.addEventListener('visibilitychange', reconnectWhenVisible)
    return () => {
      stopped = true
      setRealtimeConnected(false)
      document.removeEventListener('visibilitychange', reconnectWhenVisible)
      if (retryTimer !== null) window.clearTimeout(retryTimer)
      if (flushTimer !== null) window.clearTimeout(flushTimer)
      if (noticeTimer !== null) window.clearTimeout(noticeTimer)
      throttle.dispose()
      void connection?.stop()
    }
  }, [client, enabled])
}
