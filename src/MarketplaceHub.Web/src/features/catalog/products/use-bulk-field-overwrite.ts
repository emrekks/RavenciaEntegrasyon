// Toplu Değer Ata's confirmation before it overwrites (owner, 17 Dec 2026): with "Dolu Olanların da Üstüne Yaz" ticked, how
// many of the selected models already hold a value other than the one typed, asked of the API (POST
// /products/bulk-field/preview; it judges what the write judges) so the number is on screen before anything is saved.
// The selection is asked in the same chunks of whole models the run sends, and the counts are added.
import { useEffect, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { bulkFieldChunks, bulkFieldHasEmptyState, bulkFieldIssue, bulkFieldPayloadValue, type BulkFieldKey } from '../bulk-field-run'

// A typed value is asked for once the typing pauses; a chosen one (a list's option) at once.
export const bulkFieldOverwriteDelayMs = 350
const typedFields: ReadonlySet<BulkFieldKey> = new Set(['desi', 'warrantyMonths', 'deliveryDays', 'safetyStock', 'description'])

export type BulkFieldOverwrite = { state: 'off' | 'loading' | 'error' | 'ready'; count: number }

export function useBulkFieldOverwrite(groups: ReadonlyArray<ReadonlyArray<string>>, field: BulkFieldKey, value: string, active: boolean): BulkFieldOverwrite {
  const on = active && bulkFieldHasEmptyState(field)
  // Without a readable value every held value counts, as on the server.
  const payload = bulkFieldIssue(field, value) == null ? bulkFieldPayloadValue(field, value) : ''
  const [asked, setAsked] = useState(payload)
  useEffect(() => {
    const timer = window.setTimeout(() => setAsked(payload), typedFields.has(field) ? bulkFieldOverwriteDelayMs : 0)
    return () => window.clearTimeout(timer)
  }, [field, payload])
  const ids = groups.flat()
  const query = useQuery({
    queryKey: queryKeys.bulkFieldOverwrite(field, asked, [...ids].sort().join(',')),
    queryFn: async ({ signal }) => {
      let count = 0
      for (const productIds of bulkFieldChunks(groups)) {
        const answer = await hubApi<ApiAnswer<'postProductsBulkFieldPreview'>>('/products/bulk-field/preview', { method: 'POST', read: true, body: JSON.stringify({ productIds, field, value: asked || null }), signal })
        count += answer?.overwriteModels ?? 0
      }
      return count
    },
    enabled: on && ids.length > 0 && asked === payload,
    staleTime: 0,
    gcTime: 0,
    retry: false
  })
  if (!on) return { state: 'off', count: 0 }
  if (asked !== payload || query.isPending) return { state: 'loading', count: 0 }
  if (query.isError) return { state: 'error', count: 0 }
  return { state: 'ready', count: query.data ?? 0 }
}
