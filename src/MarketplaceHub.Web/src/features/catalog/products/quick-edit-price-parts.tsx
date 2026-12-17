import { onPhoneScreen } from '../../../shared/focus'
import { useState, type InputHTMLAttributes, type ReactNode } from 'react'
import { PanelSelect } from '../../../shared/PanelSelect'
import { parseTrEntry } from '../../../shared/tr-number'
import { formatPriceField, quickInlinePrices } from '../quick-price-edit'
import type { Product, Variant } from '../shared'
import { adjustmentWarnings, isPercentOperation, priceOperationOptions, readPriceAdjustment, type PriceOperation } from './quick-price-adjust'

// The price pieces of the Toplu Düzenleme window (ProductQuickEditModal): a price cell (one price, or both in
// "Satış ve Liste Fiyatı"), step 2's price fields with the İşlem choice, and the warning an adjustment gets before Uygula.
export type PriceSide = 'sale' | 'list'
export type PriceTexts = { list: string; sale: string }
export type ValueKind = 'stock' | 'cost' | 'list' | 'sale' | 'both'

// A cell's draft as prices, by the rule Kaydet reads it with (inlinePrices): an emptied list price is no list price (B7):
// it takes the sale price, the one being applied included; an emptied sale price is the saved one; null when a drafted
// side cannot be read.
export function draftedPrices(drafted: PriceTexts, saved: { listPrice?: number | null; salePrice?: number | null }): { listPrice: number | null; salePrice: number | null } | null {
  const read = (text: string, fallback: number | null | undefined) => text.trim() === '' ? { ok: true as const, value: fallback ?? null } : { ok: parseTrEntry(text) !== null, value: parseTrEntry(text) }
  const sale = read(drafted.sale, saved.salePrice); const list = read(drafted.list, null)
  return list.ok && sale.ok ? { listPrice: list.value, salePrice: sale.value } : null
}

// On a phone a whole price is shown without its ",00" so it fits a narrow cell (display only; the value is unchanged).
const shortOnPhone = (text: string) => onPhoneScreen() ? text.replace(/,00$/, '') : text
type QuickPriceInputProps = Omit<InputHTMLAttributes<HTMLInputElement>, 'value' | 'onChange' | 'type'> & { value: string; onValue: (value: string) => void } & Record<string, unknown>
// A value box peeks while it is focused (owner, 17 Dec 2026): the box is empty and shows its value faded as the placeholder, so typing starts a fresh value;
// leaving it untouched keeps the old value and records nothing.
function usePeek() {
  const [peek, setPeek] = useState(false)
  return { peek, begin: () => setPeek(true), end: () => setPeek(false) }
}
// A price field: the number as typed while focused, Turkish money digits ("1.249,90") otherwise.
export function QuickPriceInput({ value, onValue, ...props }: QuickPriceInputProps) {
  const [focused, setFocused] = useState(false)
  const { peek, begin, end } = usePeek()
  const shown = shortOnPhone(formatPriceField(value))
  return <input {...props} type="text" inputMode="decimal" autoComplete="off" value={focused ? (peek ? '' : value) : shown} placeholder={focused && peek ? shown : props.placeholder}
    onFocus={event => { setFocused(true); begin(); props.onFocus?.(event) }} onBlur={event => { setFocused(false); end(); props.onBlur?.(event) }} onChange={event => { end(); onValue(event.target.value) }} />
}
// The stock box, the same way: a whole number.
export function QuickStockInput({ value, onValue, ...props }: Omit<InputHTMLAttributes<HTMLInputElement>, 'value' | 'onChange' | 'type'> & { value: string; onValue: (value: string) => void } & Record<string, unknown>) {
  const [focused, setFocused] = useState(false)
  const { peek, begin, end } = usePeek()
  return <input {...props} type="text" inputMode="numeric" autoComplete="off" value={focused && peek ? '' : value} placeholder={focused && peek ? value : props.placeholder}
    onFocus={event => { setFocused(true); begin(); props.onFocus?.(event) }} onBlur={event => { setFocused(false); end(); props.onBlur?.(event) }} onChange={event => { end(); onValue(event.target.value) }} />
}

