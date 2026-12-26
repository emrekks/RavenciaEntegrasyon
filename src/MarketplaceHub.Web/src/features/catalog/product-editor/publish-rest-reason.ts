import { theirOwn } from '../products/publish-gaps/gap-texts'

/** On a partly live card, what the variants (or colours) not live yet would meet if sent. */
export function restReason({ ready, blocked, rest, unit, gaps, leftOut }: { ready: boolean; blocked: boolean; rest: number; unit: string; gaps: number; leftOut: number }) {
  if (ready && !leftOut) return { key: 'rest', text: `Kalan ${rest} ${unit} yayına hazır`, tone: 'success' }
  // Counted only where both numbers are variants; what stays back has its own heading.
  if (ready) return unit === 'varyant' && rest > leftOut ? { key: 'rest', text: `Kalan ${rest} varyantın ${theirOwn(rest - leftOut)} yayına hazır`, tone: 'success' } : null
  return blocked && rest > 0 ? { key: 'rest', text: `Kalan ${rest} ${unit}${unit === 'renk' ? 'te' : 'ta'} ${gaps} eksik`, tone: 'danger' } : null
}
