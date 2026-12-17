import { useEffect, useRef, useState, type ReactNode } from 'react'

// The quick edit windows' floating bar (design F, owner 17 Dec 2026): while variants are selected it sits at the bottom of the window's
// scroll area, a few px above the foot: "6 Seçili" and what they are, the İşlem and the value boxes, Uygula and Seçimi Temizle. It slides
// in and out (not under prefers-reduced-motion). It is in the flow at the end of the list, so the list needs room for it only while it is shown.
export function QuickEditBar({ open, count, lead, hideApply, title, summary, fields, notes, canApply, busy, onClear }: {
  open: boolean; count: number; summary: string; fields: ReactNode; notes?: ReactNode; canApply: boolean; busy: boolean; onClear: () => void
  /** The line's first words when not "N Seçili" (the editor's window with nothing selected); hideApply: no Uygula (that window's footer applies); title: its hint. */
  lead?: string; hideApply?: boolean; title?: string
}) {
  const [mounted, setMounted] = useState(open)
  const [leaving, setLeaving] = useState(false)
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
  if (!mounted) return null
  const shown = open ? { count, summary } : last.current
  return <div className={`rr-qe-bar${leaving ? ' rr-leaving' : ''}`} role="region" aria-label="Seçili varyantlara uygula" title={title}>
    <div className="rr-qe-applyrow">
      <span className="rr-qe-scope"><b>{lead ?? `${shown.count} Seçili`}</b><small>{shown.summary}</small></span>
      {fields}
      {!hideApply && <button type="submit" className="rr-btn rr-primary rr-qe-apply" disabled={busy || !canApply} title="Değeri tablodaki hücrelere taslak olarak yazar; kaydetmez.">Uygula</button>}
      <button type="button" className="rr-btn rr-qe-clear" disabled={count === 0} onClick={onClear} aria-label="Seçimi Temizle"><span className="rr-qe-clear-t">Seçimi Temizle</span><span className="rr-qe-clear-x" aria-hidden="true">×</span></button>
    </div>
    {notes}
  </div>
}

// The window's head with the product's main picture at the left (owner, 17 Dec 2026); pressed, the picture is enlarged (the panel's image preview).
export function QuickEditHead({ image, crumb, title, model, onEnlarge }: { image: string; crumb: string; title: string; model?: string; onEnlarge: () => void }) {
  return <div className="rr-qe-head"><button type="button" className="rr-qe-thumb" aria-label="Ürün görselini büyüt" onClick={onEnlarge}><img src={image} alt="" /></button>
    <div><div className="rr-crumb">{crumb}</div><h2 title={title}>{title}</h2>{model && <p>{model}</p>}</div></div>
}
