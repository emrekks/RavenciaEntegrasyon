import { useEffect, useMemo, useState, type ReactNode } from 'react'
import { CargoProviderIcon, UiIcon } from '../../shared/components'
import { formatDate } from '../../shared/format-date'
import { formatMoney } from '../../shared/format-money'
import { formatPackageLabel } from '../../shared/package-label'
import { productImageFallbackUrls, productImageThumbnailLookup } from '../marketplace/product-image-lookups'
import { BuyerTypeTag } from '../marketplace/orders/order-row-marks'
import { invoiceDraftTitle, invoiceScenarioLabel, invoiceTypeCodeLabel, paymentMeansLabel, recipientAddressLines, recipientDisplayName, isPersonRecipient, recipientIdentityLabel, recipientIdentityNote,
  recipientStopText, recipientTaxpayerText, type InvoiceRecipient } from './invoice-recipient'
import { personName } from '../../shared/person-name'
import './invoice-recipient.css'

// The preview's invoice draft (owner, 18 Dec 2026: "gerçek fatura taslağı gibi olsun, gerekli şeyler olsun"), laid out like a
// Turkish e-invoice: the issuer, the document and its dates, "Sayın" and the buyer, the lines, the totals block, the note and
// the delivery and internet sale details. Every figure is the server's (InvoiceWorkspacePreviewItem: Figures of the E-Faturam
// request); the web formats them and never adds, rounds or works out an amount.
export type DraftLine = {
  description: string; sku: string | null; quantity: number; unit: string; vatRate: number; unitPrice: number; discountAmount: number; vatAmount: number; total: number
  invoiceUnitPrice?: number | null; lineExtensionAmount?: number | null; taxableAmount?: number | null
}
export type DraftTotals = {
  lineExtensionAmount: number; allowanceTotalAmount: number; taxExclusiveAmount: number; taxes: Array<{ vatRate: number; taxableAmount: number; vatAmount: number }>
  taxTotal: number; taxInclusiveAmount: number; payableAmount: number; amountInWords: string
}
export type DraftInternetSale = { purchaseUrl: string; paymentAgentName?: string | null; paymentMeans: string; paymentDate: string }
export type DraftItem = {
  orderNumber: string; platformCode: string; platformName: string; invoiceType: string; currency: string; lines: DraftLine[]
  targetPackageNumbers?: string[] | null; deliveryCarrierName?: string | null; deliverySentAt?: string | null; deliveryPackageNumber?: string | null; deliverySentAtNote?: string | null
  targetAlias?: string | null; existingInvoiceId: string | null
  recipient?: InvoiceRecipient | null; totals?: DraftTotals | null; internetSale?: DraftInternetSale | null
  orderDate?: string | null; issueDate?: string | null; invoiceTypeCode?: string | null; providerName?: string | null
}

function Fact({ label, children, wide }: { label: string; children: ReactNode; wide?: boolean }) {
  return <div className={wide ? 'is-wide' : undefined}><dt>{label}</dt><dd>{children}</dd></div>
}

// The price columns are amounts of the request in lira; a unit price keeps the request's precision (kuruş to four decimals,
// so up to six decimals in lira, trailing zeros dropped).
const unitPrice = (value: number, currency: string) => formatMoney(value, currency, { minimumFractionDigits: 2, maximumFractionDigits: 6 })

