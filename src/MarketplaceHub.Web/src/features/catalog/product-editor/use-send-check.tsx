import { useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { BrandMappingDialog } from '../BrandMappingDialog'
import { readPublicationReadiness, serverReadinessKey, storeAnswer, withServerGaps, type PublicationGap } from '../publication-server-readiness'
import type { PublishIssueRow } from '../PublishIssueBadge'
import type { MarketplaceConnection } from '../shared'
import type { PublishGapIssue } from './publish-gap-issues'
import type { PublishGapFix } from './use-publish-gap-fixes'

// A publish card's answer from the send itself (publication-server-readiness.ts): the saved model's colour cards, with the prices the
// save writes just before it sends. A form with unsaved edits, or a product not saved yet, is asked by its brand only: what else it
// holds is not on the server yet, and the window's own checks read it from the form; Yayınla saves first and the send checks again.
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
  const query = useQuery({
    queryKey: serverReadinessKey('store', connectionId, unsaved ? `brand:${brandId}` : asked.join(',')),
    queryFn: ({ signal }) => readPublicationReadiness({ productIds: asked, connectionIds: [connectionId], pricesFromCard: true, brandId: unsaved ? brandId : undefined }, signal),
    enabled,
    retry: false,
    staleTime: 15_000
  })
  const [brandFixId, setBrandFixId] = useState<string | null>(null)
  const failed = enabled && query.isError
  const { gaps, partial, blockedCards } = storeAnswer(enabled && !failed ? query.data ?? [] : [])
  const failedName = `${card.name} yayın kontrolü`

  // The window a reason of the send opens, over the publish window; null when the reason is one of the card's own checks.
  const fixOf = (issue: PublishGapIssue): PublishGapFix | null => {
    if (issue.attribute === failedName) return { onRun: () => { void query.refetch() } }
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
  const dialog: ReactNode = brandFixId && <BrandMappingDialog connectionId={connectionId} platformName={card.name} brandId={brandFixId}
    onClose={() => setBrandFixId(null)} onSaved={message => onSaved('Marka Eşlemesi Kaydedildi', message)} />
  return {
    pending: enabled && query.isPending,
    // The card's own gaps with what only the send refuses, or that the send could not be asked.
    withSendGaps: (own: readonly PublishGapIssue[]): PublishGapIssue[] => [
      ...withServerGaps(own, gaps), ...(failed ? [{ attribute: failedName, detail: `${card.name} için yayın kontrolü yapılamadı; yeniden deneyin.`, mappings: [] }] : [])
    ],
    fixOf, partialRows, dialog
  }
}

/** The heading of a card's yellow warnings: the attributes that go without a value, and the colours that stay back. */
export function warningsHeading(attributes: number, partial: number) {
  if (partial) return `${attributes + partial} uyarı`
  return attributes === 1 ? 'İsteğe bağlı özellik uyarısı' : `${attributes} isteğe bağlı özellik uyarısı`
}
