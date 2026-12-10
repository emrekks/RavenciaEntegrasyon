import type { ReactNode } from 'react'
import { cargoLabel } from '../components/CargoProviderIcon'
import { RrLogo } from './rr-components'

// The panel a summary card opens on hover or keyboard focus (Siparişler: the stores behind a card; İadeler: the
// platforms behind "Aksiyon Bekleyen"): one row per store or platform, its logo, name and figure, and under a line, when
// given, the cargo companies in words. The card carries .rr-metric-tipped and a tabIndex; the CSS in
// orders/order-metrics.css opens the panel, and on a touch screen a tap does (shared/touch-tips.ts).
export type TipRow = { key: string; code: string; name: string; value: ReactNode }
export type TipCargo = { cargo: string | null; orders: number }

export function MetricStoreTip({ rows, cargo = [] }: { rows: TipRow[]; cargo?: TipCargo[] }) {
  // An empty card opens no list (owner, 5 Nov 2026: "boşsa popup çıkmasın").
  if (rows.length === 0) return null
  // Below the stores, after a line, the cargo companies in words (owner, 5 Nov 2026: "logo olarak değil yazıyla").
  return <div className="rr-metric-tip" role="tooltip">{rows.map(row => <div className="rr-metric-tip-r" key={row.key}><RrLogo code={row.code} /><span>{row.name}</span><b className="rr-num">{row.value}</b></div>)}
    {cargo.length > 0 && <div className="rr-metric-tip-sep" aria-hidden="true" />}
    {cargo.map(row => <div className="rr-metric-tip-r rr-metric-tip-cargo" key={`cargo:${row.cargo}`}><span>{row.cargo ? cargoLabel(row.cargo) : 'Kargo Belirlenmedi'}</span><b className="rr-num">{row.orders.toLocaleString('tr-TR')} paket</b></div>)}
    </div>
}
