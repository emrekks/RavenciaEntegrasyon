import { useEffect } from 'react'
import { useQueryClient, type Query } from '@tanstack/react-query'
import type { HubConnection } from '@microsoft/signalr'
import { RecentOperationEventIds } from '../operations-event-deduplication'
import { RealtimeInvalidationThrottle, realtimeInvalidationsFor, skipsRealtimeRefetch, type RealtimeEvent } from '../realtime-query-keys'
import { onUnauthorized, screenAccountHeader } from '../../shared/api/client'
import { queryKeys } from '../../shared/api/query-keys'
import { isRealtimeConnected, setRealtimeConnected } from '../../shared/realtime-connection'
import { screenAccount } from '../../shared/storage-scope'
import { installRealtimeCatchUp } from '../realtime-catch-up'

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
    // One build for tries that overlap (the tab shown while the client still loads); a failed one is built again.
    let building: Promise<HubConnection> | null = null
    let signedOut: (error: unknown) => boolean = () => false
    const seenEvents = new RecentOperationEventIds()
    const pendingResources = new Set<string>()
    const pendingEvents: RealtimeEvent[] = []
    const refetchable = (query: Query) => !skipsRealtimeRefetch(query.queryKey, query.state.data)
    // A tab nobody sees does not read on an announcement (C-07): it only marks the answers old and reads each announced root
    // once, at the moment the tab is shown again. The connection stays up, so nothing announced meanwhile is lost.
    const unseen = new Map<string, readonly string[]>()
    const refresh = (queryKey: readonly string[]) => {
      const hidden = document.visibilityState === 'hidden'
      if (hidden) unseen.set(queryKey.join('\u0000'), queryKey)
      void client.invalidateQueries({ queryKey, predicate: refetchable, refetchType: hidden ? 'none' : 'active' })
    }
    const readUnseen = () => {
      if (document.visibilityState === 'hidden') return
      const roots = [...unseen.values()]
      unseen.clear()
      roots.forEach(refresh)
    }
    // Added before the catch-up's own listener, so its focus reads join these instead of being cancelled by them.
    document.addEventListener('visibilitychange', readUnseen)
    const throttle = new RealtimeInvalidationThrottle(refresh)
    // The job a screen has open (İşlem Takibi's detail) follows its own changes at once.
    const isWatchedJob = (jobId: string) => client.getQueryCache().findAll({ queryKey: queryKeys.job(jobId), exact: true, type: 'active' }).length > 0
    // The bell's "Yeni Sipariş" row is written when the order read ends, after its orders were announced here: an order
    // change looks for it once more a moment later (the 60 s poll is the backstop).
    let noticeTimer: number | null = null
    const refreshNewOrderNoticesSoon = () => {
      if (noticeTimer !== null) window.clearTimeout(noticeTimer)
      noticeTimer = window.setTimeout(() => { noticeTimer = null; refresh(queryKeys.newOrderNotices()) }, newOrderNoticeDelayMs)
    }
    const flush = () => {
      flushTimer = null
      const resources = [...pendingResources]
      const events = pendingEvents.splice(0)
      pendingResources.clear()
      for (const invalidation of realtimeInvalidationsFor(resources, events, isWatchedJob)) throttle.request(invalidation)
      if (resources.some(resource => resource.toLowerCase() === 'orders')) refreshNewOrderNoticesSoon()
    }
    // After the connection comes back, by SignalR's own reconnect or by a new start, anything may have changed meanwhile:
    // what is read again then, on a drop and when the panel comes back from the background is one rule (realtime-catch-up.ts).
    let hadConnection = false
    const catchUp = installRealtimeCatchUp(client, () => hadConnection)
    const connectedNow = () => setRealtimeConnected(true)
    const dropped = () => {
      if (!isRealtimeConnected()) return
      setRealtimeConnected(false)
      catchUp.dropped()
    }
    const scheduleStart = () => {
      if (stopped || retryTimer !== null) return
      retryTimer = window.setTimeout(() => { retryTimer = null; void start() }, realtimeRetryDelayMs(failures))
      failures += 1
    }
    const build = async () => {
      const signalR = await loadSignalR()
      signedOut = error => error instanceof signalR.HttpError && (error.statusCode === 401 || error.statusCode === 403)
      // Asked at each connect and reconnect: the browser may hold another account's session by then (screenAccountHeader).
      const account = screenAccount()
      const built = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/operations', account ? { headers: { [screenAccountHeader]: account } } : {})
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
      built.onreconnected(() => { connectedNow(); catchUp.returned() })
      built.onclose(() => { dropped(); scheduleStart() })
      return built
    }
    const start = async () => {
      if (stopped) return
      try {
        connection ??= await (building ??= build().finally(() => { building = null }))
        if (stopped || connection.state !== 'Disconnected') return
        await connection.start()
        failures = 0
        connectedNow()
        // Started again after the connection closed (a gap longer than the automatic reconnect: a deploy, sleep, a
        // network change): changes announced meanwhile were missed, as after an automatic reconnect.
        if (hadConnection) catchUp.returned()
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
      document.removeEventListener('visibilitychange', readUnseen)
      if (retryTimer !== null) window.clearTimeout(retryTimer)
      if (flushTimer !== null) window.clearTimeout(flushTimer)
      if (noticeTimer !== null) window.clearTimeout(noticeTimer)
      throttle.dispose()
      catchUp.dispose()
      void connection?.stop()
    }
  }, [client, enabled])
}
