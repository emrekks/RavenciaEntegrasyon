// One gap of a product check, named by the field it is about: the checks' own words (publicationProductChecks) are per
// product, the bulk window's "Eksikleri Gider" list groups them by field over many products.
export type PublicationProductGap = {
  // 'title', 'description', 'brandId', 'modelCode', 'barcode', 'category', 'images', 'variants', 'variantImages', 'webColor'
  // or the product's own category attribute (attributeGapField).
  field: string
  label: string
  // empty: the product has no value; variants: some of its variants have none, or one the catalog does not know; setup: the
  // category's own attribute is not set up (no values, no mapping); unread: the category's attributes could not be read.
  problem: 'empty' | 'variants' | 'setup' | 'unread'
  detail: string
  // Shopify wants it too (it takes fewer fields than the other marketplaces).
  shopify?: boolean
  // The field of the product's form that fills it, when another: automatic Web Color misses a variant's Renk.
  opens?: string
}

export const attributeGapField = (attributeId: string) => `attribute:${attributeId}`
// The attribute id of a category attribute's gap field, or null for the product's other fields.
export const attributeIdOfField = (field: string) => field.startsWith('attribute:') ? field.slice('attribute:'.length) : null
