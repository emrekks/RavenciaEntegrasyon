import { useCallback, useRef, useState, type SetStateAction } from 'react'

export type CursorPagerOptions = {
  /** Everything that makes it another list (filters, search, tab, sort, page size): a change goes back to page 1 and
   * forgets the cursors read for the list before. */
  resetKey: string
  /** The page an address opened (W16). */
  initialPage?: number
  /** The cursors an address carried, by page (page 1 needs none). */
  initialCursors?: Record<number, string | null>
}

export type CursorPager = {
  page: number
  /** Opens a page (and its cursor) of the list this same update turns to: a link's own filters and page together. Stable between renders. */
  open: (page: number, cursors?: Record<number, string | null>) => void
  /** Stable between renders. */
  setPage: (next: SetStateAction<number>) => void
  /** The cursor that reads the page shown; null for page 1 and for a page whose cursor is not known yet. */
  cursor: string | null
  cursorOf: (page: number) => string | null
  /** A cursor for this page was read (page 1 always is). */
  knows: (page: number) => boolean
  /** Keeps the cursor an answer gave for a page; nothing happens when it is already known, so it may run while rendering.
   * Stable between renders, so an effect that calls it does not run again for it. With `forKey` (the resetKey the work
   * started on) a cursor read for a list that has since changed is dropped. */
  rememberCursor: (page: number, cursor: string | null, forKey?: string) => void
}

// key null: the page was opened for the list the next render shows (open).
type PagerState = { page: number; cursors: Record<number, string | null>; key: string | null }

/**
 * The numbered pages of a list the server pages by cursor: the page shown, the cursor of every page read so far, and the
 * way back to page 1 when the list changes. The reset happens in the render that shows the other list, so no request
 * goes out for the new filters with the old page's cursor.
 */
export function useCursorPager({ resetKey, initialPage = 1, initialCursors = {} }: CursorPagerOptions): CursorPager {
  const [state, setState] = useState<PagerState>(() => ({ page: initialPage, cursors: { ...initialCursors, 1: null }, key: resetKey }))
  let current = state
  if (state.key !== resetKey) {
    current = state.key === null ? { ...state, key: resetKey } : { page: 1, cursors: { 1: null }, key: resetKey }
    setState(current)
  }
  // The state this render shows, for the stable callbacks' "already so" checks.
  const shown = useRef(current)
  shown.current = current
  const { page, cursors } = current
  const cursorOf = (target: number) => target > 1 ? cursors[target] ?? null : null

  const open = useCallback((target: number, known: Record<number, string | null> = {}) => setState({ page: target, cursors: { ...known, 1: null }, key: null }), [])
  const setPage = useCallback((next: SetStateAction<number>) => {
    if (next === shown.current.page) return
    setState(previous => {
      const target = typeof next === 'function' ? next(previous.page) : next
      return target === previous.page ? previous : { ...previous, page: target }
    })
  }, [])
  const rememberCursor = useCallback((target: number, cursor: string | null, forKey?: string) => {
    if (shown.current.cursors[target] === cursor && (forKey === undefined || shown.current.key === forKey)) return
    setState(previous => (forKey !== undefined && previous.key !== forKey) || previous.cursors[target] === cursor ? previous : { ...previous, cursors: { ...previous.cursors, [target]: cursor } })
  }, [])

  return {
    page,
    open,
    setPage,
    cursor: cursorOf(page),
    cursorOf,
    knows: target => target === 1 || cursors[target] !== undefined,
    rememberCursor
  }
}

/**
 * A list whose last page was emptied (its returns approved, its orders sent on) goes to the page that is the last one now, before an
 * empty list is drawn. Only a settled answer of this very page moves it: not the page before's rows, not one being read again.
 */
export function useLeaveEmptyPage({ page, setPage }: Pick<CursorPager, 'page' | 'setPage'>, pageSize: number, query: { data?: { items: readonly unknown[]; totalCount?: number | null }; isFetching: boolean; isPlaceholderData: boolean }) {
  const last = Math.ceil((query.data?.totalCount ?? 0) / pageSize)
  if (last && page > last && !query.data?.items.length && !query.isFetching && !query.isPlaceholderData) setPage(last)
}
