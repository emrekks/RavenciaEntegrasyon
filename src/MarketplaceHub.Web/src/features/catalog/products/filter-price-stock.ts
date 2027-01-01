// Ürünler › the list head's Toplu İşlemler › Fiyat Düzenle / Stok Düzenle over every product of the filter (owner, 19 Dec 2026):
// one rule for every variant in place of the quick edit's matrix. What each variant becomes is worked out here with the quick
// edit's own arithmetic and checks (quick-price-adjust.ts, quick-price-edit.ts, variant-stock-set.ts); the writes go through its
// Kaydet (quick-edit-price-save.ts, variant-stock-set.ts › saveVariantStockSets: POST /variants/bulk-writes), so each keeps its
// single request's rules, versions and marketplace sends. A variant that cannot take the rule is left out, with its reason.
import { parseTrEntry } from '../../../shared/tr-number'
import { channelOffer, hasAtMostTwoDecimals, PANEL_PRICE_CHOICE, panelPrices, panelPriceTarget, priceFieldText, quickPriceTarget, type QuickPriceColumn } from '../quick-price-edit'
import type { Product, Variant } from '../shared'
import { parseStockInput, stockTarget, type VariantStockSet } from '../variant-stock-set'
import { adjustedPrices, readPriceAdjustment } from './quick-price-adjust'
import { appliedListText, raisedListPrice, type PriceOperation } from './quick-price-operations'
import type { PriceCellDraft } from './quick-edit-price-save'

// A variant of the filter: card is the list's card (its own default prices), variant the model's read (version, offers, on-hand).
export type FilterVariantItem = { card: Product; variant: Variant }
export type FilterSkip = { reason: string; skus: string[] }

type Prices = { listPrice: number | null; salePrice: number | null }
const count = (value: number) => value.toLocaleString('tr-TR')
const money = (value: number) => `${value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })} ₺`
const same = (left: number | null, right: number | null) => left === right || (left != null && right != null && Math.abs(left - right) < 0.005)
// A change of more than this share of the price is named in the confirmation (owner, 19 Dec 2026).
export const priceJumpShare = 0.3

function skipper() {
  const groups = new Map<string, string[]>()
  return {
    add: (reason: string, sku: string) => groups.set(reason, [...(groups.get(reason) ?? []), sku]),
    list: (): FilterSkip[] => [...groups].map(([reason, skus]) => ({ reason, skus }))
  }
}
const capital = (text: string) => text ? text[0].toLocaleUpperCase('tr-TR') + text.slice(1).replace(/\.$/, '') : text

// mirrorList: Liste Fiyatına da Uygula with the list price box left empty (quick-price-operations.ts › appliedListText).
export type PriceEdit = { columnId: string; operation: PriceOperation; sale: string; list: string; mirrorList?: boolean }
export type PriceCell = { cardId: string; sku: string; before: Prices; after: { listPrice: number; salePrice: number }; draft: PriceCellDraft }
// raised: the variants whose list price Değeri Yaz lifts to the new sale price (Liste Fiyatına da Uygula).
export type FilterPricePlan = { cells: PriceCell[]; skipped: FilterSkip[]; unchanged: number; jumps: PriceCell[]; by: { sale: number | null; list: number | null }; raised: number }

