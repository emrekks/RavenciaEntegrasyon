import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { writesEnded } from '../../shared/api/writes'
import type { PublicationAttributeIssue } from './publication-attribute-readiness'
import type { PublishGapIssue } from './product-editor/publish-gap-issues'
import { isLeftOutVariant } from './publication-left-out-variants'
import { recordBatcher } from './record-batcher'

// What the send itself would answer (POST /products/publication-readiness: Yayınla's own build, run without sending). The
// windows' own checks name the gaps of the form and of the mappings field by field; this is the judge: a store it refuses cannot be
// chosen, whatever those checks know (owner, 22 Dec 2026: Pazarama looked ready while the send refused its brand).
export type PublicationReadinessItem = ApiAnswer<'postProductsPublicationReadiness'>['items'][number]
export type PublicationGap = PublicationReadinessItem['gaps'][number]

// Under the readiness root, so every save that marks the publish check stale marks this read too.
export const serverReadinessKey = (...parts: string[]) => queryKeys.publicationAttributeReadiness('server', ...parts)

type ReadinessRequest = { productIds: readonly string[]; connectionIds: readonly string[]; pricesFromCard?: boolean; brandId?: string; bulk?: boolean }

// The server's limits for one request (PublicationReadinessPolicy): a model of more colour cards, or a panel of more stores, is asked in parts.
export const readinessMaxProducts = 50
export const readinessMaxConnections = 20
const parts = <T,>(items: readonly T[], size: number): T[][] => items.length ? Array.from({ length: Math.ceil(items.length / size) }, (_, index) => items.slice(index * size, (index + 1) * size)) : [[]]

