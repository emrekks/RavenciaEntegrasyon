import type { ReactNode } from 'react'

// **Bold** and a {{tone|badge}} in a tip (the marketplace logo's name and state): drawn as bold text and a small coloured badge, read as "Name, State".
export const plainTip = (tip: string) => tip.replaceAll('**', '').replace(/ ?\{\{[^|}]*\|([^}]*)\}\}/g, ', $1')
export const richTip = (tip: string): ReactNode => tip.includes('**') ? tip.split(/(\*\*[^*]*\*\*|\{\{[^|}]*\|[^}]*\}\})/).filter(Boolean).map((part, index) => {
  if (part.startsWith('**')) return <b key={index}>{part.slice(2, -2)}</b>
  const badge = /^\{\{([^|}]*)\|([^}]*)\}\}$/.exec(part)
  return badge ? <span key={index} className={`rr-tip-badge rr-tip-badge-${badge[1]}`}>{badge[2]}</span> : <span key={index} className="rr-tip-plain">{part}</span>
}) : tip
