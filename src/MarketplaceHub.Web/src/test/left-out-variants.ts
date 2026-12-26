import type { PublicationGap } from '../features/catalog/publication-server-readiness'

/** A variant the send goes without, as POST /products/publication-readiness says it: a warning that names the stock code. */
export const leftOutGap = (variantSku: string, changes: Partial<PublicationGap> = {}): PublicationGap => ({
  code: 'INVENTORY_REQUIRED', severity: 'WARN', scope: 'PRODUCT', field: 'stock', title: 'Stok', message: 'MAIN stok kaydı yok.', fix: 'PRODUCT_FIELD', variantSku, variantId: `variant-${variantSku}`,
  brandId: null, categoryId: null, externalAttributeId: null, attributeName: null, localValueId: null, valueName: null, ...changes
})
export const vatGap = (sku: string) => leftOutGap(sku, { code: 'VAT_RATE_INVALID', field: 'vatRate', title: 'KDV Oranı', message: `'${sku}' için KDV oranı 8,5; Trendyol için 0, 1, 10 veya 20 olmalıdır.` })
