import { invoiceTypeLabel } from './invoice-copy'
import { invoiceFailureReason } from './invoice-failure-reasons'
import { personName } from '../../shared/person-name'
import type { OrderBuyerType } from '../marketplace/orders/order-row-marks'

// "Fatura Alıcısı" (owner, 18 Dec 2026): who the invoice is issued to, as the server reads it from the code that writes the
// E-Faturam request (InvoiceRecipientSummaryView). The web only words it; it never decides a kind, a number or a type.
export type InvoiceRecipient = {
  buyerType: OrderBuyerType
  partyKind: string
  firstName?: string | null
  surname?: string | null
  companyTitle?: string | null
  identityKind?: string | null
  identityNumber?: string | null
  taxOffice?: string | null
  addressLine?: string | null
  district?: string | null
  city?: string | null
  postalCode?: string | null
  countryCode?: string | null
  invoiceType?: string | null
  taxpayerStatus?: string | null
  taxpayerTitle?: string | null
  stopCode?: string | null
  // Read from the receiver the issued invoice froze ("Faturadaki Alıcı"); false: the order as it is now ("Fatura Kesilecek Alıcı").
  fromIssuedInvoice?: boolean | null
}

export const isPersonRecipient = (recipient: Pick<InvoiceRecipient, 'partyKind'>) => recipient.partyKind === 'PERSON'

/** The name as the invoice writes it: "Ad Soyad" for a person (each word capitalised), a company's title as it is; null when none. */
export function recipientDisplayName(recipient: InvoiceRecipient) {
  if (!isPersonRecipient(recipient)) return recipient.companyTitle?.trim() || null
  return personName([recipient.firstName, recipient.surname].filter(Boolean).join(' ').trim()) || null
}

/** Which number the invoice carries: a person's T.C. kimlik no, a company's VKN, or the consumer identity of an e-Archive. */
export function recipientIdentityLabel(kind: string | null | undefined) {
  return kind === 'VKN' ? 'Vergi Kimlik No (VKN)' : kind === 'TCKN' || kind === 'CONSUMER' ? 'T.C. Kimlik No' : 'T.C. / Vergi No'
}

export function recipientIdentityNote(kind: string | null | undefined) {
  return kind === 'CONSUMER' ? 'Bireysel e-Arşiv faturada nihai tüketici numarası yazılır.' : null
}

/** The E-Faturam taxpayer lookup as the recipient summary states it; never a guess when it was not asked. */
export function recipientTaxpayerText(status: string | null | undefined) {
  return ({
    REGISTERED: 'e-Fatura Mükellefi',
    NOT_REGISTERED: 'e-Fatura Mükellefi Değil',
    UNKNOWN: 'Sorgulanamadı',
    NOT_REQUIRED: 'Sorgu Gerekmez (Bireysel Alıcı)',
  } as Record<string, string>)[status ?? ''] ?? 'Sorgulanmadı'
}

/** The document type; open until the taxpayer lookup of the preview decides it. */
export function recipientInvoiceTypeText(invoiceType: string | null | undefined) {
  return invoiceType ? invoiceTypeLabel(invoiceType) : 'Önizlemede Mükellef Sorgusuyla Belirlenir'
}

/** Why the invoice would stop for this recipient, in the panel's reasons table; null when nothing stops it. */
export function recipientStopText(recipient: Pick<InvoiceRecipient, 'stopCode'>) {
  return recipient.stopCode ? invoiceFailureReason(recipient.stopCode) : null
}

/** The recipient's address as the invoice writes it: the street, then "İlçe / İl", then the postal code (and a foreign country). */
export function recipientAddressLines(recipient: InvoiceRecipient) {
  const place = [recipient.district, recipient.city].filter(Boolean).join(' / ')
  const country = recipient.countryCode && recipient.countryCode !== 'TR' ? recipient.countryCode : null
  const postal = [recipient.postalCode, country].filter(Boolean).join(' ')
  return [recipient.addressLine, place, postal].filter((line): line is string => Boolean(line?.trim()))
}

/** An E-Arşiv internet sale's payment means (E-Faturam paymentInfo.paymentMeans). */
export function paymentMeansLabel(means: string | null | undefined) {
  return ({
    MEDIATOR: 'Aracı Hizmet Sağlayıcı',
    CREDIT_CARD: 'Kredi / Banka Kartı',
    EFT: 'EFT / Havale',
    ON_DELIVERY: 'Kapıda Ödeme',
    OTHER: 'Diğer',
  } as Record<string, string>)[means ?? ''] ?? (means || '—')
}

/** The draft's title: the document the request issues. */
export function invoiceDraftTitle(invoiceType: string | null | undefined) {
  return invoiceType === 'TEMELFATURA' ? 'e-Fatura' : invoiceType === 'TICARIFATURA' ? 'e-Fatura' : 'e-Arşiv Fatura'
}

/** The scenario E-Faturam issues it under. */
export function invoiceScenarioLabel(invoiceType: string | null | undefined) {
  return invoiceType === 'TEMELFATURA' ? 'Temel Fatura' : invoiceType === 'TICARIFATURA' ? 'Ticari Fatura' : 'e-Arşiv'
}

/** invoiceInfo.invoiceTypeCode. */
export function invoiceTypeCodeLabel(code: string | null | undefined) {
  return code === 'SATIS' ? 'Satış' : code || '—'
}
