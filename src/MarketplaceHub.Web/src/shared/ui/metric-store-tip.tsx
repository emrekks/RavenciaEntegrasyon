import type { ReactNode, RefObject } from 'react'
import { UiIcon } from '../components/UiIcon'
import { useTipSlotPlace } from './tip-slot'
import { cargoLabel } from '../components/CargoProviderIcon'
import { RrLogo } from './rr-components'

// The panel a summary card opens on hover or keyboard focus (Siparişler: the stores behind a card; İadeler: the
// platforms behind "Aksiyon Bekleyen"): one row per store or platform, its logo, name and figure, and under a line, when
// given, the cargo companies in words. The card carries .rr-metric-tipped and a tabIndex; the CSS in
// orders/order-metrics.css opens the panel, and on a touch screen a tap does (shared/touch-tips.ts).
export type TipRow = { key: string; code: string; name: string; value: ReactNode }
export type TipCargo = { cargo: string | null; orders: number }

// The (i) beside a card's title: the one place that opens the panel (pointer on it, keyboard focus on it, a tap). It is a button of its own
// with the glyph and hit area of the Raporlar marks (info-hover.css, order-metrics.css); inline styles put it level with the title text and
// undo the global button rules. With a slot the card is one button already (it opens a list): the title ends in <MetricTipSlot> and the mark
// lies over it as a sibling of that button.
const markStyle = {
  display: 'inline-block', position: 'relative', top: -1, width: 14, height: 14, minWidth: 0, minHeight: 0, margin: '0 0 0 4px', padding: 0, verticalAlign: 'middle',
  color: 'var(--rr-muted)', background: 'none', border: 0, borderRadius: '50%', boxShadow: 'none', cursor: 'default', lineHeight: 0
} as const
export function MetricTipMark({ label, tipId, slot }: { label: string; tipId: string; slot?: RefObject<HTMLElement | null> }) {
  const at = useTipSlotPlace(slot ?? { current: null }, '.rr-metric-tipped')
  const style = slot ? (at ? { ...markStyle, position: 'absolute' as const, left: at.left, top: at.top, margin: 0, zIndex: 2 } : { ...markStyle, visibility: 'hidden' as const }) : markStyle
  return <button type="button" className="reports-tip-mark rr-tip-mark" style={style} aria-label={`${label} hakkında`} aria-describedby={tipId}><UiIcon name="infoCircle" size={14} className="reports-qmark" /></button>
}
export function MetricTipSlot({ slot }: { slot: RefObject<HTMLElement | null> }) {
  return <i ref={slot} className="rr-tip-slot" aria-hidden="true" />
}

export function MetricStoreTip({ rows, cargo = [], id }: { rows: TipRow[]; cargo?: TipCargo[]; id?: string }) {
  // An empty card opens no list (owner, 5 Nov 2026: "boşsa popup çıkmasın").
  if (rows.length === 0) return null
  // Below the stores, after a line, the cargo companies in words (owner, 5 Nov 2026: "logo olarak değil yazıyla").
  return <div className="rr-metric-tip" role="tooltip" id={id}>{rows.map(row => <div className="rr-metric-tip-r" key={row.key}><RrLogo code={row.code} /><span>{row.name}</span><b className="rr-num">{row.value}</b></div>)}
    {cargo.length > 0 && <div className="rr-metric-tip-sep" aria-hidden="true" />}
    {cargo.map(row => <div className="rr-metric-tip-r rr-metric-tip-cargo" key={`cargo:${row.cargo}`}><span>{row.cargo ? cargoLabel(row.cargo) : 'Kargo Belirlenmedi'}</span><b className="rr-num">{row.orders.toLocaleString('tr-TR')} paket</b></div>)}
    </div>
}
