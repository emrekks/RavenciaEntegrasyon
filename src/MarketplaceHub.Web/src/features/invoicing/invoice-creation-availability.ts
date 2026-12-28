export type InvoiceCreationCandidate = {
  platformCode: string
  invoiceId: string | null
  invoiceStatus: string
  canCreateInvoice: boolean
  invoiceCreationEnabled: boolean
}

export type InvoiceProviderConnection = { id: string; platformCode: string; environment: string; status: string; hasCredential: boolean }

const retryableInvoiceStatuses = new Set(['FATURA_REDDEDILDI', 'FATURA_PLATFORMA_AKTARILMADI', 'REJECTED', 'VALIDATION_FAILED', 'MANUAL_REVIEW', 'MARKETPLACE_FAILED'])
// The retries that send the invoice to E-Faturam again (a submission), unlike a delivery of an issued invoice.
const submissionRetryStatuses = new Set(['FATURA_REDDEDILDI', 'REJECTED', 'VALIDATION_FAILED'])

const code = (value: string) => value.trim().toUpperCase()

/** The connection's "Faturalama" switch's own text (MarketplaceInvoiceCreationPolicy.DisabledMessage on the server). */
export const invoiceCreationSwitchOffReason = 'Fatura oluşturma bu bağlantı ayarlarında kapalı. Entegrasyonlar bölümünden açın.'

/** Marketplaces that may issue their sellers' invoices themselves: with the connection's switch off nothing of a new invoice is offered. */
export const marketplaceMayInvoice: Readonly<Record<string, true | undefined>> = { TRENDYOL: true }

/** A resend to E-Faturam the connection's switch holds back, as the server's preview does; an issued invoice's delivery is not held. */
export function isInvoiceRetryHeldBySwitch(item: InvoiceCreationCandidate) {
  return Boolean(item.invoiceId) && !item.invoiceCreationEnabled && submissionRetryStatuses.has(code(item.invoiceStatus))
}

function normalizedInvoiceEnvironment(value: string | null | undefined) {
  const environment = value?.trim().toUpperCase()
  return environment === 'STAGE' || environment === 'PRODUCTION' ? environment : null
}

/** Selects a credentialed provider only when it belongs to the marketplace's exact environment. */
export function invoiceProviderForEnvironment<T extends InvoiceProviderConnection>(connections: T[], marketplaceEnvironment: string | null | undefined): T | undefined {
  const environment = normalizedInvoiceEnvironment(marketplaceEnvironment)
  if (!environment) return undefined
  return connections.find(connection => code(connection.platformCode) === 'TRENDYOL_EFATURAM'
    && ['ACTIVE', 'VERIFIED'].includes(code(connection.status))
    && connection.hasCredential
    && normalizedInvoiceEnvironment(connection.environment) === environment)
}

/** Mirrors the invoice action rendered for a row, excluding only a transient in-flight request. */
export function isInvoiceCreationAvailable(item: InvoiceCreationCandidate, providerHasCredential: boolean) {
  // Existing invoices open a read-only preview. The server decides whether
  // delivery or fiscal retry is safe using the original provider and gates.
  if (item.invoiceId) return retryableInvoiceStatuses.has(code(item.invoiceStatus)) && !isInvoiceRetryHeldBySwitch(item)
  if (!item.invoiceCreationEnabled) return false
  if (code(item.platformCode) === 'SHOPIFY') return item.canCreateInvoice
  if (!providerHasCredential) return false
  return item.canCreateInvoice
}

/** Keeps the invoice action visible for eligible marketplace rows; submission still validates its fiscal provider. */
export function isInvoiceCreationActionVisible(item: InvoiceCreationCandidate) {
  if (item.invoiceId) return retryableInvoiceStatuses.has(code(item.invoiceStatus)) && !isInvoiceRetryHeldBySwitch(item)
  return code(item.platformCode) !== 'SHOPIFY'
    && item.invoiceCreationEnabled
    && item.canCreateInvoice
}
