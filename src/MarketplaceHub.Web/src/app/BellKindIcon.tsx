import type { ReactNode } from 'react'
import type { BellKind } from '../shared/notification-kind'

// The menu's box, İşlem Takibi's "!", the panel's "i" and list, drawn on a 16 px grid: the main set is drawn on 24, and at 16 px on a
// 100% screen its 1.33 px lines fall between two pixels and turn grey (owner, 30 Dec 2026: "hd durmuyor"). Here a line stands on a
// pixel: straight 1.5 px lines at .5, the 2 px stems at whole numbers.
const ring = <circle cx="8" cy="8" r="6.5" />
const glyphs: Record<BellKind | 'ALL', ReactNode> = {
  ALL: <><path d="M6 3.5h8.5M6 7.5h8.5M6 11.5h8.5" /><path d="M2.5 3.5h.01M2.5 7.5h.01M2.5 11.5h.01" /></>,
  PROBLEM: <>{ring}<path strokeWidth="2" d="M8 5v3.2M8 11h.01" /></>,
  ORDER: <>
    <path d="M6.75 1.9a1.5 1.5 0 0 1 1.5 0l4.5 2.55a1.5 1.5 0 0 1 .75 1.3v4.5a1.5 1.5 0 0 1-.75 1.3l-4.5 2.55a1.5 1.5 0 0 1-1.5 0l-4.5-2.55a1.5 1.5 0 0 1-.75-1.3v-4.5a1.5 1.5 0 0 1 .75-1.3z" />
    <path d="M7.5 14.2V8M1.8 4.9 7.5 8l5.7-3.1M4.5 3.2l5.8 3.2" />
  </>,
  INFO: <>{ring}<path strokeWidth="2" d="M8 8v3M8 5h.01" /></>
}

/** One icon per kind, on its tab and on its rows. */
export function BellKindIcon({ kind }: { kind: BellKind | 'ALL' }) {
  return <svg className="rv-bell-glyph" viewBox="0 0 16 16" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">{glyphs[kind]}</svg>
}
