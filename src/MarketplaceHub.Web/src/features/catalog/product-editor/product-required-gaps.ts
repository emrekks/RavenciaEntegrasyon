import { editorOpenedDesi } from '../product-editor-state'
import type { Product } from '../shared'
import { editorWarrantyText, missingRequiredEditorFields, type RequiredEditorField } from './required-fields'

// The editor's required fields, read from a saved product as the editor fills its form from it (an empty delivery time
// opens as 1 there; an empty warranty stays empty, as 0 and empty differ since 15 Nov 2026); the codes of a card with
// variants are on its rows.
export function productRequiredGaps(product: Pick<Product, 'title' | 'brandId' | 'categoryId' | 'modelCode' | 'variants' | 'defaultListPrice' | 'defaultSalePrice' | 'warrantyMonths' | 'deliveryDays'>): RequiredEditorField[] {
  const primary = product.variants[0]
  const desi = editorOpenedDesi(product.variants)
  const listPrice = product.defaultListPrice ?? primary?.listPrice ?? primary?.salePrice ?? 0
  const salePrice = product.defaultSalePrice ?? primary?.salePrice ?? 0
  return missingRequiredEditorFields({
    title: product.title ?? '',
    brandId: product.brandId ?? '',
    categoryId: product.categoryId ?? '',
    modelCode: primary?.modelCode ?? product.modelCode ?? '',
    baseSku: primary?.sku ?? '',
    barcode: primary?.barcode ?? '',
    desi: desi ?? '',
    warrantyMonths: editorWarrantyText(product.warrantyMonths),
    deliveryDays: String(product.deliveryDays ?? 1),
    listPrice,
    salePrice
  }, { automaticBarcodes: false, hasVariants: product.variants.length > 1 })
}
