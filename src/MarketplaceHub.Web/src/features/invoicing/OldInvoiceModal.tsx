import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { hubApi } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { ErrorBox, Modal, UiIcon } from '../../shared/components'
import { formatDate } from '../../shared/format-date'
import { newIdempotencyKey } from '../../shared/idempotency'
import type { NotificationContext } from '../../shared/notifications'
import { PlatformMark } from '../../shared/platform-mark'
import { displayInvoiceOrderNumber, invoiceOrderContext, type InvoiceWorkspace } from './invoice-workspace-model'

type Comparison = ApiAnswer<'getInvoiceWorkspaceOrdersByOrderIdOldInvoice'>

// What happens on the marketplace after the decision, said before it.
function deliveryText(hold: Comparison['deliveryHold'], platform: string) {
  if (hold === 'MANUAL_DOCUMENT') return `Siparişte elle eklenmiş bir fatura var. Eski fatura siparişe bağlanır ama ${platform} siparişine kendiliğinden gönderilmez, İncelenecekler’de kalır.`
  if (hold) return `Eski faturanın tarihi doğrulanamadı. Fatura siparişe bağlanır ama ${platform} siparişine kendiliğinden gönderilmez, İncelenecekler’de kalır.`
  return `Belgesi okununca fatura bağlantısı ${platform} siparişine gönderilir.`
}

// "Eski Faturayı Kullan" (owner, 23 Dec 2026): the order's old invoice was found at E-Faturam and stopped the new draft. The window shows what
// differs between the two; with his tick the old one becomes the order's invoice and the draft is closed unsent. No invoice is issued here.
export function OldInvoiceModal({ item, onClose, onNotice }: { item: InvoiceWorkspace; onClose: () => void; onNotice: (text: string, kind: 'success', context: NotificationContext) => void }) {
  const client = useQueryClient()
  const [approved, setApproved] = useState(false)
  const orderNumber = displayInvoiceOrderNumber(item.orderNumber)
  const comparison = useQuery({
    queryKey: queryKeys.oldInvoice(item.orderId),
    queryFn: ({ signal }) => hubApi<Comparison>(`/invoice-workspace/orders/${item.orderId}/old-invoice`, { signal }),
    retry: false
  })
  const seen = comparison.data
  // The panel lacks the number when the answer that carried it was lost: the owner writes the one in the portal (the server checks it again).
  const [number, setNumber] = useState('')
  const typedNumber = number.trim().toUpperCase()
  const needsNumber = Boolean(seen && !seen.oldInvoiceNumber)
  const numberReady = !needsNumber || /^[A-Z0-9]{3}\d{13}$/.test(typedNumber)
  const use = useMutation({
    mutationFn: async (pair: Comparison) => hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdUseOldInvoice'>>(`/invoice-workspace/orders/${item.orderId}/use-old-invoice`, {
      method: 'POST',
      headers: { 'Idempotency-Key': newIdempotencyKey('use-old-invoice') },
      body: JSON.stringify({ confirmed: true, oldInvoiceId: pair.oldInvoiceId, newInvoiceId: pair.newInvoiceId, oldInvoiceNumber: pair.oldInvoiceNumber ? null : typedNumber })
    }),
    onSuccess: async result => {
      onNotice(`#${item.orderNumber} nolu sipariş: ${result.message}`, 'success', invoiceOrderContext(item, 'Eski Fatura Kullanıldı', 'Eski faturayı kullanma'))
      onClose()
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    }
  })
  const failure = comparison.error ?? use.error
  return <Modal open title="Eski Faturayı Kullan" description={`${orderNumber} siparişinin eski faturası E-Faturam’da duruyor. Bu faturayı siparişin faturası yapabilirsiniz.`}
    className="invoice-confirm-modal invoice-old-modal" onClose={onClose} footer={<>
      <button type="button" className="secondary" onClick={onClose}>Vazgeç</button>
      <button type="button" className="primary" disabled={!approved || !seen || !numberReady || use.isPending} onClick={() => { if (seen) use.mutate(seen) }}>{use.isPending ? 'E-Faturam’dan Okunuyor…' : 'Eski Faturayı Kullan'}</button>
    </>}>
    {comparison.isPending && <p className="invoice-confirm-note">Eski fatura ile yeni taslak karşılaştırılıyor…</p>}
    {seen && <>
      <div className="invoice-confirm-order">
        <PlatformMark code={item.platformCode} name={item.platformDisplayName} />
        <span><strong>Eski Fatura: {seen.oldTotal}</strong><small>{[seen.oldReceiver, seen.oldInvoiceNumber, seen.oldIssuedAt ? formatDate(seen.oldIssuedAt) : null].filter(Boolean).join(', ')}</small></span>
      </div>
      {seen.differences.length === 0
        ? <p className="invoice-confirm-note"><UiIcon name="circleCheck" />Eski fatura ile yeni taslak aynı: alıcı, tutar, KDV ve ürün satırları değişmemiş.</p>
        : <table className="invoice-old-differences">
          <thead><tr><th scope="col">Fark</th><th scope="col">Eski Fatura</th><th scope="col">Yeni Taslak</th></tr></thead>
          <tbody>{seen.differences.map((difference, index) => <tr key={index}><th scope="row">{difference.label}</th><td>{difference.old ?? 'Yok'}</td><td>{difference.new ?? 'Yok'}</td></tr>)}</tbody>
        </table>}
      <p className="invoice-confirm-note">Bu bilgiler panelin o gün gönderdiği bilgilerdir; E-Faturam’dan okunmaz.</p>
      {needsNumber && <label className="invoice-old-number">E-Faturam Portalındaki Fatura Numarası
        <input value={number} maxLength={20} required autoComplete="off" placeholder="ABC2026000000001" aria-invalid={typedNumber !== '' && !numberReady} onChange={event => setNumber(event.target.value)} />
        <small>{typedNumber !== '' && !numberReady
          ? 'Numara 16 karakter olmalı: 3 harf ya da rakam, ardından 13 rakam.'
          : 'Portalda eski faturayı açıp numarasını kopyalayın ve buraya yapıştırın. Bu numara pazaryerine gider; panel doğru olup olmadığını denetleyemez.'}</small>
      </label>}
      <p className={`invoice-confirm-note${seen.deliveryHold ? ' is-warn' : ''}`}><UiIcon name={seen.deliveryHold ? 'alert' : 'truck'} />{deliveryText(seen.deliveryHold, item.platformDisplayName)}</p>
      <p className="invoice-confirm-note is-warn"><UiIcon name="alert" />
        Onaylarsanız eski fatura E-Faturam’dan yeniden okunur. Geçerliyse siparişin faturası olur, yeni taslak gönderilmeden kapanır ve bir daha gönderilemez. Yeni fatura kesilmez.</p>
      <label className="check"><input type="checkbox" checked={approved} onChange={event => setApproved(event.target.checked)} />{' '}
        {seen.differences.length === 0 ? 'Eski fatura bu siparişin faturası olsun.' : 'Farkları gördüm, eski fatura bu siparişin faturası olsun.'}</label>
    </>}
    {failure && <ErrorBox error={failure} />}
  </Modal>
}
