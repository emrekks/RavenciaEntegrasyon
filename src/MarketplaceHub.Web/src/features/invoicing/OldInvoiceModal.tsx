import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { ErrorBox, Modal, UiIcon } from '../../shared/components'
import { formatDate } from '../../shared/format-date'
import { newIdempotencyKey } from '../../shared/idempotency'
import { PlatformMark } from '../../shared/platform-mark'
import { displayInvoiceOrderNumber, type InvoiceWorkspace } from './invoice-workspace-model'

type Comparison = ApiAnswer<'getInvoiceWorkspaceOrdersByOrderIdOldInvoice'>

// "Eski Faturayı Kullan" (owner, 23 Dec 2026): the order's old invoice was found at E-Faturam and stopped the new draft. The window shows what
// differs between the two; with his tick the old one becomes the order's invoice and the draft is closed unsent. No invoice is issued here.
export function OldInvoiceModal({ item, onClose, onDone }: { item: InvoiceWorkspace; onClose: () => void; onDone: (message: string) => void }) {
  const client = useQueryClient()
  const [approved, setApproved] = useState(false)
  const orderNumber = displayInvoiceOrderNumber(item.orderNumber)
  const comparison = useQuery({
    queryKey: queryKeys.oldInvoice(item.orderId),
    queryFn: ({ signal }) => hubApi<Comparison>(`/invoice-workspace/orders/${item.orderId}/old-invoice`, { signal }),
    retry: false
  })
  const seen = comparison.data
  const use = useMutation({
    mutationFn: async (pair: Comparison) => hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdUseOldInvoice'>>(`/invoice-workspace/orders/${item.orderId}/use-old-invoice`, {
      method: 'POST',
      headers: { 'Idempotency-Key': newIdempotencyKey('use-old-invoice') },
      body: JSON.stringify({ confirmed: true, oldInvoiceId: pair.oldInvoiceId, newInvoiceId: pair.newInvoiceId })
    }),
    onSuccess: async result => {
      onDone(result.message)
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    }
  })
  const failure = comparison.error ?? use.error
  return <Modal open title="Eski Faturayı Kullan" description={`${orderNumber} siparişinin eski faturası E-Faturam’da duruyor. Bu faturayı siparişin faturası yapabilirsiniz.`}
    className="invoice-confirm-modal invoice-old-modal" onClose={onClose} footer={<>
      <button type="button" className="secondary" onClick={onClose}>Vazgeç</button>
      <button type="button" className="primary" disabled={!approved || !seen || use.isPending} onClick={() => { if (seen) use.mutate(seen) }}>{use.isPending ? 'E-Faturam’dan Okunuyor…' : 'Eski Faturayı Kullan'}</button>
    </>}>
    {comparison.isPending && <p className="invoice-confirm-note">Eski fatura ile yeni taslak karşılaştırılıyor…</p>}
    {seen && <>
      <div className="invoice-confirm-order">
        <PlatformMark code={item.platformCode} name={item.platformDisplayName} />
        <span><strong>Eski Fatura: {seen.oldTotal}</strong><small>{[seen.oldReceiver, seen.oldInvoiceNumber ?? 'Fatura numarası okunamadı', seen.oldIssuedAt ? formatDate(seen.oldIssuedAt) : null].filter(Boolean).join(', ')}</small></span>
      </div>
      {seen.differences.length === 0
        ? <p className="invoice-confirm-note"><UiIcon name="circleCheck" />Eski fatura ile yeni taslak aynı: alıcı, tutar, KDV ve ürün satırları değişmemiş.</p>
        : <table className="invoice-old-differences">
          <thead><tr><th scope="col">Fark</th><th scope="col">Eski Fatura</th><th scope="col">Yeni Taslak</th></tr></thead>
          <tbody>{seen.differences.map((difference, index) => <tr key={index}><th scope="row">{difference.label}</th><td>{difference.old ?? 'Yok'}</td><td>{difference.new ?? 'Yok'}</td></tr>)}</tbody>
        </table>}
      {!seen.issueDateCertain && <p className="invoice-confirm-note is-warn"><UiIcon name="alert" />Eski faturanın tarihi doğrulanamadı. Fatura siparişe bağlanır ama pazaryerine kendiliğinden gönderilmez.</p>}
      <p className="invoice-confirm-note is-warn"><UiIcon name="alert" />Onaylarsanız eski fatura E-Faturam’dan yeniden okunur. Geçerliyse siparişin faturası olur, yeni taslak gönderilmeden kapanır ve bir daha gönderilemez. Yeni fatura kesilmez.</p>
      <label className="check"><input type="checkbox" checked={approved} onChange={event => setApproved(event.target.checked)} /> {seen.differences.length === 0 ? 'Eski fatura bu siparişin faturası olsun.' : 'Farkları gördüm, eski fatura bu siparişin faturası olsun.'}</label>
    </>}
    {failure && <ErrorBox error={failure} />}
  </Modal>
}
