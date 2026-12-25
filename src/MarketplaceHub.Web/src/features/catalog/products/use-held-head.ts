import { useCallback, useLayoutEffect, useRef } from 'react'

// Düşük Stok: a pressed model opens (or closes) where it is (owner, 25 Dec 2026). Its head is measured before the press and
// the body scrolls by the difference, in the same frame, when the list is drawn again. At the start or end of the list it
// cannot always scroll that far; the head then moves, and no room is kept for it.
export function useHeldHead(open: string | null) {
  const gridRef = useRef<HTMLDivElement>(null)
  const held = useRef<{ id: string; top: number } | null>(null)
  const headOf = (id: string) => gridRef.current?.querySelector<HTMLElement>(`[data-low-model="${id}"] > .rr-lowf-h`) ?? null
  const hold = useCallback((id: string) => {
    const head = headOf(id)
    held.current = head ? { id, top: head.getBoundingClientRect().top } : null
  }, [])
  useLayoutEffect(() => {
    const press = held.current
    held.current = null
    const head = press && headOf(press.id)
    const body = gridRef.current?.closest<HTMLElement>('.rr-m-body')
    if (!press || !head || !body) return
    body.scrollTop += head.getBoundingClientRect().top - press.top
    // Only a head that is not seen at all is brought in, by the least scroll.
    const seen = head.getBoundingClientRect(), view = body.getBoundingClientRect()
    if (seen.bottom < view.top || seen.top > view.bottom) head.scrollIntoView({ block: 'nearest' })
  }, [open])
  return { gridRef, hold }
}