// What the boxes show: one value, named in the band above the sizes, in step 2's title and in its field. Both prices:
// the band names them once, in the order each cell holds them (sale above, list below).
export function valueKindOf(field: string | undefined): ValueKind {
  if (!field || field === 'stock') return 'stock'
  if (field === 'costPrice') return 'cost'
  if (field === 'list' || field === 'listPrice') return 'list'
  return field === 'both' ? 'both' : 'sale'
}
const labels: Record<ValueKind, { heading: string; title: string }> = {
  stock: { heading: 'Stok (Adet)', title: 'Stok Değerini Düzenle' },
  cost: { heading: 'Maliyet (₺)', title: 'Maliyeti Düzenle' },
  list: { heading: 'Liste Fiyatı (₺)', title: 'Liste Fiyatını Düzenle' },
  sale: { heading: 'Satış Fiyatı (₺)', title: 'Satış Fiyatını Düzenle' },
  both: { heading: 'Satış ve Liste Fiyatı (₺)', title: 'Satış ve Liste Fiyatını Düzenle' },
}
export const valueLabels = (kind: ValueKind) => labels[kind]

// A sale price refused for passing the list price: one line saying how to move both (an empty box keeps its price).
export const listPassHint = (field: string | undefined, takesListPrice: boolean, failures: ReadonlyArray<{ message: string }>) =>
  field === 'both' && takesListPrice && failures.some(failure => failure.message.includes('liste fiyatı satış fiyatından küçük olamaz'))
    ? ' Satış ve Liste Fiyatı kutularını birlikte doldurun; boş bıraktığınız fiyat değişmez.' : ''

type FieldRenderer = (label: string, value: string, set: (value: string) => void, className?: string) => ReactNode
// Step 2's price fields. Outside the product editor a price is written as typed (Değeri Yaz) or moved by a percent or an
// amount from each variant's own value (İşlem); the field says which unit it takes. Changing İşlem empties the fields and
// puts the cursor in the first, so a price typed before is never taken as a percent.
// The phone's trigger shows the short name (% Artır) so it fits beside the two boxes and Uygula; the list keeps the full names.
const shortOperation: Record<PriceOperation, string> = { SET: 'Değeri Yaz', PERCENT_UP: '% Artır', PERCENT_DOWN: '% Azalt', AMOUNT_UP: '₺ Artır', AMOUNT_DOWN: '₺ Azalt' }
export function PriceStepFields({ kind, heading, operation, onOperation, sale, list, onSale, onList, field, withOperation }: {
  kind: Exclude<ValueKind, 'stock' | 'cost'>; heading: string; operation: PriceOperation; onOperation: (operation: PriceOperation) => void
  sale: string; list: string; onSale: (value: string) => void; onList: (value: string) => void; field: FieldRenderer; withOperation: boolean
}) {
  const unit = withOperation && isPercentOperation(operation) ? '(%)' : '(₺)'
  const choose = (value: PriceOperation) => {
    onOperation(value); onSale(''); onList('')
    window.setTimeout(() => document.querySelector<HTMLInputElement>('.rr-qe-modal .rr-qe-applyrow input.rr-in')?.focus(), 0)
  }
  const options = priceOperationOptions.map(option => ({ value: option.value, label: option.label }))
  return <>
    {withOperation && <div className="rr-fld rr-qe-f200"><small>İşlem</small><PanelSelect ariaLabel="İşlem" value={operation} onChange={choose} options={options} triggerLabel={onPhoneScreen() ? shortOperation[operation] : undefined} /></div>}
    {kind !== 'list' && field(kind === 'both' ? `Satış Fiyatı ${unit}` : heading.replace('(₺)', unit), sale, onSale, 'rr-qe-f140')}
    {kind !== 'sale' && field(`Liste Fiyatı ${unit}`, list, onList, 'rr-qe-f140')}
  </>
}

