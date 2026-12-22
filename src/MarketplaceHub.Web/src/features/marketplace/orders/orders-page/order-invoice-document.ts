import type { ApiAnswer } from '../../../../shared/api/api-answer'
import { hubApi } from '../../../../shared/api'
import { isNativeApp } from '../../../../shared/native-app'
import { openExternal, openPanelDocument, reportNativeFailure } from '../../../../shared/native-windows'
import { safeExternalUrl } from '../../../../shared/safe-url'

type InvoiceDocumentSource = { id: string; invoiceId: string | null; hasInvoiceDocumentLink?: boolean }

/** Whether the order row offers "Faturayı Gör": the panel's own invoice, or the marketplace's invoice link. */
export function hasOrderInvoiceDocument(item: InvoiceDocumentSource) {
  return Boolean(item.invoiceId) || item.hasInvoiceDocumentLink === true
}

/**
 * Opens the order's invoice in a new tab. The panel's invoice opens at once. The marketplace's invoice link is a bearer
 * secret the order list no longer carries (PRF-006): the tab is opened in the click itself, so no pop-up blocker refuses
 * it, and is sent to the link once GET /orders/{id} has given it; without a link it closes again. The iOS app has no second
 * window: there the panel's invoice is saved, and the link is read first and then handed to the system browser.
 */
export function openOrderInvoiceDocument(item: InvoiceDocumentSource, open: typeof window.open = (...args) => window.open(...args), load = (id: string) => hubApi<ApiAnswer<'getOrdersById'>>(`/orders/${id}`)) {
  if (isNativeApp()) { void openInApp(item, load).catch(reportNativeFailure); return }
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

async function openInApp(item: InvoiceDocumentSource, load: (id: string) => Promise<ApiAnswer<'getOrdersById'>>) {
  if (item.invoiceId) return openPanelDocument(`/api/v1/invoices/${item.invoiceId}/documents/latest/content`, 'fatura.pdf')
  if (!item.hasInvoiceDocumentLink) return
  const url = safeExternalUrl((await load(item.id)).invoiceDocumentUrl)
  if (!url) throw new Error('The order has no usable invoice link.')
  openExternal(url)
}
