// The Siparişler header's way to Okunamayan Siparişler: shown only while orders wait there (open quarantine rows), with
// their count; nothing for a role that may not read them (the count answers 403) or while nothing waits.
import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { RrIcon } from '../../../shared/ui/rr-components'
import './unreadable-orders.css'

export function UnreadableOrdersLink() {
  const count = useQuery({
    queryKey: queryKeys.orderQuarantine('count'),
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getOrderQuarantineCount'>>('/order-quarantine/count', { signal }),
    staleTime: 60_000,
    refetchInterval: 300_000,
    retry: false
  })
  const open = count.data?.openCount ?? 0
  if (open <= 0) return null
  const unseen = count.data?.unseenCount ?? 0
  return <Link className={`rr-btn${unseen > 0 ? ' rr-unreadable-link-warn' : ''}`} to="/orders/unreadable" title={`${open} sipariş pazaryeri kaydı eksik ya da tutarsız olduğu için panele alınamadı.`}><RrIcon name="alert" />Okunamayan Siparişler ({open.toLocaleString('tr-TR')})</Link>
}
