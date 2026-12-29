import { useState } from 'react'
import { needsOrderNumberSearch } from './invoice-order-number-search'
import { InvoiceStatusBadge, Modal, UiIcon } from '../../shared/components'
import { PlatformMark } from '../../shared/platform-mark'
import { InvoiceGlyph, invoiceGlyphKind } from '../../shared/ui/invoice-state-glyph'
import { type InvoiceWorkspace, displayInvoiceOrderNumber, invoiceCustomerDisplayName, type ManualConfirmationKind } from './invoice-workspace-model'

// Sentences the closing of a cancelled or refused invoice says with and without a new invoice after it.
const cancelledOnly = 'Portalda iptal edilmemiş bir fatura için bunu yapmayın.'
const readAgain = 'Onaylarsanız faturanın durumu E-Faturam’dan yeniden okunur. Hâlâ hatalı belge (29 veya 405) görünüyorsa bu kayıt kapanır'
const notInPanel = 'Bu bağlantıda fatura oluşturma kapalı olduğu için yenisi panelden kesilemez.'

const manualConfirmationCopy: Record<ManualConfirmationKind, { title: string; confirm: string; tone: 'primary' | 'warn' | 'danger'; note: string }> = {
  delivered: { title: 'Pazaryerinde Gördüm, Tamamla', confirm: 'Faturayı Tamamla', tone: 'primary' as const, note: 'Onaylarsanız fatura tamamlandı olarak işaretlenir ve tekrar gönderilmez.' },
  reviewDelivered: { title: 'İletildi Say', confirm: 'İletildi Say', tone: 'primary' as const, note: 'Onaylarsanız yalnız paneldeki kayıt “iletildi” olarak tamamlanır. Pazaryerine veya E-Faturam’a hiçbir şey gönderilmez.' },
  replace: {
    title: 'Portalda İptal Ettim, Yeni Fatura Kes',
    confirm: 'İptal Edildi, Yeni Fatura Kes',
    tone: 'warn' as const,
    note: `Onaylarsanız bu fatura panelde iptal olarak kapanır ve aynı siparişe yeni fatura kesebilirsiniz. ${cancelledOnly}`
  },
  replaceRejected: {
    title: 'Sağlayıcı Reddetti, Yeni Fatura Kes',
    confirm: 'Kaydı Kapat, Yeni Fatura Kes',
    tone: 'warn' as const,
    note: `${readAgain} ve aynı siparişe yeni fatura kesebilirsiniz; başka bir durumda kayıt değiştirilmez. Yeni fatura ayrıca onayınızla kesilir.`
  },
  noRemote: {
    title: 'Sağlayıcıda Fatura Yok, Yeniden Gönder',
    confirm: 'Fatura Yok, Önizlemeyi Aç',
    tone: 'danger' as const,
    note: 'Onaylarsanız faturanın güncel önizlemesi açılır. Siparişin alıcısı ya da tutarı değiştiyse eski taslak kapanır ve fatura yeni bilgilerle hazırlanır. '
      + 'Siz o önizlemeyi onaylamadan hiçbir şey gönderilmez. Portalda fatura varsa aynı siparişe iki fatura kesilmiş olur, sorumluluğu size aittir.'
  },
  retryDelivery: {
    title: 'Tekrar Gönder',
    confirm: 'Tekrar Gönder',
    tone: 'primary' as const,
    note: 'Yeni fatura kesilmez. Kesilmiş faturanın belgesi gerekirse E-Faturam’dan yeniden alınır ve pazaryerine iletilir; pazaryerine ulaşmış olabilecek bir iletim tekrar gönderilmez.'
  },
}

// The same for an order whose new invoice is not issued in the panel (its connection's switch off): only the record closes.
const closeOnlyCopy: Partial<typeof manualConfirmationCopy> = {
  noRemote: {
    title: 'Sağlayıcıda Fatura Yok', confirm: 'Fatura Yok, Kaydet', tone: 'danger' as const,
    note: `Onaylarsanız yalnız faturanın E-Faturam’da olmadığı kaydedilir; hiçbir şey gönderilmez. ${notInPanel} Portalda fatura varsa onaylamayın.`
  },
  replace: {
    title: 'Portalda İptal Ettim', confirm: 'İptal Edildi, Kaydı Kapat', tone: 'warn' as const,
    note: `Onaylarsanız bu fatura panelde iptal olarak kapanır. ${notInPanel} ${cancelledOnly}`
  },
  replaceRejected: {
    title: 'Sağlayıcı Reddetti, Kaydı Kapat', confirm: 'Kaydı Kapat', tone: 'warn' as const,
    note: `${readAgain}; başka bir durumda kayıt değiştirilmez. ${notInPanel}`
  }
}

