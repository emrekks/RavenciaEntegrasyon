import { useLayoutEffect, useState, type RefObject } from 'react'

// Where an (i) mark goes when its row or card is one button already (a button inside a button is not allowed): the label ends in an empty
// slot of the mark's width (4 px gap + 14 px mark), and the mark, a sibling of that button, lies over the slot. The place is the slot's, from
// the left and top of the positioned host (the closest element matching hostSelector); the mark stays inside its label's right edge when the
// label is cut short. The host's size is watched, so it follows a resize, a font coming in or a longer label.
export function useTipSlotPlace(slot: RefObject<HTMLElement | null>, hostSelector: string) {
  const [at, setAt] = useState<{ left: number; top: number } | null>(null)
  useLayoutEffect(() => {
    const node = slot.current, host = node?.closest<HTMLElement>(hostSelector)
    if (!node || !host) return undefined
    const place = () => {
      const box = node.getBoundingClientRect(), around = host.getBoundingClientRect(), text = node.parentElement?.getBoundingClientRect()
      const left = Math.min(box.left - around.left + 4, (text ? text.right - around.left : Infinity) - 14)
      const top = box.top + box.height / 2 - around.top - 8
      setAt(was => was && Math.abs(was.left - left) < .25 && Math.abs(was.top - top) < .25 ? was : { left, top })
    }
    place()
    if (typeof ResizeObserver === 'undefined') return undefined
    const watch = new ResizeObserver(place)
    watch.observe(host)
    return () => watch.disconnect()
  })
  return at
}
