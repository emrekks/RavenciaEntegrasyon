import { Fragment, useState } from 'react'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { useConfirmDialog } from '../../shared/components'
import { formatDateTime } from '../../shared/format-date'
import { newIdempotencyKey } from '../../shared/idempotency'
import { jobStatusLabel } from '../../shared/job-status-labels'
import { PanelSelect } from '../../shared/PanelSelect'
import { useLacksElevatedRole } from '../elevated-role'
import { JobAckControl } from './JobAckControl'
import { Body, ErrorCell, Identity, OpenJob, PAGE_SIZE, PagedFoot, Product, openProduct, qs, useClampPage } from './monitor-detail-parts'

// The Sorun window's failed-push and lost-link tabs with their actions ("Görüldü", "Eşleştirmeyi Kaldır" and its undo),
// loaded only when such a tab opens (PriceStockProblemDialog).
type FailedPushes = ApiAnswer<'getPriceStockMonitorByConnectionIdFailedPushes'>
type LostLinks = ApiAnswer<'getPriceStockMonitorByConnectionIdLostLinks'>
type LostLinksAck = ApiAnswer<'postPriceStockMonitorByConnectionIdLostLinksAcknowledge'>
type LostLinksUnlink = ApiAnswer<'postPriceStockMonitorByConnectionIdLostLinksUnlink'>

// "Görüldü" (owner, 3 Dec 2026): a seen problem stays open and listed, faded under a "Görülenler" line after the unseen
// ones; it leaves every counter. The marks are the panel's records only (nothing is sent or retried).
const seenTitle = (at: string, by?: string | null) => `Görüldü · ${by ? `${by}, ` : ''}${formatDateTime(at)}`
function SeenGroupRow({ count, columns }: { count: number; columns: number }) {
  return <tr className="md-group"><td colSpan={columns}>Görülenler ({count.toLocaleString('tr-TR')}) · sayaçlara girmez; yeniden olursa yeniden uyarır</td></tr>
}
// Where the Görülenler line goes on this page: before the first seen row, when the page has one.
const firstSeenIndex = (items: ReadonlyArray<{ acknowledgedAt?: string | null }>) => items.findIndex(item => item.acknowledgedAt)

function useInvalidateProblems() {
  const client = useQueryClient()
  return () => Promise.all([client.invalidateQueries({ queryKey: queryKeys.priceStockMonitor() }), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
}

export function FailedPushesTab({ connectionId, kind, onOpenJob }: { connectionId: string; kind: 'failed' | 'manual-review'; onOpenJob?: (jobId: string) => void }) {
  const [page, setPage] = useState(1)
  const canMark = !useLacksElevatedRole()
  const invalidate = useInvalidateProblems()
  const query = useQuery({ queryKey: queryKeys.priceStockMonitor('failed-pushes', connectionId, kind, page), placeholderData: keepPreviousData,
    queryFn: ({ signal }) => hubPoll<FailedPushes>(`/price-stock-monitor/${connectionId}/failed-pushes?${qs({ kind, page, pageSize: PAGE_SIZE })}`, { signal }) })
  const ack = useMutation({
    mutationFn: ({ ids, clear }: { ids: string[]; clear: boolean }) => hubApi<ApiAnswer<'postJobsAcknowledgements'> | ApiAnswer<'postJobsAcknowledgementsClear'>>(clear ? '/jobs/acknowledgements/clear' : '/jobs/acknowledgements', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(clear ? 'job-ack-clear' : 'job-ack') }, body: JSON.stringify({ jobIds: ids }) }),
    onSuccess: () => invalidate()
  })
  const data = query.data
  useClampPage(data, data?.totalCount, page, setPage)
  const unseenShown = data?.items.filter(item => !item.acknowledgedAt).map(item => item.jobId) ?? []
  const split = data ? firstSeenIndex(data.items) : -1
  return <>
    {canMark && unseenShown.length > 1 && <div className="md-filters"><button type="button" className="rr-btn md-bulk" disabled={ack.isPending} onClick={() => ack.mutate({ ids: unseenShown, clear: false })}>Sayfadakileri Görüldü İşaretle ({unseenShown.length.toLocaleString('tr-TR')})</button></div>}
    {ack.isError && <p className="rr-lead md-error" role="alert">{ack.error instanceof Error ? ack.error.message : 'İşaretlenemedi.'}</p>}
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap"><table className="md-tbl"><thead><tr><th>Zaman</th><th>Durum</th><th>Hata</th><th /></tr></thead><tbody>
        {data.items.map((item, index) => <Fragment key={item.jobId}>
          {index === split && <SeenGroupRow count={data.totalCount - (data.unseenCount ?? 0)} columns={4} />}
          <tr className={item.acknowledgedAt ? 'md-seen' : undefined}>
            <td className="md-nowrap">{item.at ? formatDateTime(item.at) : '—'}</td>
            <td>{jobStatusLabel(item.status)}</td>
            <td title={item.errorSummary ?? undefined}><ErrorCell code={item.errorCode} summary={item.errorSummary} /></td>
            <td className="md-act"><JobAckControl allowed={canMark} pending={ack.isPending} unseen={item.acknowledgedAt ? [] : [item.jobId]} seen={item.acknowledgedAt ? [item.jobId] : []} seenTitle={item.acknowledgedAt ? seenTitle(item.acknowledgedAt) : ''} onMark={ids => ack.mutate({ ids, clear: false })} onClear={ids => ack.mutate({ ids, clear: true })} /><OpenJob jobId={item.jobId} onOpenJob={onOpenJob} /></td></tr>
        </Fragment>)}
      </tbody></table></div>
      <PagedFoot page={data.page} pageSize={data.pageSize} total={data.totalCount} shown={data.items.length} onPage={setPage} />
    </>}</Body>
  </>
}

