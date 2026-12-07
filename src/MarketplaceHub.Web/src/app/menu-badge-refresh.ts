import { useEffect } from 'react'
import { useQueryClient, type QueryClient } from '@tanstack/react-query'
import { RealtimeInvalidationThrottle } from './realtime-query-keys'
import { queryKeys } from '../shared/api/query-keys'
import { pendingOrdersQuery } from '../shared/order-navigation-count'
import { problemCountsQuery } from '../features/operations/problem-counts'
import { pollUnlessRealtime } from '../shared/realtime-connection'

// The menu badges and what each one reads. One rule for all of them: when the page that shows the same thing has just
// read it again, or any change a person made went through (a mutation), the badge reads again too, so it never lags
// behind the page (owner, 4 Dec 2026: İadeler said Aksiyon Bekleyen 0 while the menu still said 3).
export const menuBadgeKeys = {
  orders: pendingOrdersQuery.queryKey,
  returns: queryKeys.dashboardBootstrap(),
  invoices: queryKeys.invoiceWorkspaceSummary(),
  questions: queryKeys.questions('navigation-waiting'),
  problems: problemCountsQuery.queryKey,
} as const
const allBadgeKeys: readonly (readonly string[])[] = Object.values(menuBadgeKeys)

// How often the badges read again while the tab is on screen and the realtime channel is down (the orders badge keeps
// its own 15 s, see pendingOrdersQuery); while it is up, every 2 minutes as a backup (shared/realtime-connection.ts).
export const menuBadgeRefetchMs = 30_000
export const menuBadgeRefetchInterval = pollUnlessRealtime(menuBadgeRefetchMs)
// A badge is read again at most this often because of a page or a mutation: the first at once, one more at the end.
export const menuBadgeRefreshThrottleMs = 3_000
// A page that read within this long of its badge's own read says nothing the badge does not (both opened together).
export const menuBadgeSameReadMs = 2_000

const idOf = (key: readonly unknown[]) => key.join('\u0000')
const badgeIds = new Set(allBadgeKeys.map(idOf))

// The page queries (by root) whose fresh answer says the badge may have moved.
const badgesByRoot: Record<string, readonly (readonly string[])[]> = {
  orders: [menuBadgeKeys.orders, menuBadgeKeys.invoices],
  shipment: [menuBadgeKeys.orders, menuBadgeKeys.invoices],
  'invoice-workspace-page': [menuBadgeKeys.invoices],
  invoice: [menuBadgeKeys.invoices],
  'invoice-viewer': [menuBadgeKeys.invoices],
  returns: [menuBadgeKeys.returns],
  return: [menuBadgeKeys.returns],
  'return-quarantine': [menuBadgeKeys.returns],
  questions: [menuBadgeKeys.questions],
  jobs: [menuBadgeKeys.problems],
  job: [menuBadgeKeys.problems],
  'operational-issues': [menuBadgeKeys.problems],
}

/** The badges a page query that just read successfully asks to read again (none for a badge's own query). */
export function badgesAfterQuery(queryKey: readonly unknown[]): readonly (readonly string[])[] {
  if (badgeIds.has(idOf(queryKey))) return []
  return badgesByRoot[String(queryKey[0])] ?? []
}

/** Installs the rule on one query client; returns the function that removes it. */
export function installMenuBadgeRefresh(client: QueryClient): () => void {
  const throttle = new RealtimeInvalidationThrottle(queryKey => {
    // A tab that is not on screen only marks the badge old; it reads when the person returns (refetchOnWindowFocus).
    void client.invalidateQueries({ queryKey, exact: true, refetchType: document.visibilityState === 'hidden' ? 'none' : 'active' }, { cancelRefetch: false })
  })
  const request = (keys: readonly (readonly string[])[]) => { for (const queryKey of keys) throttle.request({ queryKey, minIntervalMs: menuBadgeRefreshThrottleMs }) }
  const stopQueries = client.getQueryCache().subscribe(event => {
    if (event.type !== 'updated' || event.action.type !== 'success') return
    const pageReadAt = event.query.state.dataUpdatedAt
    // A badge read together with the page (the screen just opened) is not read a second time.
    request(badgesAfterQuery(event.query.queryKey).filter(key => (client.getQueryState(key)?.dataUpdatedAt ?? 0) <= pageReadAt - menuBadgeSameReadMs))
  })
  const stopMutations = client.getMutationCache().subscribe(event => {
    if (event.type === 'updated' && event.action.type === 'success') request(allBadgeKeys)
  })
  return () => { stopQueries(); stopMutations(); throttle.dispose() }
}

export function useMenuBadgeRefresh() {
  const client = useQueryClient()
  useEffect(() => installMenuBadgeRefresh(client), [client])
}
