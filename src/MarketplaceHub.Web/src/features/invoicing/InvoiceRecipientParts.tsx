import { UiIcon } from '../../shared/components'
import { BuyerTypeTag } from '../marketplace/orders/order-row-marks'
import { addressBlock } from './invoice-workspace-model'
import { isPersonRecipient, recipientIdentityLabel, recipientIdentityNote, recipientInvoiceTypeText, recipientStopText, recipientTaxpayerText, type InvoiceRecipient } from './invoice-recipient'
import { personName } from '../../shared/person-name'
import './invoice-recipient.css'

// "Fatura Alıcısı" in a Faturalar row's details (owner, 18 Dec 2026): the buyer kind, the name and surname (or the title),
// the number the invoice carries with which one it is, the tax office, the document type, the e-Fatura lookup and, before
// an invoice exists, whatever would stop it. Every value is the server's (InvoiceRecipientSummaryView). An issued invoice
// shows the receiver it froze ("Faturadaki Alıcı"); an order not invoiced yet the order as it is now ("Fatura Kesilecek
// Alıcı"); an order invoiced outside the panel (a manual document, or the marketplace shows an invoice) shows none.
export function InvoiceRecipientSection({ recipient, invoicedElsewhere }: { recipient: InvoiceRecipient | null | undefined; invoicedElsewhere: boolean }) {
  if (!recipient || (invoicedElsewhere && !recipient.fromIssuedInvoice)) return null
  const person = isPersonRecipient(recipient)
  const stop = recipient.fromIssuedInvoice ? null : recipientStopText(recipient)
  const note = recipientIdentityNote(recipient.identityKind)
  return <section className="invoice-detail-section invoice-recipient" aria-labelledby="invoice-recipient-title">
    <div className="invoice-detail-section-heading">
      <div className="invoice-recipient-title"><h3 id="invoice-recipient-title">{recipient.fromIssuedInvoice ? 'Faturadaki Alıcı' : 'Fatura Kesilecek Alıcı'}</h3><BuyerTypeTag buyerType={recipient.buyerType} /></div>
      <span className="invoice-recipient-reason">{recipient.buyerType.reason}</span>
    </div>
    <div className="invoice-detail-summary-facts invoice-recipient-facts">
      {person ? <>
        <div><small>Ad</small><strong>{personName(recipient.firstName) || '—'}</strong></div>
        <div><small>Soyad</small><strong>{personName(recipient.surname) || '—'}</strong></div>
      </> : <div><small>Unvan</small><strong>{recipient.companyTitle || '—'}</strong></div>}
      <div><small>{recipientIdentityLabel(recipient.identityKind)}</small><strong className="invoice-recipient-number">{recipient.identityNumber || 'Yok'}</strong>{note && <small>{note}</small>}</div>
      {recipient.taxOffice && <div><small>Vergi Dairesi</small><strong>{recipient.taxOffice}</strong></div>}
      <div><small>Fatura Türü</small><strong>{recipientInvoiceTypeText(recipient.invoiceType)}</strong></div>
      <div><small>e-Fatura Mükellefiyeti</small><strong>{recipientTaxpayerText(recipient.taxpayerStatus)}</strong>{recipient.taxpayerTitle && <small>GİB Unvanı: {recipient.taxpayerTitle}</small>}</div>
    </div>
    {stop && <div className="invoice-detail-callout is-danger" role="alert"><UiIcon name="alert" /><span><strong>Fatura bu haliyle kesilmez.</strong> {stop}</span></div>}
  </section>
}

function AddressCard({ title, value }: { title: string; value: string | null | undefined }) {
  const block = addressBlock(value)
  if (!block.lines.length && !block.phone) return null
  return <article>
    <h3>{title}</h3>
    <address className="invoice-address-block">
      {block.lines.map((line, index) => <p key={`${index}-${line}`} className={index === 0 ? 'is-street' : undefined}>{line}</p>)}
      {block.phone && <p className="is-phone">Telefon: {block.phone}</p>}
    </address>
  </article>
}

// The row's two address cards, written as addresses (the street, "İlçe / İl", the postal code), not as labelled fields.
export function InvoiceDetailAddresses({ shipmentAddressJson, invoiceAddressJson }: { shipmentAddressJson: string | null | undefined; invoiceAddressJson: string | null | undefined }) {
  const shipment = addressBlock(shipmentAddressJson)
  const invoice = addressBlock(invoiceAddressJson)
  if (!shipment.lines.length && !shipment.phone && !invoice.lines.length && !invoice.phone) return <p className="invoice-detail-address-note">Pazaryeri sipariş kaydında adres bilgisi bulunmuyor.</p>
  return <section className="invoice-detail-addresses">
    <AddressCard title="Teslimat Adresi" value={shipmentAddressJson} />
    <AddressCard title="Fatura Adresi" value={invoiceAddressJson} />
  </section>
}
