import { variantCodeMatchKey } from './platform-code-rules'

type ProductIdentifier = { sku: string; barcode: string | null }

const normalizeIdentifier = (value: string | null | undefined) => variantCodeMatchKey(value ?? '')

export function productCopyIdentifierConflicts(source: readonly ProductIdentifier[], draft: readonly ProductIdentifier[]) {
  const sourceSkus = new Set(source.map(item => normalizeIdentifier(item.sku)).filter(Boolean))
  const sourceBarcodes = new Set(source.map(item => normalizeIdentifier(item.barcode)).filter(Boolean))

  return {
    skus: draft.some(item => sourceSkus.has(normalizeIdentifier(item.sku))),
    barcodes: draft.some(item => sourceBarcodes.has(normalizeIdentifier(item.barcode)))
  }
}
