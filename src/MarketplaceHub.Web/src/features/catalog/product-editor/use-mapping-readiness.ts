import { useEffect } from 'react'
import { useQuery, type QueryClient } from '@tanstack/react-query'
import type { MarketplaceConnection } from '../shared'
import type { PublicationAttributeSelection } from '../publication-attribute-readiness'
import { READINESS_WAIT_POLL_MS, attributeListFetchingText, isAttributeListFetching, useFreshMappingSave } from '../publication-readiness-wait'
import { loadPublicationAttributeIssues, publicationReadinessQueryKey } from './publication-readiness'
import { publishPlatformName } from './editor-helpers'
import { answerAwaited, waitsForConnection } from './readiness-checking'

// A publish card's mapping check (category mapping, the marketplace's required attributes, value mappings). Right after a category mapping
// save the attribute list may still be on its way (publication-readiness-wait.ts): the check then looks again by itself (3 s, up to 90 s;
// not in a hidden tab, and not once the card is gone), the card says so and cannot be selected meanwhile. A failed recheck never shows
// what the answer before it found (react-query keeps the old data beside the error): only the failed check stands.
export function useMappingReadiness(
  client: QueryClient,
  card: { name: string; connection: Pick<MarketplaceConnection, 'id' | 'platformCode'> },
  categoryId: string,
  categoryName: string,
  selectedAttributes: PublicationAttributeSelection[],
  enabled: boolean,
  selection: { selected: boolean; onDeselect: () => void }
) {
  const freshSave = useFreshMappingSave()
  const queryKey = publicationReadinessQueryKey(card.connection.id, categoryId, selectedAttributes)
  const query = useQuery({
    queryKey,
    queryFn: () => loadPublicationAttributeIssues(client, card.connection, card.name, categoryId, selectedAttributes, categoryName),
    enabled,
    retry: false,
    staleTime: 15_000
  })
  const failed = enabled && query.isError
  const awaited = enabled && answerAwaited(client, queryKey, query)
  const listMissing = failed && isAttributeListFetching(query.error)
  const fetching = listMissing && freshSave.open
  const { selected, onDeselect } = selection
  // Looks again every 3 s while the list is awaited (a hidden tab waits); the panel's reads mark themselves as background polls while nobody touches it.
  const { refetch } = query
  useEffect(() => {
    if (!fetching) return undefined
    const timer = window.setInterval(() => { if (!document.hidden) void refetch({ cancelRefetch: false }) }, READINESS_WAIT_POLL_MS)
    return () => window.clearInterval(timer)
  }, [fetching, refetch])
  useEffect(() => {
    if (fetching && selected) onDeselect()
  }, [fetching, onDeselect, selected])
  return {
    query,
    data: enabled && !query.isError ? query.data : undefined,
    failed,
    pending: enabled && query.isPending,
    // Being read again because a mapping was saved: what is shown is from before it.
    checking: awaited, offline: waitsForConnection(awaited, query),
    fetching,
    waitedOut: listMissing && !fetching,
    fetchingLine: attributeListFetchingText(publishPlatformName(card.connection.platformCode)),
    mappingSaved: freshSave.saved
  }
}
