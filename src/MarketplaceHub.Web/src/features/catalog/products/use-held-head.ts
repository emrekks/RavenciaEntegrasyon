import { useCallback, useLayoutEffect, useRef } from 'react'

// Düşük Stok: a pressed model opens (or closes) where it is (owner, 25 Dec 2026). Its head is measured before the press and
// put back at the same height, in the same frame, when the list is drawn again: the body scrolls by the difference, and where
// it cannot scroll that far (the model that closed stood above, near the list's end or start) the list keeps that room.
export function useHeldHead(open: string | null) {
  const gridRef = useRef<HTMLDivElement>(null)
  const held = useRef<{ id: string; top: number } | null>(null)
  const headOf = (id: string) => gridRef.current?.querySelector<HTMLElement>(`[data-low-model="${id}"] > .rr-lowf-h`) ?? null
  const hold = useCallback((id: string) => {
    const head = headOf(id)
    held.current = head ? { id, top: head.getBoundingClientRect().top } : null
  }, [])
  // The kept room goes with the list it was made for (a new search, category, sort or tab).
  const release = useCallback(() => { gridRef.current?.removeAttribute('style') }, [])
  useLayoutEffect(() => {
    const press = held.current
    held.current = null
    const grid = gridRef.current
    const head = press && headOf(press.id)
    const body = grid?.closest<HTMLElement>('.rr-m-body')
    if (!press || !grid || !head || !body) return
    grid.removeAttribute('style')
    const off = () => head.getBoundingClientRect().top - press.top
    body.scrollTop += off()
    const rest = off()
    if (rest < -0.5) grid.style.marginTop = `${-rest}px`
    else if (rest > 0.5) { grid.style.paddingBottom = `${rest}px`; body.scrollTop += rest }
    // Only a head that is not seen at all (pressed by the keyboard out of view) is brought in, by the least scroll.
    const seen = head.getBoundingClientRect(), view = body.getBoundingClientRect()
    if (seen.bottom < view.top || seen.top > view.bottom) head.scrollIntoView({ block: 'nearest' })
  }, [open])
  return { gridRef, hold, release }
}