// The manual invoice confirmations, formerly browser dialogs: the order, the invoice and what the choice does.
export function InvoiceManualConfirmationModal({ kind, item, orderNumberSearch = false, onCancel, onConfirm }: { kind: ManualConfirmationKind; item: InvoiceWorkspace; orderNumberSearch?: boolean; onCancel: () => void; onConfirm: () => void }) {
  const copy = (item.invoiceCreationEnabled ? undefined : closeOnlyCopy[kind]) ?? manualConfirmationCopy[kind]
  const searchRequired = kind === 'noRemote' && (orderNumberSearch || needsOrderNumberSearch(item))
  const [searched, setSearched] = useState(false)
  const orderNumber = displayInvoiceOrderNumber(item.orderNumber)
  const description = kind === 'reviewDelivered'
    ? `${orderNumber} siparişinde pazaryerinde görünen fatura ${item.invoiceNumber ?? 'bu fatura'} mı? Pazaryeri satıcı panelinde kontrol ettiyseniz iletildi sayın.`
    : kind === 'delivered'
    ? `${orderNumber} siparişinde ${item.invoiceNumber ?? 'mevcut'} numaralı faturayı pazaryerinin satıcı panelinde gördünüz mü?`
    : kind === 'replace'
      ? `${orderNumber} için ${item.invoiceNumber ?? 'mevcut'} numaralı faturayı E-Faturam portalında iptal ettiniz mi?`
      : kind === 'replaceRejected'
        ? `E-Faturam ${orderNumber} siparişinin ${item.invoiceNumber ?? 'mevcut'} numaralı faturasını hatalı belge olarak bildirdi. ${
          item.invoiceCreationEnabled ? 'Bu kayıt kapatılıp siparişe yeni fatura kesilmesi açılsın mı?' : 'Bu kayıt kapatılsın mı?'}`
      : kind === 'retryDelivery'
        ? `${orderNumber} siparişinin ${item.invoiceNumber ?? 'kesilmiş'} numaralı faturası pazaryerine şimdi yeniden iletilsin mi?`
        : searchRequired
          ? `Panel bu bağlantıda faturanın kesilip kesilmediğini E-Faturam’dan okuyamıyor; yalnız sizin kontrolünüze güvenir. E-Faturam portalında ${orderNumber} sipariş numarasıyla arayıp fatura olmadığını gördünüz mü?`
          : `${orderNumber} için E-Faturam portalında fatura olmadığını doğruladınız mı?`
  return <Modal open
    title={
    copy.title
  }
    description={
    description
  }
    className="invoice-confirm-modal"
    onClose={
    onCancel
  }
    footer={
    <>
      <button type="button" className="secondary" onClick={onCancel}>Vazgeç</button>
      <button type="button" className={copy.tone === 'danger' ? 'destructive' : 'primary'} disabled={kind === 'noRemote' && !searched} onClick={onConfirm}>{copy.confirm}</button>
    </>
  }>
    <div className="invoice-confirm-order">
      <PlatformMark code={item.platformCode} name={item.platformDisplayName} />
      <span><strong>{orderNumber}</strong><small>{invoiceCustomerDisplayName(item)}{item.invoiceNumber ? `, ${item.invoiceNumber}` : ''}</small></span>
      <InvoiceStatusBadge icon={<InvoiceGlyph kind={invoiceGlyphKind(item.invoiceStatus)} />} status={item.invoiceStatus} />
    </div>
    <p className={`invoice-confirm-note is-${copy.tone}`}><UiIcon name="alert" />{copy.note}</p>
    {kind === 'noRemote' && <label className="check"><input type="checkbox" checked={searched} onChange={event => setSearched(event.target.checked)} />{' '}
      {searchRequired ? `E-Faturam portalında ${orderNumber} sipariş numarasıyla aradım, fatura yok.` : 'E-Faturam’da baktım, bu fatura kesilmemiş.'}</label>}
  </Modal>
}
