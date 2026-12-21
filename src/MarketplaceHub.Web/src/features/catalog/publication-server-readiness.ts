import type { QueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import type { PublishGapIssue } from './product-editor/publish-gap-issues'

// What the send itself would answer (POST /products/publication-readiness: Yayınla's own build, run without sending). The
// windows' own checks name the gaps of the form and of the mappings field by field; this is the judge: a store it refuses cannot be
// chosen, whatever those checks know (owner, 22 Dec 2026: Pazarama looked ready while the send refused its brand).
export type PublicationReadinessItem = ApiAnswer<'postProductsPublicationReadiness'>['items'][number]
export type PublicationGap = PublicationReadinessItem['gaps'][number]

// Under the readiness root, so every save that marks the publish check stale marks this read too.
export const serverReadinessKey = (...parts: string[]) => queryKeys.publicationAttributeReadiness('server', ...parts)

type ReadinessRequest = { productIds: readonly string[]; connectionIds: readonly string[]; pricesFromCard?: boolean; brandId?: string }

export async function readPublicationReadiness(request: ReadinessRequest, signal?: AbortSignal): Promise<PublicationReadinessItem[]> {
  const answer = await hubApi<ApiAnswer<'postProductsPublicationReadiness'>>('/products/publication-readiness', {
    method: 'POST', signal,
    body: JSON.stringify({ productIds: request.productIds, connectionIds: request.connectionIds, pricesFromCard: request.pricesFromCard ?? false, brandId: request.brandId || null })
  })
  return answer?.items ?? []
}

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

/** One store's answer over a model's colour cards: what blocks every card that could go, and what only some of them meet. */
export function storeAnswer(items: readonly PublicationReadinessItem[]) {
  const asked = items.filter(item => item.state === 'READY' || item.state === 'BLOCKED')
  const blocked = asked.filter(item => item.state === 'BLOCKED')
  const gaps = blocked.flatMap(item => item.gaps.filter(blocks))
  const unique = [...new Map(gaps.map(gap => [`${gap.code}|${gap.message}`, gap])).values()]
  return blocked.length < asked.length ? { gaps: [], partial: unique, blockedCards: blocked.length } : { gaps: unique, partial: [], blockedCards: blocked.length }
}

// The bulk window asks about many records, a few at a time: the records asked for in one tick go in one request, which stops only
// when every record in it was cancelled.
const batchSize = 25
export function serverReadinessBatcher(client: QueryClient, connectionIds: readonly string[]) {
  let waiting: Array<{ productId: string; signal: AbortSignal; resolve: (items: PublicationReadinessItem[]) => void; reject: (reason: unknown) => void }> = []
  const flush = () => {
    const batch = waiting
    waiting = []
    for (let start = 0; start < batch.length; start += batchSize) {
      const part = batch.slice(start, start + batchSize)
      const request = new AbortController()
      part.forEach(item => item.signal.addEventListener('abort', () => { if (part.every(other => other.signal.aborted)) request.abort() }, { once: true }))
      readPublicationReadiness({ productIds: part.map(item => item.productId), connectionIds }, request.signal)
        .then(items => part.forEach(item => item.resolve(items.filter(answer => answer.productId === item.productId))), reason => part.forEach(item => item.reject(reason)))
    }
  }
  const ask = (productId: string, signal: AbortSignal) => new Promise<PublicationReadinessItem[]>((resolve, reject) => {
    if (!waiting.length) setTimeout(flush, 0)
    waiting.push({ productId, signal, resolve, reject })
  })
  return (productId: string) => client.fetchQuery({ queryKey: serverReadinessKey('bulk', connectionIds.join(','), productId), queryFn: ({ signal }) => ask(productId, signal), staleTime: 15_000, retry: false })
}
