import { useLayoutEffect, useRef, useState, type CSSProperties } from 'react'

// A block whose content loads later (a list, a strip) keeps the height it had the last time it was shown on this kind
// of screen while it loads, so what sits under it does not jump down when the content arrives. Heights are kept apart
// for phones and wider screens.
export function useRememberedHeight<T extends HTMLElement>(key: string, loading: boolean): { ref: React.RefObject<T | null>; style: CSSProperties | undefined } {
  const ref = useRef<T>(null)
  const storageKey = `rv-height:${key}:${typeof window !== 'undefined' && window.matchMedia('(max-width: 760px)').matches ? 'phone' : 'wide'}`
  const [stored] = useState(() => { try { return Number(localStorage.getItem(storageKey)) || 0 } catch { return 0 } })
  const written = useRef(stored)
  useLayoutEffect(() => {
    const element = ref.current
    if (loading || !element) return
    const height = Math.round(element.getBoundingClientRect().height)
    if (height === written.current) return
    written.current = height
    try { localStorage.setItem(storageKey, String(height)) } catch { /* storage unavailable */ }
  })
  return { ref, style: loading && stored ? { minHeight: stored } : undefined }
}