export async function readPublicationReadiness(request: ReadinessRequest, signal?: AbortSignal): Promise<PublicationReadinessItem[]> {
  const asked = parts(request.connectionIds, readinessMaxConnections).flatMap(connectionIds => parts(request.productIds, readinessMaxProducts).map(productIds => ({ connectionIds, productIds })))
  const answers = await Promise.all(asked.map(({ connectionIds, productIds }) => hubApi<ApiAnswer<'postProductsPublicationReadiness'>>('/products/publication-readiness', {
    method: 'POST', read: true, signal,
    body: JSON.stringify({ productIds, connectionIds, pricesFromCard: request.pricesFromCard ?? false, brandId: request.brandId || null, bulk: request.bulk ?? false })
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

// The gap's name: the store's field it is about (Kol Tipi), else the subject of its code (Marka Eşlemesi).
export const serverGapTitle = (gap: PublicationGap) => gap.attributeName || gap.title
const aboutField = (gap: PublicationGap) => gap.field === 'attributes' || gap.field === 'attributeValues'
// An option value the panel's list does not hold: it names the option's field, and is fixed in the variants, not in that field's mappings.
const aboutOption = (gap: PublicationGap) => gap.field === 'variants' && Boolean(gap.attributeName)
const fieldOf = (mapping: PublicationAttributeIssue) => mapping.externalAttributeId ?? mapping.fix?.externalAttributeId
// The chip of the store's field a gap is about, by the field's id: "Kol Tipi: Standart Kol" and "Kol Tipi: Uzun Kol" are one chip.
const chipOfField = (gap: PublicationGap, issues: readonly PublishGapIssue[]) =>
  gap.externalAttributeId ? issues.find(issue => {
    if (aboutOption(gap) !== Boolean(issue.server && aboutOption(issue.server))) return false
    return issue.server?.externalAttributeId === gap.externalAttributeId || issue.mappings.some(mapping => fieldOf(mapping) === gap.externalAttributeId)
  }) : undefined

function fieldSaid(gap: PublicationGap, issues: readonly PublishGapIssue[]) {
  const own = chipOfField(gap, issues)
  // On the same field another value may still be missing; a finding about the field itself (not mapped, no value) covers them all.
  if (own) return own.mappings.some(mapping => fieldOf(mapping) === gap.externalAttributeId && (!gap.localValueId || !mapping.fix || mapping.fix.localValueId === gap.localValueId))
  // A finding without the field's id (Web Color, a check of an older answer): by its name, or by the sentence when the send names none.
  return issues.some(issue => (issue.mappings.length > 0 || issue.field?.startsWith('attribute:') || issue.field === 'webColor')
    && [issue.attribute, ...issue.mappings.filter(mapping => !gap.externalAttributeId || !fieldOf(mapping)).flatMap(mapping => [mapping.attribute, mapping.fieldName ?? '', mapping.panelAttribute ?? ''])]
      .some(name => name && (gap.attributeName ? sameName(name, gap.attributeName) : gap.message.includes(name))))
}
const sameName = (left: string, right: string) => left.trim().toLocaleLowerCase('tr-TR') === right.trim().toLocaleLowerCase('tr-TR')

// Whether the window's own checks already say what the send says: the category mapping, the same product field, or the same field of the
// store's category (and the same value of it). Then the window's chip stays (it carries the finer fix); anything else the send refuses
// is a gap of its own.
function alreadySaid(gap: PublicationGap, issues: readonly PublishGapIssue[]) {
  if (gap.field === 'categoryMapping' || gap.field === 'category') return issues.some(issue => issue.attribute === 'Kategori eşlemesi' || issue.field === 'category')
  if (gap.field === 'shopifyScopes') return issues.some(shopifyScopes)
  if (aboutField(gap)) return fieldSaid(gap, issues)
  if (aboutOption(gap)) return issues.some(issue => issue.field === 'variants' && Boolean(gap.valueName) && issue.detail.includes(gap.valueName!))
  const fields = sameField[gap.field] ?? [gap.field]
  return issues.some(issue => Boolean(issue.field) && fields.includes(issue.field!))
}

/** What only the send knows: its blocking gaps the window's own checks do not say. */
export const unsaidGaps = (issues: readonly PublishGapIssue[], gaps: readonly PublicationGap[]) => gaps.filter(gap => blocks(gap) && !alreadySaid(gap, issues))

/** The window's gaps with what only the send knows, each once: one chip a field of the store, however many of its values are missing. */
export function withServerGaps(issues: readonly PublishGapIssue[], gaps: readonly PublicationGap[]): PublishGapIssue[] {
  const result = [...issues]
  for (const gap of unsaidGaps(issues, gaps)) {
    const same = chipOfField(gap, result) ?? result.find(issue => issue.server && !issue.server.externalAttributeId && !gap.externalAttributeId && serverGapTitle(issue.server) === serverGapTitle(gap))
    if (same) { if (!same.detail.includes(gap.message)) result[result.indexOf(same)] = { ...same, detail: `${same.detail} ${gap.message}` } }
    else result.push({ attribute: serverGapTitle(gap), detail: gap.message, mappings: [], server: gap })
  }
  return result
}

/**
 * One store's answer over the asked colour cards (null: a product not saved yet): what blocks every card that could go, what only some
 * of them meet, the variants a send goes without, and whether a card has no answer at all.
 */
export function storeAnswer(items: readonly PublicationReadinessItem[], askedIds: readonly (string | null)[]) {
  const unread = askedIds.some(id => !isAnswered(items.find(item => (item.productId ?? null) === id)))
  const asked = items.filter(item => item.state === 'READY' || item.state === 'BLOCKED')
  const blocked = asked.filter(item => item.state === 'BLOCKED')
  const gaps = blocked.flatMap(item => item.gaps.filter(blocks))
  const unique = [...new Map(gaps.map(gap => [`${gap.code}|${gap.externalAttributeId ?? ''}|${gap.localValueId ?? ''}|${gap.message}`, gap])).values()]
  const rest = { leftOut: asked.flatMap(item => item.gaps.filter(isLeftOutVariant)), blockedCards: blocked.length, unread }
  return blocked.length < asked.length ? { gaps: [], partial: unique, ...rest } : { gaps: unique, partial: [], ...rest }
}

// The bulk window asks about many records, as Toplu Yayınla sends them (`bulk`: a card that is there is left as it is): one run of its check asks each once, `batchSize` a request, the whole selection up front
// (prefetch). A run keeps its answers for itself, so a recheck always asks again and never takes an answer an earlier run is still waiting
// for. A record whose answer crossed one of the panel's own saves is asked once more: the answer may be from before it.
export const readinessBatchSize = 25
export const readinessRequestsAtOnce = 4
const askAgainLimit = 2
export type ServerReadiness = {
  // `connectionId`: the store the caller reads; one the run was not started for is asked by itself.
  (productId: string, connectionId?: string): Promise<PublicationReadinessItem[]>
  prefetch: (productIds: readonly string[], connectionId?: string) => void
  stop: () => void
}
export function serverReadinessBatcher(connectionIds: readonly string[]): ServerReadiness {
  const batchers = new Map<string, ReturnType<typeof recordAnswers>>()
  const of = (connectionId?: string) => {
    const key = !connectionId || connectionIds.includes(connectionId) ? '' : connectionId
    const known = batchers.get(key) ?? recordAnswers(key ? [key] : connectionIds)
    batchers.set(key, known)
    return known
  }
  return Object.assign((productId: string, connectionId?: string) => of(connectionId).ask(productId), {
    prefetch: (productIds: readonly string[], connectionId?: string) => { for (const id of productIds) void of(connectionId).ask(id).catch(() => undefined) },
    stop: () => { for (const batcher of batchers.values()) batcher.stop() }
  })
}

function recordAnswers(connectionIds: readonly string[]) {
  const batcher = recordBatcher(async (productIds, signal) => {
    const items = await readPublicationReadiness({ productIds, connectionIds, bulk: true }, signal)
    return productId => items.filter(answer => answer.productId === productId)
  }, readinessBatchSize, readinessRequestsAtOnce)
  // `after`: the writes ended when the answer was asked for, then those it is known to follow.
  type Answer = { after: number; items: Promise<PublicationReadinessItem[]> }
  const answers = new Map<string, Answer>()
  const settled = async (productId: string, answer: Answer) => {
    for (let again = 0; ; again++) {
      const before = writesEnded()
      const items = await batcher.ask(productId)
      if (writesEnded() === before) answer.after = before
      if (writesEnded() === before || again >= askAgainLimit) return items
    }
  }
  return {
    stop: batcher.stop,
    ask: (productId: string) => {
      const known = answers.get(productId)
      if (known && known.after === writesEnded()) return known.items
      const answer: Answer = { after: writesEnded(), items: Promise.resolve([]) }
      answer.items = settled(productId, answer)
      answers.set(productId, answer)
      return answer.items
    }
  }
}
