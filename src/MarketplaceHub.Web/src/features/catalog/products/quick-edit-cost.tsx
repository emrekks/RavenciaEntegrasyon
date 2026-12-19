import { parseTrEntry, trEntryHelp } from '../../../shared/tr-number'
import { hasAtMostTwoDecimals, PANEL_PRICE_CHOICE, priceFieldText, type QuickPriceColumn } from '../quick-price-edit'
import { QuickPriceInput } from './quick-edit-price-parts'

// Toplu Düzenleme's Maliyet value: the panel's own unit cost of each variant, a draft per cell like Stok. Nothing here reaches a
// marketplace (cost is no marketplace field); Kaydet writes it alone (quick-edit-cost-write). 0 and an emptied box both mean "not
// entered" (the cost is stored as empty), as in the product editor.
export type ValueTab = { id: string; label: string; kind: 'stock' | 'price' | 'cost' | 'draft' | 'draftChannel'; columnId?: string; field: 'stock' | 'sale' | 'list' | 'both' | 'costPrice' | 'listPrice' | 'salePrice' }

// A variant's stored cost as the box starts it; no cost is an empty box.
export const costText = (variant: { costPrice?: number | null }) => variant.costPrice != null && variant.costPrice > 0 ? priceFieldText(variant.costPrice) : ''

// Nothing to save: no cost draft, so the cost write module is not even loaded.
export const noCostSaved = () => ({ saved: [] as string[], failed: [] as Array<{ id: string; sku: string; message: string; stale: boolean }>, versions: new Map<string, number>() })

// A typed cost: empty is 0 (not entered), never negative, at most two decimals, read by the one rule of every price box.
export function readCost(text: string): { ok: true; value: number } | { ok: false; message: string } {
  if (text.trim() === '') return { ok: true, value: 0 }
  if (text.trim().startsWith('-')) return { ok: false, message: 'Maliyet negatif olamaz.' }
  const value = parseTrEntry(text)
  if (value === null) return { ok: false, message: trEntryHelp.replace('Fiyat okunamadı', 'Maliyet okunamadı') }
  if (!hasAtMostTwoDecimals(value)) return { ok: false, message: 'Maliyet en fazla iki ondalık basamak içerebilir.' }
  return { ok: true, value }
}

// The one list of what the matrix edits outside the product editor: Stok, the panel's price, Maliyet (the role that is not
// given the cost does not get it), then each marketplace's price. A marketplace that takes a list price shows both prices in every cell.
export function quickEditValueTabs(priceColumns: ReadonlyArray<QuickPriceColumn>, costHidden: boolean): ValueTab[] {
  const price = priceColumns.map((column): ValueTab => {
    const field = column.takesListPrice ? 'both' : 'sale'
    return { id: `${column.id}:${field}`, label: `${column.id === PANEL_PRICE_CHOICE ? 'Panel' : column.label} Fiyatı`, kind: 'price', columnId: column.id, field }
  })
  const cost: ValueTab[] = costHidden ? [] : [{ id: 'costPrice', label: 'Maliyet', kind: 'cost', field: 'costPrice' }]
  const afterPanel = price.findIndex(tab => tab.columnId === PANEL_PRICE_CHOICE) + 1
  return [{ id: 'stock', label: 'Stok', kind: 'stock', field: 'stock' }, ...price.slice(0, afterPanel), ...cost, ...price.slice(afterPanel)]
}

// One cost cell: the stored cost, or the draft typed over it (purple frame, the saved cost in its tooltip); Escape puts it back.
export function QuickCostCell({ variant, draft, error, where, identity, onValue, onRevert }: {
  variant: { sku: string; costPrice?: number | null }; draft: string | undefined; error: string; where: Record<string, number>; identity: string
  onValue: (value: string) => void; onRevert: () => void
}) {
  const original = costText(variant)
  return <span className={`rr-mx-box${draft !== undefined ? ' rr-draft' : ''}`}><QuickPriceInput {...where} className="rr-in rr-num rr-mx-in" aria-label={`${variant.sku} maliyet`} aria-invalid={error ? true : undefined}
    title={error || (draft !== undefined ? `Kaydedilmedi, kayıtlı maliyet: ${original || '—'}, ${identity}` : identity)} value={draft ?? original} onValue={onValue}
    onKeyDown={event => { if (event.key === 'Escape' && draft !== undefined) { event.preventDefault(); onRevert() } }} /></span>
}
