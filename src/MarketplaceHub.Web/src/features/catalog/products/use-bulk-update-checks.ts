// Ürünler › Ürün Bilgilerini Güncelle: what the window checks before Gönder, for many cards at once (owner, 19 Dec 2026: a whole
// filter). Which cards can go comes from POST /products/update-readiness, 500 cards a request (a draft never goes, a card missing a
// required field is held back), instead of one product read a card. The pictures are checked only for the cards whose pictures the
// pick sends: one read of each model (GET /products/{id}: every colour card of the model with its galleries), three at a time, with
// the editor's rule (savedVariantsWithoutPicture: a variant without a picture of its colour).
import { useCallback, useEffect, useRef, useState } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { mapWithConcurrency } from '../product-editor/product-media-save'
import type { Product } from '../shared'
import { savedVariantsWithoutPicture } from '../variant-pictures'

export const readinessChunkSize = 500
const modelReadConcurrency = 3

// A card's readiness, or failed (not read: it is not sent).
export type CardCheck = { status: string; gaps: readonly string[] } | 'failed'
// A card's variants without a picture of their colour, or failed (its model could not be read: it waits where the pictures go).
export type PictureCheck = number | 'failed'

export function useBulkUpdateChecks(productIds: readonly string[], modelOf: (id: string) => string, picturesWanted: readonly string[]) {
  const client = useQueryClient()
  const [cards, setCards] = useState<ReadonlyMap<string, CardCheck>>(new Map())
  const [pictures, setPictures] = useState<ReadonlyMap<string, PictureCheck>>(new Map())
  const live = useRef(true)
  useEffect(() => { live.current = true; return () => { live.current = false } }, [])

  const readCards = useCallback((all: readonly string[]) => {
    let current = true
    void (async () => {
      for (let start = 0; start < all.length && current; start += readinessChunkSize) {
        const ids = all.slice(start, start + readinessChunkSize)
        const found = new Map<string, CardCheck>(ids.map(id => [id, 'failed']))
        try {
          const answer = await hubApi<ApiAnswer<'postProductsUpdateReadiness'>>('/products/update-readiness', { method: 'POST', read: true, body: JSON.stringify({ productIds: ids }) })
          for (const item of answer?.items ?? []) found.set(item.productId, { status: item.status, gaps: item.gaps })
        } catch { /* the chunk's cards stay failed: they are not sent */ }
        if (current) setCards(known => new Map([...known, ...found]))
      }
    })()
    return () => { current = false }
  }, [])
  useEffect(() => readCards(productIds), [productIds, readCards])

  // One read a model, for every card of it the window holds (also those not wanted yet: a later pick finds them read).
  const asked = useRef(new Set<string>())
  const wantedKey = picturesWanted.join(',')
  const [round, setRound] = useState(0)
  useEffect(() => {
    const models = new Map<string, string>()
    for (const id of wantedKey ? wantedKey.split(',') : []) {
      const model = modelOf(id)
      if (!asked.current.has(model) && !models.has(model)) models.set(model, id)
    }
    if (!models.size) return
    for (const model of models.keys()) asked.current.add(model)
    void mapWithConcurrency([...models], modelReadConcurrency, async ([model, id]) => {
      const members = productIds.filter(cardId => modelOf(cardId) === model)
      let found: Array<[string, PictureCheck]>
      try {
        const read = await client.query({ queryKey: queryKeys.product(id), queryFn: ({ signal }) => hubApi<Product>(`/products/${id}`, { signal }), staleTime: 15_000, retry: false })
        found = members.map(cardId => [cardId, savedVariantsWithoutPicture(read, cardId).length])
      } catch {
        found = members.map(cardId => [cardId, 'failed'])
      }
      if (live.current) setPictures(known => new Map([...known, ...found]))
    })
  }, [client, modelOf, productIds, round, wantedKey])

  // "Yeniden Dene": only what could not be read, checked again as at the start (L44-8).
  const failedCards = [...cards].flatMap(([id, check]) => check === 'failed' ? [id] : [])
  const failedPictures = [...pictures].flatMap(([id, check]) => check === 'failed' ? [id] : [])
  const without = <T,>(map: ReadonlyMap<string, T>, ids: readonly string[]) => new Map([...map].filter(([id]) => !ids.includes(id)))
  function retry() {
    setCards(known => without(known, failedCards))
    setPictures(known => without(known, failedPictures))
    for (const id of failedPictures) asked.current.delete(modelOf(id))
    setRound(value => value + 1)
    readCards(failedCards)
  }
  return { cards, pictures, failed: failedCards.length + failedPictures.length, retry }
}
