import type { NotificationChangeRow, NotificationChangeTable } from '../../../shared/notification-changes'
import { parseTrEntry } from '../../../shared/tr-number'

// What one Kaydet of the quick edit window tells the bell (owner, 17 Dec 2026): ONE entry per save, never merged with another save (its group key is its
// own): a sentence ("SLR008 modelinde 4 varyantın stoğu artırıldı (toplam +16 adet).") and, in Ayrıntı, a small table grouped by colour with the old and the
// new value and the change as a pill. The barcode is in each row's hint, not on screen. Only what is needed is kept.
export type VariantInfo = { color: string; size: string; barcode: string | null; sku: string }
export type StockChange = { id: string; before: number; after: number }
export type PriceSides = { sale: string; list: string }
export type PriceChange = { id: string; label: string; before: PriceSides; after: PriceSides }
export const maxDetailRows = 60

const tr = (value: number) => value.toLocaleString('tr-TR', { maximumFractionDigits: 2 })
const money = (value: number) => value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
const signed = (value: number, format = tr) => `${value > 0 ? '+' : value < 0 ? '−' : ''}${format(Math.abs(value))}`
// The rows follow the window's own order of the variants (colours as it shows them, sizes S, M, L, XL by the panel's size order), given as the ids in that order.
const byVariant = (order: readonly string[]) => {
  const place = new Map(order.map((id, index) => [id, index]))
  const at = (change: { id: string }) => place.get(change.id) ?? -1
  return (left: { id: string }, right: { id: string }) => at(left) - at(right)
}

function stockSentence(where: string, changes: StockChange[]) {
  const up = changes.filter(change => change.after > change.before).length; const down = changes.filter(change => change.after < change.before).length
  const total = signed(changes.reduce((sum, change) => sum + change.after - change.before, 0))
  const what = down === 0 ? `${up} varyantın stoğu artırıldı` : up === 0 ? `${down} varyantın stoğu azaltıldı` : `${up} varyant artırıldı, ${down} varyant azaltıldı`
  return `${where} ${what} (toplam ${total} adet).`
}

function priceSentence(where: string, changes: PriceChange[]) {
  const sale = changes.some(change => change.before.sale !== change.after.sale); const list = changes.some(change => change.before.list !== change.after.list)
  const labels = new Set(changes.map(change => change.label)); const channel = labels.size === 1 && changes[0].label !== 'Panel Fiyatı' ? ` (${changes[0].label})` : ''
  return `${where} ${new Set(changes.map(change => change.id)).size} varyantın ${sale && list ? 'satış ve liste fiyatı' : list ? 'liste fiyatı' : 'satış fiyatı'} güncellendi${channel}.`
}

// The product a saved variant belongs to: one save can hold variants of several models (products ticked in the list).
export type ReportProduct = { id: string; modelCode?: string | null; title: string }
const modelName = ({ modelCode, title }: ReportProduct) => modelCode && modelCode !== '—' ? modelCode : title

export function quickEditSaveReport(input: { productOf: (id: string) => ReportProduct; stock: StockChange[]; price: PriceChange[]; info: (id: string) => VariantInfo; order: readonly string[]; id: string }) {
  const { info } = input
  const modelOf = (id: string) => modelName(input.productOf(id))
  const ordered = <T extends { id: string }>(changes: T[]) => [...changes].sort(byVariant(input.order))
  const modelsOf = (changes: Array<{ id: string }>) => [...new Set(changes.map(change => modelOf(change.id)))]
  const models = modelsOf(ordered([...input.stock, ...input.price]))
  const several = models.length > 1
  // Of several models each one's rows stand together, under the model's name and the colour.
  const sorted = <T extends { id: string }>(changes: T[]) => ordered(changes).sort((left, right) => models.indexOf(modelOf(left.id)) - models.indexOf(modelOf(right.id)))
  const group = (id: string) => several ? [modelOf(id), info(id).color].filter(Boolean).join(', ') : info(id).color
  const stock = sorted(input.stock); const price = sorted(input.price)
  const where = (changes: Array<{ id: string }>) => { const names = modelsOf(changes); return names.length > 1 ? `${names.length} modelde` : `${names[0]} modelinde` }
  const hint = (id: string, extra = '') => [info(id).barcode || info(id).sku, extra].filter(Boolean).join(', ')
  const rows: Array<[string, NotificationChangeRow]> = [
    ...stock.map((change): [string, NotificationChangeRow] => [group(change.id), {
      label: info(change.id).size, before: String(change.before), after: String(change.after), change: signed(change.after - change.before), tone: change.after >= change.before ? 'up' : 'down', hint: hint(change.id)
    }]),
    ...price.flatMap(change => (['sale', 'list'] as const).filter(side => change.before[side] !== change.after[side]).map((side): [string, NotificationChangeRow] => {
      const before = parseTrEntry(change.before[side]); const after = parseTrEntry(change.after[side]); const delta = before != null && after != null ? after - before : null
      const percent = delta != null && before ? `%${tr(Math.round(Math.abs(delta) / before * 1000) / 10)}` : ''
      const both = change.before.sale !== change.after.sale && change.before.list !== change.after.list
      return [group(change.id), {
        label: `${info(change.id).size}${both ? (side === 'sale' ? ' Satış' : ' Liste') : ''}`.trim(), before: change.before[side] || '—', after: change.after[side],
        change: delta != null ? `${signed(delta, money)} ₺` : '', tone: delta != null && delta < 0 ? 'down' : 'up', hint: hint(change.id, percent)
      }]
    }))
  ]
  const shown = rows.slice(0, maxDetailRows)
  const groups: NotificationChangeTable['groups'] = []
  for (const [title, row] of shown) { const last = groups.at(-1); if (last && last.title === title) last.rows.push(row); else groups.push({ title, rows: [row] }) }
  const changes: NotificationChangeTable = { groups, more: rows.length > maxDetailRows ? rows.length - maxDetailRows : undefined }
  const message = [stock.length ? stockSentence(where(stock), stock) : '', price.length ? priceSentence(where(price), price) : ''].filter(Boolean).join(' ')
  return { message, changes, target: several ? { href: '/products', label: 'Ürünlere Git' } : { href: `/products/${input.productOf((stock[0] ?? price[0]).id).id}`, label: 'Ürüne Git' }, groupKey: `quick-edit-save:${input.id}` }
}
