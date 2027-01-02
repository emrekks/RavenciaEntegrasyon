import { useEffect, useRef, useState } from 'react'
import { scrollParent } from './components/useStuckBottom'

// A table of a window that can hold thousands of rows draws the first ones and adds the next as the end comes near while scrolling
// (2 Jan 2027: 1.980 rows at once froze a phone for seconds at the opening and at every tick). The rows still to come hold their place as one
// empty row of about their height. The counts, the totals and what is sent are read from the data, never from the rows drawn.
const firstRows = 60
const moreRows = 120

/** `rows`: the same array while they are the same rows. Without IntersectionObserver (tests) all are drawn. */
export function useGrowingRows<T>(rows: readonly T[], colSpan: number) {
  const all = typeof IntersectionObserver === 'undefined'
  const [grown, setGrown] = useState({ rows, count: firstRows })
  const count = all ? rows.length : Math.min(rows.length, grown.rows === rows ? grown.count : firstRows)
  const end = useRef<HTMLTableRowElement>(null)
  const [rowHeight, setRowHeight] = useState(0)
  useEffect(() => {
    const element = end.current
    if (!element) return undefined
    const drawn = (element.getBoundingClientRect().top - (element.parentElement?.getBoundingClientRect().top ?? 0)) / count
    if (drawn > 0) setRowHeight(current => Math.abs(current - drawn) > 1 ? drawn : current)
    const observer = new IntersectionObserver(entries => { if (entries.some(entry => entry.isIntersecting)) setGrown({ rows, count: count + moreRows }) }, { root: scrollParent(element), rootMargin: '100% 0px' })
    observer.observe(element)
    return () => observer.disconnect()
  }, [rows, count])
  const left = rows.length - count
  return left > 0
    ? { shown: rows.slice(0, count), pending: <tr ref={end} aria-hidden="true"><td colSpan={colSpan} style={{ height: Math.round(left * rowHeight), padding: 0, border: 0 }} /></tr> }
    : { shown: rows, pending: null }
}
