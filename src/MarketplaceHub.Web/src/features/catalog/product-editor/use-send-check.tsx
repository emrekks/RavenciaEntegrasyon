import { useEffect, useState, useSyncExternalStore, type ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { onWriteEnded, writesEnded } from '../../../shared/api/writes'
import { BrandMappingDialog } from '../BrandMappingDialog'
import { readPublicationReadiness, serverReadinessKey, serverGapTitle, storeAnswer, unreadDetail, unreadTitle, withServerGaps, type PublicationGap, type PublicationReadinessItem } from '../publication-server-readiness'
import { leftOutCount, leftOutCountText, leftOutReasons } from '../publication-left-out-variants'
import type { PublishIssueRow } from '../PublishIssueBadge'
import type { MarketplaceConnection } from '../shared'
import type { PublishGapIssue } from './publish-gap-issues'
import type { PublishGapFix } from './use-publish-gap-fixes'
import { answerAwaited, waitsForConnection } from './readiness-checking'

// The panel's writes so far, once they have been quiet for a moment: a save is several requests, and the check follows the last of them.
const quietAfterMs = 400
function useSettledWrites() {
  const [settled, setSettled] = useState(writesEnded)
  useEffect(() => {
    let timer = 0
    const settle = () => { window.clearTimeout(timer); timer = window.setTimeout(() => setSettled(writesEnded()), quietAfterMs) }
    if (writesEnded() !== settled) settle()
    const stop = onWriteEnded(settle)
    return () => { stop(); window.clearTimeout(timer) }
    // Subscribed once; a write between the first render and here is seen by the comparison above.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])
  return settled
}

// A publish card's answer from the send itself (publication-server-readiness.ts): the saved model's colour cards, with the prices the
// save writes just before it sends. A form with unsaved edits, or a product not saved yet, is asked by its brand only: what else it
// holds is not on the server yet, and the window's own checks read it from the form; Yayınla saves first and the send checks again.
// Any save of the panel asks it again (the key carries the writes so far), whichever window made it.
export function useSendCheck({ card, productIds, brandId, unsaved, enabled, onMapCategory, onMapField, onProductGap, onSaved }: {
  card: { name: string; connection: Pick<MarketplaceConnection, 'id'> }
  productIds: readonly string[]
  brandId: string
  unsaved: boolean
  enabled: boolean
  // Where a reason of the send is fixed: the card's own windows, and the product's field.
  onMapCategory?: () => void
  onMapField?: (issue: PublishGapIssue, gap: PublicationGap) => void
  onProductGap: (issue: PublishGapIssue) => PublishGapFix
  onSaved: (title: string, message: string) => void
}) {
  const connectionId = card.connection.id
  const asked = unsaved ? [] : productIds
  const question = unsaved ? `brand:${brandId}` : asked.join(',')
  const writes = useSettledWrites()
  const writesNow = useSyncExternalStore(onWriteEnded, writesEnded)
  const client = useQueryClient()
  const queryKey = serverReadinessKey('store', connectionId, question, String(writes))
  const query = useQuery({
    queryKey,
    // The answer to the same question stays on screen while a save has it asked again.
    placeholderData: (previous: PublicationReadinessItem[] | undefined, asking) => asking?.queryKey[4] === question ? previous : undefined,
    queryFn: ({ signal }) => readPublicationReadiness({ productIds: asked, connectionIds: [connectionId], pricesFromCard: true, brandId: unsaved ? brandId : undefined }, signal),
    enabled,
    retry: false,
    staleTime: 15_000
  })
  const [brandFixId, setBrandFixId] = useState<string | null>(null)
  const answer = storeAnswer(enabled && !query.isError ? query.data ?? [] : [], unsaved ? [null] : asked)
  const { gaps, partial, blockedCards, leftOut } = answer
  const failed = enabled && (query.isError || (query.isSuccess && answer.unread))
  // The one rule of this window: Yayınla is enabled only when the readiness on screen was computed for exactly the current saved state
  // and selection. What is shown is something else while a write is not in the question yet (the question carries the writes so far) and
  // while its answer is awaited (answerAwaited); a failed answer is none (it says "Durum Okunamadı" and blocks).
  const awaited = answerAwaited(client, queryKey, query)
  const checking = enabled && (writes !== writesNow || awaited)

  // The window a reason of the send opens, over the publish window; null when the reason is one of the card's own checks.
  const fixOf = (issue: PublishGapIssue): PublishGapFix | null => {
    if (issue.attribute === unreadTitle) return { onRun: () => { void query.refetch() } }
    const gap = issue.server
    if (!gap) return null
    switch (gap.fix) {
      case 'BRAND_MAPPING': { const id = gap.brandId || brandId; return id ? { onRun: () => setBrandFixId(id) } : {} }
      case 'CATEGORY_MAPPING': return onMapCategory ? { onRun: onMapCategory } : {}
      case 'ATTRIBUTE_MAPPING':
      case 'VALUE_MAPPING': return onMapField ? { onRun: () => onMapField(issue, gap) } : { href: '/mappings/categories' }
      case 'CONNECTION_SETTING': return { href: '/integrations' }
      case 'PRODUCT_FIELD':
      case 'VARIANT_IMAGE': return onProductGap({ ...issue, field: gap.field })
      default: return {}
    }
  }
  // Some of the model's colours can go and others cannot: the store stays selectable and says which reason keeps how many back.
  const partialRows = withServerGaps([], partial).map((issue): PublishIssueRow => ({
    key: `partial-${issue.attribute}`, title: issue.attribute, detail: `${blockedCards} renk kartı gönderilmez: ${issue.detail}`, ...fixOf(issue)
  }))
  // The variants a send to a card already there goes without, under their own heading.
  const leftOutVariants = leftOutCount(leftOut)
  const leftOutRows = leftOutReasons(leftOut).map(({ key, gap, text }): PublishIssueRow => {
    const issue: PublishGapIssue = { attribute: serverGapTitle(gap), detail: text, mappings: [], server: gap }
    return { key: `left-out-${key}`, title: issue.attribute, detail: text, ...fixOf(issue) }
  })
  const dialog: ReactNode = brandFixId && <BrandMappingDialog connectionId={connectionId} platformName={card.name} brandId={brandFixId}
    onClose={() => setBrandFixId(null)} onSaved={message => onSaved('Marka Eşlemesi Kaydedildi', message)} />
  return {
    // `pending`: there is nothing to show yet; `checking`: what is shown may not be chosen or sent by.
    pending: enabled && query.isPending, checking, offline: enabled && waitsForConnection(awaited, query),
    // The card's own gaps with what only the send refuses, or that the send could not be asked.
    withSendGaps: (own: readonly PublishGapIssue[]): PublishGapIssue[] => [
      ...withServerGaps(own, gaps), ...(failed ? [{ attribute: unreadTitle, detail: unreadDetail(card.name), mappings: [] }] : [])
    ],
    fixOf, partialRows, dialog, leftOutVariants,
    leftOut: leftOutVariants ? { heading: leftOutCountText(leftOutVariants), rows: leftOutRows } : undefined
  }
}

/** The heading of a card's yellow warnings: the attributes that go without a value, and the colours that stay back. */
export function warningsHeading(attributes: number, partial: number) {
  if (partial) return `${attributes + partial} uyarı`
  return attributes === 1 ? 'İsteğe bağlı özellik uyarısı' : `${attributes} isteğe bağlı özellik uyarısı`
}
