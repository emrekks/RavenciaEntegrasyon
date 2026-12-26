import { useEffect, useState, type ReactNode, type Ref } from 'react'
import { useMediaQuery } from '../hooks/useMediaQuery'
import { UiIcon } from './UiIcon'

// The one pagination of the panel, on every list (Ürünler, Siparişler, İadeler, Faturalar, İşlem Takibi, the job and
// monitor windows, Eşleştirmeler, Raporlar): one row with the record summary on the left ("1–20 / 2.638 kayıt"), the
// numbered pages with previous and next arrows, and "Sayfaya Git" with a Git button on the right. Pages are 1-based.
// The page size picker ("Sayfa Başına") stays in the list card's header, where every list keeps it.
// A list of one page shows only its summary (nothing at all without one).

// The page list, one rule at every width: the first and the last page, the current page and its neighbours (`neighbours` on
// each side: 2 on desktop and tablet, 1 on a phone, 0 on a narrow phone) are always there; a skipped range is a "…" gap
// (null), and a range of exactly one page shows that page's number instead (never "1 … 3"). The window is computed here,
// not hidden by CSS.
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

const count = (value: number) => value.toLocaleString('tr-TR')

/**
 * The summary of a page: "21–40 / 2.638 kayıt" (rows 21 to 40 of 2.638). Without a total (a list read by cursor whose end
 * is not known yet) only the rows shown: "21–40 kayıt". No rows: "0 kayıt".
 */
export function pagerSummary({ page, pageSize, shown, total, noun = 'kayıt' }: { page: number; pageSize: number; shown: number; total?: number | null; noun?: string }) {
  if (shown <= 0) return `${count(total ?? 0)} ${noun}`
  const first = (Math.max(1, page) - 1) * pageSize + 1
  const range = `${count(first)}–${count(first + shown - 1)}`
  return total == null ? `${range} ${noun}` : `${range} / ${count(total)} ${noun}`
}

/** A typed "Sayfaya Git" value as a page, or null when it is not one (empty, not a whole number, below 1). */
export function jumpTarget(draft: string, totalPages: number, openEnded = false): number | null {
  const value = Number(draft.trim())
  if (draft.trim() === '' || !Number.isFinite(value) || value < 1) return null
  const page = Math.floor(value)
  return openEnded ? page : Math.min(Math.max(1, Math.floor(totalPages)), page)
}

function PagerNumbers({ page, totalPages, openEnded, disabled, held, onGo }: { page: number; totalPages: number; openEnded: boolean; disabled: boolean; held: boolean; onGo: (page: number) => void }) {
  const phone = useMediaQuery('(max-width: 760px)')
  const narrow = useMediaQuery('(max-width: 420px)')
  const items = pagerPages(page, totalPages, narrow ? 0 : phone ? 1 : 2)
  // A list whose end is not known yet ends in a gap: there are pages after the last one read.
  if (openEnded) items.push(null)
  const edge = (value: number) => value === 1 ? 'Sayfa 1, ilk sayfa' : !openEnded && value === totalPages ? `Sayfa ${totalPages}, son sayfa` : undefined
  return <>{items.map((value, index) => value === null
    ? <span key={`gap-${index}`} className="rr-pages-gap" aria-hidden="true" title={openEnded && index === items.length - 1 ? 'Daha eski kayıtlar var' : undefined}>…</span>
    : <button key={value}
      type="button"
      className={value === page ? 'rr-on' : undefined}
      aria-current={value === page ? 'page' : undefined}
      aria-label={totalPages > 1 || openEnded ? edge(value) : undefined}
      disabled={disabled}
      aria-disabled={held || undefined}
      onClick={() => { if (value !== page) onGo(value) }}>
      {value}
    </button>)}</>
}

export type PagerProps = {
  page: number
  /** The pages known; with openEnded more may follow. */
  totalPages: number
  /** A page after this one exists (a cursor list may know it before it knows the page count). */
  hasNext?: boolean
  /** The list's end is not known yet (read by cursor): a gap follows the last page and "Sayfaya Git" is not capped. */
  openEnded?: boolean
  /** Rows are being read for the page asked for: the controls wait and a spinner says so. */
  loading?: boolean
  onPageChange: (page: number) => void
  onPrevious?: () => void
  onNext?: () => void
  disabled?: boolean
  /** What is listed is being read again: clicks are ignored, but unlike disabled the buttons keep focus and look. */
  held?: boolean
  /** The record summary on the left, usually pagerSummary(…). */
  summary?: ReactNode
  className?: string
  ariaLabel?: string
  /** The bar itself (Ürünler reads the next page ahead when it comes near). */
  ref?: Ref<HTMLElement>
}

export function Pager({ page, totalPages, hasNext, openEnded = false, loading = false, onPageChange, onPrevious, onNext, disabled = false, held = false, summary, className, ariaLabel = 'Sayfalama', ref }: PagerProps) {
  const safeTotal = Math.max(1, Math.floor(totalPages))
  const safePage = openEnded ? Math.max(1, Math.floor(page)) : Math.min(Math.max(1, Math.floor(page)), safeTotal)
  const [draft, setDraft] = useState('')
  useEffect(() => setDraft(''), [safePage])
  const nextExists = hasNext ?? (safePage < safeTotal || openEnded)
  const single = safeTotal <= 1 && !nextExists && !openEnded
  if (single && !summary) return null
  const locked = disabled || loading
  const target = jumpTarget(draft, safeTotal, openEnded)
  const go = (next: number) => { if (!held && next !== safePage) onPageChange(next) }
  const back = () => { if (held) return; if (onPrevious) onPrevious(); else go(safePage - 1) }
  const forward = () => { if (held) return; if (onNext) onNext(); else go(safePage + 1) }
  // While held nothing is asked, so what was typed stays for when the list is here.
  const jump = () => { if (held) return; if (target !== null) go(target); setDraft('') }
  return <nav ref={ref} className={['rr', 'rr-pager', className].filter(Boolean).join(' ')} aria-label={ariaLabel} aria-busy={loading || undefined}>
    {summary || loading ? <span className="rr-pager-sum">{summary}{loading ? <span className="rr-pager-busy" role="status"><UiIcon name="sync" size={14} className="rv-button-loading-icon" />Yükleniyor…</span> : null}</span> : null}
    {single ? null : <>
      <div className="rr-pages">
        <button type="button" aria-label="Önceki" disabled={locked || safePage <= 1} aria-disabled={held || undefined} onClick={back}><UiIcon name="chevronLeft" size={16} /></button>
        <PagerNumbers page={safePage} totalPages={safeTotal} openEnded={openEnded} disabled={locked} held={held} onGo={go} />
        <button type="button" aria-label="Sonraki" disabled={locked || !nextExists} aria-disabled={held || undefined} onClick={forward}><UiIcon name="chevronRight" size={16} /></button>
      </div>
      <label className="rr-jump">
        <span className="rr-jump-label">Sayfaya Git</span>
        <input className="rr-in"
          type="number"
          inputMode="numeric"
          min={1}
          max={openEnded ? undefined : safeTotal}
          placeholder={String(safePage)}
          aria-label="Sayfa numarası"
          aria-invalid={draft.trim() !== '' && target === null ? true : undefined}
          value={draft}
          disabled={locked}
          readOnly={held}
          onChange={event => setDraft(event.target.value)}
          onKeyDown={event => { if (event.key === 'Enter') { event.preventDefault(); jump() } }} />
        <button type="button" className="rr-btn" disabled={locked || target === null} aria-disabled={held || undefined} onClick={jump}>Git</button>
      </label>
    </>}
  </nav>
}
