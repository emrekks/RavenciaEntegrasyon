import './stale.css'

// The rows on screen belong to an older question while the newer one is read (a query's placeholderData): their area is
// dimmed and announced as busy. Whatever acts on a shown row or page is switched off with the same flag.
export function staleArea(stale: boolean, className = '') {
  const classes = [className, stale ? 'is-stale-data' : ''].filter(Boolean).join(' ')
  return { className: classes || undefined, 'aria-busy': stale || undefined }
}

// A button that opens something of a stale row: off while stale, and marked so the area's dimming is its only dimming
// (a button disabled for its own reason keeps the disabled look).
export const staleLock = (stale: boolean) => ({ disabled: stale, 'data-stale-lock': stale || undefined })
