import { useEffect, useState } from 'react'
import { useMediaQuery } from '../hooks/useMediaQuery'
import { UiIcon } from './UiIcon'

// The one pagination of the panel (the "rr" look of Ürünler, Siparişler and İadeler): numbered pages, previous and next
// arrows, and "Sayfaya Git" with a Git button. Pages are 1-based. hasNext lets a cursor-based list say that a page
// after the last known one exists.
// The page list, one rule at every width: the first and the last page, the current page and its neighbours (`neighbours` on
// each side: 1 on a phone, 2 elsewhere) are always there; a skipped range is a "…" gap (null), and a range of exactly one
// page shows that page's number instead (never "1 … 3"). The window is computed here, not hidden by CSS.
export function pagerPages(page: number, totalPages: number, neighbours = 2): Array<number | null> {
  const total = Math.max(1, Math.floor(totalPages))
  const current = Math.min(Math.max(1, Math.floor(page)), total)
  const shown = new Set([1, total])
  for (let value = current - neighbours; value <= current + neighbours; value += 1) if (value >= 1 && value <= total) shown.add(value)
  const sorted = [...shown].sort((left, right) => left - right)
  const out: Array<number | null> = []
  sorted.forEach((value, index) => {
    const before = sorted[index - 1]
    if (before !== undefined && value - before === 2) out.push(before + 1)
    else if (before !== undefined && value - before > 2) out.push(null)
    out.push(value)
  })
  return out
}

// The numbered buttons (and gaps) of the rr pager; shared by every list so they all page the same way.
export function PagerNumbers({ page, totalPages, disabled = false, onGo }: { page: number; totalPages: number; disabled?: boolean; onGo: (page: number) => void }) {
  const total = Math.max(1, totalPages)
  const phone = useMediaQuery('(max-width: 760px)')
  return <>{pagerPages(page, total, phone ? 1 : 2).map((value, index) => value === null
    ? <span key={`gap-${index}`} className="rr-pages-gap" aria-hidden="true">…</span>
    : <button key={
      value
    }
      type="button"
      className={
      value === page ? 'rr-on' : undefined
    }
      data-of={
      value === page ? total : undefined
    }
      data-edge={
      total > 1 && (value === 1 || value === total) ? '' : undefined
    }
      aria-current={
      value === page ? 'page' : undefined
    }
      aria-label={
      total > 1 && value === 1 ? 'Sayfa 1, ilk sayfa' : total > 1 && value === total ? `Sayfa ${total}, son sayfa` : undefined
    }
      disabled={
      disabled
    }
      onClick={
      () => onGo(value)
    }>
      {value}
    </button>)
    }
    </>
}

export function Pager({
  page,
  totalPages,
  hasNext,
  onPageChange,
  onPrevious,
  onNext,
  disabled = false,
  className,
  ariaLabel = 'Sayfalama'
}: {
  page: number;
  totalPages: number;
  hasNext?: boolean;
  onPageChange: (page: number) => void;
  onPrevious?: () => void;
  onNext?: () => void;
  disabled?: boolean;
  className?: string;
  ariaLabel?: string
}) {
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
    <label className="rr-jump">
      <span className="rr-jump-label">Sayfaya Git</span>
      <input className="rr-in"
        type="number"
        inputMode="numeric"
        min={
        1
      }
        max={
        safeTotal
      }
        placeholder={
        String(safePage)
      }
        aria-label="Sayfa numarası"
        value={
        draft
      }
        disabled={
        disabled
      }
        onChange={
        event => setDraft(event.target.value)
      }
        onKeyDown={
        event => { if (event.key === 'Enter') { event.preventDefault(); jump() } }
      } />
      <button type="button" className="rr-btn" disabled={disabled} onClick={jump}>Git</button>
    </label>
  </nav>
}
