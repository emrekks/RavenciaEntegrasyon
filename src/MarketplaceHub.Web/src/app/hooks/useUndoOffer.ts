import { useCallback, useEffect, useRef, useState } from 'react'

export const undoOfferMs = 7000

/**
 * "Geri Al" for a few seconds after something was done. `commit` is what may only happen once it cannot be taken back any more: when
 * the time is over, another offer takes its place, the window closes or the page goes away (before the page's own last sends, which
 * listen to the same event without capture).
 */
export function useUndoOffer() {
  const [text, setText] = useState<string | null>(null)
  const held = useRef<{ undo: () => void; commit?: () => void; timer: number } | null>(null)
  const settle = useCallback((undo: boolean) => {
    const offer = held.current
    held.current = null
    if (!offer) return
    window.clearTimeout(offer.timer)
    if (undo) offer.undo()
    else offer.commit?.()
    setText(null)
  }, [])
  useEffect(() => {
    const leave = () => settle(false)
    window.addEventListener('pagehide', leave, { capture: true })
    return () => { window.removeEventListener('pagehide', leave, { capture: true }); leave() }
  }, [settle])
  const offer = (message: string, undo: () => void, commit?: () => void) => {
    settle(false)
    held.current = { undo, commit, timer: window.setTimeout(() => settle(false), undoOfferMs) }
    setText(message)
  }
  return { text, offer, undo: () => settle(true) }
}
