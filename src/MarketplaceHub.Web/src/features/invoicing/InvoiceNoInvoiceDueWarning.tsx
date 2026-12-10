import { Modal, UiIcon } from '../../shared/components'
import type { NoInvoiceDueRow } from './invoice-no-invoice-due'

// Loaded only when a preview names such an order (InvoiceWorkspacePreviewModal), so the preview's own chunk stays small.
export const noInvoiceDueTitle = 'Bu Sipariş İçin Fatura Gerekmiyor'
export const noInvoiceDueBulkTitle = 'Bazı Siparişler İçin Fatura Gerekmiyor'

export type NoInvoiceDueWarningCopy = {
  title: string
  // The red status line at the top and the short plain lines under it (no parentheses, no semicolons; owner, 2 Dec 2026),
  // then the question; `text` is all of them in one string.
  state: string
  lines: string[]
  question: string
  text: string
  // The orders the owner may still invoice ("Yine de Kes" / "Hepsini Kes"): every one of them since the owner's evening
  // rule of 1 Dec 2026 (a cancelled order too, for its whole original sale).
  returnedIds: string[]
  // Selected orders that need an invoice: "Bunları Atla ve Diğerlerini Kes" is offered only when there are some.
  others: number
}

const question = 'Yine de kesmek istiyor musunuz?'

/** The warning's words for the pending rows of a preview of `total` orders. */
export function noInvoiceDueWarning(pending: readonly NoInvoiceDueRow[], total: number): NoInvoiceDueWarningCopy {
  const returned = pending.filter(row => row.noInvoiceDue === 'RETURNED')
  const cancelled = pending.filter(row => row.noInvoiceDue === 'CANCELLED')
  const returnedIds = pending.map(row => row.orderId)
  const others = Math.max(0, total - pending.length)
  // What such an invoice holds, said plainly (InvoiceSaleReturns.WholeSaleLines on the server).
  const issued = ['Yine de keserseniz fatura siparişin ilk hâlindeki bütün ürünler için sipariş tutarıyla kesilir']
  if (pending.some(row => row.noInvoiceDueMayBeTemporary)) issued.push('Sipariş bir paket bölünmesi yüzünden iptal görünüyor olabilir', 'Yeni paket henüz okunmadı bu yüzden bu durum geçici olabilir')
  const done = (state: string, title: string, lines: string[], ask = question): NoInvoiceDueWarningCopy => ({ title, state, lines, question: ask, text: [...lines, ask].filter(Boolean).join('. '), returnedIds, others })
  if (total === 1 && pending.length === 1) {
    const order = `#${pending[0].orderNumber}`
    return returned.length
      ? done('Siparişin Tamamı İade Edildi', noInvoiceDueTitle, [`Sipariş ${order} için bütün ürünler iade edildi`, 'Bu sipariş için satış faturası kesilmesi gerekmez', ...issued])
      : done('Sipariş İptal Edildi', noInvoiceDueTitle, [`Sipariş ${order} bütün ürünleriyle iptal edildi`, 'Bu sipariş için satış faturası kesilmesi gerekmez', ...issued])
  }
  return done(returned.length && !cancelled.length ? 'Siparişler İade Edildi' : cancelled.length && !returned.length ? 'Siparişler İptal Edildi' : 'Siparişler İptal veya İade Edildi', noInvoiceDueBulkTitle, [
    `Seçilen ${total} siparişten ${pending.length} tanesi için satış faturası kesilmesi gerekmez`,
    ...(returned.length ? [`${returned.length} siparişin bütün ürünleri iade edildi`] : []),
    ...(cancelled.length ? [`${cancelled.length} sipariş iptal edildi`] : []),
    ...issued
  ], '')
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
  return <Modal open title={warning.title} className={`invoice-confirm-modal invoice-no-due-modal${stacked ? ' rv-modal-stacked' : ''}`} onClose={onCancel} footer={single
    ? <>
      {warning.returnedIds.length > 0 && <button type="button" className="secondary rv-button-danger" onClick={() => onInvoiceAnyway(warning.returnedIds)}>Yine de Kes</button>}
      <button type="button" className="primary" data-autofocus onClick={onCancel}>Vazgeç</button>
    </>
    : <>
      <button type="button" className="secondary" data-autofocus={skipFirst ? undefined : true} onClick={onCancel}>Vazgeç</button>
      {warning.returnedIds.length > 0 && <button type="button" className="secondary rv-button-danger" onClick={() => onInvoiceAnyway(warning.returnedIds)}>Hepsini Kes</button>}
      {skipFirst && <button type="button" className="primary" data-autofocus onClick={onSkip}>Bunları Atla ve Diğerlerini Kes</button>}
    </>
    }>
    <p className="invoice-no-due-state"><UiIcon name="alert" />{warning.state}</p>
    <div className="invoice-no-due-lines">{warning.lines.map(line => <p key={line}>{line}</p>)}{warning.question && <p className="invoice-no-due-question">{warning.question}</p>}</div>
    {!single && <ul aria-label="Fatura gerekmeyen siparişler">{pending.map(row => <li key={row.orderId}>#{row.orderNumber} · {row.noInvoiceDue === 'RETURNED' ? 'Bütün ürünleri iade edildi' : 'Bütün ürünleri iptal edildi'}</li>)}</ul>}
  </Modal>
}
