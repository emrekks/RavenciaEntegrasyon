import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { hubApi } from '../../../../shared/api'
import { safeExternalUrl } from '../../../../shared/safe-url'

type InvoiceDocumentSource = { id: string; invoiceId: string | null; hasInvoiceDocumentLink?: boolean }

/** Whether the order row offers "Faturayı Gör": the panel's own invoice, or the marketplace's invoice link. */
export function hasOrderInvoiceDocument(item: InvoiceDocumentSource) {
  return Boolean(item.invoiceId) || item.hasInvoiceDocumentLink === true
}

/**
 * Opens the order's invoice in a new tab. The panel's invoice opens at once. The marketplace's invoice link is a bearer
 * secret the order list no longer carries (PRF-006): the tab is opened in the click itself, so no pop-up blocker refuses
 * it, and is sent to the link once GET /orders/{id} has given it; without a link it closes again.
 */
export function openOrderInvoiceDocument(item: InvoiceDocumentSource, open: typeof window.open = (...args) => window.open(...args), load = (id: string) => hubApi<ApiAnswer<'getOrdersById'>>(`/orders/${id}`)) {
  if (item.invoiceId) { open(`/api/v1/invoices/${item.invoiceId}/documents/latest/content`, '_blank', 'noopener'); return }
  if (!item.hasInvoiceDocumentLink) return
  const tab = open('', '_blank')
  if (!tab) return
  tab.opener = null
  void load(item.id)
    .then(detail => {
      const url = safeExternalUrl(detail.invoiceDocumentUrl)
      if (url) tab.location.replace(url)
      else tab.close()
    })
    .catch(() => tab.close())
}
