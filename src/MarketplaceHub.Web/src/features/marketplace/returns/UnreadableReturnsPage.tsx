// İadeler › Okunamayan İadeler (ReturnQuarantinePolicy, scan 4 Dec 2026): the marketplace return claims the return read
// could not take in, one row each with the store, the claim number, the reason, when it was first and last seen, how often a
// read found it unreadable and its state. Every return read tries the claim again and the row closes by itself once a read
// takes it; "Görüldü" takes an open row off the problem count (owner and administrators). The rows hold no customer data.
// The page itself is the order quarantine's too (UnreadablePage).
import { useState } from 'react'
import { Link } from 'react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { queryKeys } from '../../../shared/api/query-keys'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { errorText } from '../../../shared/components'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { isElevatedRole } from '../../elevated-role'
import type { Me } from '../../../shared/api'
import { UnreadablePage } from '../orders/UnreadablePage'

type Page = ApiAnswer<'getReturnQuarantine'>

export const unreadableReturnsPath = '/returns/unreadable'

export function UnreadableReturnsPage() {
  const client = useQueryClient()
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
  return <UnreadablePage back={{ to: '/returns', label: 'İadeler' }} title="Okunamayan İadeler" loading="Okunamayan iadeler yükleniyor…"
    empty={{ title: 'Okunamayan İade Yok', text: 'Pazaryerlerinden gelen bütün iade talepleri panele alındı.' }}
    notice={error && <NoticeToast kind="error" message={error} onClose={() => setError(null)} durationMs={6000} />}
    query={query} includeResolved={includeResolved} onIncludeResolved={() => setIncludeResolved(value => !value)} seen={seen} canAct={canAct}
    numberLabel="Talep No" number={item => item.returnClaimId ? <Link to={`/returns/${item.returnClaimId}`}>{item.externalClaimId}</Link> : item.externalClaimId}
    tone={status => status === 'RESOLVED' ? 'ok' : 'warn'} lastColumn="rr-uq-seen" />
}
