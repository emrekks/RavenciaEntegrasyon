import { useState, type ReactNode } from 'react'
import { RrModal } from '../../../shared/ui/rr-components'
import { useIsReadOnlyRole } from '../../elevated-role'
import '../commission-tariffs.css'
// One formatter per format, made once: toLocaleString with options builds a new Intl.NumberFormat on every call, and
// the tariff table formats thousands of amounts per render.
const twoDecimals = new Intl.NumberFormat('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })

// What one unit sold at a price pays besides its commission (UnitProfitCostsView on the server): the product cost, the
// store's cargo tariff, the service fee, the withholding tax and the net VAT, with the VAT rate they were taken at.
export type UnitProfitCosts = { cost: number; cargo: number; serviceFee: number; stoppage: number; netVat: number; vatRate: number }

const expenseVatRate = 20
const vat = (amount: number, rate: number) => rate > 0 ? amount * rate / (100 + rate) : 0
// To kuruş, half away from zero as the server rounds (16,865 is 16,87, not the float's 16,86).
export const kurus = (value: number) => { const rounded = Math.round(Number((Math.abs(value) * 100).toPrecision(12))) / 100; return value < 0 ? -rounded : rounded }

// The profit of a price of the seller's own, worked out as the server's UnitProfit does; the cargo, fee and VAT rate
// come from a band of the same product the server priced.
export function unitProfit(price: number, commission: number, cost: number, basis: Pick<UnitProfitCosts, 'cargo' | 'serviceFee' | 'vatRate'>): { profit: number; costs: UnitProfitCosts } {
  const { cargo, serviceFee, vatRate } = basis
  const stoppage = kurus((price - vat(price, vatRate)) * 0.01)
  const netVat = kurus(kurus(vat(price, vatRate)) - kurus(vat(cost, vatRate)) - kurus(vat(commission, expenseVatRate)) - kurus(vat(cargo, expenseVatRate)) - kurus(vat(serviceFee, expenseVatRate)))
  const costs = { cost, cargo, serviceFee, stoppage, netVat, vatRate }
  return { profit: kurus(price - commission - cost - cargo - serviceFee - stoppage - netVat), costs }
}

// The profit as a share of the product cost (Kâr Oranı).
export const onCost = (profit: number, costs: UnitProfitCosts | null | undefined) => costs && costs.cost > 0 ? kurus(profit / costs.cost * 100) : null

const money = (value: number) => `${value < 0 ? '−' : ''}${twoDecimals.format(Math.abs(value))} ₺`
const percent = (value: number) => `%${value < 0 ? '−' : ''}${twoDecimals.format(Math.abs(value))}`

// "100,85 ₺ Kâr (%63,03)": the profit and its share of the cost.
export function profitText(profit: number, costs: UnitProfitCosts | null | undefined) {
  const share = onCost(profit, costs)
  return `${money(profit)} ${profit < 0 ? 'Zarar' : 'Kâr'}${share === null ? '' : ` (${percent(share)})`}`
}

// The same in a narrow band card: "100,85 ₺ · %63,03" ("Kâr" / "Zarar" stays in the badge's name and hint).
export function compactProfitText(profit: number, costs: UnitProfitCosts | null | undefined) {
  const share = onCost(profit, costs)
  return share === null ? `${money(profit)} ${profit < 0 ? 'Zarar' : 'Kâr'}` : `${money(profit)} · ${percent(share)}`
}

export type ProfitPrice = { price: number; rate: number | null; commission: number | null; remaining: number | null; costs?: UnitProfitCosts | null }

// A price's profit as a badge that opens its calculation (label: the range of a model's variants instead); the reason it
// is not known otherwise. READONLY is not given the cost breakdown (costs null, CostVisibility) but keeps the profit: it
// shows as plain text, with no calculation to open, and an unknown profit never says the cost is missing. The calculation is headed by the product (title), the price it was worked at (tag, a chip)
// and a note beside the chip (aside).
export function ProfitBadge({ price, title, tag, aside, missing, label, compact }: { price: ProfitPrice; title?: string; tag?: string; aside?: string; missing?: string; label?: ReactNode; compact?: boolean }) {
  const [open, setOpen] = useState(false)
  const readOnly = useIsReadOnlyRole()
  if (price.remaining === null || (!price.costs && !readOnly)) return <b className="unit-profit-badge is-unknown">{readOnly ? 'Kâr hesaplanamadı' : missing ?? 'Kâr hesaplanamadı'}</b>
  if (!price.costs) return <b className={`unit-profit-badge${price.remaining < 0 ? ' is-loss' : ''}`}>{label ?? (compact ? compactProfitText(price.remaining, null) : profitText(price.remaining, null))}</b>
  const full = profitText(price.remaining, price.costs)
  // compact: the short text in a narrow card, the full one ("… Kâr (%…)") in its name and hint.
  const short = compact && label === undefined
  return <>
    <button type="button" className={`unit-profit-badge${price.remaining < 0 ? ' is-loss' : ''}`} onClick={event => { event.stopPropagation(); setOpen(true) }}
      title={short ? `${full} · nasıl hesaplandığını görmek için tıklayın` : 'Nasıl hesaplandığını görmek için tıklayın'} aria-label={short ? full : undefined}>
      {label ?? (short ? compactProfitText(price.remaining, price.costs) : full)}<span aria-hidden="true">›</span>
    </button>
    {/* Out of the table cell, so the card's styles do not reach it. */}
    {open && <ProfitBreakdown price={price} title={title} tag={tag} aside={aside} onClose={() => setOpen(false)} />}
  </>
}

// Hesaplama Kalemleri: every charge the price pays, and what is left.
export function ProfitBreakdown({ price, title, tag, aside, onClose }: { price: ProfitPrice; title?: string; tag?: string; aside?: string; onClose: () => void }) {
  const costs = price.costs!
  const profit = price.remaining!
  const share = onCost(profit, costs)
  // Net VAT owed is a charge; when the charges carry more VAT than the sale it comes back and adds to the profit.
  const vatBack = costs.netVat < 0
  const rows: Array<[string, string, number]> = [
    ['Satış Fiyatı', 'Müşterinin ödediği', price.price],
    ['Komisyon Tutarı', price.rate === null ? 'Komisyon oranı bilinmiyor' : `Komisyon oranı %${price.rate.toLocaleString('tr-TR', { maximumFractionDigits: 2 })}`, -(price.commission ?? 0)],
    ['Ürün Maliyeti', `Ürün ayarlarındaki maliyet, KDV'si %${costs.vatRate.toLocaleString('tr-TR')}`, -costs.cost],
    ['Kargo Ücreti', 'Mağazanın güncel kargo tarifesi', -costs.cargo],
    ['Hizmet Bedeli', 'Sipariş başına 10,99 ₺ + KDV', -costs.serviceFee],
    ['Stopaj Kesintisi', "KDV hariç fiyatın %1'i", -costs.stoppage],
    ['Net KDV', vatBack ? "Giderlerin KDV'si satışınkinden fazla; fark kâra eklenir" : "Satış KDV'si − maliyet, komisyon, kargo ve hizmet bedeli KDV'si", -costs.netVat]
  ]
  // The product on at most two lines, the price's chip and its note under it.
  const heading = title || tag || aside ? <>
    {title && <span className="unit-profit-title" title={title}>{title}</span>}
    {(tag || aside) && <span className="unit-profit-meta">{tag && <span className="unit-profit-tag">{tag}</span>}{aside && <span>{aside}</span>}</span>}
  </> : undefined
  return <RrModal onClose={onClose} size="sm" modalClass="unit-profit-modal" title="Hesaplama Kalemleri" desc={heading}>
    <ul className="unit-profit-rows">
      {rows.map(([label, note, amount], index) => <li key={label}><span><b>{label}</b><small>{note}</small></span>
        <strong className={index > 0 && amount > 0 ? 'is-gain' : undefined}>{index > 0 && amount > 0 ? '+' : ''}{money(amount)}</strong></li>)}
    </ul>
    <div className={`unit-profit-total${profit < 0 ? ' is-loss' : ''}`}>
      <span><span>{profit < 0 ? 'Zarar' : 'Kâr'}</span><strong>{money(profit)}</strong></span>
      {share !== null && <span><span>Kâr Oranı <small>maliyete göre</small></span><strong>{percent(share)}</strong></span>}
    </div>
  </RrModal>
}
