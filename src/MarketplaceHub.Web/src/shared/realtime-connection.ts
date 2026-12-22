// Whether the realtime channel (app/hooks/useOperationsRealtime) is up. While it is, every order, return, invoice and
// question change reaches the panel as an announcement that refreshes the menu counts and the bell at once, so their
// polls only back it up and run every few minutes (PRF-002: an idle tab made ~670 requests an hour). When the channel
// drops, the polls go back to their own short intervals at once (app/realtime-catch-up.ts reads them when it stays away).

let connected = false
const listeners = new Set<() => void>()

export function isRealtimeConnected() {
  return connected
}

export function setRealtimeConnected(next: boolean) {
  if (next === connected) return
  connected = next
  for (const listener of [...listeners]) listener()
}

export function subscribeRealtimeConnection(listener: () => void) {
  listeners.add(listener)
  return () => { listeners.delete(listener) }
}

/** The backup poll of a count a realtime announcement refreshes (the menu badges). */
export const realtimeBackupPollMs = 120_000
/** The bell's backup poll: an unchanged list is answered 304 without its body (GET /notifications/new-orders). */
export const realtimeBellBackupPollMs = 300_000

/**
 * A refetchInterval for a poll that realtime announcements also refresh: its own interval while the channel is down,
 * the longer backup interval while it is up. TanStack Query asks again after every read and every invalidation.
 */
export function pollUnlessRealtime(ownMs: number, connectedMs: number = realtimeBackupPollMs) {
  return () => connected ? Math.max(ownMs, connectedMs) : ownMs
}
