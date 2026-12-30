import { useId, useMemo, useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { TitleHint } from '../../../shared/components'
import { useIsHostWorkspace } from '../../host-workspace'
import { priceCalculatorPlatform } from '../../../shared/platform-names'
import { ownsDeviceCopies, scopedStorageKey } from '../../../shared/storage-scope'
import { parseTrEntry, parseTrMeasure, parseTrPercent, trEntryHelp } from '../../../shared/tr-number'
import { RrModal } from '../../../shared/ui/rr-components'
import { DEFAULT_CARGO, DEFAULT_COMMISSION_RATE, DEFAULT_SERVICE_FEE, appliedPrices, roundLabel, roundSuggestion, suggestPrice, type PriceTargetBasis, type PriceTargetKind } from './price-suggestion'
import { assumptionSource, cargoHint, commissionHint, serviceFeeHint, type HintContent } from './price-assumptions'
import './price-suggestion.css'

const twoDecimals = new Intl.NumberFormat('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
const money = (value: number) => `${value < 0 ? '−' : ''}${twoDecimals.format(Math.abs(value))} ₺`
const percent = (value: number | null) => value === null ? '—' : `%${value < 0 ? '−' : ''}${twoDecimals.format(Math.abs(value))}`
// Read by the one rule of typed prices (parseTrEntry, B5): "1.250" is 1250, "12,5" is 12.5; "1.25" and "1,250" are refused (null).
const numberOf = (value: string) => value.trim() === '' ? null : parseTrEntry(value)
// A rate (commission, target margin, VAT) takes a "%" around it, never a currency (review 23 Nov, i).
const rateOf = (value: string) => value.trim() === '' ? null : parseTrPercent(value)
// The service fee: lira, or with a "%" a share of the price (N11 %2, PttAVM %1,5).
const feeOf = (value: string) => {
  const share = value.includes('%')
  const fee = share ? rateOf(value) : numberOf(value)
  return fee === null ? null : share ? { serviceFee: 0, serviceFeeRate: fee } : { serviceFee: fee }
}
// The cost as the window opened with it is the editor's loaded value (O2): read with any number of decimals (12,3456).
const loadedNumber = (value: string) => value.trim() === '' ? null : parseTrMeasure(value)

// The commission and cargo a user typed last are kept in this browser (a product not on a store has no tariff yet).
// v2 (10 Nov 2026): the defaults moved to 21,5 % commission and 100 TL cargo; a value kept under the old key was most
// often the old default, so the new ones start fresh.
// Per tenant and user; the value without them is what the browser kept before, read only for the account it belongs to.
const storageKey = () => scopedStorageKey('rv.priceSuggestion.assumptions.v2')
const earlierStorageKey = 'rv.priceSuggestion.assumptions.v2'
// A number as the window shows it: Turkish decimal comma (the fields are text, so "21,5" can be typed).
const shown = (value: number) => String(value).replace('.', ',')
type Assumptions = { commissionRate: string; cargo: string; serviceFee: string }
// Every shop starts with the same figures and types its own over them (owner, 30 Dec 2026).
function readAssumptions(): Assumptions {
  const fallback = { commissionRate: shown(DEFAULT_COMMISSION_RATE), cargo: shown(DEFAULT_CARGO), serviceFee: shown(DEFAULT_SERVICE_FEE) }
  try {
    const saved = JSON.parse(window.localStorage.getItem(storageKey()) ?? (ownsDeviceCopies() ? window.localStorage.getItem(earlierStorageKey) : null) ?? 'null') as Partial<Assumptions> | null
    return saved ? { ...fallback, ...Object.fromEntries(Object.entries(saved).filter(([, value]) => typeof value === 'string')) } : fallback
  } catch { return fallback }
}
function writeAssumptions(value: Assumptions) { try { window.localStorage.setItem(storageKey(), JSON.stringify(value)) } catch { /* private window: nothing kept */ } }

// A field of the window: its label with an optional "i" hint beside it (outside the <label>, so the input keeps the
// label's text as its name), and the input.
function Field({ label, hint, children }: { label: string; hint?: ReactNode; children: (id: string) => ReactNode }) {
  const id = useId()
  return <div className="price-suggestion-field">
    <span className="price-suggestion-label"><label htmlFor={id}>{label}</label>{hint ? <TitleHint label={label}>{hint}</TitleHint> : null}</span>
    {children(id)}
  </div>
}

// The hint's card: the marketplaces' published women's-clothing figures, one row per marketplace.
function AssumptionHint({ content }: { content: HintContent }) {
  return <span className="price-suggestion-hint">
    {content.map(([store, value]) => <span key={store} className="price-suggestion-hint-row"><strong>{store}</strong> {value}</span>)}
    <span className="price-suggestion-hint-row">{assumptionSource}</span>
  </span>
}

export type PriceSuggestionFields ={ cost: string; vatRate: string; vatIncluded: boolean; listPrice: string }

// "Hesapla" beside Fiyat, Stok ve Vergi: the window that suggests a selling price for a wanted profit.
export function PriceSuggestionLink({ fields, variantCount = 0, onApply }: { fields: PriceSuggestionFields; variantCount?: number; onApply: (prices: { salePrice: string; listPrice: string }) => void }) {
  const [open, setOpen] = useState(false)
  return <>
    <button type="button" className="price-suggestion-link" onClick={() => setOpen(true)}>Hesapla</button>
    {/* RrModal draws it in the body, out of the pricing card, so the card's styles do not reach it. */}
    {open && <PriceSuggestionDialog fields={fields} variantCount={variantCount} onClose={() => setOpen(false)} onApply={prices => { onApply(prices); setOpen(false) }} />}
  </>
}

export function PriceSuggestionDialog({ fields, variantCount = 0, onClose, onApply }: { fields: PriceSuggestionFields; variantCount?: number; onClose: () => void; onApply: (prices: { salePrice: string; listPrice: string }) => void }) {
  // The hints and the starting target are the installation's own shop's (its cargo contract, its card processor, its profit): no other shop is shown them.
  const ownFigures = useIsHostWorkspace()
  const [basis, setBasis] = useState<PriceTargetBasis>('cost')
  const [cost, setCost] = useState(fields.cost)
  const costValue = cost === fields.cost ? loadedNumber(cost) : numberOf(cost)
  const [targetRate, setTargetRate] = useState(ownFigures ? '65' : '')
  const [targetKind, setTargetKind] = useState<PriceTargetKind>('rate')
  const [targetAmount, setTargetAmount] = useState(ownFigures ? '200' : '')
  // What the shop saved as its Trendyol store's own figures (Entegrasyonlar › Masraflar) comes before what this browser kept: the kept
  // figures may be the starting ones. The product is on every store, so with two of them no one's figures are taken (onlyStore). What is
  // typed here wins over both. Until the read answers, or without a figure, nothing changes.
  const own = useQuery({ queryKey: queryKeys.costFiguresList(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getConnectionsCostFigures'>>('/connections/cost-figures', { signal }) })
    .data?.items.find(store => store.onlyStore && store.platformCode === priceCalculatorPlatform)
  const [kept] = useState(readAssumptions)
  const [typedCosts, setTypedCosts] = useState<Partial<Assumptions>>({})
  const saved = { commissionRate: own?.commissionRate, cargo: own?.cargo, serviceFee: own?.serviceFee }
  const costOf = (name: keyof Assumptions) => typedCosts[name] ?? (saved[name] == null ? kept[name] : shown(saved[name]))
  const assumptions: Assumptions = { commissionRate: costOf('commissionRate'), cargo: costOf('cargo'), serviceFee: costOf('serviceFee') }
  // The profit's KDV is the product's own: without one there is no suggestion, never a usual rate in its place.
  const vatRate = rateOf(fields.vatRate)
  const updateAssumption = (name: keyof Assumptions, value: string) => { setTypedCosts(current => ({ ...current, [name]: value })); writeAssumptions({ ...assumptions, [name]: value }) }

  // Yuvarla: on, the result is carried up to the next price ending in 9,00 and stays so while an input changes.
  const [roundOn, setRoundOn] = useState(false)
  const target = targetKind === 'amount' ? numberOf(targetAmount) : rateOf(targetRate)
  const commissionRate = rateOf(assumptions.commissionRate)
  const cargo = numberOf(assumptions.cargo)
  const fee = useMemo(() => feeOf(assumptions.serviceFee), [assumptions.serviceFee])
  const costs = useMemo(() => vatRate === null || costValue === null || commissionRate === null || cargo === null || !fee ? null
    : { cost: costValue, commissionRate, cargo, ...fee, vatRate, vatIncluded: fields.vatIncluded }, [costValue, commissionRate, cargo, fee, vatRate, fields.vatIncluded])
  const calculated = useMemo(() => costs && target !== null ? suggestPrice({ ...costs, targetRate: target, basis, targetKind }) : null, [costs, target, basis, targetKind])
  const rounding = useMemo(() => {
    const rounded = calculated && roundSuggestion(calculated, costs!)
    return rounded && { rounded, label: roundLabel(fields.vatIncluded ? rounded.price : rounded.grossPrice) }
  }, [calculated, costs, fields.vatIncluded])
  // What the window shows and Fiyatı Uygula writes: the rounded result when Yuvarla is on and the calculated one is not ...9,00 already.
  const suggestion = roundOn && rounding ? rounding.rounded : calculated

  // The boxes of the costs that are empty or cannot be read, named and marked (VKL-1).
  const unread = [commissionRate === null && 'Komisyon Oranı', cargo === null && 'Kargo Ücreti', !fee && 'Hizmet Bedeli'].filter(Boolean)
  const missing = vatRate === null ? 'KDV oranı girilmemiş; önce KDV Oranı seçin.' : cost.trim() !== '' && costValue === null ? `Maliyet: ${trEntryHelp}` : costValue === null || costValue <= 0 ? 'Maliyeti girin.' : target === null ? (
    targetKind === 'amount' ? 'Hedef kâr tutarını girin.' : 'Hedef kâr oranını girin.'
  ) : unread.length ? `${unread.join(', ')} boş ya da okunamadı; 12,5 biçiminde yazın.` : 'Bu oran için fiyat bulunamadı; masraflar satışın bu kadarını bırakmıyor.'
  const footer = <>
    <span className="rr-note">{variantCount > 0 ? `${variantCount.toLocaleString('tr-TR')} varyanta uygulanır` : ''}</span>
    <button type="button" className="rr-btn" onClick={onClose}>İptal</button>
    <button type="button" className="rr-btn rr-primary" disabled={!suggestion} onClick={() => suggestion && onApply(appliedPrices(suggestion.price, fields.listPrice))}>Fiyatı Uygula</button>
  </>
  return <RrModal onClose={onClose} size="md" modalClass="price-suggestion-modal" title="Fiyat Hesapla" hint="Maliyet ve istediğiniz kâr oranından satış fiyatı önerir; kâr, komisyon tarifesindeki kâr hesabıyla aynı kalemlerle bulunur." foot={footer}>
    <div className="price-suggestion-basis" role="group" aria-label="Hedef kâr nasıl girilsin">
      {([['rate', 'Oran (%)'], ['amount', 'Tutar (₺)']] as const).map(([value, label]) => <button key={value} type="button" aria-pressed={targetKind === value} onClick={() => setTargetKind(value)}>{label}</button>)}
    </div>
    <div className="price-suggestion-basis" role="group" aria-label="Kâr oranı neye göre">
      {([['cost', 'Maliyete Göre'], ['sale', 'Satışa Göre']] as const).map(([value, label]) => <button key={value} type="button" aria-pressed={basis === value} onClick={() => setBasis(value)}>{label}</button>)}
    </div>
    <div className="price-suggestion-fields">
      <label>Maliyet (₺)<input value={cost} onChange={event => setCost(event.target.value)} type="text" inputMode="decimal" /></label>
      {targetKind === 'rate'
        ? <label>Hedef Kâr Oranı (%)<input value={targetRate} onChange={event => setTargetRate(event.target.value)} type="text" inputMode="decimal" /></label>
        : <label>Hedef Kâr Tutarı (₺)<input value={targetAmount} onChange={event => setTargetAmount(event.target.value)} type="text" inputMode="decimal" /></label>}
      <Field label="Komisyon Oranı (%)"
        hint={ownFigures && <AssumptionHint content={commissionHint} />}>
        {id => <input id={id} value={assumptions.commissionRate} aria-invalid={commissionRate === null} onChange={event => updateAssumption('commissionRate', event.target.value)} type="text" inputMode="decimal" />}
      </Field>
      <Field label="Kargo Ücreti (₺)" hint={ownFigures && <AssumptionHint content={cargoHint} />}>
        {id => <input id={id} value={assumptions.cargo} aria-invalid={cargo === null} onChange={event => updateAssumption('cargo', event.target.value)} type="text" inputMode="decimal" />}
      </Field>
      <Field label="Hizmet Bedeli (₺ ya da %)"
        hint={ownFigures && <AssumptionHint content={serviceFeeHint} />}>
        {id => <input id={id} value={assumptions.serviceFee} aria-invalid={!fee} onChange={event => updateAssumption('serviceFee', event.target.value)} type="text" inputMode="decimal" />}
      </Field>
    </div>
    {suggestion ? <div className={`price-suggestion-result${suggestion.profit < 0 ? ' is-loss' : ''}`} aria-live="polite">
      <div className="price-suggestion-top">
        <div className="price-suggestion-price"><span>Önerilen Satış Fiyatı{fields.vatIncluded ? '' : ' (KDV Hariç)'}</span><strong data-testid="price-suggestion-price">{money(suggestion.price)}</strong>
          {!fields.vatIncluded && <small>Müşterinin ödediği {money(suggestion.grossPrice)}</small>}</div>
        <div className="price-suggestion-round">
          <button type="button" className="rr-btn" disabled={!rounding} aria-pressed={roundOn && !!rounding} title={rounding ? undefined : 'Fiyat zaten 9,00 ile bitiyor.'}
            onClick={() => setRoundOn(on => !on)}>{roundOn && rounding ? 'Yuvarlamayı Kaldır' : rounding ? rounding.label : 'Yuvarla'}</button>
          <small data-testid="price-suggestion-calculated">{roundOn && rounding && calculated ? `Hesaplanan: ${money(calculated.price)}` : '\u00a0'}</small>
        </div>
      </div>
      <dl>
        <div><dt>Kâr</dt><dd>{money(suggestion.profit)}</dd></div>
        <div><dt>Maliyete Göre</dt><dd>{percent(suggestion.onCost)}</dd></div>
        <div><dt>Satışa Göre</dt><dd>{percent(suggestion.margin)}</dd></div>
      </dl>
    </div> : <p className="price-suggestion-empty" aria-live="polite">{missing}</p>}
  </RrModal>
}
