import { priceFieldText } from '../quick-price-edit'

// The product editor's Toplu Düzenle: the same window as the products list's, working on the editor's unsaved variant
// rows. Nothing is saved or sent anywhere: applying changes the rows, and the editor's Kaydet saves them as usual.
export type QuickEditDraftRow = { key: string; optionSignature: string; options: Record<string, string>; sku: string; barcode: string; stock: number; salePrice: number; listPrice: number; costPrice: number | null }
export type QuickEditDraftValues = { stock: string; listPrice: string; salePrice: string; costPrice: string }
export type QuickEditDraftChange = { key: string; stock: number; listPrice: number; salePrice: number; costPrice: number | null }
export type QuickEditDraftBulk = { listPrice: string; salePrice: string; costPrice: string; stockAction: 'SET' | 'ADD' | 'SUBTRACT'; stockAmount: string }

const priceText = (value: number | null) => value == null || !Number.isFinite(value) || value === 0 ? '' : priceFieldText(value)
// A row's cells as text: an empty price (0, a new row) and an empty cost stay empty, never "0".
export function quickEditDraftValues(row: QuickEditDraftRow): QuickEditDraftValues {
  return { stock: String(row.stock ?? 0), listPrice: priceText(row.listPrice), salePrice: priceText(row.salePrice), costPrice: row.costPrice == null ? '' : priceFieldText(row.costPrice) }
}
