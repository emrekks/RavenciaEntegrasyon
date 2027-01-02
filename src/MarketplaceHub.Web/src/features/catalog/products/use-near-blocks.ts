import { useEffect, useLayoutEffect, useState, type RefObject } from 'react'
import { scrollParent } from '../../../shared/components/useStuckBottom'

// A long list of the quick edit window draws only the blocks of rows on and around the screen (owner report, 2 Jan 2027: 33 models, 1.980
// variants; drawing every row froze a phone 11 s at opening and 3-5 s at every tick and key). A block that is not drawn is an empty box of
// the same height, so the scrollbar and the rows' places are those of the whole list. Only the drawing is cut: the selection, the drafts,
// Uygula and Kaydet work on the variants' data, never on the rows on screen.
// Drawn: the blocks within one screen above and below the visible part, and the block holding the focus with its two neighbours, so a box
// being typed in keeps its keyboard when it is scrolled away, and Tab, Enter and the arrows always find the next row.
const canWatch = () => typeof IntersectionObserver !== 'undefined'
export const blockOf = (element: Element | null) => { const at = element?.closest<HTMLElement>('[data-block]')?.dataset.block; return at === undefined ? null : Number(at) }

const same = (left: ReadonlySet<number>, right: ReadonlySet<number>) => left.size === right.size && [...left].every(item => right.has(item))

/** `layout`: changes when the blocks do (another product list, other rows); `content`: when what a row shows may have (not while scrolling). Without IntersectionObserver (tests) every block is drawn. */
export function useNearBlocks(list: RefObject<HTMLElement | null>, long: boolean, layout: unknown, content: unknown) {
  const windowed = long && canWatch()
  const [near, setNear] = useState<ReadonlySet<number>>(() => new Set([0]))
  const [focused, setFocused] = useState<number | null>(null)
  const [rowHeight, setRowHeight] = useState(0)
  // A row's own height, read from a drawn one (a phone's rows are taller, and its text size can be set larger).
  useLayoutEffect(() => {
    const height = windowed ? list.current?.querySelector('.rr-pc-row')?.getBoundingClientRect().height : 0
    if (height && Math.abs(height - rowHeight) > 0.01) setRowHeight(height)
  }, [list, windowed, content, rowHeight])
  useLayoutEffect(() => {
    const element = list.current
    if (!windowed || !element || !rowHeight) return undefined
    const blocks = [...element.querySelectorAll<HTMLElement>('[data-block]')]
    const scroller = scrollParent(element)
    // What is near is worked out once before the first paint, so the window never opens with empty cards.
    const view = scroller?.getBoundingClientRect() ?? { top: 0, bottom: window.innerHeight }
    const ahead = view.bottom - view.top
    const first = new Set(blocks.filter(block => { const box = block.getBoundingClientRect(); return box.bottom >= view.top - ahead && box.top <= view.bottom + ahead }).map(block => Number(block.dataset.block)))
    setNear(current => same(current, first) ? current : first)
    const observer = new IntersectionObserver(entries => setNear(current => {
      const next = new Set(current)
      for (const entry of entries) { const at = Number((entry.target as HTMLElement).dataset.block); if (entry.isIntersecting) next.add(at); else next.delete(at) }
      return same(current, next) ? current : next
    }), { root: scroller, rootMargin: '100% 0px' })
    for (const block of blocks) observer.observe(block)
    return () => observer.disconnect()
  }, [list, windowed, layout, rowHeight])
  useEffect(() => {
    const element = list.current
    if (!windowed || !element) return undefined
    const enter = (event: FocusEvent) => setFocused(blockOf(event.target as Element))
    const leave = (event: FocusEvent) => { if (!element.contains(event.relatedTarget as Node | null)) setFocused(null) }
    element.addEventListener('focusin', enter); element.addEventListener('focusout', leave)
    return () => { element.removeEventListener('focusin', enter); element.removeEventListener('focusout', leave) }
  }, [list, windowed])
  return {
    drawn: (block: number) => !windowed || near.has(block) || (focused !== null && Math.abs(block - focused) <= 1),
    heightOf: (rows: number) => Math.round(rows * rowHeight * 100) / 100
  }
}
