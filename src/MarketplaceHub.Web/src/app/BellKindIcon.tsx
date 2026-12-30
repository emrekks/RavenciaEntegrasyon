import type { BellKind } from '../shared/notification-kind'

// The menu's box, İşlem Takibi's "!", the panel's "i" and list, drawn on a 16 px grid (owner, 30 Dec 2026: "hd durmuyor", then "1920 de
// hala bi tırtıklı"). Every line is 2 px and its edges stand on whole pixels: Windows draws them with the graphics card, which breaks a
// 1.5 px line of a 100% screen into steps. So little detail that 16 px holds it. The strokes are CSS (notification-panel.css).
const ring = 'M8 1a7 7 0 1 1 0 14 7 7 0 0 1 0-14z'
const glyphs: Record<BellKind | 'ALL', string> = {
  ALL: 'M1 3h2M5 3h10M1 8h2M5 8h10M1 13h2M5 13h10',
  PROBLEM: `${ring}M8 4v5M8 10v2`,
  ORDER: 'M8 1.2l6 3.3v7l-6 3.3-6-3.3v-7zM2 4.5 8 8l6-3.5M8 8v6.8',
  INFO: `${ring}M8 4v2M8 7v5`
}

export const BellGlyph = ({ lines }: { lines: string }) => <svg className="rv-bell-glyph" viewBox="0 0 16 16" aria-hidden="true"><path d={lines} /></svg>

/** One icon per kind, on its tab and on its rows. */
export const BellKindIcon = ({ kind }: { kind: BellKind | 'ALL' }) => <BellGlyph lines={glyphs[kind]} />
