import type { ApiAnswer } from '../../../shared/api/api-answer'
import { useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../../shared/api'
import { MessageToast } from '../../../shared/components/NoticeToast'
import { formatDateTime } from '../../../shared/format-date'
import { useLacksElevatedRole } from '../../elevated-role'
import { brandReferenceKey } from './brand-reference'
import './brand-list-shrink.css'

export type BrandListShrink = NonNullable<ApiAnswer<'getReferenceDataBrandsShrink'>>

export const brandListShrinkKey = (connectionId: string) => [...brandReferenceKey(connectionId), 'shrink'] as const

// Whether an approval is still live: given and not past its 48 hours (ReferenceSyncService.IsLiveShrinkApproval).
export function isLiveShrinkApproval(shrink: Pick<BrandListShrink, 'approvedAt' | 'approvalExpiresAt'>, now = Date.now()) {
  return !!shrink.approvedAt && !!shrink.approvalExpiresAt && Date.parse(shrink.approvalExpiresAt) > now
}

/**
 * Kuyruk Faz 1B (review D2): a brand list read that lacked too many brands was not applied (REFERENCE_LIST_SHRANK) and
 * nothing was deleted. When the shrink is real on the marketplace, the owner or an administrator approves it here and
 * the next read of this connection applies it once (within 48 hours); otherwise nothing needs doing. "Onayı Geri Al"
 * (18 Dec 2026) takes a live approval back before a read uses it: the next short read is refused again.
 */
export function BrandListShrinkNotice({ connectionId, platformLabel }: { connectionId: string; platformLabel: string }) {
  const client = useQueryClient()
  const lacksRole = useLacksElevatedRole()
  const [toast, setToast] = useState<{ message: string; kind: 'success' | 'error' } | null>(null)
  const shrink = useQuery({
    queryKey: brandListShrinkKey(connectionId),
    queryFn: ({ signal }) => hubApi<BrandListShrink | null>(`/reference-data/brands/shrink?connectionId=${encodeURIComponent(connectionId)}`, { signal }),
    enabled: !!connectionId,
    retry: false
  })
  const approve = useMutation({
    mutationFn: () => hubApi<BrandListShrink>(`/reference-data/brands/shrink/approval?connectionId=${encodeURIComponent(connectionId)}`, { method: 'POST', body: '{}' }),
    onSuccess: value => client.setQueryData(brandListShrinkKey(connectionId), value)
  })
  const revoke = useMutation({
    mutationFn: () => hubApi<BrandListShrink>(`/reference-data/brands/shrink/approval?connectionId=${encodeURIComponent(connectionId)}`, { method: 'DELETE' }),
    onSuccess: value => {
      client.setQueryData(brandListShrinkKey(connectionId), value)
      setToast({ kind: 'success', message: 'Küçülme onayı geri alındı; sonraki kısa okuma yine uygulanmaz, marka listesi korunur.' })
    },
    onError: error => setToast({ kind: 'error', message: error instanceof Error ? error.message : 'Onay geri alınamadı.' })
  })
  const toastView = toast && <MessageToast message={toast.message} kind={toast.kind} onClose={() => setToast(null)} />
  if (!shrink.data) return toastView || null
  // Past its 48 hours an approval counts for nothing on the server: the notice asks for a new one.
  const live = isLiveShrinkApproval(shrink.data)
  return <>
    {toastView}
    <div className="brand-list-shrink" role="status">
      <div>
        <strong>{platformLabel} Marka Listesi Küçüldü, Uygulanmadı</strong>
        <p>{shrink.data.summary}</p>
        {live
          ? <small>Küçülme onaylandı ({formatDateTime(shrink.data.approvedAt!)}); sonraki okuma bir kez uygular. Onay {formatDateTime(shrink.data.approvalExpiresAt!)} tarihine kadar geçerli.</small>
          : lacksRole ? <small>Onayı yalnız sahip ya da yönetici verebilir.</small> : null}
        {approve.isError && <small role="alert">{approve.error instanceof Error ? approve.error.message : 'Onay kaydedilemedi.'}</small>}
      </div>
      {!live && !lacksRole && <button type="button" className="secondary" disabled={approve.isPending} onClick={() => approve.mutate()}>{approve.isPending ? 'Onaylanıyor…' : 'Küçülmeyi Onayla'}</button>}
      {live && !lacksRole && <button type="button" className="secondary" disabled={revoke.isPending} onClick={() => revoke.mutate()}>{revoke.isPending ? 'Geri Alınıyor…' : 'Onayı Geri Al'}</button>}
    </div>
  </>
}
