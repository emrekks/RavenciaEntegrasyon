// Ürün etiketleri (owner, 15 Dec 2026): the owner's own names for groups of products ("Penye Bluz"), given from the
// products list and used to pick the products of a bulk action. A tag sits on a model (a row of the list): every colour
// card of the row carries it. This file is what the products list itself needs (the row chips, the Etiket filter); what only
// the popovers and Etiketleri Yönet use (names, tick states, the writes) is product-tag-edits.ts and loads with them.
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'

export type ProductTag = ApiAnswer<'getCatalogProductTags'>['items'][number]
export type TagChip = { id: string; name: string }
export type TagCard = { id: string; familyKey?: string | null; tags?: readonly TagChip[] | null }

export const tagListKey = queryKeys.products('tags')

export const compareTagNames = (left: string, right: string) => left.localeCompare(right, 'tr', { sensitivity: 'base', numeric: true })

/** The list filter value: tag ids, comma separated, "all:" in front when every tag is asked. */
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

export const loadProductTags = (signal?: AbortSignal) => hubApi<ApiAnswer<'getCatalogProductTags'>>('/catalog/product-tags', { signal }).then(answer => answer.items)

/** The panel head's link that selects every row of the tag filter. */
export function tagSelectAllLabel(value: string, count: number) {
  const many = parseTagFilter(value).ids.length > 1
  return `${many ? 'Bu Etiketlere' : 'Bu Etikete'} Sahip Tüm Ürünleri Seç (${count.toLocaleString('tr-TR')})`
}
