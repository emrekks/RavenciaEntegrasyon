import { notificationLinks, type NotificationDetail, type NotificationSubject } from '../../../shared/notifications'

// What one Kaydet of the quick edit window tells the bell (owner, 17 Dec 2026): ONE entry per save, never merged with another save (its group key is
// its own), a summary line (the model is the entry's subject row, shown once) and, in Ayrıntı, one row per variant: colour · size, barcode and the value before → after. Only what is needed is kept.
export type VariantInfo = { color: string; size: string; barcode: string | null; sku: string }
export type StockChange = { id: string; before: number; after: number }
export type PriceSides = { sale: string; list: string }
export type PriceChange = { id: string; label: string; before: PriceSides; after: PriceSides }
export const maxDetailRows = 60

const side = (name: string, before: string, after: string) => before !== after ? `${name} ${before || '—'} → ${after}` : ''
const priceText = (change: PriceChange) => [side('Satış', change.before.sale, change.after.sale), side('Liste', change.before.list, change.after.list), change.label === 'Panel Fiyatı' ? '' : change.label].filter(Boolean).join(' · ')
const nameOf = (info: VariantInfo) => [info.color, info.size].filter(Boolean).join(' · ')

const signed = (value: number) => `${value > 0 ? '+' : value < 0 ? '−' : ''}${Math.abs(value).toLocaleString('tr-TR')}`
const byVariant = (info: (id: string) => VariantInfo) => (left: { id: string }, right: { id: string }) => {
  const a = info(left.id); const b = info(right.id)
  return a.color.localeCompare(b.color, 'tr') || a.size.localeCompare(b.size, 'tr', { numeric: true })
}

export function quickEditSaveReport(input: { product: { id: string; modelCode: string; title: string }; stock: StockChange[]; price: PriceChange[]; info: (id: string) => VariantInfo; id: string }) {
  const { product, info } = input
  const stock = [...input.stock].sort(byVariant(info)); const price = [...input.price].sort(byVariant(info))
  const model = product.modelCode && product.modelCode !== '—' ? product.modelCode : product.title
  const summary: string[] = []
  if (stock.length) {
    const colors = new Set(stock.map(change => info(change.id).color)).size
    summary.push(`${stock.length} varyant · ${signed(stock.reduce((sum, change) => sum + change.after - change.before, 0))} adet${colors > 1 ? ` (${colors} renk)` : ''}`)
  }
  if (price.length) {
    const sale = price.some(change => change.before.sale !== change.after.sale); const list = price.some(change => change.before.list !== change.after.list)
    const channel = new Set(price.map(change => change.label)).size === 1 && price[0].label !== 'Panel Fiyatı' ? ` (${price[0].label})` : ''
    summary.push(`${new Set(price.map(change => change.id)).size} varyantın ${sale && list ? 'satış ve liste fiyatı' : list ? 'liste fiyatı' : 'satış fiyatı'} değişti${channel}`)
  }
  const code = (id: string) => info(id).barcode || info(id).sku
  const rows: NotificationDetail[] = [
    ...stock.map(change => ({ label: nameOf(info(change.id)), value: `${code(change.id)} · ${change.before} → ${change.after} (${signed(change.after - change.before)})` })),
    ...price.map(change => ({ label: nameOf(info(change.id)), value: `${code(change.id)} · ${priceText(change)}` }))
  ]
  const details = rows.length > maxDetailRows ? [...rows.slice(0, maxDetailRows), { label: '…', value: `+${rows.length - maxDetailRows} daha` }] : rows
  const subject: NotificationSubject = { kind: 'product', id: product.id, label: model, href: notificationLinks.product(product.id) }
  return { message: summary.join(' · '), details, subject, groupKey: `quick-edit-save:${input.id}` }
}
