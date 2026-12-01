import { useEffect, useState } from 'react'
import { UiIcon } from './UiIcon'

// The one pagination of the panel (the "rr" look of Ürünler, Siparişler and İadeler): numbered pages, previous and next
// arrows, and "Sayfaya Git" with a Git button. Pages are 1-based. hasNext lets a cursor-based list say that a page
// after the last known one exists.
// The page list: page 1 and the last page are always there, so both stay one click away. Up to 7 pages show every
// page; more pages show 7 slots (numbers and "…" gaps, null = gap) whatever the current page, so the arrows do not move
// while paging. A gap always hides at least two pages (one hidden page is shown as a number instead).
export function pagerPages(page: number, totalPages: number): Array<number | null> {
  const total = Math.max(1, Math.floor(totalPages))
  if (total <= 7) return Array.from({ length: total }, (_, index) => index + 1)
  const current = Math.min(Math.max(1, Math.floor(page)), total)
  const range = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, index) => from + index)
  if (current <= 4) return [...range(1, 5), null, total]
  if (current >= total - 3) return [1, null, ...range(total - 4, total)]
  return [1, null, current - 1, current, current + 1, null, total]
}

// The numbered buttons (and gaps) of the rr pager; shared by every list so they all page the same way.
export function PagerNumbers({ page, totalPages, disabled = false, onGo }: { page: number; totalPages: number; disabled?: boolean; onGo: (page: number) => void }) {
  const total = Math.max(1, totalPages)
  return <>{pagerPages(page, total).map((value, index) => value === null
    ? <span key={`gap-${index}`} className="rr-pages-gap" aria-hidden="true">…</span>
    : <button key={value} type="button" className={value === page ? 'rr-on' : undefined} data-of={value === page ? total : undefined} data-edge={total > 1 && (value === 1 || value === total) ? '' : undefined} aria-current={value === page ? 'page' : undefined} aria-label={total > 1 && value === 1 ? 'Sayfa 1, ilk sayfa' : total > 1 && value === total ? `Sayfa ${total}, son sayfa` : undefined} disabled={disabled} onClick={() => onGo(value)}>{value}</button>)}</>
}

export function Pager({ page, totalPages, hasNext, onPageChange, onPrevious, onNext, disabled = false, className, ariaLabel = 'Sayfalama' }: { page: number; totalPages: number; hasNext?: boolean; onPageChange: (page: number) => void; onPrevious?: () => void; onNext?: () => void; disabled?: boolean; className?: string; ariaLabel?: string }) {
  const safeTotal = Math.max(1, totalPages)
  const safePage = Math.min(Math.max(1, page), safeTotal)
  const [draft, setDraft] = useState('')
  useEffect(() => setDraft(''), [safePage])
  const go = (next: number) => { if (Number.isFinite(next) && next >= 1) onPageChange(Math.min(safeTotal, Math.max(1, Math.floor(next)))) }
  const jump = () => { go(Number(draft)); setDraft('') }
  return <nav className={['rr', 'rr-pager', 'rr-pager-bare', className].filter(Boolean).join(' ')} aria-label={ariaLabel}>
    <div className="rr-pages">
      <button type="button" aria-label="Önceki" disabled={disabled || safePage <= 1} onClick={() => (onPrevious ? onPrevious() : go(safePage - 1))}><UiIcon name="chevronLeft" size={16} /></button>
      <PagerNumbers page={safePage} totalPages={safeTotal} disabled={disabled} onGo={go} />
      <button type="button" aria-label="Sonraki" disabled={disabled || !(hasNext ?? safePage < safeTotal)} onClick={() => (onNext ? onNext() : go(safePage + 1))}><UiIcon name="chevronRight" size={16} /></button>
    </div>
    <label className="rr-jump"><span className="rr-jump-label">Sayfaya Git</span><input className="rr-in" type="number" inputMode="numeric" min={1} max={safeTotal} placeholder={String(safePage)} aria-label="Sayfa numarası" value={draft} disabled={disabled} onChange={event => setDraft(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); jump() } }} /><button type="button" className="rr-btn" disabled={disabled} onClick={jump}>Git</button></label>
  </nav>
}
