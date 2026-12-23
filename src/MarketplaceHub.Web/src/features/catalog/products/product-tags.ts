// Ürün etiketleri (owner, 15 Dec 2026): the owner's own names for groups of products ("Penye Bluz"), given from the
// products list and used to pick the products of a bulk action. A tag sits on a model (a row of the list): every colour
// card of the row carries it. This file is what the products list itself needs (the row chips, the Etiket filter, the
// switch of Etiketleri Yönet); what only the popovers and Etiketleri Yönet use (names, tick states, the writes) is
// product-tag-edits.ts and loads with them.
import { useSyncExternalStore } from 'react'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'

export type ProductTagList = ApiAnswer<'getCatalogProductTags'>
export type ProductTag = ProductTagList['items'][number]
export type TagChip = { id: string; name: string }
export type TagCard = { id: string; familyKey?: string | null; tags?: readonly TagChip[] | null }

/** The tag list's cache holds the whole answer (the tags and the Etiketsiz count); `select: tagItems` reads the tags. */
export const tagListKey = queryKeys.products('tags')
export const tagItems = (answer: ProductTagList) => answer.items

/** Etiketsiz (owner, 19 Dec 2026): the filter value's id for the rows that carry no tag (the server's "none"). */
export const UNTAGGED = 'none'
export const UNTAGGED_LABEL = 'Etiketsiz'

export const compareTagNames = (left: string, right: string) => left.localeCompare(right, 'tr', { sensitivity: 'base', numeric: true })

/** The list filter value: tag ids (Etiketsiz as "none"), comma separated, "all:" in front when every tag is asked. */
export function parseTagFilter(value: string): { ids: string[]; all: boolean } {
  const all = value.startsWith('all:')
  return { ids: (all ? value.slice(4) : value).split(',').map(id => id.trim()).filter(Boolean), all }
}

export function tagFilterValue(ids: readonly string[], all: boolean) {
  return ids.length ? `${all && ids.length > 1 ? 'all:' : ''}${ids.join(',')}` : ''
}

/** GET /products: tags=<ids>&tagMatch=all. */
export function appendTagParams(params: URLSearchParams, value: string | undefined) {
  if (!value) return
  const { ids, all } = parseTagFilter(value)
  if (!ids.length) return
  params.set('tags', ids.join(','))
  if (all) params.set('tagMatch', 'all')
}

/** The row's chips: the union of its cards' tags, by name. */
export function rowTags(cards: readonly TagCard[]): TagChip[] {
  const byId = new Map<string, TagChip>()
  for (const card of cards) for (const tag of card.tags ?? []) byId.set(tag.id, tag)
  return [...byId.values()].sort((left, right) => compareTagNames(left.name, right.name))
}

export const loadProductTagList = (signal?: AbortSignal) => hubApi<ProductTagList>('/catalog/product-tags', { signal })

/** The panel head's link that selects every row of the tag filter. */
export function tagSelectAllLabel(value: string, count: number) {
  const { ids } = parseTagFilter(value)
  const total = `Tüm Modelleri Seç (${count.toLocaleString('tr-TR')})`
  if (ids.includes(UNTAGGED)) return ids.length > 1 ? `Filtredeki ${total}` : `${UNTAGGED_LABEL} ${total}`
  return `${ids.length > 1 ? 'Bu Etiketlere' : 'Bu Etikete'} Sahip ${total}`
}

// Etiketleri Yönet: one window for the page, drawn by the Etiket filter field (always on the products list) and opened by the
// settings icon of the Etiket filter and of the Etiketler panel (a row's or the selection bar's), which close themselves first.
let managing = false
const manageListeners = new Set<() => void>()
function setManaging(open: boolean) {
  if (managing === open) return
  managing = open
  for (const listener of manageListeners) listener()
}
export const openTagManager = () => setManaging(true)
export const closeTagManager = () => setManaging(false)
const subscribeManaging = (listener: () => void) => { manageListeners.add(listener); return () => { manageListeners.delete(listener) } }
export const useTagManagerOpen = () => useSyncExternalStore(subscribeManaging, () => managing)