function DraftParties({ item }: { item: DraftItem }) {
  const recipient = item.recipient
  const name = recipient ? recipientDisplayName(recipient) : null
  const note = recipient ? recipientIdentityNote(recipient.identityKind) : null
  const packages = (item.targetPackageNumbers ?? []).map(number => formatPackageLabel(number)).filter(Boolean)
  return <div className="inv-draft-head">
    <section className="inv-draft-party" aria-label="Düzenleyen">
      <h4>Düzenleyen</h4>
      <p className="inv-draft-name">{item.providerName || 'E-Faturam'}</p>
      <p className="inv-draft-muted">Unvan, VKN, vergi dairesi ve adres E-Faturam hesabınızdaki firma bilgilerinden faturaya eklenir.</p>
    </section>
    <section className="inv-draft-doc" aria-label="Fatura Bilgileri">
      <h4>{invoiceDraftTitle(item.invoiceType)}</h4>
      <dl className="inv-draft-meta">
        <Fact label="Senaryo">{invoiceScenarioLabel(item.invoiceType)}</Fact>
        <Fact label="Fatura Tipi">{invoiceTypeCodeLabel(item.invoiceTypeCode)}</Fact>
        {!item.existingInvoiceId && item.issueDate && <Fact label="Düzenleme Tarihi">{formatDate(item.issueDate)}<small>Fatura gönderildiği an tarihlenir.</small></Fact>}
        <Fact label="Sipariş No">#{item.orderNumber}</Fact>
        <Fact label="Sipariş Tarihi">{formatDate(item.orderDate)}</Fact>
        <Fact label="Platform">{item.platformName}</Fact>
        {packages.length > 0 && <Fact label="Paket No">{packages.join(', ')}</Fact>}
      </dl>
    </section>
    {recipient && <section className="inv-draft-party is-buyer" aria-label="Alıcı">
      <h4>Sayın</h4>
      {/* A person's name and surname go to the invoice as two fields, split by the server: each on its own line, so a wrong split shows. */}
      {name && isPersonRecipient(recipient) ? <dl className="inv-draft-person">
        <div><dt>Ad</dt><dd className="inv-draft-name">{personName(recipient.firstName) || '—'}<BuyerTypeTag buyerType={recipient.buyerType} /></dd></div>
        <div><dt>Soyad</dt><dd className="inv-draft-name">{personName(recipient.surname) || '—'}</dd></div>
      </dl> : <p className="inv-draft-name">{name ?? 'Ad bilgisi yok'}<BuyerTypeTag buyerType={recipient.buyerType} /></p>}
      {recipientAddressLines(recipient).map((line, index) => <p key={`${index}-${line}`} className="inv-draft-address">{line}</p>)}
      <dl className="inv-draft-meta">
        <Fact label={recipientIdentityLabel(recipient.identityKind)}>{recipient.identityNumber || 'Yok'}{note && <small>{note}</small>}</Fact>
        {recipient.taxOffice && <Fact label="Vergi Dairesi">{recipient.taxOffice}</Fact>}
        <Fact label="e-Fatura" wide>{recipientTaxpayerText(recipient.taxpayerStatus)}{item.targetAlias && <small>Etiket: {item.targetAlias}</small>}{recipient.taxpayerTitle && <small>GİB Unvanı: {recipient.taxpayerTitle}</small>}</Fact>
      </dl>
    </section>}
  </div>
}

const draftColumns = ['Sıra', 'Mal / Hizmet', 'Miktar', 'Birim Fiyat', 'İskonto', 'KDV Oranı', 'KDV Tutarı', 'Mal Hizmet Tutarı']

// The product's photo by its stock code: the CDN's small copy first (~10 KB instead of the ~145 KB full photo), then the original.
function DraftLineImage({ sku, name }: { sku: string | null; name: string }) {
  const sources = useMemo(() => [...new Set(productImageFallbackUrls([sku], null, name).flatMap(url => [productImageThumbnailLookup(url), url]))], [sku, name])
  const [index, setIndex] = useState(0)
  useEffect(() => setIndex(0), [sources])
  const src = sources[index]
  return <span className="inv-draft-thumb">{src
    ? <img src={src} alt={`${name} görseli`} loading="lazy" decoding="async" referrerPolicy="no-referrer" onError={() => setIndex(current => current + 1)} />
    : <UiIcon name="image" size={16} />}</span>
}