// An adjustment that would more than double a selected price or cut it by more than half is named before Uygula, from each
// variant's price now (its cell's draft when it has one). A warning only; Uygula still runs.
export function AdjustNotes({ operation, sale, list, takesListPrice, columnId, items, draftOf }: {
  operation: PriceOperation; sale: string; list: string; takesListPrice: boolean; columnId: string
  items: ReadonlyArray<{ product: Product; variant: Variant }>; draftOf: (variantId: string) => PriceTexts | undefined
}) {
  const adjust = readPriceAdjustment(operation, sale, list, takesListPrice)
  if (!adjust?.ok || (adjust.by.sale == null && adjust.by.list == null)) return null
  const prices = items.flatMap(item => {
    const shown = quickInlinePrices(columnId, item.variant, item.product)
    const drafted = draftOf(item.variant.id)
    const current = drafted ? draftedPrices(drafted, shown) : shown
    return current ? [{ key: item.variant.id, ...current }] : []
  })
  return <>{adjustmentWarnings(adjust.operation, adjust.by, prices).map(text => <div key={text} className="rv-draftbar-warn" role="alert">{text}</div>)}</>
}

// One price cell: the read-only price of a marketplace that follows the panel (follow), else the box (or, for both prices,
// the sale box above the list box; Tab, Enter and the arrow keys go sale, list, then the next cell, see QuickEditColorRows). A box holding a
// draft carries the purple frame: of the two prices only the one that changed (rr-mx-changed), each on its own; Escape puts
// the saved value back.
export function QuickPriceCell({ fields, where, identity, name, follow, original, draftPair, blocked, error, fallback, onValue, onRevert }: {
  fields: PriceSide[]; where: Record<string, number>; identity: string; name: string
  follow: { title: string; value: (field: PriceSide) => number | null | undefined } | null
  original: PriceTexts; draftPair?: PriceTexts; blocked: string; error: string; fallback: boolean
  onValue: (value: PriceTexts) => void; onRevert: () => void
}) {
  const pair = fields.length > 1
  if (follow) {
    const shown = (field: PriceSide) => { const value = follow.value(field); return value != null ? shortOnPhone(formatPriceField(value)) : '—' }
    return pair
      ? <span className="rr-mx-pair" title={follow.title}>{fields.map(field => <span key={field} className="rr-mx-follow">{shown(field)}</span>)}</span>
      : <span className="rr-mx-follow" title={follow.title}>{shown(fields[0])}</span>
  }
  const current = draftPair ?? original
  const drafted = (field: PriceSide) => draftPair !== undefined && draftPair[field] !== original[field]
  const fallbackNote = 'Kayıtlı panel fiyatı yok; ürün düzenleyicideki gibi ilk aktif kanal fiyatı gösteriliyor. Değiştirirseniz panel fiyatı olarak kaydedilir.'
  const title = (field: PriceSide) => error || blocked
    || (drafted(field) ? `Kaydedilmedi · kayıtlı ${pair ? (field === 'list' ? 'liste ' : 'satış ') : ''}fiyat: ${original[field] || '—'} · ${identity}` : fallback ? fallbackNote : identity)
  const box = (field: PriceSide, index: number) =>
    <QuickPriceInput key={field} {...where} data-ms={pair ? index : undefined} className={`rr-in rr-num rr-mx-in${pair && drafted(field) ? ' rr-mx-changed' : ''}`} aria-invalid={error ? true : undefined} title={title(field)} disabled={!!blocked}
      placeholder={field === 'list' ? 'Liste' : 'Satış'} aria-label={`${name} ${field === 'list' ? 'liste' : 'satış'} fiyatı`} value={current[field]}
      onValue={value => onValue({ ...current, [field]: value })}
      onKeyDown={event => { if (event.key === 'Escape' && draftPair !== undefined) { event.preventDefault(); onRevert() } }} />
  // Both prices: the two boxes side by side, Satış then Liste (the card's head names the columns).
  return pair ? <span className="rr-mx-pair">{fields.map(box)}</span> : <span className={`rr-mx-box${fields.some(drafted) ? ' rr-draft' : ''}`}>{fields.map(box)}</span>
}
