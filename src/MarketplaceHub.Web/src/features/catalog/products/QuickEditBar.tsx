import { useEffect, useRef, useState, type ReactNode } from 'react'
import { createPortal } from 'react-dom'

// The quick edit windows' apply row (owner, 18 Dec 2026): with two or more variants selected the window's footer grows a row above its
// note and buttons: "6 Seçili" and what they are, the İşlem and the value boxes, Uygula and Seçimi Temizle. Nothing to open or close, and it
// never covers the table. The row is drawn into the footer (a portal), so it can sit there although the footer belongs to the window.
export function QuickEditBar({ open, idle, count, lead, hideApply, two, title, summary, fields, notes, canApply, busy, onClear }: {
  open: boolean; count: number; summary: string; fields: ReactNode; notes?: ReactNode; canApply: boolean; busy: boolean; onClear: () => void
  /** The line's first words when not "N Seçili" (the editor's window with nothing selected); hideApply: no Uygula (that window's footer applies); title: its hint. */
  lead?: string; hideApply?: boolean; title?: string
  /** idle: fewer than two variants selected; the row keeps its place, dimmed and inert, so the window never changes size. */
  idle?: boolean
  /** The price row has two boxes (a phone puts them side by side under İşlem); the stock row has one. */
  two?: boolean
}) {
  const [foot, setFoot] = useState<Element | null>(null)
  const apply = useRef<HTMLButtonElement>(null)
  useEffect(() => setFoot(open ? document.querySelector('.rr-qe-modal .rr-m-foot') : null), [open])
  // The footer is outside the window's form: Enter in a box presses Uygula (which submits that form).
  const row = useRef<HTMLDivElement>(null)
  useEffect(() => {
    const element = row.current
    const enter = (event: globalThis.KeyboardEvent) => { if (event.key === 'Enter' && event.target instanceof HTMLInputElement) { event.preventDefault(); apply.current?.click() } }
    element?.addEventListener('keydown', enter)
    return () => element?.removeEventListener('keydown', enter)
  }, [open, foot])
  if (!open || !foot) return null
  return createPortal(<div className={`rr-qe-bar${idle ? ' is-idle' : ''}`} role="region" aria-label="Seçili varyantlara uygula" inert={idle || undefined}>
    <div className={`rr-qe-applyrow${two ? ' rr-qe-two' : ''}`} title={title}
      ref={row}>
      <span className="rr-qe-scope"><b>{lead ?? `${count} Seçili`}</b><small>{summary}</small></span>
      {fields}
      {!hideApply && <button ref={apply} type="submit" form="product-quick-edit-form" className="rr-btn rr-primary rr-qe-apply" disabled={busy || !canApply} title="Değeri tablodaki hücrelere taslak olarak yazar; kaydetmez.">Uygula</button>}
      <button type="button" className="rr-btn rr-qe-clear" disabled={count === 0} onClick={onClear} aria-label="Seçimi Temizle">Seçimi Temizle</button>
    </div>
    {notes}
  </div>, foot)
}