// Değeri Yaz takes prices; the other operations a percent or an amount for each side typed (a side left empty is kept).
function readEdit(edit: PriceEdit, takesListPrice: boolean): { ok: true; by: { sale: number | null; list: number | null } } | { ok: false; message: string } {
  if (edit.operation !== 'SET') {
    const read = readPriceAdjustment(edit.operation, edit.sale, edit.list, takesListPrice)
    if (!read || !read.ok) return { ok: false, message: read && !read.ok ? read.message : 'Değer okunamadı.' }
    return read.by.sale == null && read.by.list == null ? { ok: false, message: 'Değişikliği yazın.' } : { ok: true, by: read.by }
  }
  const price = (text: string) => { const value = text.trim() ? parseTrEntry(text) : null; return value === null ? null : value }
  const sale = price(edit.sale)
  const list = takesListPrice ? price(edit.list) : null
  if (edit.sale.trim() && sale === null || takesListPrice && edit.list.trim() && list === null) return { ok: false, message: 'Fiyat okunamadı; 799 ya da 799,90 gibi yazın.' }
  if (sale == null && list == null) return { ok: false, message: 'Yeni fiyatı yazın.' }
  if (sale != null && !(sale > 0) || list != null && !(list > 0)) return { ok: false, message: 'Fiyat sıfırdan büyük olmalıdır.' }
  if (sale != null && !hasAtMostTwoDecimals(sale) || list != null && !hasAtMostTwoDecimals(list)) return { ok: false, message: 'Fiyat en fazla iki ondalık basamak içerebilir.' }
  if (sale != null && list != null && list < sale) return { ok: false, message: 'Liste fiyatı satış fiyatından küçük olamaz.' }
  return { ok: true, by: { sale, list } }
}

// The cells to write: for the panel price each variant's own (its followers going with it, as in the quick edit), for a store the
// variant's offer there (it becomes the variant's own price there, Özel Fiyat). offerKey: a key a variant for the cell's request.
export function planFilterPrices(items: readonly FilterVariantItem[], columns: readonly QuickPriceColumn[], edit: PriceEdit, offerKey: (variantId: string) => string):
  { ok: true; plan: FilterPricePlan } | { ok: false; message: string } {
  const column = columns.find(item => item.id === edit.columnId)
  if (!column) return { ok: false, message: 'Fiyatın yazılacağı yeri seçin.' }
  const panel = column.id === PANEL_PRICE_CHOICE
  const mirror = edit.mirrorList === true && column.takesListPrice
  const read = readEdit({ ...edit, list: appliedListText(edit.sale, edit.list, edit.operation, mirror) }, column.takesListPrice)
  if (!read.ok) return read
  const channels = columns.filter(item => item.id !== PANEL_PRICE_CHOICE)
  const skipped = skipper()
  const cells: PriceCell[] = []
  let unchanged = 0
  let raised = 0
  for (const { card, variant } of items) {
    const target = panel ? panelPriceTarget(variant) : quickPriceTarget(variant, column.id, channels.length)
    if (target.kind === 'blocked') { skipped.add(capital(target.reason), variant.sku); continue }
    if (target.kind === 'create') { skipped.add(`${column.label} için fiyatı yok`, variant.sku); continue }
    const offer = panel ? null : channelOffer(variant, column.id)
    const before: Prices = panel ? panelPrices(variant, card) : { listPrice: offer?.listPrice ?? null, salePrice: offer?.salePrice ?? null }
    let sale: number | null
    let list: number | null
    if (edit.operation === 'SET') {
      sale = read.by.sale ?? before.salePrice
      const lift = mirror && read.by.list == null && sale != null
      list = !column.takesListPrice ? sale : read.by.list ?? (lift && sale != null ? raisedListPrice(before.listPrice, sale) : before.listPrice ?? sale)
    } else {
      const moved = adjustedPrices(before, edit.operation, read.by, column.takesListPrice)
      if (!moved.ok) { skipped.add(capital(moved.message), variant.sku); continue }
      sale = moved.sale ?? before.salePrice
      list = column.takesListPrice ? moved.list ?? before.listPrice ?? sale : sale
    }
    if (sale == null || !(sale > 0) || list == null) { skipped.add('Satış fiyatı yok', variant.sku); continue }
    if (list < sale) { skipped.add('Liste fiyatı satış fiyatından küçük kalır', variant.sku); continue }
    if (same(sale, before.salePrice) && same(list, before.listPrice ?? before.salePrice)) { unchanged++; continue }
    const loaded = { list: priceFieldText(before.listPrice ?? before.salePrice), sale: priceFieldText(before.salePrice) }
    const draft: PriceCellDraft = {
      column, channels: panel ? channels : [], switched: {}, variant, connectionCount: channels.length, list: priceFieldText(list), sale: priceFieldText(sale), loaded,
      offerCreateKey: offerKey(variant.id), panelVatInclusion: card.vatInclusion
    }
    cells.push({ cardId: card.id, sku: variant.sku, before, after: { listPrice: list, salePrice: sale }, draft })
    if (edit.operation === 'SET' && mirror && read.by.list == null && before.listPrice != null && list > before.listPrice) raised++
  }
  const jumped = (before: number | null, after: number) => before != null && before > 0 && Math.abs(after - before) / before > priceJumpShare
  const jumps = cells.filter(cell => jumped(cell.before.salePrice, cell.after.salePrice) || jumped(cell.before.listPrice, cell.after.listPrice))
  return { ok: true, plan: { cells, skipped: skipped.list(), unchanged, jumps, by: read.by, raised } }
}

