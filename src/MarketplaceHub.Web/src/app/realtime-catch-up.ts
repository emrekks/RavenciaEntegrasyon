import { focusManager, notifyManager, type Query, type QueryClient } from '@tanstack/react-query'
import { isRealtimeConnected } from '../shared/realtime-connection'
import { queryKeys } from '../shared/api/query-keys'
import { menuBadgeKeys } from './menu-badge-refresh'
import { realtimeReconnectQueryKeys, skipsRealtimeRefetch } from './realtime-query-keys'

// What the panel reads again after it was in the background, or after the realtime connection dropped.
//
// THE RULE. A change is announced only while the connection is up, so an answer is complete only when its read BEGAN after
// the connection (last) came up. When it comes back, every announced query (realtimeReconnectQueryKeys) whose read began
// before that moment is read once more, whether it was read before the drop or during the gap; a read that began after it is
// left alone. A read under way at that moment is not cancelled: it finishes, the screen shows it, and it is read once more.
//
// ONE WAVE. Coming back to the panel used to read the same queries up to three times: on the focus, on the drop the phone
// noticed a moment later, and when the connection was up again. The first two now wait `catchUpWaitMs` for the
// connection, whose wave reads all of it; when it does not come in time they are read then, as before.
//
// While the focus waits TanStack is told the page is not focused yet, so the polls whose time ran out while the phone held
// the app still do not all read in that moment either.
//
// SHORT ABSENCE. Back within `shortAbsenceMs` with the connection up, nothing announced is read: every change arrived.
// Queries without announcements follow their own refetchOnWindowFocus at once in every case.

/** How long the focus and the drop wait for the connection before they read by themselves. */
export const catchUpWaitMs = 1_500
/** An absence this short with the connection up reads no announced query. */
export const shortAbsenceMs = 30_000

// The polls that run as a backup while the connection is up (pollUnlessRealtime): the menu counts a realtime announcement
// refreshes and the bell. The problem counts poll on their own interval whatever the connection does.
export const realtimeBackedPollKeys: readonly (readonly string[])[] = [menuBadgeKeys.orders, menuBadgeKeys.returns, menuBadgeKeys.invoices, menuBadgeKeys.questions, queryKeys.newOrderNotices()]

const announcedRoots: ReadonlySet<unknown> = new Set(realtimeReconnectQueryKeys.map(key => key[0]))
const announced = (query: Query) => announcedRoots.has(query.queryKey[0])
const backedPollIds: ReadonlySet<string> = new Set(realtimeBackedPollKeys.map(key => JSON.stringify(key)))
const backedPoll = (query: Query) => backedPollIds.has(JSON.stringify(query.queryKey))
const onScreen = () => document.visibilityState !== 'hidden'

/** Installs the rule on one query client. `hadConnection`: a connection stood before, so one is expected back. */
export function installRealtimeCatchUp(client: QueryClient, hadConnection: () => boolean) {
  let timer: number | null = null
  // What waits for the connection: the reads of the focus, and the counts whose backup poll lost its announcements.
  let focusWaits = false
  let dropWaits = false
  let hiddenAt: number | null = onScreen() ? null : Date.now()

  const queries = (filter: (query: Query) => boolean) => client.getQueryCache().getAll().filter(filter)
  // What TanStack does on a focus, for these queries: the stale ones that ask for it are read, a waiting retry goes on.
  const focus = (list: Query[]) => notifyManager.batch(() => { for (const query of list) query.onFocus() })
  const stopWaiting = () => { if (timer !== null) window.clearTimeout(timer); timer = null }
  const settled = () => {
    stopWaiting()
    dropWaits = false
    if (!focusWaits) return
    focusWaits = false
    // Focused again (unless hidden): TanStack makes the focus reads it held back, joining the ones already under way.
    focusManager.setFocused(undefined)
  }
  const wait = () => {
    stopWaiting()
    timer = window.setTimeout(() => {
      const dropped = dropWaits
      settled()
      if (dropped) void client.refetchQueries({ predicate: backedPoll, type: 'active' }, { cancelRefetch: false })
    }, catchUpWaitMs)
  }

  const shown = () => {
    const absence = hiddenAt === null ? 0 : Date.now() - hiddenAt
    void client.resumePausedMutations()
    if (!hadConnection()) { hiddenAt = null; focus(queries(() => true)); return }
    focus(queries(query => !announced(query)))
    if (isRealtimeConnected() && absence < shortAbsenceMs) {
      hiddenAt = null
      // Marked old while hidden (a badge, a drop), or waiting for the focus to go on.
      focus(queries(query => announced(query) && (query.state.isInvalidated || query.state.fetchStatus !== 'idle')))
      return
    }
    focusWaits = true
    focusManager.setFocused(false)
    wait()
  }
  const hidden = () => {
    // Hidden again before the reads of the last return were made: the absence goes on from its first moment.
    if (!focusWaits) hiddenAt = Date.now()
    settled()
  }
  const onVisibility = () => { if (onScreen()) shown(); else hidden() }
  // The one listener of TanStack's focus: it decides per query instead of telling every query at once.
  focusManager.setEventListener(() => {
    document.addEventListener('visibilitychange', onVisibility)
    return () => document.removeEventListener('visibilitychange', onVisibility)
  })

  return {
    /** The connection dropped: the backed polls are marked old (which puts them back on their own short intervals) and read after the wait. */
    dropped() {
      void client.invalidateQueries({ predicate: backedPoll, refetchType: 'none' })
      if (!onScreen()) return
      dropWaits = true
      wait()
    },
    /** The connection is back after a gap: the one wave. */
    returned() {
      const wave = (query: Query) => announced(query) && !skipsRealtimeRefetch(query.queryKey, query.state.data)
      const underWay = new Set(queries(query => wave(query) && query.state.fetchStatus !== 'idle'))
      void client.invalidateQueries({ predicate: query => wave(query) && !underWay.has(query) }, { cancelRefetch: false })
      for (const query of underWay) {
        const readAgain = () => { void client.invalidateQueries({ predicate: other => other === query }, { cancelRefetch: false }) }
        void query.fetch(undefined, { cancelRefetch: false }).then(readAgain, readAgain)
      }
      settled()
    },
    dispose() {
      settled()
      // TanStack's own listener again (focusManager's default).
      focusManager.setEventListener(onFocus => {
        const listener = () => onFocus()
        window.addEventListener('visibilitychange', listener, false)
        return () => window.removeEventListener('visibilitychange', listener)
      })
    },
  }
}
