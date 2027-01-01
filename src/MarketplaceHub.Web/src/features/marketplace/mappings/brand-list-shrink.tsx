import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { MessageToast } from '../../../shared/components/NoticeToast'
import { queryKeys } from '../../../shared/api/query-keys'
import { formatDateTime } from '../../../shared/format-date'
import { useLacksElevatedRole } from '../../elevated-role'
import { brandReferenceKey } from './brand-reference'
import './brand-list-shrink.css'
import { messageOf } from '../../../shared/message-of'

export type BrandListShrink = NonNullable<ApiAnswer<'getReferenceDataBrandsShrink'>>

export const brandListShrinkKey = (connectionId: string) => [...brandReferenceKey(connectionId), 'shrink'] as const

// Whether an approval is still live: given and not past its 48 hours (ReferenceListShrink.IsLiveApproval).
export function isLiveShrinkApproval(shrink: Pick<BrandListShrink, 'approvedAt' | 'approvalExpiresAt'>, now = Date.now()) {
  return !!shrink.approvedAt && !!shrink.approvalExpiresAt && Date.parse(shrink.approvalExpiresAt) > now
}

type ListShrink = Pick<BrandListShrink, 'summary' | 'approvedAt' | 'approvalExpiresAt'>

/**
 * One refused shrink with the owner's one-time approval. "Onayı Geri Al" (18 Dec 2026) takes a live approval back before a read
 * uses it: the next short read is refused again. approvalPath: POST approves, DELETE takes it back; the answer is the new view.
 */
export function ShrinkCard<Shrink extends ListShrink>({ title, shrink, approvalPath, revokedText, onChange }: { title: string; shrink: Shrink; approvalPath: string; revokedText: string; onChange: (value: Shrink) => void }) {
  const lacksRole = useLacksElevatedRole()
  const [toast, setToast] = useState<{ message: string; kind: 'success' | 'error' } | null>(null)
  const approve = useMutation({ mutationFn: () => hubApi<Shrink>(approvalPath, { method: 'POST', body: '{}' }), onSuccess: onChange })
  const revoke = useMutation({
    mutationFn: () => hubApi<Shrink>(approvalPath, { method: 'DELETE' }),
    onSuccess: value => { onChange(value); setToast({ kind: 'success', message: revokedText }) },
    onError: error => setToast({ kind: 'error', message: messageOf(error, 'Onay geri alınamadı.') })
  })
  // Past its 48 hours an approval counts for nothing on the server: the notice asks for a new one.
  const live = isLiveShrinkApproval(shrink)
  return <>
    {toast && <MessageToast message={toast.message} kind={toast.kind} onClose={() => setToast(null)} />}
    <div className="brand-list-shrink" role="status">
      <div>
        <strong>{title}</strong>
        <p>{shrink.summary}</p>
        {live
          ? <small>Küçülme onaylandı ({formatDateTime(shrink.approvedAt!)}); sonraki okuma bir kez uygular. Onay {formatDateTime(shrink.approvalExpiresAt!)} tarihine kadar geçerli.</small>
          : lacksRole ? <small>Onayı yalnız sahip ya da yönetici verebilir.</small> : null}
        {approve.isError && <small role="alert">{approve.error instanceof Error ? approve.error.message : 'Onay kaydedilemedi.'}</small>}
      </div>
      {!live && !lacksRole && <button data-write type="button" className="secondary" disabled={approve.isPending} onClick={() => approve.mutate()}>{approve.isPending ? 'Onaylanıyor…' : 'Küçülmeyi Onayla'}</button>}
      {live && !lacksRole && <button type="button" className="secondary" disabled={revoke.isPending} onClick={() => revoke.mutate()}>{revoke.isPending ? 'Geri Alınıyor…' : 'Onayı Geri Al'}</button>}
    </div>
  </>
}

/**
 * Kuyruk Faz 1B (review D2): a brand list read that lacked too many brands was not applied (REFERENCE_LIST_SHRANK) and
 * nothing was deleted. When the shrink is real on the marketplace, the owner or an administrator approves it here and
 * the next read of this connection applies it once (within 48 hours); otherwise nothing needs doing.
 */
export function BrandListShrinkNotice({ connectionId, platformLabel }: { connectionId: string; platformLabel: string }) {
  const client = useQueryClient()
  const query = `connectionId=${encodeURIComponent(connectionId)}`
  const shrink = useQuery({
    queryKey: brandListShrinkKey(connectionId),
    queryFn: ({ signal }) => hubApi<BrandListShrink | null>(`/reference-data/brands/shrink?${query}`, { signal }),
    enabled: !!connectionId,
    retry: false
  })
  if (!shrink.data) return null
  return <ShrinkCard title={`${platformLabel} Marka Listesi Küçüldü, Uygulanmadı`}
    shrink={shrink.data}
    approvalPath={`/reference-data/brands/shrink/approval?${query}`}
    revokedText="Küçülme onayı geri alındı; sonraki kısa okuma yine uygulanmaz, marka listesi korunur."
    onChange={value => client.setQueryData(brandListShrinkKey(connectionId), value)} />
}

export type ReferenceListShrink = ApiAnswer<'getReferenceDataShrinks'>[number]
const listTitles: Record<string, string> = { CATEGORIES: 'Kategori Listesi', CATEGORY_ATTRIBUTES: 'Özellik Listesi', ATTRIBUTE_VALUES: 'Değer Listesi' }

/** 28-2 (24 Dec 2026): the same for the category, field and value lists of the connection, on Kategori Eşleme. */
export function ReferenceListShrinkNotices({ connectionId, platformLabel }: { connectionId: string; platformLabel: string }) {
  const client = useQueryClient()
  const key = queryKeys.referenceListShrinks(connectionId)
  const query = `connectionId=${encodeURIComponent(connectionId)}`
  const shrinks = useQuery({ queryKey: key, queryFn: ({ signal }) => hubApi<ReferenceListShrink[]>(`/reference-data/shrinks?${query}`, { signal }), enabled: !!connectionId, retry: false })
  return <>{shrinks.data?.map(shrink => <ShrinkCard key={shrink.id}
    title={`${platformLabel} ${listTitles[shrink.resourceType] ?? 'Listesi'} Küçüldü, Uygulanmadı`}
    shrink={shrink}
    approvalPath={`/reference-data/shrinks/${shrink.id}/approval?${query}`}
    revokedText="Küçülme onayı geri alındı; sonraki kısa okuma yine uygulanmaz, liste korunur."
    onChange={value => client.setQueryData<ReferenceListShrink[]>(key, list => list?.map(item => item.id === value.id ? value : item))} />)}</>
}
