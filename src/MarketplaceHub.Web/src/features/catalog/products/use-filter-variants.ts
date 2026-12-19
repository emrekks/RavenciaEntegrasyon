// Ürünler › the filter-wide price and stock change: the variants of the filter's cards as the quick edit reads them (GET
// /products/{id}: each variant's version, its offer on every marketplace and its on-hand), one read a model (the answer holds
// every colour card of the model), three at a time. A model that could not be read is named and left out; nothing is guessed.
import { useEffect, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { queryKeys } from '../../../shared/api/query-keys'
import { mapWithConcurrency } from '../product-editor/product-media-save'
import type { Product } from '../shared'
import type { FilterVariantItem } from './filter-price-stock'
import { groupByFamily } from './product-family-key'

const modelReadConcurrency = 3

export type FilterVariants = { items: FilterVariantItem[] | null; done: number; total: number; failed: string[] }

export function useFilterVariants(records: readonly Product[]): FilterVariants {
  const client = useQueryClient()
  // The window opens on one filter's cards and reads them once.
  const [state, setState] = useState<FilterVariants>(() => ({ items: null, done: 0, total: groupByFamily(records).length, failed: [] }))
  useEffect(() => {
    let live = true
    const models = groupByFamily(records)
    const found: FilterVariantItem[][] = new Array(models.length)
    const failed: string[] = []
    let done = 0
    void mapWithConcurrency(models, modelReadConcurrency, async (model, index) => {
      const cards = new Map(model.members.map(card => [card.id, card]))
      const opened = model.members[0]
      try {
        const read = await client.fetchQuery({ queryKey: queryKeys.product(opened.id), queryFn: ({ signal }) => hubApi<Product>(`/products/${opened.id}`, { cache: 'no-store', signal }), staleTime: 0 })
        // Only the cards of the filter: another colour card of the model stays as it is.
        found[index] = read.variants.flatMap(variant => { const card = cards.get(variant.productId || read.id); return card ? [{ card, variant }] : [] })
      } catch {
        failed.push(opened.modelCode?.trim() || opened.title)
        found[index] = []
      }
      done += 1
      if (live) setState(current => ({ ...current, done }))
    }).then(() => { if (live) setState({ items: found.flat(), done, total: models.length, failed }) })
    return () => { live = false }
  }, [client, records])
  return state
}
