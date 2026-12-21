import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { writesEnded } from '../../shared/api/writes'
import type { PublishGapIssue } from './product-editor/publish-gap-issues'

// What the send itself would answer (POST /products/publication-readiness: Yayınla's own build, run without sending). The
// windows' own checks name the gaps of the form and of the mappings field by field; this is the judge: a store it refuses cannot be
// chosen, whatever those checks know (owner, 22 Dec 2026: Pazarama looked ready while the send refused its brand).
export type PublicationReadinessItem = ApiAnswer<'postProductsPublicationReadiness'>['items'][number]
export type PublicationGap = PublicationReadinessItem['gaps'][number]

// Under the readiness root, so every save that marks the publish check stale marks this read too.
export const serverReadinessKey = (...parts: string[]) => queryKeys.publicationAttributeReadiness('server', ...parts)

type ReadinessRequest = { productIds: readonly string[]; connectionIds: readonly string[]; pricesFromCard?: boolean; brandId?: string }

// The server's limits for one request (PublicationReadinessPolicy): a model of more colour cards, or a panel of more stores, is asked in parts.
export const readinessMaxProducts = 50
export const readinessMaxConnections = 20
const parts = <T,>(items: readonly T[], size: number): T[][] => items.length ? Array.from({ length: Math.ceil(items.length / size) }, (_, index) => items.slice(index * size, (index + 1) * size)) : [[]]

export async function readPublicationReadiness(request: ReadinessRequest, signal?: AbortSignal): Promise<PublicationReadinessItem[]> {
  const asked = parts(request.connectionIds, readinessMaxConnections).flatMap(connectionIds => parts(request.productIds, readinessMaxProducts).map(productIds => ({ connectionIds, productIds })))
  const answers = await Promise.all(asked.map(({ connectionIds, productIds }) => hubApi<ApiAnswer<'postProductsPublicationReadiness'>>('/products/publication-readiness', {
    method: 'POST', read: true, signal,
    body: JSON.stringify({ productIds, connectionIds, pricesFromCard: request.pricesFromCard ?? false, brandId: request.brandId || null })
  })))
  return answers.flatMap(answer => answer?.items ?? [])
}

// Unknown is never ready: no answer about a card, or one this build does not know, keeps the store from being chosen until it is read.
export const unreadTitle = 'Durum Okunamadı'
export const unreadDetail = (cardName: string) => `${cardName} için yayın kontrolü yapılamadı; yeniden deneyin.`
const knownStates: readonly string[] = ['READY', 'BLOCKED', 'ALREADY_THERE', 'IN_PROGRESS']
export const isAnswered = (item: PublicationReadinessItem | undefined): item is PublicationReadinessItem => Boolean(item && knownStates.includes(item.state))

const blocks = (gap: PublicationGap) => gap.severity === 'BLOCK'
const shopifyScopes = (issue: PublishGapIssue) => /^Shopify API izin/.test(issue.attribute)
// A product field the window's own check speaks of is one gap there, whatever the send calls it.
const sameField: Readonly<Record<string, readonly string[]>> = {
  images: ['images', 'variantImages'], variantImages: ['images', 'variantImages'], salePrice: ['salePrice', 'listPrice'], sku: ['sku', 'baseSku']
}

// Whether the window's own checks already say what the send says: the category mapping, the same product field, or an attribute
// the sentence names. Then the window's chip stays (it carries the finer fix); anything else the send refuses is a chip of its own.
function alreadySaid(gap: PublicationGap, issues: readonly PublishGapIssue[]) {
  if (gap.field === 'categoryMapping' || gap.field === 'category') return issues.some(issue => issue.attribute === 'Kategori eşlemesi' || issue.field === 'category')
  if (gap.field === 'shopifyScopes') return issues.some(shopifyScopes)
  if (gap.field === 'attributes' || gap.field === 'attributeValues')
    return issues.some(issue => (issue.mappings.length > 0 || issue.field?.startsWith('attribute:') || issue.field === 'webColor')
      && [issue.attribute, ...issue.mappings.flatMap(mapping => [mapping.attribute, mapping.fieldName ?? '', mapping.panelAttribute ?? ''])].some(name => name && gap.message.includes(name)))
  const fields = sameField[gap.field] ?? [gap.field]
  return issues.some(issue => Boolean(issue.field) && fields.includes(issue.field!))
}

/** The window's gaps with what only the send knows, each once. */
export function withServerGaps(issues: readonly PublishGapIssue[], gaps: readonly PublicationGap[]): PublishGapIssue[] {
  const result = [...issues]
  for (const gap of gaps.filter(blocks)) {
    if (alreadySaid(gap, issues)) continue
    const same = result.find(issue => issue.server?.title === gap.title)
    if (same) { if (!same.detail.includes(gap.message)) result[result.indexOf(same)] = { ...same, detail: `${same.detail} ${gap.message}` } }
    else result.push({ attribute: gap.title, detail: gap.message, mappings: [], server: gap })
  }
  return result
}

/**
 * One store's answer over the asked colour cards (null: a product not saved yet): what blocks every card that could go, what only some
 * of them meet, and whether a card has no answer at all.
 */
export function storeAnswer(items: readonly PublicationReadinessItem[], askedIds: readonly (string | null)[]) {
  const unread = askedIds.some(id => !isAnswered(items.find(item => (item.productId ?? null) === id)))
  const asked = items.filter(item => item.state === 'READY' || item.state === 'BLOCKED')
  const blocked = asked.filter(item => item.state === 'BLOCKED')
  const gaps = blocked.flatMap(item => item.gaps.filter(blocks))
  const unique = [...new Map(gaps.map(gap => [`${gap.code}|${gap.message}`, gap])).values()]
  return blocked.length < asked.length ? { gaps: [], partial: unique, blockedCards: blocked.length, unread } : { gaps: unique, partial: [], blockedCards: blocked.length, unread }
}

// The bulk window asks about many records, a few at a time: the records asked for in one tick go in one request. One batcher serves one
// run of the check and keeps its answers for that run alone, so a recheck always asks again and never takes an answer an earlier run is
// still waiting for. A record whose answer crossed one of the panel's own saves is asked once more: the answer may be from before it.
const batchSize = 25
const askAgainLimit = 2
export type ServerReadiness = (productId: string) => Promise<PublicationReadinessItem[]>
export function serverReadinessBatcher(connectionIds: readonly string[]): ServerReadiness {
  let waiting: Array<{ productId: string; resolve: (items: PublicationReadinessItem[]) => void; reject: (reason: unknown) => void }> = []
  const flush = () => {
    const batch = waiting
    waiting = []
    for (const part of parts(batch, batchSize)) {
      readPublicationReadiness({ productIds: part.map(item => item.productId), connectionIds })
        .then(items => part.forEach(item => item.resolve(items.filter(answer => answer.productId === item.productId))), reason => part.forEach(item => item.reject(reason)))
    }
  }
  const ask = (productId: string) => new Promise<PublicationReadinessItem[]>((resolve, reject) => {
    if (!waiting.length) setTimeout(flush, 0)
    waiting.push({ productId, resolve, reject })
  })
  const askSettled = async (productId: string) => {
    for (let again = 0; ; again++) {
      const before = writesEnded()
      const items = await ask(productId)
      if (writesEnded() === before || again >= askAgainLimit) return items
    }
  }
  const answers = new Map<string, { after: number; items: Promise<PublicationReadinessItem[]> }>()
  return productId => {
    const known = answers.get(productId)
    if (known && known.after === writesEnded()) return known.items
    const items = askSettled(productId)
    answers.set(productId, { after: writesEnded(), items })
    return items
  }
}
