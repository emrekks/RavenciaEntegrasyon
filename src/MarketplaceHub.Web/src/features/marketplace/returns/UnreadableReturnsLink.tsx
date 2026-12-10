// The İadeler header's way to Okunamayan İadeler: shown only while claims wait there (open return quarantine rows), with
// their count; nothing while nothing waits or when the count cannot be read. Only the owner and administrators read it (the
// API's Elevated gate), so other roles neither see it nor ask for it. The order quarantine's link (UnreadableOrdersLink)
// is the model.
import { Link } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubPoll, type Me } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrIcon } from '../../../shared/ui/rr-components'
import { isElevatedRole } from '../../elevated-role'
import '../orders/unreadable-orders.css'

export function UnreadableReturnsLink() {
  const canRead = isElevatedRole(useQueryClient().getQueryData<Me>(queryKeys.me())?.role)
  const count = useQuery({
    queryKey: queryKeys.returnQuarantine('count'),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getReturnQuarantineCount'>>('/return-quarantine/count', { signal }),
    staleTime: 60_000,
    refetchInterval: 300_000,
    retry: false,
    enabled: canRead
  })
  const open = count.data?.openCount ?? 0
  if (!canRead || open <= 0) return null
  const unseen = count.data?.unseenCount ?? 0
  return <Link className={
    `rr-btn${unseen > 0 ? ' rr-unreadable-link-warn' : ''}`
  }
    to="/returns/unreadable"
    title={
    `${open} iade talebi pazaryeri kaydı eksik ya da tutarsız olduğu için panele alınamadı.`
  }>
    <RrIcon name="alert" />Okunamayan İadeler ({open.toLocaleString('tr-TR')})</Link>
}
