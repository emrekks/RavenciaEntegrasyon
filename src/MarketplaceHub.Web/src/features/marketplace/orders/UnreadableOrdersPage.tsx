// Siparişler › Okunamayan Siparişler (OrderQuarantinePolicy, owner 3 Dec 2026): the marketplace orders the panel could not
// take in (their record was incomplete or inconsistent), one row each with the store, the order number, the reason, when it
// was first and last seen, how often it was read again and its state. "Yeniden Oku" queues a read of the one order by its
// number (nothing is written to the marketplace; the row shows the result); "Görüldü" takes an open row off the problem
// count. Both are for the owner and administrators. A row closes by itself once the order is in the panel. The rows hold no
// customer data.
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { errorText } from '../../../shared/components'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { RrIcon } from '../../../shared/ui/rr-components'
import { isElevatedRole } from '../../elevated-role'
import type { Me } from '../../../shared/api'
import { UnreadablePage } from './UnreadablePage'

type Page = ApiAnswer<'getOrderQuarantine'>
type Entry = Page['items'][number]
type Notice = { kind: 'success' | 'error' | 'info'; message: string }

export const unreadableOrdersPath = '/orders/unreadable'

const tone = (status: string): 'bad' | 'ok' | 'warn' | 'info' =>
  status === 'RESOLVED' ? 'ok' : status === 'EXHAUSTED' || status === 'NEEDS_REVIEW' ? 'bad' : status === 'REREAD_REQUESTED' ? 'info' : 'warn'

export function UnreadableOrdersPage() {
  const client = useQueryClient()
  const [includeResolved, setIncludeResolved] = useState(false)
  const [notice, setNotice] = useState<Notice | null>(null)
  const canAct = isElevatedRole(client.getQueryData<Me>(queryKeys.me())?.role)
  const query = useQuery({
    queryKey: queryKeys.orderQuarantine('list', includeResolved),
    queryFn: ({ signal }) => hubPoll<Page>(`/order-quarantine${includeResolved ? '?includeResolved=true' : ''}`, { signal }),
    // While a queued read waits, the list is read again now and then so its result shows.
    refetchInterval: current => current.state.data?.items.some(item => item.status === 'REREAD_REQUESTED') ? 15_000 : false
  })
  const refresh = () => void client.invalidateQueries({ queryKey: queryKeys.orderQuarantine() })
  const reread = useMutation({
    mutationFn: (entry: Entry) => hubApi<ApiAnswer<'postOrderQuarantineByIdReread'>>(`/order-quarantine/${entry.id}/reread`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('order-quarantine-reread') } }),
    onSuccess: result => setNotice({ kind: result.outcome === 'RESOLVED' ? 'success' : 'info', message: result.message }),
    onError: error => setNotice({ kind: 'error', message: errorText(error) }),
    onSettled: refresh
  })
  const seen = useMutation({
    mutationFn: (ids: string[]) => hubApi<ApiAnswer<'postOrderQuarantineSeen'>>('/order-quarantine/seen', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('order-quarantine-seen') }, body: JSON.stringify({ ids }) }),
    onError: error => setNotice({ kind: 'error', message: errorText(error) }),
    onSettled: refresh
  })
  return <UnreadablePage back={{ to: '/orders', label: 'Siparişler' }} title="Okunamayan Siparişler" loading="Okunamayan siparişler yükleniyor…"
    empty={{ title: 'Okunamayan Sipariş Yok', text: 'Pazaryerlerinden gelen bütün siparişler panele alındı.' }}
    notice={notice && <NoticeToast kind={notice.kind} message={notice.message} onClose={() => setNotice(null)} durationMs={6000} />}
    note="Pazaryeri kaydı eksik ya da tutarsız olduğu için panele alınamayan siparişler. Panel bunları numarasıyla aralıklarla yeniden okur; sipariş panele alınınca kayıt kendiliğinden çözülür. Yeniden Oku pazaryerine bir şey yazmaz."
    query={query} includeResolved={includeResolved} onIncludeResolved={() => setIncludeResolved(value => !value)} seen={seen} canAct={canAct}
    numberLabel="Sipariş No" number={item => item.externalOrderId} tone={tone} lastColumn="rr-uq-acts"
    action={item => <button data-write type="button" className="rr-btn" disabled={reread.isPending || item.status === 'REREAD_REQUESTED'}
      aria-busy={reread.isPending && reread.variables?.id === item.id} onClick={() => reread.mutate(item)}><RrIcon name="refresh" />Yeniden Oku</button>} />
}