// What the price confirmation says the rule does: "satış fiyatı %10 artırılacak", "satış ve liste fiyatı 50,00 ₺ azaltılacak".
export function priceRuleText(operation: PriceOperation, by: { sale: number | null; list: number | null }) {
  const amount = (value: number) => operation === 'PERCENT_UP' || operation === 'PERCENT_DOWN' ? `%${value.toLocaleString('tr-TR')}` : money(value)
  if (operation === 'SET' && by.sale != null && by.sale === by.list) return `satış ve liste fiyatı ${money(by.sale)} yapılacak`
  if (operation === 'SET') return [by.sale != null ? `satış fiyatı ${money(by.sale)}` : '', by.list != null ? `liste fiyatı ${money(by.list)}` : ''].filter(Boolean).join(', ') + ' yapılacak'
  const verb = operation === 'PERCENT_UP' || operation === 'AMOUNT_UP' ? 'artırılacak' : 'azaltılacak'
  if (by.sale != null && by.list != null) return by.sale === by.list ? `satış ve liste fiyatı ${amount(by.sale)} ${verb}` : `satış fiyatı ${amount(by.sale)}, liste fiyatı ${amount(by.list)} ${verb}`
  return by.sale != null ? `satış fiyatı ${amount(by.sale)} ${verb}` : `liste fiyatı ${amount(by.list ?? 0)} ${verb}`
}

export function priceConfirmation({ products, plan, column, operation }: { products: number; plan: FilterPricePlan; column: QuickPriceColumn; operation: PriceOperation }) {
  const where = column.id === PANEL_PRICE_CHOICE ? '' : `${column.label} `
  const lines = [`Filtredeki ${count(products)} modelin ${count(plan.cells.length)} varyantında ${where}${priceRuleText(operation, plan.by)}.`]
  const jump = plan.jumps[0]
  if (jump) {
    const saleJumped = jump.before.salePrice != null && jump.before.salePrice > 0 && Math.abs(jump.after.salePrice - jump.before.salePrice) / jump.before.salePrice > priceJumpShare
    const [before, after] = saleJumped ? [jump.before.salePrice ?? 0, jump.after.salePrice] : [jump.before.listPrice ?? 0, jump.after.listPrice]
    lines.push(`${count(plan.jumps.length)} varyantın fiyatı %30'dan fazla değişecek (ör. ${jump.sku}: ${money(before)} → ${money(after)}).`)
  }
  if (plan.raised) lines.push(`${count(plan.raised)} varyantın liste fiyatı yeni satış fiyatının altında kaldığı için satış fiyatına yükseltilecek; üstündekiler değişmez.`)
  lines.push(column.id === PANEL_PRICE_CHOICE
    ? 'Özel Fiyat işaretli olmayan mağazalardaki fiyat da aynı değere güncellenir; yazma anahtarı açık mağazalara anlık gönderim gider.'
    : `Bu fiyat ${column.label} için varyantların kendi fiyatı olur (Özel Fiyat); yazma anahtarı açıksa anlık gönderim gider.`)
  const skipped = plan.skipped.reduce((sum, group) => sum + group.skus.length, 0)
  if (skipped) lines.push(`${count(skipped)} varyant atlanacak.`)
  return { title: 'Filtredeki Fiyatları Değiştir', confirmLabel: `${count(plan.cells.length)} Varyantı Güncelle`, lines }
}

