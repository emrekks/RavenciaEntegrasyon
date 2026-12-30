import { useLayoutEffect, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { invoiceSendDeniedReason, useCanSendInvoices } from '../../shared/hooks/useCanSendInvoices'
import { UiIcon } from '../../shared/components'
import { invoiceCreationSwitchOffReason, isInvoiceCreationActionVisible, isInvoiceRetryHeldBySwitch } from './invoice-creation-availability'
import { isInvoiceFailureStatus } from './invoice-workspace-status'
import { handSetInvoiceStatusPlatforms, invoiceAwaitsProviderAnswer } from './invoice-copy'
import { useDismissable } from '../../shared/hooks/useDismissable'
import { viewportBottomEdge } from '../../shared/viewport-clamp'
import {
  type InvoiceWorkspace,
  displayInvoiceOrderNumber,
  deliveryUnderReview,
  eArchiveReissueClosedReason,
  hasProviderRefusal,
  providerHoldsInvoiceRecord,
  isBuyerRejectedInvoice,
  buyerRejectedManualDeniedReason,
  buyerRejectedActionTitle,
  isProviderRejectedInvoice
} from './invoice-workspace-model'

export function InvoiceReferenceActionsMenu({ item, canCreateInvoice, canSyncOrder, canRefreshInvoiceStatus, invoiceStatusRefreshing, retryDeliveryPending, deliverySending, deliveryPending, returnMovePending, onCreateInvoice, onRetryDelivery, onSyncOrder, onRefreshInvoiceStatus, onReturnMove, onConfirmNoRemoteInvoice, onUseOldInvoice, onReplaceCancelledInvoice, onReplaceRejectedInvoice, onConfirmDelivered, onAddManualInvoice, onSendManualInvoice, onMarkReviewed, onClearReviewMark }: {
  item: InvoiceWorkspace
  // İncelenecekler: the owner's "Çözüldü Olarak İşaretle" (a mark only) and its undo.
  onMarkReviewed: () => void
  onClearReviewMark: () => void
  canCreateInvoice: boolean
  canSyncOrder: boolean
  canRefreshInvoiceStatus: boolean
  invoiceStatusRefreshing: boolean
  // This row's confirmed Tekrar Gönder is on its way: a second one would queue a second delivery beside it.
  retryDeliveryPending: boolean
  // This row's manual delivery request is on its way (Kuyruğa Alınıyor…); deliveryPending also covers a queued one.
  deliverySending: boolean
  deliveryPending: boolean
  // İadeler: "İadeler'e Taşı" (a returned order without an invoice) and its "Geri Al".
  returnMovePending: boolean
  onReturnMove: (undo: boolean) => void
  onCreateInvoice: () => void
  onRetryDelivery: () => void
  onSyncOrder: () => void
  onRefreshInvoiceStatus: () => void
  onConfirmNoRemoteInvoice: () => void
  onUseOldInvoice: () => void
  onReplaceCancelledInvoice: () => void
  onReplaceRejectedInvoice: () => void
  onConfirmDelivered: () => void
  onAddManualInvoice: () => void
  onSendManualInvoice: () => void
}) {
  const [open, setOpen] = useState(false)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const menuRef = useRef<HTMLDivElement>(null)
  const [position, setPosition] = useState({ left: 8, top: 8, minWidth: 0 })
  // Sending an invoice to the marketplace and overriding the fiscal record are for the owner and administrators.
  const canSend = useCanSendInvoices()
  const hasManualDocument = Boolean(item.manualInvoiceDocumentId)
  const canSendManual = hasManualDocument && item.manualInvoiceDeliveryStatus !== 'CONFIRMED'
  // E-Faturam 105: the buyer rejected the commercial invoice, which E-Faturam holds. Nothing is re-sent and it cannot be
  // cancelled on the portal (only an e-Archive is): no "Tekrar Dene" (the server refuses it, INVOICE_BUYER_REJECTED); the
  // row's reason says the way on (Manuel Fatura Ekle).
  const buyerRejected = isBuyerRejectedInvoice(item)
  const canRetryInvoice = Boolean(item.platformCode !== 'SHOPIFY' && item.invoiceId && isInvoiceFailureStatus(item.invoiceStatus) && isInvoiceCreationActionVisible(item)) && !buyerRejected
  // An issued invoice in the delivery retry (missing document or a failed delivery): "Tekrar Gönder" fetches its
  // document again and delivers it, instead of the preview that would need a stored document.
  const canRetryDelivery = Boolean(item.platformCode !== 'SHOPIFY' && item.invoiceId && item.deliveryRetry && item.deliveryRetry.state !== 'IN_PROGRESS')
  // "İptal ve İade" (owner, 1 Dec 2026): the order needs no invoice; "Fatura Oluştur" opens the preview, which asks
  // "Bu Sipariş İçin Fatura Gerekmiyor" first.
  const invoiceActionAvailable = canCreateInvoice || canRetryInvoice || canRetryDelivery || Boolean(item.noInvoiceDue && item.invoiceCreationEnabled)
  const invoiceActionLabel = canRetryDelivery
    ? 'Tekrar Gönder'
    : canRetryInvoice
      ? item.invoiceStatus === 'FATURA_PLATFORMA_AKTARILMADI' ? 'Platforma Tekrar Gönder' : 'Tekrar Dene'
      : 'Fatura Oluştur'
  const manualDeliveryDisabled = !canSend || deliveryPending || !canSendManual || !item.manualInvoiceIssuedAt
  const manualDeliveryTitle = !canSend
    ? invoiceSendDeniedReason
    : deliveryPending
    ? 'Fatura iletimi zaten sırada.'
    : !hasManualDocument
      ? 'Önce manuel fatura belgesi ekleyin.'
      : item.manualInvoiceDeliveryStatus === 'CONFIRMED'
        ? 'Manuel fatura pazaryerine zaten iletildi.'
        : !item.manualInvoiceIssuedAt
          ? 'Pazaryerine iletmek için fatura tarihi gerekli.'
          : item.manualInvoiceDeliveryErrorCode ?? undefined
  useLayoutEffect(() => {
    if (!open) return
    const updatePosition = () => {
      const trigger = triggerRef.current?.getBoundingClientRect()
      // Layout size: the menu grows in from .92 as it opens (styles/motion.css).
      const menu = menuRef.current
      if (!trigger) return
      const width = Math.max(menu?.offsetWidth || 220, trigger.width)
      const height = menu?.offsetHeight || 150
      const below = trigger.bottom + 5
      // The room under it ends at the phone's bottom dock (viewportBottomEdge), not at the window's edge.
      const top = viewportBottomEdge() - below >= height + 8 || trigger.top <= height + 12
        ? below
        : Math.max(8, trigger.top - height - 5)
      // Left edges aligned with the trigger, kept inside the screen.
      const left = Math.max(8, Math.min(trigger.left, window.innerWidth - width - 8))
      setPosition({ left, top, minWidth: trigger.width })
    }
    const frame = window.requestAnimationFrame(updatePosition)
    window.addEventListener('resize', updatePosition)
    window.addEventListener('scroll', updatePosition, true)
    return () => {
      window.cancelAnimationFrame(frame)
      window.removeEventListener('resize', updatePosition)
      window.removeEventListener('scroll', updatePosition, true)
    }
  }, [open])
  useDismissable(open, [triggerRef, menuRef], () => setOpen(false), { triggerRef })
  return <div className="invoice-reference-actions-menu">
    <button ref={triggerRef} type="button" className="invoice-reference-actions-trigger" aria-haspopup="menu" aria-expanded={open} onClick={() => setOpen(value => !value)}>
      <span>İşlemler</span><UiIcon name="chevronDown" />
    </button>
    {open && createPortal(<div ref={menuRef} className="invoice-reference-actions-popover" role="menu" aria-label={`${displayInvoiceOrderNumber(item.orderNumber)} sipariş işlemleri`} style={{ left: position.left, top: position.top, minWidth: position.minWidth || undefined }}>
      <button data-write type="button" role="menuitem" disabled={!invoiceActionAvailable || canRetryDelivery && (!canSend || retryDeliveryPending)} title={!invoiceActionAvailable ? buyerRejected ? buyerRejectedActionTitle : isInvoiceRetryHeldBySwitch(item) ? invoiceCreationSwitchOffReason : !item.invoiceId && !item.invoiceCreationEnabled && (item.canCreateInvoice || item.noInvoiceDue) ? invoiceCreationSwitchOffReason : 'Bu sipariş için fatura oluşturma şu anda uygun değil.' : canRetryDelivery && !canSend ? invoiceSendDeniedReason : canRetryDelivery && retryDeliveryPending ? 'Yeniden gönderim başlatılıyor.' : undefined} onClick={() => { setOpen(false); if (canRetryDelivery) onRetryDelivery(); else onCreateInvoice() }}><UiIcon name="invoice" size={16} />{invoiceActionLabel}</button>
      {(item.movedToReturns || item.returnChip === 'TAM_IPTAL' || item.returnChip === 'KISMI_IPTAL') && <button data-write type="button" role="menuitem" disabled={!canSend || returnMovePending} title={!canSend ? invoiceSendDeniedReason : item.movedToReturns ? 'Siparişi İadeler’den çıkarıp Fatura Bekliyor listesine geri alır.' : 'Faturası olmayan iade siparişini İadeler listesine taşır; fatura durumunu değiştirmez.'} onClick={() => { setOpen(false); onReturnMove(item.movedToReturns === true) }}><UiIcon name={item.movedToReturns ? 'undo' : 'returns'} size={16} />{item.movedToReturns ? 'Geri Al' : 'İadeler’e Taşı'}</button>}
      {item.platformCode !== 'SHOPIFY' && item.platformCode !== 'TRENDYOL' && <button data-write type="button" role="menuitem" disabled={!canSyncOrder} title={!canSyncOrder ? 'Pazaryeri sipariş bilgileri bulunamadı veya bağlantı etkin değil.' : undefined} onClick={() => { setOpen(false); onSyncOrder() }}><UiIcon name="refresh" size={16} />Sipariş Durumunu Güncelle</button>}
      <button data-write type="button" role="menuitem" disabled={!canRefreshInvoiceStatus || invoiceStatusRefreshing} title={handSetInvoiceStatusPlatforms.has(item.platformCode) ? 'Bu pazaryeri siparişteki faturayı bildirmez; fatura durumunu elle değiştirirsiniz. İptal edilen faturanın yerine yenisi için “Fatura Bekliyor”u seçin.' : canRefreshInvoiceStatus ? 'Fatura durumunu pazaryerinden yeniden okur; hiçbir şey göndermez.' : 'Pazaryeri bağlantısı etkin değil veya sipariş bilgileri eksik.'} onClick={() => { setOpen(false); onRefreshInvoiceStatus() }}><UiIcon name="refresh" size={16} />{invoiceStatusRefreshing ? 'Fatura Durumu Güncelleniyor…' : 'Fatura Durumu Güncelle'}</button>
      {item.platformCode !== 'SHOPIFY' && ['FATURA_ISLENIYOR', 'FATURA_REDDEDILDI', 'FATURA_BELIRSIZ'].includes(item.invoiceStatus ?? '') && !invoiceAwaitsProviderAnswer(item.invoiceStatus, item.invoiceErrorCode) && !providerHoldsInvoiceRecord(item) && !item.invoiceNumber && <button data-write type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : item.invoiceCreationEnabled ? 'Gönderim sonucu belirsizse ve E-Faturam portalında fatura yoksa faturanın güncel önizlemesini açar; fatura siz onaylayınca gönderilir.' : `Yalnız faturanın E-Faturam’da olmadığını kaydeder; hiçbir şey göndermez. ${invoiceCreationSwitchOffReason}`} onClick={() => { setOpen(false); onConfirmNoRemoteInvoice() }}><UiIcon name="refresh" size={16} />{item.invoiceCreationEnabled ? 'Sağlayıcıda Fatura Yok, Yeniden Gönder' : 'Sağlayıcıda Fatura Yok'}</button>}
      {item.canUseOldInvoice && <button data-write type="button" role="menuitem" disabled={!canSend}
        title={!canSend ? invoiceSendDeniedReason : 'Siparişin E-Faturam’daki eski faturasını siparişin faturası yapar; önce farkları gösterir. Yeni fatura kesilmez.'}
        onClick={() => { setOpen(false); onUseOldInvoice() }}><UiIcon name="undo" size={16} />Eski Faturayı Kullan</button>}
      {item.platformCode !== 'SHOPIFY' && item.invoiceId && item.invoiceNumber && ['FATURA_PLATFORMA_AKTARILMADI', 'FATURA_REDDEDILDI', 'FATURA_PLATFORMA_BEKLIYOR'].includes(item.invoiceStatus ?? '') && !buyerRejected && <button data-write type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : "Faturayı pazaryerinin satıcı panelinde gördüyseniz tamamlandı olarak işaretler."} onClick={() => { setOpen(false); onConfirmDelivered() }}><UiIcon name="circleCheck" size={16} />{deliveryUnderReview(item) ? 'İletildi Say' : 'Pazaryerinde Gördüm, Tamamla'}</button>}
      {item.platformCode !== 'SHOPIFY' && item.invoiceId && (['FATURA_PLATFORMA_AKTARILMADI', 'FATURA_KONTROLDE', 'FATURA_INCELEME_GEREKLI'].includes(item.invoiceStatus ?? '') || hasProviderRefusal(item)) && !buyerRejected && <button data-write type="button" role="menuitem"
        disabled={!canSend}
        title={!canSend ? invoiceSendDeniedReason : "Faturayı E-Faturam portalında iptal ettiyseniz bu kaydı kapatır" + (item.invoiceCreationEnabled ? " ve yeni fatura kesmenize izin verir." : ".")}
        onClick={() => { setOpen(false); onReplaceCancelledInvoice() }}><UiIcon name="undo" size={16} />{item.invoiceCreationEnabled ? 'Portalda İptal Ettim, Yeni Fatura Kes' : 'Portalda İptal Ettim'}</button>}
      {item.platformCode !== 'SHOPIFY' && item.invoiceId && isProviderRejectedInvoice(item) && <button data-write type="button" role="menuitem"
        disabled={!canSend || item.invoiceType === 'EARSIVFATURA'}
        title={!canSend ? invoiceSendDeniedReason : item.invoiceType === 'EARSIVFATURA' ? eArchiveReissueClosedReason : 'E-Faturam faturayı hatalı bildirdi. Durum E-Faturam’dan yeniden okunur; hâlâ hatalıysa bu kayıt kapanır' + (item.invoiceCreationEnabled ? ' ve yeni fatura kesebilirsiniz.' : '.')}
        onClick={() => { setOpen(false); onReplaceRejectedInvoice() }}><UiIcon name="undo" size={16} />{item.invoiceCreationEnabled ? 'Sağlayıcı Reddetti, Yeni Fatura Kes' : 'Sağlayıcı Reddetti, Kaydı Kapat'}</button>}
      {item.reviewMark
        ? <button data-write type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : 'Satırı yeniden İncelenecekler’e alır.'} onClick={() => { setOpen(false); onClearReviewMark() }}><UiIcon name="undo" size={16} />İşareti Kaldır</button>
        : item.reviewReason && <button data-write type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : 'Yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam’a bir şey göndermez.'} onClick={() => { setOpen(false); onMarkReviewed() }}><UiIcon name="circleCheck" size={16} />Çözüldü Olarak İşaretle</button>}
      <hr className="invoice-reference-actions-separator" /><button data-write type="button" role="menuitem" disabled={buyerRejected && !canSend} title={buyerRejected && !canSend ? buyerRejectedManualDeniedReason : undefined} onClick={() => { setOpen(false); onAddManualInvoice() }}><UiIcon name="upload" size={16} />{hasManualDocument ? 'Manuel Faturayı Değiştir' : 'Manuel Fatura Ekle'}</button>
      <button data-write type="button" role="menuitem" disabled={manualDeliveryDisabled} title={manualDeliveryDisabled ? manualDeliveryTitle : undefined} onClick={() => { setOpen(false); onSendManualInvoice() }}><UiIcon name="link" size={16} />{deliverySending ? 'Kuyruğa Alınıyor…' : 'Manuel Faturayı Pazaryerine Gönder'}</button>
    </div>, document.body)}
  </div>
}

