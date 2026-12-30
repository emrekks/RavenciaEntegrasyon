// İadeler › Okunamayan İadeler (ReturnQuarantinePolicy, scan 4 Dec 2026): the marketplace return claims the return read
// could not take in, one row each with the store, the claim number, the reason, when it was first and last seen, how often a
// read found it unreadable and its state. Every return read tries the claim again and the row closes by itself once a read
// takes it; "Görüldü" takes an open row off the problem count (owner and administrators). The rows hold no customer data.
// The order quarantine's page (UnreadableOrdersPage) is the model.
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
import '../orders/unreadable-orders.css'

type Page = ApiAnswer<'getReturnQuarantine'>

export const unreadableReturnsPath = '/returns/unreadable'

export function UnreadableReturnsPage() {
  const client = useQueryClient()
  const shellBack = useBackTarget({ to: '/returns', label: 'İadeler' })
  const [includeResolved, setIncludeResolved] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const canAct = isElevatedRole(client.getQueryData<Me>(queryKeys.me())?.role)
  const query = useQuery({
    queryKey: queryKeys.returnQuarantine('list', includeResolved),
    queryFn: ({ signal }) => hubPoll<Page>(`/return-quarantine${includeResolved ? '?includeResolved=true' : ''}`, { signal })
  })
  const seen = useMutation({
    mutationFn: (ids: string[]) => hubApi<ApiAnswer<'postReturnQuarantineSeen'>>('/return-quarantine/seen', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('return-quarantine-seen') }, body: JSON.stringify({ ids }) }),
    onError: failure => setError(errorText(failure)),
    onSettled: () => void client.invalidateQueries({ queryKey: queryKeys.returnQuarantine() })
  })
  const items = query.data?.items ?? []
  const unseen = items.filter(item => item.status !== 'RESOLVED' && !item.seenAt).map(item => item.id)
  return <section className="content f3 rr rr-unreadable-orders">
    <div className="rr-ph"><div>{!shellBack && <Link to="/returns" className="rr-btn rr-link"><RrIcon name="left" /> İadeler</Link>}<h1>Okunamayan İadeler</h1></div><div className="rr-acts">
      <button type="button" className="rr-btn" aria-pressed={includeResolved} onClick={() => setIncludeResolved(value => !value)}><RrIcon name="filter" />{includeResolved ? 'Çözülenleri Gizle' : 'Çözülenleri Göster'}</button>
      {canAct && <button data-write type="button" className="rr-btn" disabled={!unseen.length || seen.isPending} onClick={() => seen.mutate(unseen)}><RrIcon name="check" />Tümünü Görüldü Say</button>}
    </div></div>
    {error && <NoticeToast kind="error" message={error} onClose={() => setError(null)} durationMs={6000} />}
    <div className="rr-tblwrap">{query.isLoading ? <RrLoading text="Okunamayan iadeler yükleniyor…" /> : query.isError ? <RrError error={query.error} onRetry={() => void query.refetch()} /> : !items.length
      ? <EmptyState title="Okunamayan İade Yok" icon="check">Pazaryerlerinden gelen bütün iade talepleri panele alındı.</EmptyState>
      : <table className="rr-tbl rr-unreadable-tbl">
        <colgroup><col className="rr-uq-store" /><col /><col className="rr-uq-state" /><col className="rr-uq-time" /><col className="rr-uq-tries" /><col className="rr-uq-seen" /></colgroup>
        <thead><tr><th scope="col">Mağaza</th><th scope="col">Talep No ve Neden</th><th scope="col">Durum</th><th scope="col">Görülme</th><th scope="col">Deneme</th><th scope="col" aria-label="İşlemler" /></tr></thead>
        <tbody>{items.map(item => <tr key={item.id}>
          <td data-l="Mağaza"><span className="rr-unreadable-store"><RrLogo code={item.platformCode} /><span>{item.storeName ?? item.platformCode}</span></span></td>
          <td data-l="Talep No">
            <b className="rr-num">{item.returnClaimId ? <Link to={`/returns/${item.returnClaimId}`}>{item.externalClaimId}</Link> : item.externalClaimId}</b>
            <small className="rr-unreadable-reason" title={item.reasonCode}>{item.reason}</small>
          </td>
          <td data-l="Durum"><RrBadge label={item.statusLabel} tone={item.status === 'RESOLVED' ? 'ok' : 'warn'} />{item.seenAt && item.status !== 'RESOLVED' && <small className="rr-unreadable-seen">Görüldü</small>}</td>
          <td data-l="Görülme">
            <small className="rr-unreadable-time"><span>İlk:</span> <b className="rr-num">{formatDateTime(item.firstSeenAt)}</b></small>
            <small className="rr-unreadable-time"><span>Son:</span> <b className="rr-num">{formatDateTime(item.lastSeenAt)}</b></small>
          </td>
          <td data-l="Deneme" className="rr-num">{item.attemptCount}</td>
          <td data-l="İşlemler">{canAct && item.status !== 'RESOLVED' && !item.seenAt && <span className="rr-unreadable-actions">
            <button data-write type="button" className="rr-btn" disabled={seen.isPending} onClick={() => seen.mutate([item.id])}><RrIcon name="check" />Görüldü</button>
          </span>}</td>
        </tr>)}</tbody>
      </table>}</div>
  </section>
}
