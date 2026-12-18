import { useEffect, useRef, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'
import { onPhoneScreen } from '../../../shared/focus'
import './quick-edit-bar.css'

// The quick edit windows' floating bar (design F, owner 17 Dec 2026): while variants are selected it sits at the bottom of the window's
// scroll area, a few px above the foot: "6 Seçili" and what they are, the İşlem and the value boxes, Uygula and Seçimi Temizle. It slides
// in and out (not under prefers-reduced-motion). It is in the flow at the end of the list, so the list needs room for it only while it is shown.
export function QuickEditBar({ open, count, lead, hideApply, two, title, summary, fields, notes, canApply, busy, onClear }: {
  open: boolean; count: number; summary: string; fields: ReactNode; notes?: ReactNode; canApply: boolean; busy: boolean; onClear: () => void
  /** The line's first words when not "N Seçili" (the editor's window with nothing selected); hideApply: no Uygula (that window's footer applies); title: its hint. */
  lead?: string; hideApply?: boolean; title?: string
  /** A phone shows the price bar in two rows (the boxes under İşlem); the stock bar keeps one. */
  two?: boolean
}) {
  const [mounted, setMounted] = useState(open)
  const [leaving, setLeaving] = useState(false)
  // On a phone the count is a button: pressed, it shows what is selected and Seçimi Temizle in a small card over the bar (the bar stays one row).
  const [peek, setPeek] = useState(false)
  // Hidden (owner, 18 Dec 2026): a small pill at the bottom right, "N Seçili" and an expand button; kept while the window is open, a new selection does not open it.
  const [hidden, setHidden] = useState(false)
  useEffect(() => { if (!open) setPeek(false) }, [open])
  // While it slides out the selection is gone already: the bar keeps showing what it showed.
  const last = useRef({ count, summary })
  if (open) last.current = { count, summary }
  useEffect(() => {
    if (open) { setMounted(true); setLeaving(false); return }
    if (!mounted) return
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) { setMounted(false); return }
    setLeaving(true)
    const timer = window.setTimeout(() => { setMounted(false); setLeaving(false) }, 180)
    return () => window.clearTimeout(timer)
  }, [open, mounted])
  // Hidden, the pill lives in the window's footer (left of the change text), so it never covers the list.
  const [slot, setSlot] = useState<HTMLElement | null>(null)
  useEffect(() => {
    const foot = hidden ? document.querySelector('.rr-qe-modal .rr-m-foot') : null
    if (!foot) return setSlot(null)
    const element = document.createElement('span'); element.className = 'rr-qe-footpill'; foot.prepend(element); setSlot(element)
    return () => element.remove()
  }, [hidden])
  if (!mounted) return null
  const shown = open ? { count, summary } : last.current
  if (hidden) return slot && createPortal(
    <button type="button" className="rr-qe-pill" aria-expanded={false} aria-label="Seçim çubuğunu göster"
      onClick={() => setHidden(false)}><span><b>{lead ?? `${shown.count} Seçili`}</b><i className="rr-qe-tri rr-up" aria-hidden="true" /></span></button>,
    slot)
  return <div className={`rr-qe-bar${leaving ? ' rr-leaving' : ''}`} role="region" aria-label="Seçili varyantlara uygula" title={title}>
    <div className={`rr-qe-applyrow${two ? ' rr-qe-two' : ''}`}>
      {onPhoneScreen()
        ? <button type="button" className="rr-qe-scope" aria-expanded={peek} onClick={() => setPeek(value => !value)}><b>{lead ?? `${shown.count} Seçili`}</b><i className="rr-qe-chev" aria-hidden="true" /></button>
        : <span className="rr-qe-scope"><b>{lead ?? `${shown.count} Seçili`}</b><small>{shown.summary}</small></span>}
      {peek && <div className="rr-qe-pop" role="group" aria-label="Seçim"><span>{shown.summary}</span><button type="button" className="rr-btn" disabled={count === 0} onClick={() => { setPeek(false); onClear() }}>Seçimi Temizle</button></div>}
      {fields}
      {!hideApply && <button type="submit" className="rr-btn rr-primary rr-qe-apply" disabled={busy || !canApply} title="Değeri tablodaki hücrelere taslak olarak yazar; kaydetmez.">Uygula</button>}
      <button type="button" className="rr-btn rr-qe-clear" disabled={count === 0} onClick={onClear} aria-label="Seçimi Temizle">Seçimi Temizle</button>
    </div>
    {notes}
    <button type="button" className="rr-qe-hide" aria-expanded aria-label="Seçim çubuğunu gizle" title="Gizle" onClick={() => { setPeek(false); setHidden(true) }}><span><i className="rr-qe-tri" aria-hidden="true" /></span></button>
  </div>
}

