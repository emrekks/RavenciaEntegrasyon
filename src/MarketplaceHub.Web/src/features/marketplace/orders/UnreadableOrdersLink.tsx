// The Siparişler header's way to Okunamayan Siparişler: shown only while orders wait there (open quarantine rows), with
// their count; nothing while nothing waits or when the count cannot be read. Only the owner and administrators read it (the
// API's Elevated gate), so other roles neither see it nor ask for it.
import { Link } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubPoll, type Me } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrIcon } from '../../../shared/ui/rr-components'
import { isElevatedRole } from '../../elevated-role'
import './unreadable-orders.css'

export function UnreadableOrdersLink() {
  const canRead = isElevatedRole(useQueryClient().getQueryData<Me>(queryKeys.me())?.role)
  const count = useQuery({
    queryKey: queryKeys.orderQuarantine('count'),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getOrderQuarantineCount'>>('/order-quarantine/count', { signal }),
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
    to="/orders/unreadable"
    title={
    `${open} sipariş pazaryeri kaydı eksik ya da tutarsız olduğu için panele alınamadı.`
  }>
    <RrIcon name="alert" />Okunamayan Siparişler ({open.toLocaleString('tr-TR')})</Link>
}
