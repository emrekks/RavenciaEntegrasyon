// Siparişler › Okunamayan Siparişler (OrderQuarantinePolicy, owner 3 Dec 2026): the marketplace orders the panel could not
// take in (their record was incomplete or inconsistent), one row each with the store, the order number, the reason, when it
// was first and last seen, how often it was read again and its state. "Yeniden Oku" queues a read of the one order by its
// number (nothing is written to the marketplace; the row shows the result); "Görüldü" takes an open row off the problem
// count. Both are for the owner and administrators. A row closes by itself once the order is in the panel. The rows hold no
// customer data.
import { useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { formatDateTime } from '../../../shared/format-date'
import { EmptyState, errorText, useBackTarget } from '../../../shared/components'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { RrBadge, RrError, RrIcon, RrLoading, RrLogo } from '../../../shared/ui/rr-components'
import { isElevatedRole } from '../../elevated-role'
import type { Me } from '../../../shared/api'
import './unreadable-orders.css'

type Page = ApiAnswer<'getOrderQuarantine'>
type Entry = Page['items'][number]
type Notice = { kind: 'success' | 'error' | 'info'; message: string }

export const unreadableOrdersPath = '/orders/unreadable'

const tone = (status: string): 'bad' | 'ok' | 'warn' | 'info' =>
  status === 'RESOLVED' ? 'ok' : status === 'EXHAUSTED' || status === 'NEEDS_REVIEW' ? 'bad' : status === 'REREAD_REQUESTED' ? 'info' : 'warn'

export function UnreadableOrdersPage() {
  const client = useQueryClient()
  const shellBack = useBackTarget({ to: '/orders', label: 'Siparişler' })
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
  const items = query.data?.items ?? []
  const unseen = items.filter(item => item.status !== 'RESOLVED' && !item.seenAt).map(item => item.id)
  return <section className="content f3 rr rr-unreadable-orders">
    <div className="rr-ph"><div>{!shellBack && <Link to="/orders" className="rr-btn rr-link"><RrIcon name="left" /> Siparişler</Link>}<h1>Okunamayan Siparişler</h1></div><div className="rr-acts">
      <button type="button" className="rr-btn" aria-pressed={includeResolved} onClick={() => setIncludeResolved(value => !value)}><RrIcon name="filter" />{includeResolved ? 'Çözülenleri Gizle' : 'Çözülenleri Göster'}</button>
      {canAct && <button data-write type="button" className="rr-btn" disabled={!unseen.length || seen.isPending} onClick={() => seen.mutate(unseen)}><RrIcon name="check" />Tümünü Görüldü Say</button>}
    </div></div>
    {notice && <NoticeToast kind={notice.kind} message={notice.message} onClose={() => setNotice(null)} durationMs={6000} />}
    <p className="rr-unreadable-note">Pazaryeri kaydı eksik ya da tutarsız olduğu için panele alınamayan siparişler. Panel bunları numarasıyla aralıklarla yeniden okur; sipariş panele alınınca kayıt kendiliğinden çözülür. Yeniden Oku pazaryerine bir şey yazmaz.</p>
    <div className="rr-tblwrap">{query.isLoading ? <RrLoading text="Okunamayan siparişler yükleniyor…" /> : query.isError ? <RrError error={query.error} onRetry={() => void query.refetch()} /> : !items.length
      ? <EmptyState title="Okunamayan Sipariş Yok" icon="check">Pazaryerlerinden gelen bütün siparişler panele alındı.</EmptyState>
      : <table className="rr-tbl rr-unreadable-tbl">
        <colgroup><col className="rr-uq-store" /><col /><col className="rr-uq-state" /><col className="rr-uq-time" /><col className="rr-uq-tries" /><col className="rr-uq-acts" /></colgroup>
        <thead><tr><th scope="col">Mağaza</th><th scope="col">Sipariş No ve Neden</th><th scope="col">Durum</th><th scope="col">Görülme</th><th scope="col">Deneme</th><th scope="col" aria-label="İşlemler" /></tr></thead>
        <tbody>{items.map(item => <tr key={item.id}>
          <td data-l="Mağaza"><span className="rr-unreadable-store"><RrLogo code={item.platformCode} /><span>{item.storeName ?? item.platformCode}</span></span></td>
          <td data-l="Sipariş No"><b className="rr-num">{item.externalOrderId}</b><small className="rr-unreadable-reason" title={item.reasonCode}>{item.reason}</small></td>
          <td data-l="Durum"><RrBadge label={item.statusLabel} tone={tone(item.status)} />{item.seenAt && item.status !== 'RESOLVED' && <small className="rr-unreadable-seen">Görüldü</small>}</td>
          <td data-l="Görülme">
            <small className="rr-unreadable-time"><span>İlk:</span> <b className="rr-num">{formatDateTime(item.firstSeenAt)}</b></small>
            <small className="rr-unreadable-time"><span>Son:</span> <b className="rr-num">{formatDateTime(item.lastSeenAt)}</b></small>
          </td>
          <td data-l="Deneme" className="rr-num">{item.attemptCount}</td>
          <td data-l="İşlemler">{canAct && item.status !== 'RESOLVED' && <span className="rr-unreadable-actions">
            <button data-write type="button"
              className="rr-btn"
              disabled={
              reread.isPending || item.status === 'REREAD_REQUESTED'
            }
              aria-busy={
              reread.isPending && reread.variables?.id === item.id
            }
              onClick={
              () => reread.mutate(item)
            }>
              <RrIcon name="refresh" />Yeniden Oku</button>
            {!item.seenAt && <button data-write type="button" className="rr-btn" disabled={seen.isPending} onClick={() => seen.mutate([item.id])}><RrIcon name="check" />Görüldü</button>}
          </span>}</td>
        </tr>)}</tbody>
      </table>}</div>
  </section>
}
