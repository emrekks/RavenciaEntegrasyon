import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiRequestError } from '../../../shared/api'
import { useCursorPager, type CursorPager } from '../../../shared/list/useCursorPager'

// The products list's pages: another filter, search, status tab, sort or page size (`listKey`) goes back to page 1 and forgets the
// cursors (useCursorPager). `pagerKey` names this round of the list: a page address opened after its cursor ran out (an hour) starts
// the list again at page 1 with no cursor of it kept (L43-3). `keyNow` is the round on screen now, for a read that began on the one
// before (Tümünü Seç, a jump to a page): it must not touch this one.
export function useProductListPager(listKey: string, initialPage: number, initialCursors: Record<number, string | null>) {
  const [round, setRound] = useState(0)
  const pagerKey = `${listKey}|${round}`
  const pager = useCursorPager({ resetKey: pagerKey, initialPage, initialCursors })
  const keyNow = useRef(pagerKey)
  keyNow.current = pagerKey
  const restart = useCallback(() => setRound(value => value + 1), [])
  return { pager, pagerKey, keyNow, restart }
}

// Starts the list again when its cursor has run out, and says whether the rows on screen are still the list before's, faded while
// another filter loads: they cannot be ticked into the new list's selection (L43-8).
export function useListRowsState(query: { error: Error | null; isPlaceholderData: boolean }, listKey: string, restart: () => void) {
  const { error, isPlaceholderData } = query
  useEffect(() => { if (error instanceof ApiRequestError && error.code === 'INVALID_CURSOR') restart() }, [error, restart])
  const rowsKey = useRef(listKey)
  if (!isPlaceholderData) rowsKey.current = listKey
  return rowsKey.current !== listKey
}

// A page past the end (its products were deleted, or an old address) goes to the last page, or to page 1 when the last page's cursor
// was never read: without it the request answers page 1's rows.
export function useLastProductPage(pager: CursorPager, pageSize: number, totalCount: number | null | undefined) {
  useEffect(() => {
    if (totalCount == null) return
    const last = Math.max(1, Math.ceil(totalCount / pageSize))
    if (pager.page > last) pager.setPage(pager.knows(last) ? last : 1)
  }, [pager, pageSize, totalCount])
}
