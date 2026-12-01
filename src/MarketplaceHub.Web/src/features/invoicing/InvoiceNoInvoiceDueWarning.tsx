import { Modal } from '../../shared/components'
import type { NoInvoiceDueRow } from './invoice-no-invoice-due'

// Loaded only when a preview names such an order (InvoiceWorkspacePreviewModal), so the preview's own chunk stays small.
export const noInvoiceDueTitle = 'Bu Sipariş İçin Fatura Gerekmiyor'
export const noInvoiceDueBulkTitle = 'Bazı Siparişler İçin Fatura Gerekmiyor'

export type NoInvoiceDueWarningCopy = {
  title: string
  text: string
  // The orders the owner may still invoice ("Yine de Kes" / "Hepsini Kes"): every one of them since the owner's evening
  // rule of 1 Dec 2026 (a cancelled order too, for its whole original sale).
  returnedIds: string[]
  // Selected orders that need an invoice: "Bunları Atla ve Diğerlerini Kes" is offered only when there are some.
  others: number
}

/** The warning's words for the pending rows of a preview of `total` orders. */
export function noInvoiceDueWarning(pending: readonly NoInvoiceDueRow[], total: number): NoInvoiceDueWarningCopy {
  const returned = pending.filter(row => row.noInvoiceDue === 'RETURNED')
  const cancelled = pending.filter(row => row.noInvoiceDue === 'CANCELLED')
  const returnedIds = pending.map(row => row.orderId)
  const others = Math.max(0, total - pending.length)
  // What such an invoice holds, said plainly (InvoiceSaleReturns.WholeSaleLines on the server).
  const temporary = pending.some(row => row.noInvoiceDueMayBeTemporary)
    ? ' Dikkat: sipariş bir paket bölünmesi yüzünden iptal görünüyor olabilir; yeni paket henüz okunmadı, bu durum geçici olabilir.'
    : ''
  const whatIsIssued = `Yine de keserseniz fatura, siparişin ilk hâlindeki bütün ürünler için sipariş tutarıyla kesilir.${temporary}`
  if (total === 1 && pending.length === 1) {
    const order = `#${pending[0].orderNumber}`
    const text = returned.length
      ? `${order} siparişinin bütün ürünleri iade edildi; satış faturası kesilmesi gerekmez. ${whatIsIssued} Yine de kesmek istiyor musunuz?`
      : `${order} siparişi iptal edildi (bütün ürünleri); satış faturası kesilmesi gerekmez. ${whatIsIssued} Yine de kesmek istiyor musunuz?`
    return { title: noInvoiceDueTitle, text, returnedIds, others }
  }
  const parts = [
    returned.length ? `${returned.length} siparişin bütün ürünleri iade edildi` : '',
    cancelled.length ? `${cancelled.length} sipariş iptal edildi` : ''
  ].filter(Boolean).join(', ')
  const text = `Seçilen ${total} siparişten ${pending.length} tanesi için satış faturası kesilmesi gerekmez: ${parts}. ${whatIsIssued}`
  return { title: noInvoiceDueBulkTitle, text, returnedIds, others }
}

// "Bu Sipariş İçin Fatura Gerekmiyor" (owner, 1 Dec 2026): asked before the preview of an order whose units were all
// cancelled or returned and that has no invoice. Alone: "Vazgeç" is the default; "Yine de Kes" opens the preview of the whole
// original sale (owner, 1 Dec 2026 evening: a cancelled order can be invoiced too). In a selection: "Bunları Atla ve
// Diğerlerini Kes" is the default, "Hepsini Kes" keeps them all, "Vazgeç" closes. Nothing is issued here: the preview asks.
// Three choices stack full width on a phone (rv-modal-stacked).
export function NoInvoiceDueWarningModal({ pending, total, onCancel, onSkip, onInvoiceAnyway }: { pending: NoInvoiceDueRow[]; total: number; onCancel: () => void; onSkip: () => void; onInvoiceAnyway: (orderIds: string[]) => void }) {
  const warning = noInvoiceDueWarning(pending, total)
  const single = total === 1
  const skipFirst = !single && warning.others > 0
  const stacked = !single && warning.returnedIds.length > 0 && skipFirst
  return <Modal open title={warning.title} className={`invoice-confirm-modal${stacked ? ' rv-modal-stacked' : ''}`} onClose={onCancel} footer={single
    ? <>{warning.returnedIds.length > 0 && <button type="button" className="secondary" onClick={() => onInvoiceAnyway(warning.returnedIds)}>Yine de Kes</button>}<button type="button" className="primary" data-autofocus onClick={onCancel}>Vazgeç</button></>
    : <><button type="button" className="secondary" data-autofocus={skipFirst ? undefined : true} onClick={onCancel}>Vazgeç</button>{warning.returnedIds.length > 0 && <button type="button" className="secondary" onClick={() => onInvoiceAnyway(warning.returnedIds)}>Hepsini Kes</button>}{skipFirst && <button type="button" className="primary" data-autofocus onClick={onSkip}>Bunları Atla ve Diğerlerini Kes</button>}</>}>
    <p>{warning.text}</p>
    {!single && <ul aria-label="Fatura gerekmeyen siparişler">{pending.map(row => <li key={row.orderId}>#{row.orderNumber} · {row.noInvoiceDue === 'RETURNED' ? 'Bütün ürünleri iade edildi' : 'Bütün ürünleri iptal edildi'}</li>)}</ul>}
  </Modal>
}