export type StockAction = 'SET' | 'ADD' | 'SUBTRACT'
export const stockActionOptions: ReadonlyArray<{ value: StockAction; label: string }> = [{ value: 'SET', label: 'Değeri Yaz' }, { value: 'ADD', label: 'Artır' }, { value: 'SUBTRACT', label: 'Azalt' }]
export type StockCell = { cardId: string; update: VariantStockSet }
export type FilterStockPlan = { cells: StockCell[]; skipped: FilterSkip[]; unchanged: number; amount: number }

// Each variant's MAIN on-hand set against the on-hand read (the server refuses it when an order moved it meanwhile); a result
// below zero is left out.
export function planFilterStock(items: readonly FilterVariantItem[], action: StockAction, amountText: string): { ok: true; plan: FilterStockPlan } | { ok: false; message: string } {
  const amount = parseStockInput(amountText)
  if (amount.kind === 'empty') return { ok: false, message: 'Miktarı yazın.' }
  if (amount.kind === 'invalid') return { ok: false, message: 'Miktar sıfır veya pozitif bir tam sayı olmalıdır.' }
  if (action !== 'SET' && amount.value === 0) return { ok: false, message: 'Miktar sıfırdan büyük olmalıdır.' }
  const skipped = skipper()
  const cells: StockCell[] = []
  let unchanged = 0
  for (const { card, variant } of items) {
    const current = variant.onHand
    const next = stockTarget(action, amount.value, current)
    if (next < 0) { skipped.add('Stoğu yetmiyor, sıfırın altına inemez', variant.sku); continue }
    if (next === current) { unchanged++; continue }
    cells.push({ cardId: card.id, update: { variantId: variant.id, sku: variant.sku, onHand: next, expectedOnHand: current, ...(action === 'SET' ? {} : { relative: true as const }) } })
  }
  return { ok: true, plan: { cells, skipped: skipped.list(), unchanged, amount: amount.value } }
}

export function stockConfirmation({ products, plan, action }: { products: number; plan: FilterStockPlan; action: StockAction }) {
  const variants = `Filtredeki ${count(products)} modelin ${count(plan.cells.length)} varyantı`
  const head = action === 'SET' ? `${variants}nın stoğu ${count(plan.amount)} yapılacak.` : action === 'ADD' ? `${variants}nın stoğuna ${count(plan.amount)} adet eklenecek.` : `${variants}nın stoğundan ${count(plan.amount)} adet düşülecek.`
  const lines = [head, 'Değişiklik stok hareketlerine yazılır; yazma anahtarı açık mağazalara anlık stok gönderimi gider.']
  const skipped = plan.skipped.reduce((sum, group) => sum + group.skus.length, 0)
  if (skipped) lines.push(`${count(skipped)} varyant atlanacak.`)
  return { title: 'Filtredeki Stokları Değiştir', confirmLabel: `${count(plan.cells.length)} Varyantı Güncelle`, lines }
}

// The variants a send could not write, by reason, as the notification's rows (the first SKUs named).
export function failureDetails(failures: ReadonlyArray<{ sku: string; message: string }>) {
  const groups = new Map<string, string[]>()
  for (const failure of failures) groups.set(failure.message, [...(groups.get(failure.message) ?? []), failure.sku])
  return [...groups].map(([label, skus]) => ({ label, value: skus.length > 8 ? `${skus.slice(0, 8).join(', ')} ve ${count(skus.length - 8)} varyant daha` : skus.join(', '), tone: 'error' as const }))
}