function DraftLines({ item }: { item: DraftItem }) {
  const money = (value: number | null | undefined) => formatMoney(value, item.currency)
  return <div className="inv-draft-lines-wrap">
    <table className="inv-draft-lines" aria-label={`Sipariş ${item.orderNumber} fatura kalemleri`}>
      <thead><tr>{draftColumns.map(column => <th scope="col" key={column}>{column}</th>)}</tr></thead>
      <tbody>{item.lines.map((line, index) => <tr key={`${line.sku ?? line.description}-${index}`}>
        <td data-l="Sıra">{index + 1}</td>
        <td data-l="Mal / Hizmet"><span className="inv-draft-product"><DraftLineImage sku={line.sku} name={line.description} /><span><strong>{line.description}</strong><small>{line.sku || 'Stok kodu yok'}</small></span></span></td>
        <td data-l="Miktar">{line.quantity} {line.unit === 'ADET' ? 'Adet' : line.unit}</td>
        <td data-l="Birim Fiyat">{line.invoiceUnitPrice === null || line.invoiceUnitPrice === undefined ? '—' : unitPrice(line.invoiceUnitPrice, item.currency)}</td>
        <td data-l="İskonto">{money(line.discountAmount)}</td>
        <td data-l="KDV Oranı">%{line.vatRate}</td>
        <td data-l="KDV Tutarı">{money(line.vatAmount)}</td>
        <td data-l="Mal Hizmet Tutarı"><strong>{money(line.taxableAmount)}</strong></td>
      </tr>)}</tbody>
    </table>
  </div>
}

function DraftFoot({ item }: { item: DraftItem }) {
  const totals = item.totals
  const money = (value: number) => formatMoney(value, item.currency)
  return <div className={`inv-draft-foot${totals ? '' : ' is-notes-only'}`}>
    <div className="inv-draft-notes">
      {totals?.amountInWords && <p className="inv-draft-words"><strong>Not:</strong> {totals.amountInWords}</p>}
      {(item.deliveryCarrierName || item.deliverySentAt) && <section aria-label="Gönderim Bilgileri"><h4>Gönderim Bilgileri</h4><dl className="inv-draft-meta">
        {item.deliveryCarrierName && <Fact label="Kargo Firması"><span className="inv-draft-carrier"><CargoProviderIcon value={item.deliveryCarrierName} fallbackText /></span></Fact>}
        {item.deliverySentAt && <Fact label="Gönderim Tarihi">{formatDate(item.deliverySentAt)}{item.deliverySentAtNote && <small>{item.deliverySentAtNote}</small>}</Fact>}
        {formatPackageLabel(item.deliveryPackageNumber) && <Fact label="Gönderi Paketi">{formatPackageLabel(item.deliveryPackageNumber)}</Fact>}
      </dl></section>}
      {item.internetSale && <section aria-label="İnternet Satış Bilgileri"><h4>İnternet Satış Bilgileri</h4><dl className="inv-draft-meta">
        <Fact label="Web Adresi" wide>{item.internetSale.purchaseUrl}</Fact>
        <Fact label="Ödeme Şekli">{paymentMeansLabel(item.internetSale.paymentMeans)}</Fact>
        {item.internetSale.paymentAgentName && <Fact label="Ödeme Aracısı">{item.internetSale.paymentAgentName}</Fact>}
        <Fact label="Ödeme Tarihi">{formatDate(item.internetSale.paymentDate)}</Fact>
      </dl></section>}
    </div>
    {totals && <dl className="inv-draft-totals" aria-label="Fatura toplamları">
      <div><dt>Mal Hizmet Toplam Tutarı</dt><dd>{money(totals.lineExtensionAmount)}</dd></div>
      <div><dt>Toplam İskonto</dt><dd>{money(totals.allowanceTotalAmount)}</dd></div>
      {totals.taxes.map(tax => <div key={tax.vatRate}><dt>Hesaplanan KDV (%{tax.vatRate})</dt><dd>{money(tax.vatAmount)}</dd></div>)}
      <div><dt>Vergiler Dahil Toplam Tutar</dt><dd>{money(totals.taxInclusiveAmount)}</dd></div>
      <div className="is-payable"><dt>Ödenecek Tutar</dt><dd>{money(totals.payableAmount)}</dd></div>
    </dl>}
  </div>
}

export function InvoiceDraftDocument({ item }: { item: DraftItem }) {
  const stop = item.recipient && !item.existingInvoiceId ? recipientStopText(item.recipient) : null
  return <div className="inv-draft">
    <DraftParties item={item} />
    {stop && <p className="inv-draft-stop" role="alert"><UiIcon name="alert" size={16} /><span><strong>Fatura bu haliyle kesilmez.</strong> {stop}</span></p>}
    <DraftLines item={item} />
    {(item.totals || item.deliveryCarrierName || item.deliverySentAt || item.internetSale) && <DraftFoot item={item} />}
  </div>
}
