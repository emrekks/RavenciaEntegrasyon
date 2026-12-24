function withoutVersionMetadata(value: unknown): unknown {
  if (Array.isArray(value)) return value.map(withoutVersionMetadata)
  if (!value || typeof value !== 'object') return value

  return Object.fromEntries(
    Object.entries(value)
      .filter(([key]) => key !== 'version' && key !== 'updatedAt')
      .sort(([left], [right]) => left.localeCompare(right))
      .map(([key, child]) => [key, withoutVersionMetadata(child)])
  )
}

type FormVariant = { id: string; sku?: unknown; barcode?: unknown; modelCode?: unknown; defaultListPrice?: unknown; defaultSalePrice?: unknown; costPrice?: unknown; desi?: unknown; options?: unknown }
type FormProduct = {
  title?: unknown; status?: unknown; description?: unknown; brandId?: unknown; categoryId?: unknown; modelCode?: unknown; defaultListPrice?: unknown; defaultSalePrice?: unknown
  warrantyMonths?: unknown; deliveryDays?: unknown; vatRate?: unknown; vatInclusion?: unknown; trendyolWebColorValueId?: unknown; attributes?: unknown; variants: readonly FormVariant[]
}
const formFields = (product: FormProduct) => [
  product.title, product.status, product.description, product.brandId, product.categoryId, product.modelCode, product.defaultListPrice, product.defaultSalePrice,
  product.warrantyMonths, product.deliveryDays, product.vatRate, product.vatInclusion, product.trendyolWebColorValueId, product.attributes ?? [],
  [...product.variants].sort((left, right) => left.id.localeCompare(right.id))
    .map(row => [row.id, row.sku, row.barcode, row.modelCode, row.defaultListPrice, row.defaultSalePrice, row.costPrice, row.desi, row.options ?? {}])
]

// True when the fields the editor's Kaydet writes read the same in both: what separates them is only pictures, marketplace prices,
// stock or versions, which the editor writes on its own. Anything else came from another tab and must not be taken as read.
export function sameSavedFormFields(left: FormProduct, right: FormProduct): boolean {
  return JSON.stringify(withoutVersionMetadata(formFields(left))) === JSON.stringify(withoutVersionMetadata(formFields(right)))
}

export function sameProductSnapshotIgnoringVersion(left: unknown, right: unknown): boolean {
  return JSON.stringify(withoutVersionMetadata(left)) === JSON.stringify(withoutVersionMetadata(right))
}