export function LostLinksTab({ connectionId, unlinkedCount }: { connectionId: string; unlinkedCount: number }) {
  const [health, setHealth] = useState(''); const [undoable, setUndoable] = useState<string[]>([]); const [page, setPage] = useState(1)
  const canAct = !useLacksElevatedRole()
  const invalidate = useInvalidateProblems()
  const [confirm, confirmDialog] = useConfirmDialog()
  const query = useQuery({ queryKey: queryKeys.priceStockMonitor('lost-links', connectionId, health, page), placeholderData: keepPreviousData,
    queryFn: ({ signal }) => hubPoll<LostLinks>(`/price-stock-monitor/${connectionId}/lost-links?${qs({ health, page, pageSize: PAGE_SIZE })}`, { signal }) })
  const ack = useMutation({
    mutationFn: ({ ids, clear }: { ids: string[]; clear: boolean }) => hubApi<LostLinksAck>(`/price-stock-monitor/${connectionId}/lost-links/acknowledge${clear ? '/clear' : ''}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(clear ? 'lost-link-ack-clear' : 'lost-link-ack') }, body: JSON.stringify({ variantIds: ids }) }),
    onSuccess: () => invalidate()
  })
  // "Eşleştirmeyi Kaldır" (undo: false) and its "Eşleştirmeyi Geri Al" (undo: true); the last removal can be undone right here.
  const unlink = useMutation({
    mutationFn: ({ ids, undo }: { ids: string[]; undo: boolean }) => hubApi<LostLinksUnlink>(`/price-stock-monitor/${connectionId}/lost-links/unlink${undo ? '/undo' : ''}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(undo ? 'lost-link-relink' : 'lost-link-unlink') }, body: JSON.stringify({ variantIds: ids }) }),
    onSuccess: (_, { ids, undo }) => { setUndoable(undo ? [] : ids); return invalidate() }
  })
  const data = query.data
  useClampPage(data, data?.totalCount, page, setPage)
  const unseenShown = data?.items.filter(item => !item.acknowledgedAt).map(item => item.variantId) ?? []
  const split = data ? firstSeenIndex(data.items) : -1
  const pending = ack.isPending || unlink.isPending
  const failure = ack.error ?? unlink.error
  const confirmUnlink = async (item: LostLinks['items'][number]) => {
    const code = item.externalId ?? item.barcode ?? item.sku ?? 'bu kod'
    const accepted = await confirm({ title: 'Eşleştirme Kaldırılsın mı?', message: `${item.productTitle ?? 'Ürün'}${item.variantLabel ? ` (${item.variantLabel})` : ''}: ${code} kodlu eşleştirme kaldırılmış olarak işaretlenir ve denetim kaydına yazılır. Bu varyanta bu pazaryerinde hiçbir gönderim yapılmaz: otomatik, yeniden deneme, gece ve tam uzlaştırma, panelden tek varyant gönderimi dahil. Pazaryerine şimdi de bir şey gönderilmez; ürün, varyant ve kod kalır. Eşleştirmeyi Geri Al, ürün kartından Yayınla ya da yeni bir kod girmek onu yeniden açar.`, confirmLabel: 'Eşleştirmeyi Kaldır', destructive: true })
    if (accepted) unlink.mutate({ ids: [item.variantId], undo: false })
  }
  return <>
    {confirmDialog}
    <div className="md-filters"><label className="rr-fld"><small>Durum</small><PanelSelect ariaLabel="Durum" value={health} onChange={value => { setHealth(value); setPage(1) }}
      options={[{ value: '', label: 'Tümü' }, { value: 'NOT_FOUND', label: 'Bulunamadı' }, { value: 'REJECTED', label: 'Reddedildi' }, ...(unlinkedCount > 0 || health === 'UNLINKED' ? [{ value: 'UNLINKED', label: `Kaldırılanlar (${unlinkedCount.toLocaleString('tr-TR')})` }] : [])]} /></label>
      {canAct && unseenShown.length > 1 && <button type="button" className="rr-btn md-bulk" disabled={pending} onClick={() => ack.mutate({ ids: unseenShown, clear: false })}>Sayfadakileri Görüldü İşaretle ({unseenShown.length.toLocaleString('tr-TR')})</button>}</div>
    {failure && <p className="rr-lead md-error" role="alert">{failure instanceof Error ? failure.message : 'İşlem yapılamadı.'}</p>}
    {canAct && undoable.length > 0 && <p className="rr-lead md-undo" role="status">{undoable.length.toLocaleString('tr-TR')} eşleştirme kaldırıldı; bu varyantlara gönderim yapılmaz. <button type="button" className="rr-btn rr-link" disabled={pending} onClick={() => unlink.mutate({ ids: undoable, undo: true })}>Geri Al</button></p>}
    <Body query={query} empty={!data?.items.length}>{data && <>
      <div className="md-wrap"><table className="md-tbl"><thead><tr><th>Barkod / Stok Kodu</th><th>Ürün</th><th>Durum</th><th>Tarihten Beri</th><th /></tr></thead><tbody>
        {data.items.map((item, index) => <Fragment key={item.variantId}>
          {index === split && <SeenGroupRow count={data.totalCount - (data.unseenCount ?? 0)} columns={5} />}
          <tr className={item.acknowledgedAt ? 'md-seen' : undefined}>
            <td><Identity barcode={item.barcode} sku={item.sku} /></td>
            <td><Product title={item.productTitle} variant={item.variantLabel} /></td>
            <td title={item.healthReason ?? undefined}>{item.healthStatus === 'UNLINKED' ? 'Kaldırıldı' : item.healthStatus === 'REJECTED' ? 'Reddedildi' : 'Bulunamadı'}</td>
            <td className="md-nowrap">{item.since ? formatDateTime(item.since) : '—'}</td>
            <td className="md-act">{item.healthStatus === 'UNLINKED' ? <>{canAct && <button type="button" className="rr-btn rr-link" disabled={pending} onClick={() => unlink.mutate({ ids: [item.variantId], undo: true })}>Eşleştirmeyi Geri Al</button>}{openProduct(item.productId)}</> : <><JobAckControl allowed={canAct} pending={pending} unseen={item.acknowledgedAt ? [] : [item.variantId]} seen={item.acknowledgedAt ? [item.variantId] : []} seenTitle={item.acknowledgedAt ? seenTitle(item.acknowledgedAt, item.acknowledgedByName) : ''} onMark={ids => ack.mutate({ ids, clear: false })} onClear={ids => ack.mutate({ ids, clear: true })} />
              {canAct && <button type="button" className="rr-btn rr-link" disabled={pending} onClick={() => void confirmUnlink(item)}>Eşleştirmeyi Kaldır</button>}{openProduct(item.productId)}</>}</td></tr>
        </Fragment>)}
      </tbody></table></div>
      <PagedFoot page={data.page} pageSize={data.pageSize} total={data.totalCount} shown={data.items.length} onPage={setPage} />
    </>}</Body>
  </>
}
