import type { ApiAnswer } from '../../shared/api/api-answer'
import { cardCountText } from '../../shared/metric-value'
import { useMetricSource } from '../marketplace/use-metric-source'
import { useCallback, useEffect, useLayoutEffect, useRef, useState, type MouseEvent as ReactMouseEvent } from 'react'
import { needsOrderNumberSearch } from './invoice-order-number-search'
import { platformDisplayNames } from '../../shared/platform-names'
import { copyText } from '../../shared/copy-text'
import { createPortal } from 'react-dom'
import { Link, useParams, useSearchParams } from 'react-router'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../shared/api'
import { cursorPageParams } from '../../shared/api/paging'
import { readUrlList, readUrlNumber, readUrlText, useChangeEffect, useListUrlSync } from '../../shared/list-url-state'
import { useListSelection } from '../../shared/list/useListSelection'
import { newIdempotencyKey } from '../../shared/idempotency'
import { invoiceSendDeniedReason, useCanSendInvoices } from '../../shared/hooks/useCanSendInvoices'
import { ValueBadge } from '../../shared/components/ValueBadge'
import { handSetInvoiceStatus, handSetInvoiceStatusNote, setManualInvoiceStatus } from './manual-invoice-status'
import { ShopifyInvoiceStatusDialog } from './ShopifyInvoiceStatusDialog'
import { invoiceDueText } from './invoice-due-text'
import { invoicePreviewNotice } from './invoice-preview-notice'
import { Busy, CardBackgroundIcon, CargoProviderIcon, cargoFilterOptions, CountUp, ErrorBox, InvoiceStatusBadge, Modal, Pager, StickyActionBar, TitleHint, useBackTarget, useDockHost, UiIcon, DialogSurface } from '../../shared/components'
import { buyerRejectedInvoiceStatus, fullyCancelledNoInvoiceStatus, fullyReturnedNoInvoiceStatus, invoiceStatusLabel, statusLabel } from '../../shared/status-labels'
import { appendNotification, notificationError, notificationLinks, notificationPlatformName, type NotificationContext } from '../../shared/notifications'
import { useJobOutcomeNotice } from '../../shared/job-outcome-notice'
import { NoticeToast } from '../../shared/components/NoticeToast'
import { resolveInvoiceTab } from '../../shared/dashboard-operational-links'
import { PlatformMark } from '../../shared/platform-mark'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { platformLogoSource } from '../../shared/platform-logos'
import { PlatformFilter } from '../../shared/PlatformFilter'
import { DateRangePicker } from '../../shared/DateRangePicker'
import { invoiceProviderForEnvironment, isInvoiceCreationActionVisible, isInvoiceCreationAvailable } from './invoice-creation-availability'
import { allInvoiceSortValues, InvoiceSortSelect, invoiceSortForTab } from './InvoiceSortSelect'
import { initialSort, rememberPageSize, rememberSort, storedPageSize } from '../../shared/sticky-sort'
import { PanelSelect, PanelSelectList } from '../../shared/PanelSelect'
import './invoice-filter-card.css'
import { InvoiceWorkspacePreviewModal, type InvoicePreviewTarget } from './InvoiceWorkspacePreviewModal'
import { InvoiceReviewMarkModal, ReviewMarkLine, ReviewReasonLine, useClearReviewMarks } from './InvoiceReviewMark'
import { invoiceReferenceMarketplaceHref, platformInvoiceLinkUnavailable, safeInvoiceReferenceUrl } from './invoice-reference-document-link'
import { marketplacePlatformOptions } from '../marketplace/marketplace-platform-support'
import { formatPackageLabel } from '../../shared/package-label'
import { RrAnchor, RrColumnPop, RrFilterCard, RrIcon, RrImagePreview, RrPageSize } from '../../shared/ui/rr-components'
import { waitForReferenceSyncJobs } from '../marketplace/reference-value-sync'
import { ReturnPlatformPop } from '../marketplace/shared'
import './invoice-detail-ui.css'
import './manual-invoice-document.css'
import './invoices-responsive.css'
import './invoices-sade.css'
import { InvoiceGlyph, StatusRing, type InvoiceGlyphKind, badgeGlyphKind, invoiceGlyphKind, invoiceStatusProgress, orderStatusProgress } from '../../shared/ui/invoice-state-glyph'
import { invoiceFailureGuidance, invoiceFailureReason } from './invoice-failure-reasons'
import { ViewTabsWithMore, viewTabLabel } from '../../shared/view-tabs'
import { PendingRows, useProgressiveRows } from '../../shared/progressive-rows'
import { useTabSlide } from '../../shared/tab-slide'
import { formatDate, formatDateTime, formatIstanbul, fromDateTimeLocal, istanbulDayBoundary, toDateTimeLocal } from '../../shared/format-date'
import { formatMoney } from '../../shared/format-money'
import { InvoiceLinkRevocationPanel } from './InvoiceLinkRevocationPanel'
import { invoiceWorkspaceStatus, isInvoiceFailureStatus } from './invoice-workspace-status'
import { adjustmentRequiredStatus, invoiceCancellationWarning, handSetInvoiceStatusPlatforms, platformInvoiceCheckAvailable, platformInvoiceCheckUnavailableReason, invoiceAwaitsProviderAnswer, invoiceDeliveryRetryDetail, invoiceDeliveryRetryText, invoiceDetailActionLabel, invoiceErrorText, invoiceReopenNote, localValidationNotice, manualDeliveryIdempotencyKey, providerAnswerAwaitedStatus, sendInvoiceDocumentUpload, returnedLineText, saleReturnTitle, type SaleReturnScope } from './invoice-copy'
import { cancelledLineText, cancelledTab, invoiceStatusFilterOptionLabel, returnChipLabel, returnsTab, reviewTab } from './invoice-review-copy'
import { isLinkRevocationStatus, linkRevocationStatusLabel } from './invoice-link-revocation'
import { useDismissable } from '../../shared/hooks/useDismissable'
import { viewportBottomEdge } from '../../shared/viewport-clamp'
import { unknownCount } from '../../shared/tab-counts'
import { personName } from '../../shared/person-name'
import { ListEmptyState } from '../../shared/components/EmptyState'
import { connectionQueries, invoiceCopies, queryKeys } from '../../shared/api/query-keys'
// Platforms whose invoice state is kept by hand (the API server's ManualInvoiceStatusPlatforms): Shopify has no invoice
// of its own; N11, PttAVM and Pazarama report only invoices sent through their API, not ones uploaded in their panel.
const manualInvoiceStatusPlatforms = new Set(['SHOPIFY', 'N11', 'PTTAVM', 'PAZARAMA'])

type InvoiceWorkspaceAnswer = ApiAnswer<'getInvoiceWorkspacePage'>
// CONTRACT: the API declares saleReturnScope as a string; InvoicingBillingService.WorkspaceSaleReturn writes FULL or PARTIAL.
type InvoiceWorkspace = Omit<InvoiceWorkspaceAnswer['items'][number], 'saleReturnScope'> & { saleReturnScope: SaleReturnScope | null }
type InvoiceWorkspacePage = Omit<InvoiceWorkspaceAnswer, 'items'> & { items: InvoiceWorkspace[] }
type InvoiceDetail = ApiAnswer<'getInvoicesById'>
type Connection = ApiAnswer<'getConnections'>['items'][number]
type InvoiceNoticeKind = 'success' | 'error' | 'info' | 'warning' | 'pending'
// The order an invoice notice is about, with its marketplace and store; a failure keeps the server's code.
function invoiceOrderContext(item: Pick<InvoiceWorkspace, 'orderNumber' | 'platformCode' | 'marketplaceConnectionId'>, title: string, operation: string, reason?: unknown): NotificationContext {
  return { title, operation, platformCode: item.platformCode, connectionId: item.marketplaceConnectionId ?? undefined, code: reason === undefined ? undefined : notificationError(reason, '').code, subject: { kind: 'order', id: item.orderNumber, label: `#${item.orderNumber}`, href: notificationLinks.order(item.orderNumber) } }
}
const invoiceCreationDisabledHelp = 'Fatura oluşturmak için Entegrasyonlar > bu bağlantı ayarlarından “Fatura oluşturma” seçeneğini açın.'

function displayInvoiceOrderNumber(value: string) { return `#${value.trim().replace(/^#+/, '') || '—'}` }

function InvoiceOrderNumber({ item }: { item: InvoiceWorkspace }) {
  const [copied, setCopied] = useState(false)
  async function copyOrderNumber() {
    if (!await copyText(item.orderNumber)) { setCopied(false); return }
    setCopied(true)
    window.setTimeout(() => setCopied(false), 1400)
  }
  const tooltipId = `invoice-order-copy-tooltip-${item.packageId}`
  // eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-noninteractive-element-interactions -- touch shortcut on phones (tap the number to copy); the row actions serve keyboards
  return <span className="order-number invoice-order-number"><strong onClick={event => { if (window.matchMedia('(max-width: 760px)').matches) { event.stopPropagation(); void copyOrderNumber() } }}>{displayInvoiceOrderNumber(item.orderNumber)}</strong><button type="button" className="order-number-copy" onClick={copyOrderNumber} aria-label={copied ? `Sipariş numarası ${item.orderNumber} kopyalandı` : `Sipariş numarası ${item.orderNumber} kopyala`} aria-describedby={tooltipId}><UiIcon name="copy" /><span id={tooltipId} className={`order-copy-tooltip${copied ? ' is-copied' : ''}`} role="status" aria-live="polite" aria-hidden={!copied}>{copied ? 'Kopyalandı' : 'Kopyala'}</span></button></span>
}
function invoiceCustomerDisplayName(item: Pick<InvoiceWorkspace, 'customerName' | 'cargoTrackingNumber'>) {
  const name = item.customerName.trim()
  const trackingNumber = item.cargoTrackingNumber?.trim()
  if (!trackingNumber || !name.toLocaleLowerCase('tr-TR').endsWith(trackingNumber.toLocaleLowerCase('tr-TR'))) return personName(name) || '—'
  return personName(name.slice(0, -trackingNumber.length).replace(/[\s·,;:-]+$/u, '').trim()) || '—'
}
function manualInvoiceDeliveryLabel(status: string | null) {
  switch (status) {
    case 'CONFIRMED': return 'Pazaryerinde doğrulandı'
    case 'QUEUED': return 'Platforma iletim sırada'
    case 'STARTED': return 'Platforma iletiliyor'
    case 'UNKNOWN': return 'Sonuç doğrulanıyor'
    case 'MANUAL_REVIEW': return 'İnceleme gerekli'
    case 'RETRYABLE_FAILURE': return 'Güvenli tekrar bekliyor'
    case 'FAILED': return 'İletim başarısız'
    default: return 'Henüz iletilmedi'
  }
}
function manualInvoiceDeliveryActionLabel(status: string | null) {
  if (status === 'UNKNOWN' || status === 'STARTED') return 'Sonucu Denetle'
  if (status === 'MANUAL_REVIEW') return 'Pazaryeri Durumunu Denetle'
  if (status) return 'Kontrol Et ve Tekrar İlet'
  return 'Platforma İlet'
}

function InvoiceProductSummary({ item }: { item: InvoiceWorkspace }) {
  const triggerRef = useRef<HTMLButtonElement>(null)
  const tooltipRef = useRef<HTMLDivElement>(null)
  const [open, setOpen] = useState(false)
  const [position, setPosition] = useState({ left: 16, top: 16 })
  const tooltipId = `invoice-products-${item.packageId}`
  useDismissable(open, [triggerRef, tooltipRef], () => setOpen(false))

  useLayoutEffect(() => {
    if (!open) return
    const updatePosition = () => {
      const trigger = triggerRef.current?.getBoundingClientRect()
      // The layout size, not the drawn one: the list grows in from .92 as it opens, and a size read mid-animation
      // would place it too far right on a phone.
      const tooltip = tooltipRef.current
      if (!trigger) return
      const width = tooltip?.offsetWidth || Math.min(340, window.innerWidth - 32)
      const height = tooltip?.offsetHeight || 120
      const below = trigger.bottom + 8
      // The room under it ends at the phone's bottom dock, not at the window's edge.
      const top = viewportBottomEdge() - below >= height + 12 || trigger.top <= height + 20
        ? below
        : Math.max(12, trigger.top - height - 8)
      const left = Math.min(Math.max(16, trigger.left), Math.max(16, window.innerWidth - width - 16))
      setPosition({ left, top })
    }
    const frame = window.requestAnimationFrame(updatePosition)
    window.addEventListener('resize', updatePosition)
    window.addEventListener('scroll', updatePosition, true)
    return () => {
      window.cancelAnimationFrame(frame)
      window.removeEventListener('resize', updatePosition)
      window.removeEventListener('scroll', updatePosition, true)
    }
  }, [open, item.lines])

  return <>
    {/* The product list opens on a click (not on hover) and closes on the next click, outside or with Escape. */}
    <button ref={triggerRef} type="button" className="invoice-reference-product-summary" aria-expanded={open} aria-controls={tooltipId} onClick={event => { event.stopPropagation(); setOpen(value => !value) }}>
      <small>{item.productCount} adet · {item.lines?.length ?? 1} çeşit</small><UiIcon name="chevronDown" size={12} />
    </button>
    {open && createPortal(<div ref={tooltipRef} className="invoice-reference-product-tooltip invoice-reference-product-tooltip-portal" id={tooltipId} role="dialog" aria-label="Paketteki ürünler" style={{ left: position.left, top: position.top }}>
      {item.lines?.length ? item.lines.map((line, index) => <article key={`${line.sku}-${index}`} className={line.quantity <= 0 && (line.cancelledQuantity ?? 0) > 0 ? 'invoice-line-cancelled' : undefined}>{line.imageUrl || (index === 0 ? item.primaryImageUrl : null) ? <img src={line.imageUrl || (index === 0 ? item.primaryImageUrl ?? undefined : undefined)} alt="" /> : <span className="invoice-reference-product-image-placeholder"><UiIcon name="image" size={18} /></span>}<span><strong>{line.description || line.sku || 'Ürün'}</strong><small>{cancelledLineText(line) ?? `${line.quantity} adet · Birim ${formatMoney(line.unitPrice, item.currency)}`}</small>{returnedLineText(line) && <small className="invoice-line-returned">{returnedLineText(line)}</small>}<small>Stok Kodu: {line.sku || '—'} · Barkod: {line.barcode || '—'}</small></span></article>) : <p>Sipariş ürün ayrıntısı bu kayıtta bulunmuyor.</p>}
    </div>, document.body)}
  </>
}

async function uploadManualInvoiceDocument(item: InvoiceWorkspace, file: File | null, invoiceUrl: string, invoiceNumber: string, issuedAt: string) {
  if (file && file.size > 10 * 1024 * 1024) throw new Error('Fatura dosyası en fazla 10 MB olabilir.')
  if (file && !/\.pdf$/i.test(file.name)) throw new Error('Yalnız PDF dosyası yükleyebilirsiniz.')
  if (Boolean(file) === Boolean(invoiceUrl.trim())) throw new Error('PDF dosyası veya HTTPS fatura bağlantısından yalnızca birini girin.')
  if (!issuedAt) throw new Error('Fatura tarihi gereklidir.')
  const form = new FormData()
  form.append('orderId', item.orderId)
  form.append('invoiceUrl', invoiceUrl.trim())
  form.append('invoiceNumber', invoiceNumber.trim())
  form.append('issuedAt', fromDateTimeLocal(issuedAt))
  if (file) form.append('file', file)
  await hubApi('/invoice-workspace/manual-documents', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(`manual-invoice-document:${item.orderId}`) }, body: form })
}
const interactiveRowTargets = 'button, a, input, select, textarea, label, .invoice-order-number'
function isPhoneViewport() { return window.matchMedia('(max-width: 760px)').matches }
function requiresInvoiceAction(item: InvoiceWorkspace) { return item.canCreateInvoice || item.invoiceStatus === 'FATURA_REDDEDILDI' }
function Badge({ value, tone, label }: { value: string; tone?: 'good' | 'warn' | 'neutral'; label?: string }) { const normalized = value.trim().toUpperCase(); const resolvedTone = tone ?? (['READY', 'ACCEPTED', 'COMPLETED', 'ACTIVE', 'SUPPORTED', 'CANCELLED', 'DELIVERED', 'SUCCESS', 'CONFIRMED'].includes(normalized) ? 'good' : ['UNKNOWN_RESULT', 'VALIDATION_FAILED', 'MANUAL_REVIEW', 'UNAPPROVED', 'UNKNOWN', 'CANCELLATION_PENDING', 'FAILED', 'RETRYABLE_FAILURE', 'MARKETPLACE_FAILED'].includes(normalized) ? 'warn' : 'neutral'); return <ValueBadge value={value} tone={resolvedTone} label={label} icon={<InvoiceGlyph kind={badgeGlyphKind(value, resolvedTone)} />} /> }
// Detail line under the status rings of the table (proposal M): how long it has waited, which invoice it got. The carrier is not repeated here; the Kargo column shows it.
function orderRingDetail(item: InvoiceWorkspace, kind: InvoiceGlyphKind) {
  if (kind === 'packing') return 'Paketleniyor'
  if (kind === 'done') return item.deliveredAt ? `Teslim: ${formatDate(item.deliveredAt)}` : undefined
  if (kind === 'cancelled') return 'Sipariş kapandı'
  return undefined
}
function invoiceRingDetail(item: InvoiceWorkspace, kind: InvoiceGlyphKind, failed: boolean) {
  if (failed) return invoiceFailureReason(item.invoiceErrorCode ?? null)
  if (kind === 'waiting') return item.invoiceDueAt ? invoiceDueText(item.invoiceDueAt).text : undefined
  if (kind === 'sending') return 'Yanıt bekleniyor'
  if (kind === 'done') return item.invoiceNumber || item.manualInvoiceNumber || 'Pazaryerinde'
  if (kind === 'cancelled') return item.invoiceStatus === fullyReturnedNoInvoiceStatus ? 'Tüm Ürünler İade Edildi' : item.invoiceStatus === fullyCancelledNoInvoiceStatus ? 'Tüm Ürünler İptal Edildi' : 'İptal Edildi'
  if (!item.invoiceId && item.invoiceStatus === 'FATURA_BILINMIYOR') return 'Pazaryeri bildirmiyor'
  if (!item.invoiceId && item.invoiceStatus === 'FATURA_DOGRULANAMADI') return 'Panelde yüklediyseniz işaretleyin'
  return undefined
}
function invoiceDeliveryLabel(status: string | null | undefined) {
  if (!status) return 'Platforma aktarım başlatılmadı'
  return ({ STARTED: 'Aktarım başlatıldı', SUBMITTED: 'Platforma gönderildi', CONFIRMATION_RETRYABLE: 'Platform doğrulaması bekleniyor', CONFIRMED: 'Platformda doğrulandı', RETRYABLE_FAILURE: 'Yeniden denenecek', FAILED: 'Platform aktarımı başarısız', UNKNOWN: 'Aktarım sonucu bekleniyor', REVOKED: 'Platformdaki fatura kaldırıldı', REVIEW_REQUIRED: 'Platformdaki fatura kontrol edilmeli', REVOCATION_REQUIRED: 'İptal edilen faturanın bağlantısı pazaryerinden kaldırılmalı', REVOCATION_STARTED: 'İptal edilen faturanın bağlantısı kaldırılıyor', REVOCATION_UNKNOWN: 'Bağlantı kaldırma sonucu bekleniyor', LINK_REMOVED: 'İptal edilen faturanın bağlantısı kaldırıldı' } as Record<string, string>)[status] ?? statusLabel(status)
}
function invoiceDeliveryTone(status: string | null | undefined): 'good' | 'warn' | 'neutral' {
  if (status === 'CONFIRMED') return 'good'
  if (status) return 'warn'
  return 'neutral'
}
function normalizeAddressText(value: string) { return value.toLocaleLowerCase('tr-TR').replace(/\s+/g, ' ').trim() }
function addressLines(value: string | null | undefined) {
  if (!value) return []
  try {
    const parsed = JSON.parse(value) as unknown
    const labels: Record<string, string> = {
      fulladdress: 'Adres', address: 'Adres', addressline1: 'Adres satırı', addressline2: 'Adres satırı', address1: 'Adres satırı', address2: 'Adres satırı', address_line_1: 'Adres satırı', address_line_2: 'Adres satırı', street: 'Cadde / sokak',
      neighborhood: 'Mahalle', neighbourhood: 'Mahalle', neighborhoodname: 'Mahalle', district: 'İlçe', districtname: 'İlçe',
      city: 'İl', cityname: 'İl', province: 'İl', provincename: 'İl', state: 'İl', postalcode: 'Posta kodu', postal_code: 'Posta kodu', zipcode: 'Posta kodu', zip: 'Posta kodu', postcode: 'Posta kodu',
      country: 'Ülke', countryname: 'Ülke', phone: 'Telefon'
    }
    const values: Array<{ label: string; value: string }> = []
    const visit = (node: unknown) => {
      if (typeof node !== 'object' || node === null) return
      if (Array.isArray(node)) { node.forEach(visit); return }
      const record = node as Record<string, unknown>
      Object.entries(record).forEach(([key, item]) => {
        const label = labels[key.toLocaleLowerCase('en-US')]
        if (!label || typeof item !== 'string' || !item.trim()) return
        const value = item.trim()
        // The same street text often arrives twice, once as a line and once inside the full address; show it once.
        const normalized = normalizeAddressText(value)
        const streetLabel = ['Adres', 'Adres satırı', 'Cadde / sokak'].includes(label)
        if (values.some(line => line.value === value || (streetLabel && ['Adres', 'Adres satırı', 'Cadde / sokak'].includes(line.label) && (normalizeAddressText(line.value).includes(normalized) || normalized.includes(normalizeAddressText(line.value)))))) return
        values.push({ label, value })
      })
      Object.values(record).forEach(child => { if (typeof child === 'object') visit(child) })
    }
    visit(parsed)
    return values.slice(0, 8)
  } catch { return [] }
}

function InvoiceDetailLineImage({ url, title }: { url: string; title: string }) {
  const [previewOpen, setPreviewOpen] = useState(false)
  return <>
    <button type="button" className="invoice-detail-line-media invoice-detail-line-image-button" onClick={() => setPreviewOpen(true)} aria-label={`${title} görselini büyüt`} title="Büyütmek için tıklayın">
      <img src={url} alt="" loading="lazy" decoding="async" />
    </button>
    {previewOpen && <RrImagePreview title={title} sources={[url]} onClose={() => setPreviewOpen(false)} />}
  </>
}

function InvoiceReferenceActionsMenu({ item, canCreateInvoice, canSyncOrder, canRefreshInvoiceStatus, invoiceStatusRefreshing, retryDeliveryPending, deliverySending, deliveryPending, returnMovePending, onCreateInvoice, onRetryDelivery, onSyncOrder, onRefreshInvoiceStatus, onReturnMove, onConfirmNoRemoteInvoice, onReplaceCancelledInvoice, onReplaceRejectedInvoice, onConfirmDelivered, onAddManualInvoice, onSendManualInvoice, onMarkReviewed, onClearReviewMark }: {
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
  const invoiceActionAvailable = canCreateInvoice || canRetryInvoice || canRetryDelivery || Boolean(item.noInvoiceDue)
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
      <button type="button" role="menuitem" disabled={!invoiceActionAvailable || canRetryDelivery && (!canSend || retryDeliveryPending)} title={!invoiceActionAvailable ? buyerRejected ? buyerRejectedActionTitle : 'Bu sipariş için fatura oluşturma şu anda uygun değil.' : canRetryDelivery && !canSend ? invoiceSendDeniedReason : canRetryDelivery && retryDeliveryPending ? 'Yeniden gönderim başlatılıyor.' : undefined} onClick={() => { setOpen(false); if (canRetryDelivery) onRetryDelivery(); else onCreateInvoice() }}><UiIcon name="invoice" size={16} />{invoiceActionLabel}</button>
      {(item.movedToReturns || item.returnChip === 'TAM_IPTAL' || item.returnChip === 'KISMI_IPTAL') && <button type="button" role="menuitem" disabled={!canSend || returnMovePending} title={!canSend ? invoiceSendDeniedReason : item.movedToReturns ? 'Siparişi İadeler’den çıkarıp Fatura Bekliyor listesine geri alır.' : 'Faturası olmayan iade siparişini İadeler listesine taşır; fatura durumunu değiştirmez.'} onClick={() => { setOpen(false); onReturnMove(item.movedToReturns === true) }}><UiIcon name={item.movedToReturns ? 'undo' : 'returns'} size={16} />{item.movedToReturns ? 'Geri Al' : 'İadeler’e Taşı'}</button>}
      {item.platformCode !== 'SHOPIFY' && item.platformCode !== 'TRENDYOL' && <button type="button" role="menuitem" disabled={!canSyncOrder} title={!canSyncOrder ? 'Pazaryeri sipariş bilgileri bulunamadı veya bağlantı etkin değil.' : undefined} onClick={() => { setOpen(false); onSyncOrder() }}><UiIcon name="refresh" size={16} />Sipariş Durumunu Güncelle</button>}
      <button type="button" role="menuitem" disabled={!canRefreshInvoiceStatus || invoiceStatusRefreshing} title={handSetInvoiceStatusPlatforms.has(item.platformCode) ? 'Bu pazaryeri siparişteki faturayı bildirmez; fatura durumunu elle değiştirirsiniz. İptal edilen faturanın yerine yenisi için “Fatura Bekliyor”u seçin.' : canRefreshInvoiceStatus ? 'Fatura durumunu pazaryerinden yeniden okur; hiçbir şey göndermez.' : 'Pazaryeri bağlantısı etkin değil veya sipariş bilgileri eksik.'} onClick={() => { setOpen(false); onRefreshInvoiceStatus() }}><UiIcon name="refresh" size={16} />{invoiceStatusRefreshing ? 'Fatura Durumu Güncelleniyor…' : 'Fatura Durumu Güncelle'}</button>
      {item.platformCode !== 'SHOPIFY' && ['FATURA_ISLENIYOR', 'FATURA_REDDEDILDI', 'FATURA_BELIRSIZ'].includes(item.invoiceStatus ?? '') && !invoiceAwaitsProviderAnswer(item.invoiceStatus, item.invoiceErrorCode) && !providerHoldsInvoiceRecord(item) && <button type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : "Gönderim sonucu kaybolmuş ve sağlayıcı portalında fatura görünmüyorsa yeniden gönderimi açar."} onClick={() => { setOpen(false); onConfirmNoRemoteInvoice() }}><UiIcon name="refresh" size={16} />Sağlayıcıda Fatura Yok, Yeniden Gönder</button>}
      {item.platformCode !== 'SHOPIFY' && item.invoiceId && item.invoiceNumber && ['FATURA_PLATFORMA_AKTARILMADI', 'FATURA_REDDEDILDI', 'FATURA_PLATFORMA_BEKLIYOR'].includes(item.invoiceStatus ?? '') && !buyerRejected && <button type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : "Faturayı pazaryerinin satıcı panelinde gördüyseniz tamamlandı olarak işaretler."} onClick={() => { setOpen(false); onConfirmDelivered() }}><UiIcon name="circleCheck" size={16} />{deliveryUnderReview(item) ? 'İletildi Say' : 'Pazaryerinde Gördüm, Tamamla'}</button>}
      {item.platformCode !== 'SHOPIFY' && item.invoiceId && (['FATURA_PLATFORMA_AKTARILMADI', 'FATURA_KONTROLDE'].includes(item.invoiceStatus ?? '') || hasProviderRefusal(item)) && !buyerRejected && <button type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : "Faturayı E-Faturam portalında iptal ettiyseniz bu kaydı kapatır ve yeni fatura kesmenize izin verir."} onClick={() => { setOpen(false); onReplaceCancelledInvoice() }}><UiIcon name="undo" size={16} />Portalda İptal Ettim, Yeni Fatura Kes</button>}
      {item.platformCode !== 'SHOPIFY' && item.invoiceId && isProviderRejectedInvoice(item) && <button type="button" role="menuitem" disabled={!canSend || item.invoiceType === 'EARSIVFATURA'} title={!canSend ? invoiceSendDeniedReason : item.invoiceType === 'EARSIVFATURA' ? eArchiveReissueClosedReason : 'E-Faturam faturayı hatalı bildirdi. Durum E-Faturam’dan yeniden okunur; hâlâ hatalıysa bu kayıt kapanır ve yeni fatura kesebilirsiniz.'} onClick={() => { setOpen(false); onReplaceRejectedInvoice() }}><UiIcon name="undo" size={16} />Sağlayıcı Reddetti, Yeni Fatura Kes</button>}
      {item.reviewMark
        ? <button type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : 'Satırı yeniden İncelenecekler’e alır.'} onClick={() => { setOpen(false); onClearReviewMark() }}><UiIcon name="undo" size={16} />İşareti Kaldır</button>
        : item.reviewReason && <button type="button" role="menuitem" disabled={!canSend} title={!canSend ? invoiceSendDeniedReason : 'Yalnız bir işarettir; fatura durumunu değiştirmez, pazaryerine ya da E-Faturam’a bir şey göndermez.'} onClick={() => { setOpen(false); onMarkReviewed() }}><UiIcon name="circleCheck" size={16} />Çözüldü Olarak İşaretle</button>}
      <hr className="invoice-reference-actions-separator" /><button type="button" role="menuitem" disabled={buyerRejected && !canSend} title={buyerRejected && !canSend ? buyerRejectedManualDeniedReason : undefined} onClick={() => { setOpen(false); onAddManualInvoice() }}><UiIcon name="upload" size={16} />{hasManualDocument ? 'Manuel Faturayı Değiştir' : 'Manuel Fatura Ekle'}</button>
      <button type="button" role="menuitem" disabled={manualDeliveryDisabled} title={manualDeliveryDisabled ? manualDeliveryTitle : undefined} onClick={() => { setOpen(false); onSendManualInvoice() }}><UiIcon name="link" size={16} />{deliverySending ? 'Kuyruğa Alınıyor…' : 'Manuel Faturayı Pazaryerine Gönder'}</button>
    </div>, document.body)}
  </div>
}

export function InvoicesPage() {
  // İncelenecekler (owner, 29 Nov 2026): every row that needs the owner's eyes (InvoiceReviewPolicy), opened by its card too;
  // Gizlenenler sits in "Diğer" so the strip keeps it on one line at 1280 px.
  // Owner, 1 Dec 2026 evening: İptaller (every line cancelled) and İadeler (an invoice and returns, or moved there by hand)
  // are two tabs with neutral counts (InvoiceNoInvoiceDuePolicy); Gizlenenler is gone ("Gizlenenleri kaldır"). The
  // pending tab reads "Fatura Bekleyen" (its card's name and the owner's "Fatura Bekliyor bölümü") so every tab fits in the
  // row at 1181 px without "Diğer" (measured: 863 of 883 px in the compact look).
  const tabs = [['ALL', 'Tümü'], ['UNINVOICED', 'Fatura Bekleyen'], ['INVOICED', 'Faturalandırılmışlar'], ['DUE_SOON', 'Süresi Yaklaşanlar'], ['REVIEW', 'İncelenecekler'], [cancelledTab, 'İptaller'], [returnsTab, 'İadeler']] as const
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedTab = searchParams.get('tab')
  const initialTab = resolveInvoiceTab(requestedTab)
  const client = useQueryClient(); const [search, setSearch] = useState(() => readUrlText(searchParams, 'q')); const [searchFilter, setSearchFilter] = useState(() => readUrlText(searchParams, 'q')); const [sortOrder, setSortOrder] = useState(() => initialSort('invoices', allInvoiceSortValues, 'INVOICE_DESC')); const [tab, setTab] = useState(initialTab); const sortForTab = invoiceSortForTab(tab, sortOrder); const [selectedPlatforms, setSelectedPlatforms] = useState<string[] | null>(() => readUrlList(searchParams, 'platforms').length ? readUrlList(searchParams, 'platforms') : null); const [shipmentStatusFilter, setShipmentStatusFilter] = useState(() => readUrlText(searchParams, 'shipment', 'ALL')); const [cargoFilter, setCargoFilter] = useState('ALL'); const [invoiceStatusFilter, setInvoiceStatusFilter] = useState('ALL'); const [invoiceActionFilter, setInvoiceActionFilter] = useState<'ALL' | 'CREATABLE' | 'NOT_CREATABLE'>('ALL'); const [dateFrom, setDateFrom] = useState(() => readUrlText(searchParams, 'from')); const [dateTo, setDateTo] = useState(() => readUrlText(searchParams, 'to')); const [message, setMessageState] = useState(''); const [messageKind, setMessageKind] = useState<InvoiceNoticeKind>('info'); const [pageSize, setPageSizeState] = useState(() => readUrlNumber(searchParams, 'size', storedPageSize('invoices', [20, 50, 100, 200], 20), [20, 50, 100, 200])); const setPageSize = useCallback((size: number) => { rememberPageSize('invoices', size); setPageSizeState(size) }, []); const [pageNumber, setPageNumber] = useState(() => readUrlNumber(searchParams, 'page', 1)); const [selectedSnapshot, setSelectedItem] = useState<InvoiceWorkspace | null>(null); const [shopifyStatusItem, setShopifyStatusItem] = useState<InvoiceWorkspace | null>(null); const [manualStatusBatch, setManualStatusBatch] = useState<InvoiceWorkspace[] | null>(null); const [manualUploadItem, setManualUploadItem] = useState<InvoiceWorkspace | null>(null)
  // Every list change drops the selection, a new sort too (as on Siparişler; owner, 15 Nov 2026); a page change keeps it
  // (owner, 16 Nov 2026, WEB-SAYFALAR-11): the packages picked on other pages count and take part in every bulk action,
  // from the copy taken when they were picked; an invoice is created only through the server's preview, which reads
  // every picked package again and refuses one whose state no longer allows it (useListSelection).
  const selection = useListSelection<InvoiceWorkspace>({ filterKey: JSON.stringify([searchFilter, sortForTab, tab, selectedPlatforms, shipmentStatusFilter, cargoFilter, invoiceStatusFilter, invoiceActionFilter, dateFrom, dateTo, pageSize]), rowOf: packageId => query.data?.items.find(item => item.packageId === packageId) })
  const selectedCount = selection.selectedIds.length
  // The filter card's fields wait for Filtrele (or Enter in the search), as on Siparişler; a table head's filter and
  // the phone sheet's extra fields apply at once. The address keeps the applied values.
  const [platformDraft, setPlatformDraft] = useState<string[] | null>(() => selectedPlatforms)
  const [draftFrom, setDraftFrom] = useState(dateFrom); const [draftTo, setDraftTo] = useState(dateTo); const [sortDraft, setSortDraft] = useState(sortOrder)
  function applyCardFilters() { setSearchFilter(search.trim()); setSelectedPlatforms(platformDraft?.length ? platformDraft : null); setDateFrom(draftFrom); setDateTo(draftTo); rememberSort('invoices', sortDraft); setSortOrder(sortDraft) }
  function pickPlatformsNow(next: string[]) { const value = next.length ? next : null; setPlatformDraft(value); setSelectedPlatforms(value) }
  function clearFilters() { setSearch(''); setSearchFilter(''); setPlatformDraft(null); setSelectedPlatforms(null); setShipmentStatusFilter('ALL'); setCargoFilter('ALL'); setInvoiceStatusFilter('ALL'); setInvoiceActionFilter('ALL'); setDraftFrom(''); setDraftTo(''); setDateFrom(''); setDateTo('') }
  useEffect(() => { setTab(initialTab) }, [initialTab])
  // A link that names an order (a bell notice's "Faturaya Git") while the page is open applies its search, as on Siparişler.
  const requestedSearch = searchParams.get('q') ?? ''
  useChangeEffect(requestedSearch, () => { setSearch(requestedSearch); setSearchFilter(requestedSearch.trim()) })
  const [messageTitle, setMessageTitle] = useState<string | undefined>()
  function setMessage(value: string, kind: InvoiceNoticeKind = 'info', context?: NotificationContext) { setMessageState(value); setMessageKind(kind); setMessageTitle(context?.title); if (value && kind !== 'pending') appendNotification({ ...context, message: value, kind }) }
  useEffect(() => {
    if (!message || messageKind === 'pending') return
    const timeout = window.setTimeout(() => setMessageState(''), messageKind === 'info' ? 7000 : 5500)
    return () => window.clearTimeout(timeout)
  }, [message, messageKind])
  const connections = useQuery(connectionQueries.list<Connection>())
  const providerConnections = connections.data?.items ?? []
  const provider = providerConnections.find(x => x.platformCode === 'TRENDYOL_EFATURAM' && x.hasCredential && (x.status === 'ACTIVE' || x.status === 'VERIFIED'))
  const providerForItem = (item: InvoiceWorkspace) => invoiceProviderForEnvironment(providerConnections, item.environment)
  // The cursor form (PagingContract): limit, and from the second page on the offset cursor of the page the pager names.
  const pageQuery = cursorPageParams(new URLSearchParams({ tab, providerHasCredential: String(Boolean(provider?.hasCredential)) }), pageNumber - 1, pageSize)
  if (searchFilter) pageQuery.set('search', searchFilter)
  if (selectedPlatforms?.length) pageQuery.set('platforms', selectedPlatforms.join(','))
  if (shipmentStatusFilter !== 'ALL') pageQuery.set('shipmentStatus', shipmentStatusFilter)
  if (cargoFilter !== 'ALL') pageQuery.set('cargoProviderName', cargoFilter)
  if (invoiceStatusFilter !== 'ALL') pageQuery.set('invoiceStatus', invoiceStatusFilter)
  if (sortForTab !== 'DELIVERY_DESC') pageQuery.set('sort', sortForTab)
  if (invoiceActionFilter !== 'ALL') pageQuery.set('invoiceAction', invoiceActionFilter)
  if (dateFrom) pageQuery.set('dateFrom', istanbulDayBoundary(dateFrom))
  if (dateTo) pageQuery.set('dateTo', istanbulDayBoundary(dateTo, true))
  const query = useQuery({
    queryKey: queryKeys.invoiceWorkspacePage(pageNumber, pageSize, tab, searchFilter, sortForTab, selectedPlatforms, shipmentStatusFilter, cargoFilter, invoiceStatusFilter, invoiceActionFilter, dateFrom, dateTo, Boolean(provider?.hasCredential)),
    queryFn: ({ signal }) => hubPoll<InvoiceWorkspacePage>(`/invoice-workspace/page?${pageQuery.toString()}`, { signal }),
    // The key carries whether the e-invoice provider has a credential, which is known only once the connections have
    // loaded: waiting for them keeps the page from being read twice (once with false, again with the real value).
    enabled: !connections.isPending,
    // A filter change keeps the current rows on screen while the next page loads, so the open column popover stays open.
    placeholderData: keepPreviousData,
    refetchInterval: 30_000
  })
  const confirmDelivered = useMutation({
    mutationFn: async (item: InvoiceWorkspace) => hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdConfirmMarketplaceDelivered'>>(`/invoice-workspace/orders/${item.orderId}/confirm-marketplace-delivered`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() } }),
    onSuccess: async (_result, item) => {
      setMessage(`#${item.orderNumber} nolu siparişin faturası pazaryerinde doğrulandı ve tamamlandı olarak işaretlendi.`, 'success', invoiceOrderContext(item, 'Fatura Tamamlandı Olarak İşaretlendi', 'Fatura doğrulama'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Fatura tamamlandı olarak işaretlenemedi.', 'error', invoiceOrderContext(item, 'Fatura Tamamlandı Olarak İşaretlenemedi', 'Fatura doğrulama', error))
  })
  const replaceInvoice = useMutation({
    mutationFn: async (item: InvoiceWorkspace) => hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdReplaceCancelledInvoice'>>(`/invoice-workspace/orders/${item.orderId}/replace-cancelled-invoice`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() } }),
    onSuccess: async (_result, item) => {
      setMessage(isProviderRejectedInvoice(item)
        ? `#${item.orderNumber} nolu siparişin E-Faturam’ın reddettiği faturası kapatıldı. Yeni fatura kesebilirsiniz.`
        : `#${item.orderNumber} nolu siparişin eski faturası iptal olarak kapatıldı. Yeni fatura kesebilirsiniz.`, 'success', invoiceOrderContext(item, 'Eski Fatura Kapatıldı', 'İptal edilen faturayı değiştirme'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Eski fatura kapatılamadı.', 'error', invoiceOrderContext(item, 'Eski Fatura Kapatılamadı', 'İptal edilen faturayı değiştirme', error))
  })
  const noRemoteInvoice = useMutation({
    // D-2: where E-Faturam keeps its own reference, the confirmation also states the portal was searched by the order
    // number (the dialog asks for it); the server refuses the resend without that statement.
    mutationFn: async (item: InvoiceWorkspace) => hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdConfirmNoRemoteInvoice'>>(`/invoice-workspace/orders/${item.orderId}/confirm-no-remote-invoice`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ searchedByOrderNumber: needsOrderNumberSearch(item) }) }),
    onSuccess: async (_result, item) => {
      setMessage(`#${item.orderNumber} nolu siparişin faturası için yeniden gönderim açıldı. Faturayı tekrar oluşturabilirsiniz.`, 'success', invoiceOrderContext(item, 'Fatura Yeniden Gönderime Açıldı', 'Fatura yeniden gönderimi'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Yeniden gönderim açılamadı.', 'error', invoiceOrderContext(item, 'Yeniden Gönderim Açılamadı', 'Fatura yeniden gönderimi', error))
  })
  // "Tekrar Gönder" of an issued invoice: its document fetch (when missing) and its delivery; no new invoice.
  const followJobs = useJobOutcomeNotice()
  const deliveryRetry = useMutation({
    mutationFn: async (item: InvoiceWorkspace) => {
      if (!item.invoiceId) throw new Error('Siparişte kesilmiş fatura bulunamadı.')
      return hubApi<ApiAnswer<'postInvoicesByIdDeliveryRetryJobs'>>(`/invoices/${item.invoiceId}/delivery-retry-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: JSON.stringify({ confirmed: true }) })
    },
    onSuccess: async (result, item) => {
      setMessage(`#${item.orderNumber} nolu siparişin faturası yeniden gönderiliyor; sonuç gelince bildirilecek. Yeni fatura kesilmedi.`, 'info', invoiceOrderContext(item, 'Fatura İletimi Yeniden Deneniyor', 'Fatura iletimini yeniden deneme'))
      if (result?.jobId) followJobs([{ jobId: result.jobId, platformName: notificationPlatformName(item.platformCode) ?? 'Pazaryeri', what: `#${item.orderNumber} faturası` }], invoiceOrderContext(item, '', 'Fatura iletimini yeniden deneme'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), ...invoiceCopies().map(queryKey => client.invalidateQueries({ queryKey })), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Yeniden deneme sıraya alınamadı.', 'error', invoiceOrderContext(item, 'Yeniden Deneme Başlatılamadı', 'Fatura iletimini yeniden deneme', error))
  })
  // İadeler (owner, 1 Dec 2026): "İadeler'e Taşı" / "Geri Al" of a returned order without an invoice (a list placement only).
  const returnMove = useMutation({
    mutationFn: async ({ orderIds, undo }: { orderIds: string[]; undo: boolean }) => hubApi<ApiAnswer<'postInvoiceWorkspaceReturnMoves'>>(undo ? '/invoice-workspace/return-moves/undo' : '/invoice-workspace/return-moves', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-return-move') }, body: JSON.stringify({ orderIds }) }),
    onSuccess: async (_result, variables) => {
      setMessage(variables.undo ? 'Sipariş İadeler’den geri alındı; Fatura Bekliyor listesinde.' : 'Sipariş İadeler’e taşındı.', 'success', { title: variables.undo ? 'Geri Alındı' : 'İadeler’e Taşındı', operation: 'İadeler' })
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() })])
    },
    onError: (error, variables) => setMessage(error instanceof Error ? error.message : 'Sipariş taşınamadı.', 'error', { title: variables.undo ? 'Geri Alınamadı' : 'Taşınamadı', operation: 'İadeler' })
  })
  // Manual documents whose delivery was queued from this page: "Platforma ilet" stays off for them until the page reloads.
  const [queuedManualDocuments, setQueuedManualDocuments] = useState<Set<string>>(() => new Set())
  const manualInvoiceDelivery = useMutation({
    mutationFn: async (item: InvoiceWorkspace) => {
      if (!item.manualInvoiceDocumentId) throw new Error('Siparişte güncel manuel fatura belgesi bulunamadı.')
      // A fresh key per attempt: a retry after a failed delivery must queue a new job, not replay the old answer.
      return hubApi<ApiAnswer<'postInvoiceWorkspaceManualDocumentsByIdDeliveryJobs'>>(`/invoice-workspace/manual-documents/${item.manualInvoiceDocumentId}/delivery-jobs`, { method: 'POST', headers: { 'Idempotency-Key': manualDeliveryIdempotencyKey(item.manualInvoiceDocumentId) } })
    },
    onSuccess: async (result, item) => {
      const documentId = item.manualInvoiceDocumentId
      if (documentId) setQueuedManualDocuments(current => new Set(current).add(documentId))
      // 200: every package had already confirmed the document, nothing was queued (the answer says so).
      setMessage(!('queuedPackageCount' in result) ? result.message : result.inspectionOnlyPackageCount > 0
        ? `${result.inspectionOnlyPackageCount} paketin önceki iletim sonucu belirsiz; yalnızca pazaryeri durumu okunacak, yeni belge gönderilmeyecek.`
        : `${result.queuedPackageCount} paket için taze durum kontrolü ve manuel fatura iletimi başladı; henüz iletilmedi, sonuç gelince bildirilecek.`, 'info', invoiceOrderContext(item, 'Manuel Fatura İletimi Başladı', 'Manuel fatura iletimi'))
      followJobs((result.jobIds ?? []).map(jobId => ({ jobId, platformName: notificationPlatformName(item.platformCode) ?? 'Pazaryeri', what: `#${item.orderNumber} manuel faturası` })), invoiceOrderContext(item, '', 'Manuel fatura iletimi'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Manuel fatura iletimi kuyruğa alınamadı.', 'error', invoiceOrderContext(item, 'Manuel Fatura İletilemedi', 'Manuel fatura iletimi', error))
  })
  const orderStatusSync = useMutation({
    mutationFn: async (item: InvoiceWorkspace) => {
      const connection = connections.data?.items.find(candidate => candidate.id === item.marketplaceConnectionId
        && candidate.platformCode === item.platformCode
        && (!item.environment || item.environment === 'UNKNOWN' || candidate.environment === item.environment))
      if (!connection || !['ACTIVE', 'VERIFIED'].includes(connection.status)) throw new Error('Sipariş için etkin pazaryeri bağlantısı bulunamadı.')
      if (!item.externalOrderId?.trim()) throw new Error('Pazaryeri sipariş numarası bulunamadı.')
      const supportsPackageLookup = ['TRENDYOL', 'HEPSIBURADA'].includes(item.platformCode)
      return hubApi<ApiAnswer<'postConnectionsByConnectionIdOrderSyncJobs'>>(`/connections/${connection.id}/order-sync-jobs`, {
        method: 'POST',
        headers: { 'Idempotency-Key': `invoice-order-refresh:${item.packageId}:${newIdempotencyKey()}` },
        body: JSON.stringify({ externalOrderId: item.externalOrderId, full: false, packageNumber: supportsPackageLookup ? item.externalPackageNumber : null })
      })
    },
    onSuccess: async (_result, item) => {
      setMessage('Pazaryerindeki sipariş durumu yenileme kuyruğuna alındı.', 'info', invoiceOrderContext(item, 'Sipariş Durumu Yenileniyor', 'Sipariş durumu yenileme'))
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Sipariş durumu pazaryerinden yenilenemedi.', 'error', invoiceOrderContext(item, 'Sipariş Durumu Yenilenemedi', 'Sipariş durumu yenileme', error))
  })
  const canSyncOrder = (item: InvoiceWorkspace) => Boolean(item.marketplaceConnectionId && item.externalOrderId?.trim() && connections.data?.items.some(connection => connection.id === item.marketplaceConnectionId && ['ACTIVE', 'VERIFIED'].includes(connection.status)))
  const invoiceReconcile = useMutation({
    // Waits for the read-only check to end, so the row is reloaded with what the job read rather than right after queueing it.
    mutationFn: async (item: InvoiceWorkspace) => {
      const { jobId } = await hubApi<ApiAnswer<'postInvoiceWorkspaceOrdersByOrderIdReconcileJobs'>>(`/invoice-workspace/orders/${item.orderId}/reconcile-jobs`, { method: 'POST', headers: { 'Idempotency-Key': `invoice-workspace-check:${item.orderId}:${newIdempotencyKey()}` } })
      const ended = await waitForReferenceSyncJobs([jobId], async id => (await hubApi<ApiAnswer<'getJobsById'>>(`/jobs/${id}`, { cache: 'no-store' })).job.status, { intervalMs: 1_500, timeoutMs: 90_000 })
      return ended.get(jobId)
    },
    onSuccess: async (status, item) => {
      if (status === 'SUCCEEDED') setMessage('Fatura durumu pazaryerinden yeniden okundu.', 'success', invoiceOrderContext(item, 'Fatura Durumu Okundu', 'Fatura durumu kontrolü'))
      else if (status) setMessage('Fatura durumu pazaryerinden okunamadı; ayrıntı İşlem Takibi’nde.', 'error', { ...invoiceOrderContext(item, 'Fatura Durumu Okunamadı', 'Fatura durumu kontrolü'), details: [{ label: 'İş Durumu', value: status }] })
      else setMessage('Fatura durumu kontrolü sürüyor; sayfayı biraz sonra yenileyin.', 'info')
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), client.invalidateQueries({ queryKey: queryKeys.jobs() })])
    },
    onError: (error, item) => setMessage(error instanceof Error ? error.message : 'Pazaryeri fatura kontrolü kuyruğa alınamadı.', 'error', invoiceOrderContext(item, 'Fatura Durumu Kontrol Edilemedi', 'Fatura durumu kontrolü', error))
  })
  const serverPageNumber = query.data?.pageNumber
  // Only a real answer clamps the page: the previous page kept while the next one loads still names its own number.
  useEffect(() => { if (!query.isPlaceholderData && serverPageNumber !== undefined && serverPageNumber !== pageNumber) setPageNumber(serverPageNumber) }, [query.isPlaceholderData, serverPageNumber, pageNumber])
  const [previewTargets, setPreviewTargets] = useState<InvoicePreviewTarget[] | null>(null)
  const [manualConfirmation, setManualConfirmation] = useState<{ kind: ManualConfirmationKind; item: InvoiceWorkspace } | null>(null)
  // İncelenecekler: the rows "Çözüldü Olarak İşaretle" asks about, and the undo of a mark.
  const [reviewMarkRows, setReviewMarkRows] = useState<InvoiceWorkspace[] | null>(null)
  const clearReviewMarks = useClearReviewMarks((text, kind) => setMessage(text, kind, { title: kind === 'error' ? 'İşaret Kaldırılamadı' : 'İşaret Kaldırıldı', operation: 'İncelenecekler' }))
  function runManualConfirmation() {
    const confirmation = manualConfirmation
    if (!confirmation) return
    setManualConfirmation(null)
    if (confirmation.kind === 'delivered' || confirmation.kind === 'reviewDelivered') confirmDelivered.mutate(confirmation.item)
    else if (confirmation.kind === 'replace' || confirmation.kind === 'replaceRejected') replaceInvoice.mutate(confirmation.item)
    else if (confirmation.kind === 'retryDelivery') deliveryRetry.mutate(confirmation.item)
    else noRemoteInvoice.mutate(confirmation.item)
  }
  async function openInvoicePreview(items: InvoiceWorkspace[]) {
    const targets: InvoicePreviewTarget[] = []
    const missing: string[] = []
    const manual: string[] = []
    const seenOrders = new Set<string>()
    for (const item of items) {
      if (seenOrders.has(item.orderId)) continue
      seenOrders.add(item.orderId)
      if (item.manualInvoiceDocumentId) {
        manual.push(`#${item.orderNumber}`)
        continue
      }
      if (item.invoiceId) {
        try {
          const existing = await hubApi<InvoiceDetail>(`/invoices/${item.invoiceId}`)
          targets.push({ orderId: item.orderId, packageId: item.packageId, providerConnectionId: existing.providerConnectionId })
        } catch (error) {
          setMessage(error instanceof Error ? error.message : 'Mevcut fatura bilgileri okunamadı.', 'error')
        }
        continue
      }
      const exactEnvironmentProvider = providerForItem(item)
      if (!exactEnvironmentProvider) { missing.push(`#${item.orderNumber} (${item.environment})`); continue }
      targets.push({ orderId: item.orderId, packageId: item.packageId, providerConnectionId: exactEnvironmentProvider.id })
    }
    const notice = invoicePreviewNotice(missing, manual)
    if (notice) setMessage(notice.text, notice.kind)
    if (targets.length) setPreviewTargets(targets)
  }
  const pageData = query.data
  const pageItems = pageData?.items ?? []
  // The first rows are drawn in the frame that shows a tab or page, the rest right after it (shared/progressive-rows.tsx).
  const progressiveInvoices = useProgressiveRows(pageItems, item => item.packageId)
  // The detail window shows the row as the latest page data has it, not the copy taken when it was opened.
  const selectedItem = selectedSnapshot ? pageItems.find(item => item.packageId === selectedSnapshot.packageId) ?? selectedSnapshot : null
  const manualDeliveryQueued = (item: InvoiceWorkspace) => Boolean(item.manualInvoiceDocumentId && queuedManualDocuments.has(item.manualInvoiceDocumentId))
  const platformOptions = marketplacePlatformOptions(
    connections.data?.items ?? [],
    pageItems.map(item => ({ platformCode: item.platformCode, displayName: item.platformDisplayName }))
  )
  const cargoOptions = pageData?.cargoProviders ?? []
  const shipmentStatusOptions = pageData?.shipmentStatuses ?? []
  const invoiceStatusOptions = (pageData?.invoiceStatuses ?? []).map(value => [value, invoiceStatusFilterOptionLabel(value)] as const)
  // Temizle is grey while every filter, applied or still waiting in the card, is at its default.
  const hasInvoiceFilters = Boolean(search.trim() || searchFilter || selectedPlatforms?.length || platformDraft?.length || shipmentStatusFilter !== 'ALL' || cargoFilter !== 'ALL' || invoiceStatusFilter !== 'ALL' || invoiceActionFilter !== 'ALL' || dateFrom || dateTo || draftFrom || draftTo)
  const cardFilterCount = [selectedPlatforms?.length, dateFrom || dateTo, shipmentStatusFilter !== 'ALL', cargoFilter !== 'ALL', invoiceStatusFilter !== 'ALL', invoiceActionFilter !== 'ALL', sortForTab !== 'INVOICE_DESC'].filter(Boolean).length
  const cargoPopOptions = [{ value: 'ALL', label: 'Tüm Kargolar' }, ...cargoFilterOptions(cargoOptions)]
  const shipmentPopOptions = [{ value: 'ALL', label: 'Tüm Sipariş Durumları' }, ...shipmentStatusOptions.map(value => ({ value, label: statusLabel(value) }))]
  const invoiceStatusPopOptions = [{ value: 'ALL', label: 'Tüm Fatura Durumları' }, ...invoiceStatusOptions.map(([value, label]) => ({ value, label }))]
  const invoiceActionPopOptions = [{ value: 'ALL', label: 'Tüm İşlem Durumları' }, { value: 'CREATABLE', label: 'Fatura Oluşturulabilir' }, { value: 'NOT_CREATABLE', label: 'Fatura Oluşturulamaz' }]
  // A choice of the phone sheet (Siparişler's sheet fields) and a table head's funnel: both apply at once.
  const sheetField = (label: string, current: string, options: Array<{ value: string; label: string }>, pick: (value: string) => void) => <div className="rr-fld rr-sheet-only"><small>{label}</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-label={`${label}: ${options.find(option => option.value === current)?.label ?? options[0]?.label}`} onClick={toggle}><span>{options.find(option => option.value === current)?.label ?? options[0]?.label}</span><RrIcon name="chev" /></button>}>{close => <RrColumnPop label={label} options={options} value={current} onPick={value => { pick(value); close() }} />}</RrAnchor></div>
  const headFilter = (label: string, ariaLabel: string, current: string, options: Array<{ value: string; label: string }>, pick: (value: string) => void) => <span className="rr-layer invoice-column-pop"><RrAnchor trigger={(open, toggle) => <button type="button" className={`order-column-filter-trigger${current !== 'ALL' ? ' is-active' : ''}`} aria-label={ariaLabel} aria-expanded={open} onClick={toggle}><svg className="order-filter-funnel" viewBox="0 0 24 24" aria-hidden="true"><path d="M4 5h16l-6 7.2V18l-4 1v-6.8L4 5z" /></svg></button>}>{close => <RrColumnPop label={label} options={options} value={current} onPick={value => { pick(value); close() }} />}</RrAnchor></span>
  const totalPages = pageData?.totalPages ?? 1
  const currentPage = pageData?.pageNumber ?? pageNumber
  const selectedItems = selection.selectedRows(pageItems, item => item.packageId)
  // Orders whose invoice state is kept by hand: the marketplace does not report an invoice uploaded in its own panel.
  const selectedShopifyItems = selectedItems.filter(item => manualInvoiceStatusPlatforms.has(item.platformCode))
  // İncelenecekler's bulk "Çözüldü Olarak İşaretle" and its undo (the owner and administrators, as invoice sending).
  const canMarkReviewed = useCanSendInvoices()
  const selectedReviewItems = tab === reviewTab ? selectedItems.filter(item => item.reviewReason && !item.reviewMark) : []
  const selectedMarkedItems = tab === reviewTab ? selectedItems.filter(item => item.reviewMark) : []
  // An order that needs no invoice ("İptal ve İade") goes to the preview too: its warning lists it, and the owner skips or keeps it there.
  const selectedCreatableItems = selectedItems.filter(item => !item.manualInvoiceDocumentId && (item.noInvoiceDue
    ? Boolean(providerForItem(item)?.hasCredential)
    : requiresInvoiceAction(item) && isInvoiceCreationAvailable(item, Boolean(providerForItem(item)?.hasCredential))))
  const allVisibleSelected = pageItems.length > 0 && pageItems.every(item => selection.has(item.packageId))
  const [selectionMode, setSelectionMode] = useState(false)
  const dockPhone = Boolean(useDockHost()?.phone)
  function togglePackage(packageId: string) { selection.toggle(packageId) }
  // Phones pick a card with the round dot at its left (owner, 5 Nov 2026), not by holding the card: the first dot opens
  // selection mode, then a tap on a card picks or drops it, and the mode closes with the last card dropped.
  function tapRow(event: ReactMouseEvent, item: InvoiceWorkspace) {
    if (!isPhoneViewport()) return
    if ((event.target as Element).closest(interactiveRowTargets)) return
    // A tap on a card selects it only in selection mode; the details open from the card's Detayları Aç button.
    if (selectionMode) togglePackage(item.packageId)
  }
  useEffect(() => { if (selectionMode && selectedCount === 0) setSelectionMode(false) }, [selectionMode, selectedCount])
  // Not for the values the page opened with: a page restored from the address stays.
  useChangeEffect(JSON.stringify([searchFilter, sortForTab, tab, selectedPlatforms, shipmentStatusFilter, cargoFilter, invoiceStatusFilter, invoiceActionFilter, dateFrom, dateTo, pageSize]), () => setPageNumber(1))
  useListUrlSync({ q: searchFilter, platforms: selectedPlatforms, shipment: shipmentStatusFilter, from: dateFrom, to: dateTo, size: pageSize, page: pageNumber }, { shipment: 'ALL', size: 20, page: 1 })
  // Another tab or filter shows other rows: the phone selection mode closes with the emptied selection.
  useEffect(() => { setSelectionMode(false) }, [searchFilter, tab, selectedPlatforms, shipmentStatusFilter, cargoFilter, invoiceStatusFilter, invoiceActionFilter, dateFrom, dateTo])
  const metricSource = useMetricSource()
  const counts = { all: (pageData?.uninvoicedCount ?? 0) + (pageData?.invoicedCount ?? 0), unInvoiced: pageData?.uninvoicedCount ?? 0, invoiced: pageData?.invoicedCount ?? 0, dueSoon: pageData?.dueSoonCount ?? 0, review: pageData?.reviewCount ?? 0, cancelled: pageData?.cancelledCount ?? 0, returns: pageData?.returnsCount ?? 0 }
  const activeTabLabel = tabs.find(([value]) => value === tab)?.[1] ?? 'Faturalar'
  function selectTab(value: string) {
    const nextTab = tabs.find(([tabValue]) => tabValue === value)?.[0] ?? 'UNINVOICED'
    // "Fatura Durumu" lists the values of the open tab (İncelenecekler its reasons): another tab starts without one.
    if (nextTab !== tab) setInvoiceStatusFilter('ALL')
    setTab(nextTab)
    setSearchParams(current => { const params = new URLSearchParams(current); params.set('tab', nextTab); return params }, { replace: true })
  }
  // A summary card opens its tab (the same selectTab the strip calls); when the strip is off screen it scrolls into view.
  function metricTab(value: string) {
    const active = tab === value
    function open() {
      selectTab(value)
      const strip = document.querySelector('.invoice-reference-tabs')
      const top = strip?.getBoundingClientRect().top
      if (strip && top !== undefined && (top < 0 || top > window.innerHeight * 0.6)) strip.scrollIntoView({ block: 'start', behavior: window.matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' })
    }
    return { role: 'button' as const, tabIndex: 0, 'aria-pressed': active, onClick: open, onKeyDown: (event: React.KeyboardEvent) => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); open() } } }
  }
  // A tab slides the list in from its side and starts the page from its top (shared/tab-slide.tsx).
  const tabSlide = useTabSlide(tab, tabs.map(([value]) => value))
  return <section className="content f3 invoices-page reference-invoices-page">
    <div className="page-heading invoices-reference-heading">
      <div><p className="eyebrow">Mali Belgeler</p><h1>Faturalar</h1></div>
    </div>
    {message && <NoticeToast key={`${messageKind}:${message}`} kind={messageKind} title={messageTitle} message={message} onClose={() => setMessageState('')} durationMs={messageKind === 'pending' ? undefined : messageKind === 'info' ? 7000 : 5500} />}
    <div className="invoice-reference-metrics">
      <article className={`invoice-metric-pending${tab === 'UNINVOICED' ? ' is-active' : ''}`} title="Paket bazlı işlem" {...metricTab('UNINVOICED')}><CardBackgroundIcon name="fileClock" tone="warn" /><small>Fatura Bekleyen</small><strong><CountUp value={cardCountText(pageData ? counts.unInvoiced : undefined, { hasSource: metricSource })} /></strong></article>
      <article className={`invoice-metric-due${tab === 'DUE_SOON' ? ' is-active' : ''}`} title="Teslimden 4 gün geçen" {...metricTab('DUE_SOON')}><CardBackgroundIcon name="calendarClock" tone="bad" /><small>Süresi Yaklaşan</small><strong><CountUp value={cardCountText(pageData ? counts.dueSoon : undefined, { hasSource: metricSource })} /></strong></article>
      <article className={`invoice-metric-complete${tab === 'INVOICED' ? ' is-active' : ''}`} title="İkinci fatura kapalı" {...metricTab('INVOICED')}><CardBackgroundIcon name="fileCheck" tone="ok" /><small>Faturalandırılan</small><strong><CountUp value={cardCountText(pageData ? counts.invoiced : undefined, { hasSource: metricSource })} /></strong></article>
      {/* Owner, 29 Nov 2026: İncelenecekler takes Toplam Paket's place, red (the İadeler alarm card's tone) while it holds rows. */}
      <article className={`invoice-metric-review${pageData && counts.review > 0 ? ' rr-metric-alarm' : ''}${tab === reviewTab ? ' is-active' : ''}`} title="Sahibinin bakması gereken faturalar: sorunlular, düzeltme ve iade belgesi gerekenler, incelenecek siparişler" {...metricTab(reviewTab)}><CardBackgroundIcon name="alertTriangle" tone={pageData && counts.review > 0 ? 'bad' : undefined} /><small>İncelenecekler</small><strong><CountUp value={cardCountText(pageData ? counts.review : undefined, { hasSource: metricSource })} /></strong></article>
    </div>
    <div className="invoice-reference-filter-shell">
      <ViewTabsWithMore className="invoice-reference-tabs" ariaLabel="Fatura görünümleri" value={tab} onChange={selectTab} items={tabs.map(([value, label]) => ({ value, label: viewTabLabel(({ ALL: 'all', REVIEW: 'attention', UNINVOICED: 'invoiceMissing', INVOICED: 'invoiceDone', DUE_SOON: 'due', [cancelledTab]: 'cancelled', [returnsTab]: 'return' } as const)[value], label, ({ INVOICED: 'Faturalandı', DUE_SOON: 'Süresi Yaklaşan' } as Record<string, string>)[value]), count: !pageData ? (query.isError ? unknownCount : undefined) : (value === 'ALL' ? counts.all : value === 'UNINVOICED' ? counts.unInvoiced : value === 'INVOICED' ? counts.invoiced : value === 'DUE_SOON' ? counts.dueSoon : value === reviewTab ? counts.review : value === cancelledTab ? counts.cancelled : counts.returns).toLocaleString('tr-TR') }))} />
      <div className="rr invoice-filter-scope" role="search" aria-label="Fatura filtreleri"><RrFilterCard active={cardFilterCount}><div className="rr-filters rr-has-sort invoice-filter-grid">
        <label className="rr-fld rr-search"><small>Fatura Ara</small><span style={{ position: 'relative' }}><RrIcon name="search" style={{ position: 'absolute', left: 11, top: 10, color: 'var(--rr-subtle)' }} /><input className="rr-in" style={{ paddingLeft: 34 }} aria-label="Fatura Ara" placeholder="Sipariş, müşteri, fatura, takip no…" value={search} onChange={event => setSearch(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') applyCardFilters() }} /></span></label>
        <PlatformFilter options={platformOptions} counts={pageData ? pageData.platformCounts ?? undefined : null} selected={platformDraft ?? []} onChange={next => setPlatformDraft(next.length ? next : null)} allowNone />
        <DateRangePicker className="rr-fld rr-date" from={draftFrom} to={draftTo} onChange={range => { setDraftFrom(range.from); setDraftTo(range.to) }} label="Sipariş Tarihi" placeholder="Başlangıç – Bitiş" icon={<RrIcon name="cal" />} chevron={<RrIcon name="chev" />} />
        <InvoiceSortSelect value={sortDraft} onChange={setSortDraft} tab={tab} />
        {sheetField('Kargo Firması', cargoFilter, cargoPopOptions, setCargoFilter)}
        {sheetField('Sipariş Durumu', shipmentStatusFilter, shipmentPopOptions, setShipmentStatusFilter)}
        {sheetField('Fatura Durumu', invoiceStatusFilter, invoiceStatusPopOptions, setInvoiceStatusFilter)}
        {sheetField('Oluşturma Durumu', invoiceActionFilter, invoiceActionPopOptions, value => setInvoiceActionFilter(value as typeof invoiceActionFilter))}
        <div className="rr-fld rr-sheet-only"><small>Sayfa Başına</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-label={`Sayfa başına: ${pageSize} paket`} onClick={toggle}><span>{pageSize} Paket</span><RrIcon name="chev" /></button>}>{close => <PanelSelectList ariaLabel="Sayfa başına" options={[20, 50, 100, 200].map(size => ({ value: String(size), label: `${size} Paket` }))} value={String(pageSize)} onPick={size => { setPageSize(Number(size)); close() }} />}</RrAnchor></div>
        <div className="rr-fbtns"><button type="button" className="rr-btn rr-clear" onClick={clearFilters} disabled={!hasInvoiceFilters}>Temizle</button><button type="button" className="rr-btn rr-primary" onClick={applyCardFilters}>Filtrele</button></div>
      </div></RrFilterCard></div>
    </div>
    <section key={tabSlide.key} className={`invoice-reference-workspace${tabSlide.className ? ` ${tabSlide.className}` : ''}`}>
      <header><div><h2>{activeTabLabel}</h2><p>Filtreleme sonuçları: {pageData ? pageData.totalCount.toLocaleString('tr-TR') : '—'} paket</p></div><span className="rr invoice-page-size"><RrPageSize value={pageSize} sizes={[20, 50, 100, 200]} onChange={setPageSize} /></span></header>
      {query.isPending ? <div className="invoice-reference-state"><Busy /></div> : query.isError ? <div className="invoice-reference-state"><ErrorBox error={query.error} onRetry={() => void query.refetch()} /></div> : <><div ref={progressiveInvoices.containerRef} className={`invoice-reference-table${query.isPlaceholderData ? ' is-stale-data' : ''}`} role="table" aria-busy={query.isPlaceholderData || undefined}>
        <div className="invoice-reference-head" role="row">
          <div className="invoice-reference-platform-heading"><label className="invoice-reference-select-all"><input type="checkbox" aria-label="Bu sayfadaki tüm siparişleri seç" checked={allVisibleSelected} disabled={!pageItems.length} onChange={() => selection.toggleMany(pageItems.map(item => item.packageId), !allVisibleSelected)} /><span className="sr-only">Tüm Siparişleri Seç</span></label><strong>Sipariş Bilgileri</strong>{/* The orders page's platform popover; rr-layer gives it that page's look. */}<span className="rr-layer invoice-platform-pop"><RrAnchor trigger={(open, toggle) => <button type="button" className={`order-column-filter-trigger${selectedPlatforms?.length ? ' is-active' : ''}`} aria-label="Platform filtresini aç" aria-expanded={open} onClick={toggle}><svg className="order-filter-funnel" viewBox="0 0 24 24" aria-hidden="true"><path d="M4 5h16l-6 7.2V18l-4 1v-6.8L4 5z" /></svg></button>}>{() => <ReturnPlatformPop title="Platform" options={platformOptions} counts={pageData ? pageData.platformCounts ?? undefined : null} selected={selectedPlatforms ?? []} onChange={pickPlatformsNow} />}</RrAnchor></span></div>
          <strong>Alıcı</strong>
          <div className={`order-column-filter${cargoFilter !== 'ALL' ? ' has-filter' : ''}`}><span className="order-column-filter-label">Kargo</span>{headFilter('Kargo Firması', 'Kargo filtresini aç', cargoFilter, cargoPopOptions, setCargoFilter)}</div>
          <div className={`order-column-filter${shipmentStatusFilter !== 'ALL' ? ' has-filter' : ''}`}><span className="order-column-filter-label">Sipariş Durumu</span>{headFilter('Sipariş Durumu', 'Sipariş durumu filtresini aç', shipmentStatusFilter, shipmentPopOptions, setShipmentStatusFilter)}</div>
          <div className={`order-column-filter${invoiceStatusFilter !== 'ALL' ? ' has-filter' : ''}`}><span className="order-column-filter-label">Fatura Durumu</span>{headFilter('Fatura Durumu', 'Fatura durumu filtresini aç', invoiceStatusFilter, invoiceStatusPopOptions, setInvoiceStatusFilter)}</div>
          <strong>Tutar</strong>
          <div className={`order-column-filter${invoiceActionFilter !== 'ALL' ? ' has-filter' : ''}`}><span className="order-column-filter-label">İşlemler</span>{headFilter('Oluşturma Durumu', 'Fatura oluşturma filtresini aç', invoiceActionFilter, invoiceActionPopOptions, value => setInvoiceActionFilter(value as typeof invoiceActionFilter))}</div>
        </div>
        {/* eslint-disable-next-line jsx-a11y/click-events-have-key-events, jsx-a11y/no-noninteractive-element-to-interactive-role -- phone tap target that selects the row; its checkbox and buttons are the keyboard controls */}
        {!pageItems.length && <div className="invoice-reference-state" role="row"><ListEmptyState icon="invoice" noun="Paket" hasActiveFilters={hasInvoiceFilters} onClear={clearFilters} filteredHint="Seçili fatura sekmesi ve filtrelerle eşleşen paket yok." emptyHint="Siparişlerden oluşan fatura paketleri burada listelenir." /></div>}{progressiveInvoices.rows.map(item => { const isPicked = selection.has(item.packageId); return <article className={`invoice-reference-row ${item.isDueSoon ? 'due-soon' : ''}${isPicked ? ' is-selected' : ''}`} key={item.packageId} role="row" aria-selected={selectionMode ? isPicked : undefined} onClick={event => tapRow(event, item)}>
          <div className="invoice-reference-order"><input className="invoice-reference-select" type="checkbox" aria-label={`${item.platformDisplayName} ${displayInvoiceOrderNumber(item.orderNumber)} siparişini seç`} checked={selection.has(item.packageId)} onChange={() => { togglePackage(item.packageId); if (isPhoneViewport()) setSelectionMode(true) }} /><div className="order-reference-platform"><PlatformMark code={item.platformCode} name={item.platformDisplayName} /></div><div><InvoiceOrderNumber item={item} /><small>{formatIstanbul(item.orderedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })}{item.invoiceNumber?.trim() ? ` · ${item.invoiceNumber}` : ''}</small>{item.externalPackageNumber?.trim() && item.externalPackageNumber !== item.orderNumber && formatPackageLabel(item.externalPackageNumber) && <small className="invoice-package-no">{formatPackageLabel(item.externalPackageNumber)}</small>}</div></div>
          <div className="invoice-reference-buyer"><strong>{invoiceCustomerDisplayName(item)}</strong><InvoiceProductSummary item={item} /></div>
          <div className="invoice-reference-products"><div className="cargo-provider-display invoice-cargo-provider"><CargoProviderIcon value={item.cargoProviderName ?? 'Kargo bilgisi yok'} fallbackText /></div><small>{item.cargoTrackingNumber ?? 'Takip numarası yok'}</small></div>
          <div className="invoice-reference-shipment">{(() => { const kind = badgeGlyphKind(item.shipmentStatus, 'neutral'); return <StatusRing kind={kind} progress={orderStatusProgress(kind)} label={statusLabel(item.shipmentStatus)} detail={orderRingDetail(item, kind)} /> })()}</div>
          <div className="invoice-reference-status">{(() => { const invoiceState = invoiceWorkspaceStatus(item); const failed = ['FATURA_REDDEDILDI', buyerRejectedInvoiceStatus, 'FATURA_PLATFORMA_AKTARILMADI', 'FATURA_BELIRSIZ', adjustmentRequiredStatus].includes(invoiceState.value); const dueCritical = invoiceGlyphKind(invoiceState.value) === 'waiting' && item.invoiceDueAt ? invoiceDueText(item.invoiceDueAt).critical : false; return <StatusRing kind={invoiceGlyphKind(invoiceState.value)} progress={invoiceStatusProgress(invoiceState.value)} label={invoiceStatusLabel(invoiceState.value)} title={failed ? invoiceFailureReason(item.invoiceErrorCode ?? null) : undefined} detail={invoiceRingDetail(item, invoiceGlyphKind(invoiceState.value), failed)} detailClassName={failed ? 'is-danger' : dueCritical ? 'deadline critical' : invoiceGlyphKind(invoiceState.value) === 'done' && (item.invoiceNumber || item.manualInvoiceNumber) ? 'invoice-number' : undefined} /> })()}{handSetInvoiceStatus(item.manualInvoiceStatus) && <small className="invoice-hand-set-note">{handSetInvoiceStatusNote}</small>}{item.deliveryRetry && <small className="invoice-delivery-retry-note" title={invoiceDeliveryRetryDetail(item.deliveryRetry) ?? undefined}>{invoiceDeliveryRetryText(item.deliveryRetry)}</small>}{item.returnDocumentNote && <small className="invoice-return-document-note" title={item.returnDocumentNote}>İade Belgesi Gerekli</small>}{returnChipLabel(item.returnChip) && <small className="invoice-return-document-note invoice-return-chip" title={item.returnChip === 'KISMI_IPTAL' ? item.saleReturnNote ?? 'İade edilen ürünler faturaya girmez.' : item.returnChip === 'TAM_IPTAL' ? 'Siparişin bütün ürünleri fatura kesilmeden iade edildi; fatura kesmek isterseniz önce uyarı gösterilir.' : 'Faturalı siparişte iade var.'}>{returnChipLabel(item.returnChip)}{item.movedToReturns ? ' · İadeler’e Taşındı' : ''}</small>}{item.issueBlockCode && <small className="invoice-return-document-note invoice-issue-block" title={invoiceFailureReason(item.issueBlockCode)}>İndirim Dağıtılamadı, Tutar Doğrulanamıyor</small>}{item.marketplaceInvoiceReadErrorCode && <small className="invoice-marketplace-read-error" title={item.marketplaceInvoiceReadErrorSummary ?? undefined}>{item.marketplaceInvoiceReadErrorCode === 'REMOTE_PACKAGE_NOT_FOUND' ? 'Paket bilgisi pazaryerinden alınamadı; kayıtlı fatura durumu gösteriliyor.' : 'Pazaryeri fatura durumu yenilenemedi.'}</small>}{tab === reviewTab && item.reviewReason && <ReviewReasonLine reason={item.reviewReason} help={item.reviewReasonHelp} code={item.invoiceErrorCode} />}{item.reviewMark && <ReviewMarkLine mark={item.reviewMark} />}</div>
          <div className="invoice-reference-amount"><strong>{formatMoney(item.amount, item.currency)}</strong><small>{item.isDueSoon ? 'Öncelikli Takip' : 'Sipariş Toplamı'}</small></div>
          <div className="invoice-reference-actions">
            <InvoiceReferenceActionsMenu
              item={item}
              canCreateInvoice={!item.manualInvoiceDocumentId && (item.platformCode === 'SHOPIFY'
                ? isInvoiceCreationAvailable(item, Boolean(providerForItem(item)?.hasCredential)) && (!item.invoiceId || item.canCreateInvoice)
                : !item.invoiceId && isInvoiceCreationActionVisible(item))}
              canSyncOrder={canSyncOrder(item)}
              canRefreshInvoiceStatus={handSetInvoiceStatusPlatforms.has(item.platformCode) || (canSyncOrder(item) && Boolean(item.allowedActions?.includes('CHECK_PLATFORM')))}
              invoiceStatusRefreshing={invoiceReconcile.isPending && invoiceReconcile.variables?.orderId === item.orderId}
              retryDeliveryPending={deliveryRetry.isPending && deliveryRetry.variables?.orderId === item.orderId}
              deliverySending={manualInvoiceDelivery.isPending && manualInvoiceDelivery.variables?.orderId === item.orderId}
              deliveryPending={(manualInvoiceDelivery.isPending && manualInvoiceDelivery.variables?.orderId === item.orderId) || manualDeliveryQueued(item)}
              onCreateInvoice={() => openInvoicePreview([item])}
              onRetryDelivery={() => setManualConfirmation({ kind: 'retryDelivery', item })}
              onSyncOrder={() => orderStatusSync.mutate(item)}
              onRefreshInvoiceStatus={() => handSetInvoiceStatusPlatforms.has(item.platformCode) ? setManualStatusBatch([item]) : invoiceReconcile.mutate(item)}
              returnMovePending={returnMove.isPending && Boolean(returnMove.variables?.orderIds.includes(item.orderId))}
              onReturnMove={undo => returnMove.mutate({ orderIds: [item.orderId], undo })}
              onConfirmDelivered={() => setManualConfirmation({ kind: deliveryUnderReview(item) ? 'reviewDelivered' : 'delivered', item })}
              onReplaceCancelledInvoice={() => setManualConfirmation({ kind: 'replace', item })}
              onReplaceRejectedInvoice={() => setManualConfirmation({ kind: 'replaceRejected', item })}
              onConfirmNoRemoteInvoice={() => setManualConfirmation({ kind: 'noRemote', item })}
              onAddManualInvoice={() => setManualUploadItem(item)}
              onSendManualInvoice={() => manualInvoiceDelivery.mutate(item)}
              onMarkReviewed={() => setReviewMarkRows([item])}
              onClearReviewMark={() => clearReviewMarks.mutate([item.packageId])}
            />
            {platformInvoiceLinkUnavailable(item) && <small className="invoice-marketplace-note">Platformda fatura var</small>}
            <div className="invoice-reference-action-footer"><button type="button" className="invoice-reference-details-trigger" onClick={() => setSelectedItem(item)}>Detayları Aç <UiIcon name="externalLink" /></button></div>
          </div>
        </article> })}
        <PendingRows as="div" height={progressiveInvoices.pendingHeight} />
      </div>{pageItems.length > 0 && <div className="order-pagination"><span>Toplam {(pageData?.totalCount ?? 0).toLocaleString('tr-TR')} adet</span><Pager page={currentPage} totalPages={totalPages} onPageChange={setPageNumber} ariaLabel="Fatura sayfaları" /></div>}</>}
    </section>
      <StickyActionBar open={selectedItems.length > 0} label="Toplu fatura işlemleri" className="invoice-reference-bulk-toolbar" lead={<span>{selectedItems.length} sipariş seçildi</span>}>{selectedCreatableItems.length > 0 && <button type="button" data-dock-primary onClick={() => openInvoicePreview(selectedCreatableItems)}><UiIcon name="download" size={16} />Toplu Fatura Oluştur ({selectedCreatableItems.length})</button>}{selectedShopifyItems.length > 0 && <button type="button" className={selectedCreatableItems.length ? 'secondary' : undefined} onClick={() => { setManualStatusBatch(selectedShopifyItems); selection.remove(selectedShopifyItems.map(item => item.packageId)) }}><UiIcon name="edit" size={16} /> Fatura Durumunu Güncelle ({selectedShopifyItems.length})</button>}{selectedReviewItems.length > 0 && <button type="button" className={selectedCreatableItems.length || selectedShopifyItems.length ? 'secondary' : undefined} disabled={!canMarkReviewed} title={!canMarkReviewed ? invoiceSendDeniedReason : undefined} onClick={() => setReviewMarkRows(selectedReviewItems)}><UiIcon name="circleCheck" size={16} />Çözüldü Olarak İşaretle ({selectedReviewItems.length})</button>}{selectedMarkedItems.length > 0 && <button type="button" className="secondary" disabled={!canMarkReviewed || clearReviewMarks.isPending} title={!canMarkReviewed ? invoiceSendDeniedReason : undefined} onClick={() => clearReviewMarks.mutate(selectedMarkedItems.map(item => item.packageId), { onSuccess: () => selection.remove(selectedMarkedItems.map(item => item.packageId)) })}><UiIcon name="undo" size={16} />İşareti Kaldır ({selectedMarkedItems.length})</button>}<button type="button" className="secondary" data-dock-clear data-dock-count={selectedItems.length} aria-label={`${selectedItems.length} seçili, seçimi kaldır`} onClick={() => selection.clear()}>Seçimi Temizle</button>{dockPhone && !allVisibleSelected && <button type="button" className="secondary" data-dock-keep onClick={() => selection.toggleMany(pageItems.map(item => item.packageId), true)}>Sayfadakileri Seç ({pageItems.length})</button>}</StickyActionBar>
    {selectedItem && <div className="invoice-detail-backdrop" role="presentation" onMouseDown={() => setSelectedItem(null)}><DialogSurface as="section" onClose={() => setSelectedItem(null)} className="workspace-modal invoice-detail-modal" aria-labelledby="invoice-detail-title" onMouseDown={event => event.stopPropagation()}>
      <header className="invoice-detail-header"><div className="invoice-detail-identity">{platformLogoSource(selectedItem.platformCode) && <img className="invoice-detail-title-logo" src={platformLogoSource(selectedItem.platformCode)!} alt="" aria-hidden="true" />}<div><h2 id="invoice-detail-title"><InvoiceOrderNumber item={selectedItem} /></h2><p className="invoice-detail-meta"><span><UiIcon name="users" size={14} />{invoiceCustomerDisplayName(selectedItem)}</span><span><UiIcon name="calendar" size={14} />{formatIstanbul(selectedItem.orderedAt, { day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit' })}</span></p></div></div><div className="invoice-detail-header-actions"><button type="button" className="modal-close" onClick={() => setSelectedItem(null)} aria-label="Detay panelini kapat"><UiIcon name="close" /></button></div></header>
      <div className="invoice-detail-body"><section className="invoice-detail-summary"><div><small>Sipariş Durumu</small><Badge value={selectedItem.shipmentStatus} /></div><div className="invoice-detail-invoice-status"><small>Fatura Durumu</small><InvoiceStatusBadge icon={<InvoiceGlyph kind={invoiceGlyphKind(invoiceWorkspaceStatus(selectedItem).value)} />} status={invoiceWorkspaceStatus(selectedItem).value} />{handSetInvoiceStatus(selectedItem.manualInvoiceStatus) && <small className="invoice-hand-set-note">{handSetInvoiceStatusNote}</small>}{selectedItem.marketplaceInvoiceReadErrorSummary && <small className="invoice-detail-error-reason">Pazaryeri fatura durumu güncellenemedi: {selectedItem.marketplaceInvoiceReadErrorSummary}</small>}{selectedItem.marketplaceInvoiceReadErrorCode && <code className="invoice-detail-error-code">Pazaryeri kontrol hatası: {selectedItem.marketplaceInvoiceReadErrorCode}</code>}{selectedItem.invoiceErrorCode && <code className="invoice-detail-error-code">Hata kodu: {selectedItem.invoiceErrorCode}</code>}</div><div><small>Toplam</small><strong title={formatMoney(selectedItem.amount, selectedItem.currency)}>{formatMoney(selectedItem.amount, selectedItem.currency)}</strong></div><div><small>Kargo / Takip</small><div className="cargo-provider-display invoice-detail-cargo"><CargoProviderIcon value={selectedItem.cargoProviderName ?? 'Kargo bilgisi yok'} fallbackText /></div><strong>{selectedItem.cargoTrackingNumber ?? 'Takip no yok'}</strong></div></section>
        <section className="invoice-detail-section invoice-summary-section"><div className="invoice-detail-section-heading"><div><h3>Fatura Bilgileri<TitleHint label="Fatura Bilgileri">Mali fatura, pazaryerindeki fatura ve teslim kanıtı ayrı izlenir.</TitleHint></h3></div></div><div className="invoice-detail-summary-facts">{selectedItem.invoiceNumber?.trim() && <div><small>Mali Fatura Numarası</small><strong>{selectedItem.invoiceNumber}</strong></div>}<div><small>Mali Fatura</small><Badge value={selectedItem.fiscalStatus ?? 'NONE'} label={statusLabel(selectedItem.fiscalStatus ?? 'NONE')} /></div><div><small>Pazaryerindeki Fatura</small><Badge value={selectedItem.platformInvoiceStatus ?? 'UNKNOWN'} label={statusLabel(selectedItem.platformInvoiceStatus ?? 'UNKNOWN')} tone={selectedItem.platformInvoiceStatus === 'INVOICED' ? 'good' : selectedItem.platformInvoiceStatus === 'UNKNOWN' ? 'warn' : 'neutral'} /></div><div><small>İletim Kanıtı</small><Badge value={selectedItem.deliveryStatus ?? selectedItem.invoiceDeliveryStatus ?? 'NOT_SENT'} tone={invoiceDeliveryTone(selectedItem.deliveryStatus ?? selectedItem.invoiceDeliveryStatus)} label={invoiceDeliveryLabel(selectedItem.deliveryStatus ?? selectedItem.invoiceDeliveryStatus)} />{selectedItem.invoiceDeliveryReference && <small>Referans: {selectedItem.invoiceDeliveryReference}</small>}</div><div><small>Son Başarılı Kontrol</small><strong>{selectedItem.lastSuccessfulCheckAt ? formatDateTime(selectedItem.lastSuccessfulCheckAt) : 'Henüz başarılı kontrol yok'}</strong></div></div>{platformInvoiceLinkUnavailable(selectedItem) && <p className="invoice-detail-muted">Pazaryerinde fatura var; pazaryeri fatura bağlantısını paylaşmıyor.</p>}{isInvoiceFailureStatus(selectedItem.invoiceStatus) && <div className="invoice-detail-callout is-danger" role="alert"><UiIcon name="alert" /><span><strong>{invoiceFailureReason(selectedItem.invoiceErrorCode)}</strong> {invoiceFailureGuidance(selectedItem.invoiceErrorCode)}</span></div>}{selectedItem.deliveryRetry && <div className="invoice-detail-callout invoice-delivery-retry" role="status"><UiIcon name="refresh" /><span><strong>{invoiceDeliveryRetryText(selectedItem.deliveryRetry)}</strong> {invoiceDeliveryRetryDetail(selectedItem.deliveryRetry)}</span>{selectedItem.deliveryRetry.state !== 'IN_PROGRESS' && selectedItem.invoiceId && <button type="button" className="secondary" onClick={() => { setManualConfirmation({ kind: 'retryDelivery', item: selectedItem }); setSelectedItem(null) }} disabled={deliveryRetry.isPending}>Tekrar Gönder</button>}</div>}{selectedItem.returnDocumentNote && <ReturnDocumentCallout note={selectedItem.returnDocumentNote} />}{selectedItem.saleReturnScope && selectedItem.saleReturnNote && <SaleReturnCallout scope={selectedItem.saleReturnScope} note={selectedItem.saleReturnNote} />}{(invoiceReferenceMarketplaceHref(selectedItem) || selectedItem.manualInvoiceDocumentUrl || (selectedItem.invoiceId && selectedItem.invoiceDocumentAvailable)) && <div className="invoice-detail-links">{invoiceReferenceMarketplaceHref(selectedItem) && <a className="invoice-document-link" href={invoiceReferenceMarketplaceHref(selectedItem)!} target="_blank" rel="noreferrer"><UiIcon name="externalLink" />Pazaryerindeki Güncel Fatura Bağlantısını Aç</a>}{selectedItem.manualInvoiceDocumentUrl && <a className="invoice-document-link" href={selectedItem.manualInvoiceDocumentUrl} target="_blank" rel="noreferrer"><UiIcon name="externalLink" />Manuel Fatura Belgesini Aç</a>}{selectedItem.invoiceId && selectedItem.invoiceDocumentAvailable && <a className="invoice-document-link" href={`/api/v1/invoices/${selectedItem.invoiceId}/documents/latest/content`} target="_blank" rel="noreferrer"><UiIcon name="externalLink" />Mali Sağlayıcı Yerel PDF’sini Aç</a>}</div>}{selectedItem.manualInvoiceDocumentId && <div className="invoice-detail-summary-facts"><div><small>Manuel platform belgesi</small><Badge value={manualInvoiceDeliveryLabel(selectedItem.manualInvoiceDeliveryStatus)} tone={selectedItem.manualInvoiceDeliveryStatus === 'CONFIRMED' ? 'good' : 'neutral'} />{selectedItem.manualInvoiceDeliveryErrorCode && <small>{selectedItem.manualInvoiceDeliveryErrorCode}</small>}</div>{selectedItem.manualInvoiceNumber && <div><small>Belge numarası</small><strong>{selectedItem.manualInvoiceNumber}</strong></div>}</div>}<div className="invoice-detail-document-actions">{selectedItem.manualInvoiceDocumentId && selectedItem.manualInvoiceDeliveryStatus !== 'CONFIRMED' && <button type="button" onClick={() => manualInvoiceDelivery.mutate(selectedItem)} disabled={(manualInvoiceDelivery.isPending && manualInvoiceDelivery.variables?.orderId === selectedItem.orderId) || manualDeliveryQueued(selectedItem) || !selectedItem.manualInvoiceIssuedAt}>{manualInvoiceDelivery.isPending && manualInvoiceDelivery.variables?.orderId === selectedItem.orderId ? 'Kuyruğa Alınıyor…' : manualDeliveryQueued(selectedItem) ? 'Platforma İletim Sırada' : manualInvoiceDeliveryActionLabel(selectedItem.manualInvoiceDeliveryStatus)}</button>}{selectedItem.platformCode === 'SHOPIFY' && <button type="button" className="secondary" disabled={!selectedItem.invoiceCreationEnabled && !selectedItem.invoiceId} title={!selectedItem.invoiceCreationEnabled && !selectedItem.invoiceId ? invoiceCreationDisabledHelp : undefined} onClick={() => { setShopifyStatusItem(selectedItem); setSelectedItem(null) }}>Fatura Durumunu Değiştir</button>}</div></section>
        {Boolean(selectedItem.previousPlatformInvoiceReferences?.length) && <section className="invoice-detail-section"><details className="invoice-platform-reference-history"><summary>Önceki Pazaryeri Fatura Referansları ({selectedItem.previousPlatformInvoiceReferences!.length})</summary>{selectedItem.previousPlatformInvoiceReferences!.map((reference, index) => <div className="invoice-detail-document-actions" key={`${reference.changedAt}-${index}`}><span>{reference.invoiceNumber ? `Fatura ${reference.invoiceNumber} · ` : ''}{formatDateTime(reference.changedAt)} · {reference.changeReason}</span>{safeInvoiceReferenceUrl(reference.invoiceUrl) && <a className="invoice-document-link" href={safeInvoiceReferenceUrl(reference.invoiceUrl)!} target="_blank" rel="noreferrer"><UiIcon name="externalLink" />Geçmiş Bağlantıyı Aç</a>}</div>)}</details></section>}
        <section className="invoice-detail-section"><div className="invoice-detail-section-heading"><h3>Ürünler</h3><span>{selectedItem.lines?.length ?? selectedItem.productCount} kalem</span></div><div className="invoice-detail-lines">{(selectedItem.lines ?? []).map((line, index) => <article className="invoice-detail-line" key={`${line.sku}-${index}`}>{line.imageUrl ? <InvoiceDetailLineImage url={line.imageUrl} title={line.description} /> : <span className="invoice-detail-line-media"><UiIcon name="image" /></span>}<div><strong>{line.description}</strong><small>Stok Kodu: {line.sku || '—'} · Barkod: {line.barcode || '—'}</small><small>{line.quantity} adet · Birim {formatMoney(line.unitPrice, selectedItem.currency)} · KDV %{line.vatRate}</small>{returnedLineText(line) && <small className="invoice-line-returned">{returnedLineText(line)}</small>}</div></article>)}{!selectedItem.lines?.length && <p className="invoice-detail-muted">Ürün satırı detayına ulaşılamadı; sipariş kaydı korunuyor.</p>}</div></section>
        {addressLines(selectedItem.shipmentAddressJson).length || addressLines(selectedItem.invoiceAddressJson).length ? <section className="invoice-detail-addresses">{addressLines(selectedItem.shipmentAddressJson).length > 0 && <article><h3>Teslimat Adresi</h3>{addressLines(selectedItem.shipmentAddressJson).map(line => <span key={`${line.label}:${line.value}`}><strong>{line.label}:</strong> {line.value}</span>)}</article>}{addressLines(selectedItem.invoiceAddressJson).length > 0 && <article><h3>Fatura Adresi</h3>{addressLines(selectedItem.invoiceAddressJson).map(line => <span key={`${line.label}:${line.value}`}><strong>{line.label}:</strong> {line.value}</span>)}</article>}</section> : <p className="invoice-detail-address-note">Pazaryeri sipariş kaydında adres bilgisi bulunmuyor.</p>}
      </div><footer className="invoice-detail-footer">{selectedItem.allowedActions?.includes('CHECK_PLATFORM') && <button type="button" className="secondary invoice-detail-platform-refresh" onClick={() => invoiceReconcile.mutate(selectedItem)} disabled={invoiceReconcile.isPending || !platformInvoiceCheckAvailable(selectedItem.platformCode)} title={platformInvoiceCheckUnavailableReason(selectedItem.platformCode) ?? 'Pazaryeri fatura bilgisini platformdan yeniden okur'}>{invoiceReconcile.isPending ? 'Güncelleniyor…' : 'Platformdan Bilgileri Güncelle'}</button>}<span className="invoice-detail-footer-gap" /><button type="button" className="secondary" onClick={() => setSelectedItem(null)}>Kapat</button>{selectedItem.invoiceId && <Link className="button-link invoice-detail-open-record" to={`/invoices/${selectedItem.invoiceId}`}>Fatura Kaydını Aç <UiIcon name="externalLink" /></Link>}</footer>
    </DialogSurface></div>}
    {!provider?.hasCredential && Boolean(pageData?.hasPendingMarketplaceInvoices) && <div className="unknown invoice-provider-notice"><strong>E-Faturam bağlantısı hazır değil</strong><p>Fatura oluşturmak için sipariş bağlantısıyla aynı ortamda (test veya canlı) etkin ve API bilgileri kayıtlı bir E-Faturam bağlantısı gerekir.</p><Link className="button-link" to="/integrations">Bağlantıyı Yönet</Link></div>}
    {shopifyStatusItem && <ShopifyInvoiceStatusDialog orderNumber={displayInvoiceOrderNumber(shopifyStatusItem.orderNumber)} invoiceStatus={shopifyStatusItem.invoiceStatus} manualInvoiceStatus={shopifyStatusItem.manualInvoiceStatus} resolvePackageId={() => shopifyStatusItem.packageId} onClose={() => setShopifyStatusItem(null)} onFeedback={setMessage} />}
    {manualUploadItem && <InvoiceWorkspaceUploadModal item={manualUploadItem} onClose={() => setManualUploadItem(null)} onFeedback={setMessage} />}
    {manualStatusBatch && <InvoiceWorkspaceBulkStatusModal items={manualStatusBatch} onClose={() => setManualStatusBatch(null)} onFeedback={setMessage} />}
    {reviewMarkRows && <InvoiceReviewMarkModal rows={reviewMarkRows.map(row => ({ packageId: row.packageId, orderNumber: displayInvoiceOrderNumber(row.orderNumber), reviewReason: row.reviewReason, reviewKey: row.reviewKey }))} onClose={() => setReviewMarkRows(null)} onDone={() => { selection.remove(reviewMarkRows.map(row => row.packageId)); setReviewMarkRows(null) }} onFeedback={(text, kind) => setMessage(text, kind, { title: kind === 'error' ? 'İşaretlenemedi' : 'Çözüldü Olarak İşaretlendi', operation: 'İncelenecekler' })} />}
    {manualConfirmation && <InvoiceManualConfirmationModal kind={manualConfirmation.kind} item={manualConfirmation.item} onCancel={() => setManualConfirmation(null)} onConfirm={runManualConfirmation} />}
    {previewTargets && <InvoiceWorkspacePreviewModal targets={previewTargets} onClose={() => setPreviewTargets(null)} onNotice={(text, kind, context) => setMessage(text, kind, context)} onComplete={() => { selection.remove(previewTargets.map(target => target.packageId)); void Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), ...invoiceCopies().map(queryKey => client.invalidateQueries({ queryKey }))]) }} />}
  </section>
}

type ManualConfirmationKind = 'delivered' | 'reviewDelivered' | 'replace' | 'replaceRejected' | 'noRemote' | 'retryDelivery'
// A delivery the marketplace read sent to review (REVIEW_REQUIRED): the operator checked the seller panel. Only the
// panel record changes; nothing is sent to the marketplace or to E-Faturam.
function deliveryUnderReview(item: Pick<InvoiceWorkspace, 'deliveryStatus' | 'invoiceDeliveryStatus'>) { return (item.deliveryStatus ?? item.invoiceDeliveryStatus) === 'REVIEW_REQUIRED' }
// B14A-05 (audit 6 Dec 2026): E-Faturam read the invoice as a document error (29) or faulty (405), so no valid document
// exists. The owner may close the record and invoice the order anew; the server reads the status again first and refuses
// anything else (InvoiceProviderRejectionPolicy).
// Third review: an e-Archive is never re-issued here (every documented gibStatus keeps it with the tax authority); the
// action stays visible but closed, with the way that works.
const eArchiveReissueClosedReason = 'e-Arşivde yeni fatura kesimi buradan açılmaz: E-Faturam belgeyi GİB raporlamasında gösteriyor. Faturayı E-Faturam portalında iptal edip “Portalda İptal Ettim, Yeni Fatura Kes”i kullanın.'
// The provider read the invoice and refused it (REMOTE_STATUS_*), or reads it as valid while the order holds a manual
// invoice document (MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS, a surplus invoice the owner may cancel on the portal): it has
// a provider id, so "Portalda İptal Ettim" applies (the server reads the status first and replaces it only if cancelled).
function hasProviderRefusal(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return item.invoiceStatus === 'FATURA_REDDEDILDI'
    && (Boolean(item.invoiceErrorCode?.startsWith('REMOTE_STATUS_')) || item.invoiceErrorCode === 'MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS')
}
// The provider holds a record of this invoice: "Sağlayıcıda Fatura Yok" is always refused there, so it is not offered.
function providerHoldsInvoiceRecord(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return hasProviderRefusal(item) || item.invoiceErrorCode === 'INVOICE_ISSUE_DATE_UNVERIFIED'
}
// E-Faturam 105 (Reddedildi, "Yanıt verilenler için"): the buyer rejected the commercial invoice (InvoiceProblemNoticePolicy.
// BuyerRejectedCode). The provider holds it and only an e-Archive is cancelled on the portal: no retry, no portal cancellation.
function isBuyerRejectedInvoice(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return item.invoiceStatus === 'FATURA_REDDEDILDI' && item.invoiceErrorCode === 'REMOTE_STATUS_105'
}
// The server sets such a record aside only for the owner and the administrators (BuyerRejectedInvoices.ElevatedRequiredCode).
const buyerRejectedManualDeniedReason = 'Alıcının reddettiği faturanın yerine manuel belge eklemek yalnız sahip ve yöneticiler içindir.'
const buyerRejectedActionTitle = 'Alıcı faturayı reddetti; panel yeni fatura kesmez. Yeni fatura gerekiyorsa E-Faturam portalında düzenleyip Manuel Fatura Ekle ile ekleyin.'
function isProviderRejectedInvoice(item: Pick<InvoiceWorkspace, 'invoiceStatus' | 'invoiceErrorCode'>) {
  return item.invoiceStatus === 'FATURA_REDDEDILDI' && (item.invoiceErrorCode === 'REMOTE_STATUS_29' || item.invoiceErrorCode === 'REMOTE_STATUS_405')
}

const manualConfirmationCopy: Record<ManualConfirmationKind, { title: string; confirm: string; tone: 'primary' | 'warn' | 'danger'; note: string }> = {
  delivered: { title: 'Pazaryerinde Gördüm, Tamamla', confirm: 'Faturayı Tamamla', tone: 'primary' as const, note: 'Onaylarsanız fatura tamamlandı olarak işaretlenir ve tekrar gönderilmez.' },
  reviewDelivered: { title: 'İletildi Say', confirm: 'İletildi Say', tone: 'primary' as const, note: 'Onaylarsanız yalnız paneldeki kayıt “iletildi” olarak tamamlanır. Pazaryerine veya E-Faturam’a hiçbir şey gönderilmez.' },
  replace: { title: 'Portalda İptal Ettim, Yeni Fatura Kes', confirm: 'İptal Edildi, Yeni Fatura Kes', tone: 'warn' as const, note: 'Onaylarsanız bu fatura panelde iptal olarak kapanır ve aynı siparişe yeni fatura kesebilirsiniz. Portalda iptal edilmemiş bir fatura için bunu yapmayın.' },
  replaceRejected: { title: 'Sağlayıcı Reddetti, Yeni Fatura Kes', confirm: 'Kaydı Kapat, Yeni Fatura Kes', tone: 'warn' as const, note: 'Onaylarsanız faturanın durumu E-Faturam’dan yeniden okunur. Hâlâ hatalı belge (29 veya 405) görünüyorsa bu kayıt kapanır ve aynı siparişe yeni fatura kesebilirsiniz; başka bir durumda kayıt değiştirilmez. Yeni fatura ayrıca onayınızla kesilir.' },
  noRemote: { title: 'Sağlayıcıda Fatura Yok, Yeniden Gönder', confirm: 'Yeniden Gönderilebilir Yap', tone: 'danger' as const, note: 'Onaylarsanız bu fatura yeniden gönderilebilir hâle gelir. Portalda fatura varsa mükerrer fatura oluşur.' },
  retryDelivery: { title: 'Tekrar Gönder', confirm: 'Tekrar Gönder', tone: 'primary' as const, note: 'Yeni fatura kesilmez. Kesilmiş faturanın belgesi gerekirse E-Faturam’dan yeniden alınır ve pazaryerine iletilir; pazaryerine ulaşmış olabilecek bir iletim tekrar gönderilmez.' },
}

// The manual invoice confirmations, formerly browser dialogs: the order, the invoice and what the choice does.
function InvoiceManualConfirmationModal({ kind, item, onCancel, onConfirm }: { kind: ManualConfirmationKind; item: InvoiceWorkspace; onCancel: () => void; onConfirm: () => void }) {
  const copy = manualConfirmationCopy[kind]
  const searchRequired = kind === 'noRemote' && needsOrderNumberSearch(item)
  const [searched, setSearched] = useState(false)
  const orderNumber = displayInvoiceOrderNumber(item.orderNumber)
  const description = kind === 'reviewDelivered'
    ? `${orderNumber} siparişinde pazaryerinde görünen fatura ${item.invoiceNumber ?? 'bu fatura'} mı? Pazaryeri satıcı panelinde kontrol ettiyseniz iletildi sayın.`
    : kind === 'delivered'
    ? `${orderNumber} siparişinde ${item.invoiceNumber ?? 'mevcut'} numaralı faturayı pazaryerinin satıcı panelinde gördünüz mü?`
    : kind === 'replace'
      ? `${orderNumber} için ${item.invoiceNumber ?? 'mevcut'} numaralı faturayı E-Faturam portalında iptal ettiniz mi?`
      : kind === 'replaceRejected'
        ? `E-Faturam ${orderNumber} siparişinin ${item.invoiceNumber ?? 'mevcut'} numaralı faturasını hatalı belge olarak bildirdi. Bu kayıt kapatılıp siparişe yeni fatura kesilmesi açılsın mı?`
      : kind === 'retryDelivery'
        ? `${orderNumber} siparişinin ${item.invoiceNumber ?? 'kesilmiş'} numaralı faturası pazaryerine şimdi yeniden iletilsin mi?`
        : searchRequired
          ? `E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; panel faturanın kesilmediğini bilemez. E-Faturam portalında ${orderNumber} sipariş numarasıyla arayıp fatura olmadığını gördünüz mü?`
          : `${orderNumber} için E-Faturam portalında fatura olmadığını doğruladınız mı?`
  return <Modal open title={copy.title} description={description} className="invoice-confirm-modal" onClose={onCancel} footer={<><button type="button" className="secondary" onClick={onCancel}>Vazgeç</button><button type="button" className={copy.tone === 'danger' ? 'destructive' : 'primary'} disabled={searchRequired && !searched} onClick={onConfirm}>{copy.confirm}</button></>}>
    <div className="invoice-confirm-order"><PlatformMark code={item.platformCode} name={item.platformDisplayName} /><span><strong>{orderNumber}</strong><small>{invoiceCustomerDisplayName(item)}{item.invoiceNumber ? ` · ${item.invoiceNumber}` : ''}</small></span><InvoiceStatusBadge icon={<InvoiceGlyph kind={invoiceGlyphKind(item.invoiceStatus)} />} status={item.invoiceStatus} /></div>
    <p className={`invoice-confirm-note is-${copy.tone}`}><UiIcon name="alert" />{copy.note}</p>
    {searchRequired && <label className="check"><input type="checkbox" checked={searched} onChange={event => setSearched(event.target.checked)} /> E-Faturam portalında {orderNumber} sipariş numarasıyla aradım, fatura yok.</label>}
  </Modal>
}

function InvoiceWorkspaceBulkStatusModal({ items, onClose, onFeedback }: { items: InvoiceWorkspace[]; onClose: () => void; onFeedback: (message: string, kind: InvoiceNoticeKind, context?: NotificationContext) => void }) {
  const client = useQueryClient()
  const [status, setStatus] = useState<'PENDING' | 'UPLOADED'>('PENDING')
  const update = useMutation({
    mutationFn: () => setManualInvoiceStatus(items.map(item => item.packageId), status),
    onSuccess: async result => {
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), ...invoiceCopies().map(queryKey => client.invalidateQueries({ queryKey }))])
      const label = status === 'UPLOADED' ? 'Faturası yüklendi' : 'Fatura bekliyor'
      const reopened = result.reopenedCount ? ` ${result.reopenedCount} siparişte iptal edilen faturanın linki geçersiz sayıldı; yeni fatura kesilebilir.` : ''
      const platforms = [...new Set(items.map(item => item.platformCode))]
      // The old status is named only when every selected order was in the same one.
      const previous = [...new Set(items.map(item => item.manualInvoiceStatus ?? ''))]
      const previousLabel = previous.length === 1 && previous[0] ? (previous[0] === 'UPLOADED' ? 'Faturası yüklendi' : 'Fatura bekliyor') : undefined
      onFeedback(`${result.updatedCount} sipariş “${label}” olarak işaretlendi. Dosya yüklenmedi, pazaryerine fatura gönderilmedi.${reopened}`, 'success', {
        title: 'Fatura Durumu Güncellendi',
        operation: 'Fatura durumunu elle işaretleme',
        platformCode: platforms.length === 1 ? platforms[0] : undefined,
        statusChange: { from: previousLabel, to: label },
        items: items.map(item => ({ kind: 'order' as const, id: item.orderId, label: `#${item.orderNumber.replace(/^#+/u, '')}`, href: notificationLinks.order(item.orderNumber), result: 'success' as const })),
        record: true
      })
      onClose()
    },
    onError: error => onFeedback(error instanceof Error ? error.message : 'Fatura durumları güncellenemedi.', 'error')
  })
  const reopenNote = status === 'PENDING' ? invoiceReopenNote(items.map(item => item.platformCode)) : null
  const single = items.length === 1 ? items[0] : null
  return <div className="workspace-modal-backdrop" role="presentation" onMouseDown={() => { if (!update.isPending) onClose() }}><DialogSurface as="section" onClose={() => { if (!update.isPending) onClose() }} className="workspace-modal shopify-invoice-status-modal" aria-labelledby="invoice-workspace-bulk-status-title" onMouseDown={event => event.stopPropagation()}><header><div><p className="eyebrow">{single ? single.platformDisplayName : 'Toplu Fatura Durumu'}</p><h2 id="invoice-workspace-bulk-status-title">{single ? 'Fatura Durumunu Güncelle' : 'Seçilen Siparişlerin Fatura Durumunu Güncelle'}<TitleHint label={single ? 'Fatura Durumunu Güncelle' : 'Seçilen Siparişlerin Fatura Durumunu Güncelle'}>Yalnızca panel kaydı güncellenir; fatura dosyası yüklenmez, pazaryerine fatura gönderilmez. Faturayı pazaryerinin kendi panelinden yüklediğiniz siparişler için kullanın.</TitleHint></h2><p>{single ? displayInvoiceOrderNumber(single.orderNumber) : `${items.length} sipariş`}</p></div><button type="button" className="modal-close" onClick={onClose} disabled={update.isPending} aria-label="Pencereyi kapat"><UiIcon name="close" /></button></header><div className="shopify-invoice-status-form"><label htmlFor="invoice-bulk-status"><span>Yeni Fatura Durumu</span><PanelSelect id="invoice-bulk-status" ariaLabel="Yeni fatura durumu" value={status} onChange={setStatus} disabled={update.isPending} options={[{ value: 'PENDING' as const, label: 'Fatura Bekliyor' }, { value: 'UPLOADED' as const, label: 'Faturası Yüklendi' }]} /></label>{reopenNote && <ul className="invoice-status-notes" role="note" aria-label="Bilgilendirme"><li>{reopenNote}</li></ul>}<ul className="invoice-bulk-status-orders">{items.map(item => <li key={item.packageId}><span className="invoice-bulk-status-platform"><PlatformSquareMark code={item.platformCode} name={item.platformDisplayName} size="sm" labelled /></span><span className="invoice-bulk-status-order">{displayInvoiceOrderNumber(item.orderNumber)}<small>{personName(item.customerName)} · {formatDate(item.orderedAt)}</small></span><span className="invoice-bulk-status-value">{invoiceStatusLabel(invoiceWorkspaceStatus(item).value)}</span></li>)}</ul><footer><button type="button" className="secondary" onClick={onClose} disabled={update.isPending}>Vazgeç</button><button type="button" onClick={() => update.mutate()} disabled={update.isPending}>{update.isPending ? 'Güncelleniyor…' : `${items.length} Siparişi Güncelle`}</button></footer></div></DialogSurface></div>
}

function InvoiceWorkspaceUploadModal({ item, onClose, onFeedback }: { item: InvoiceWorkspace; onClose: () => void; onFeedback: (message: string, kind: InvoiceNoticeKind) => void }) {
  const client = useQueryClient()
  const [file, setFile] = useState<File | null>(null)
  const [invoiceUrl, setInvoiceUrl] = useState('')
  const [invoiceNumber, setInvoiceNumber] = useState(item.manualInvoiceNumber ?? '')
  const [issuedAt, setIssuedAt] = useState(toDateTimeLocal(item.manualInvoiceIssuedAt))
  const [message, setMessage] = useState('')
  const [dragging, setDragging] = useState(false)
  const upload = useMutation({
    mutationFn: async () => {
      await uploadManualInvoiceDocument(item, file, invoiceUrl, invoiceNumber, issuedAt)
    },
    onSuccess: async () => {
      onFeedback('Manuel fatura belgesi siparişe kaydedildi. Platforma iletim başlamadı; iletimi ayrı düğmeden başlatabilirsiniz.', 'success')
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspaceSummary() }), client.invalidateQueries({ queryKey: queryKeys.invoiceWorkspacePage() }), client.invalidateQueries({ queryKey: queryKeys.orders() }), ...invoiceCopies().map(queryKey => client.invalidateQueries({ queryKey }))])
      onClose()
    },
    onError: error => { const errorMessage = error instanceof Error ? error.message : 'Manuel fatura belgesi kaydedilemedi.'; setMessage(errorMessage); onFeedback(errorMessage, 'error') }
  })
  function choose(selected: File | undefined) { if (selected) { setFile(selected); setInvoiceUrl(''); setMessage('') } }
  const hasOneSource = Boolean(file) !== Boolean(invoiceUrl.trim())
  return <div className="workspace-modal-backdrop" role="presentation" onMouseDown={() => { if (!upload.isPending) onClose() }}><DialogSurface as="section" onClose={() => { if (!upload.isPending) onClose() }} className="workspace-modal invoice-upload-modal invoice-workspace-upload-modal" aria-labelledby="invoice-workspace-upload-title" onMouseDown={event => event.stopPropagation()}>
    <header><div><p className="eyebrow">{item.platformDisplayName.toLocaleUpperCase('tr-TR')} · {displayInvoiceOrderNumber(item.orderNumber)}</p><h2 id="invoice-workspace-upload-title">Siparişe Manuel Fatura Belgesi Ekle<TitleHint label="Siparişe Manuel Fatura Belgesi Ekle">Belge, e-Faturam bağlantısı veya mali taslak gerektirmeden kaydedilir; platforma gönderim başlatmaz.{item.manualInvoiceDocumentId ? ' Yeni belge siparişin güncel manuel sürümü olur; eski sürüm ve gönderim geçmişi korunur.' : ''}</TitleHint></h2></div><button type="button" className="modal-close" onClick={onClose} disabled={upload.isPending} aria-label="Pencereyi kapat"><UiIcon name="close" /></button></header>
    <div className="invoice-upload-context"><div><small>Mali Fatura Kaydı</small><InvoiceStatusBadge icon={<InvoiceGlyph kind={invoiceGlyphKind(item.invoiceStatus)} />} status={item.invoiceStatus} /></div><div><small>Platform Belgesi</small><Badge value={manualInvoiceDeliveryLabel(item.manualInvoiceDeliveryStatus)} tone={item.manualInvoiceDeliveryStatus === 'CONFIRMED' ? 'good' : 'neutral'} /></div></div>
    {item.manualInvoiceDocumentUrl && <a className="invoice-document-link" href={item.manualInvoiceDocumentUrl} target="_blank" rel="noreferrer">Mevcut Manuel Belgeyi Aç <UiIcon name="externalLink" /></a>}
    {item.invoiceId && item.invoiceDocumentAvailable && <a className="invoice-document-link" href={`/api/v1/invoices/${item.invoiceId}/documents/latest/content`} target="_blank" rel="noreferrer">Mali Sağlayıcı Belgesini Aç <UiIcon name="externalLink" /></a>}
    <label className="invoice-upload-field"><span>Fatura Numarası</span><input value={invoiceNumber} onChange={event => setInvoiceNumber(event.target.value)} maxLength={64} placeholder="Fatura numarası" /></label>
    <label className="invoice-upload-field"><span>Fatura Tarihi</span><input type="datetime-local" value={issuedAt} onChange={event => setIssuedAt(event.target.value)} /></label>
    <label className="invoice-upload-field"><span>Mevcut HTTPS Fatura Bağlantısı</span><input type="url" value={invoiceUrl} onChange={event => { setInvoiceUrl(event.target.value); if (event.target.value) setFile(null) }} placeholder="https://…" /></label>
    <div className="invoice-upload-or">veya PDF dosyası</div>
    <label className={`invoice-dropzone${dragging ? ' dragging' : ''}`} onDragEnter={event => { event.preventDefault(); setDragging(true) }} onDragOver={event => event.preventDefault()} onDragLeave={() => setDragging(false)} onDrop={event => { event.preventDefault(); setDragging(false); choose(event.dataTransfer.files[0]) }}><input type="file" accept=".pdf,application/pdf" onChange={event => choose(event.target.files?.[0])} /><span className="invoice-upload-icon" aria-hidden="true"><UiIcon name="upload" /></span><strong>{file ? file.name : 'PDF Dosyasını Seçin'}</strong><small>{file ? `${(file.size / 1024 / 1024).toFixed(2)} MB` : 'PDF · En fazla 10 MB'}</small><b>Dosya Seç</b></label>
    {message && <p className="error" role="alert">{message}</p>}
    <footer><button type="button" className="secondary" onClick={onClose} disabled={upload.isPending}>Vazgeç</button><button type="button" disabled={!hasOneSource || !issuedAt || upload.isPending} onClick={() => upload.mutate()}>{upload.isPending ? 'Kaydediliyor…' : 'Belgeyi Kaydet'}</button></footer>
  </DialogSurface></div>
}

// Issuing, cancelling and sending to the marketplace: owner and administrators only (RoleAuthorizationMiddleware).
const invoiceSendActions = new Set(['SUBMIT', 'CANCEL', 'DELIVER', 'RETRY_DELIVERY'])

export function InvoiceDetailPage() {
  const shellBack = useBackTarget({ to: '/invoices', label: 'Faturalar' })
  const { id = '' } = useParams(); const [searchParams] = useSearchParams(); const client = useQueryClient(); const [notice, setNoticeState] = useState(''); const [noticeKind, setNoticeKind] = useState<InvoiceNoticeKind>('info'); const [confirmed, setConfirmed] = useState(false); const [uploadFile, setUploadFile] = useState<File | null>(null)
  // Every notice of this page is about this invoice: its number (or its order's) and a link back to it.
  function setNotice(value: string, kind: InvoiceNoticeKind = 'info') {
    setNoticeState(value); setNoticeKind(kind)
    const invoice = query.data
    if (value && kind !== 'pending') appendNotification({ message: value, kind, subject: invoice ? { kind: 'invoice', id: invoice.id, label: invoice.invoiceNumber ?? `#${invoice.orderNumber} faturası`, href: notificationLinks.invoice(invoice.id) } : undefined })
  }
  useEffect(() => {
    if (!notice) return
    const timeout = window.setTimeout(() => setNoticeState(''), noticeKind === 'info' ? 7000 : 5500)
    return () => window.clearTimeout(timeout)
  }, [notice, noticeKind])
  const query = useQuery({ queryKey: queryKeys.invoice(id), queryFn: ({ signal }) => hubApi<InvoiceDetail>(`/invoices/${id}`, { signal }) })
  const canSend = useCanSendInvoices()
  const followJobs = useJobOutcomeNotice()
  const operation = useMutation({
    mutationFn: async ({ action, invoice }: { action: string; invoice: InvoiceDetail }) => {
      if (action === 'VALIDATE') return hubApi<InvoiceDetail>(`/invoices/${id}/validate`, { method: 'POST', headers: { 'If-Match': `"v${invoice.version}"` } })
      if (action === 'RECONCILE') return hubApi(`/invoices/${id}/reconcile-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() } })
      const endpoint = action === 'SUBMIT' ? 'submit-jobs' : action === 'STAGE_CAPABILITY_PROBE' ? 'stage-capability-probe-jobs' : action === 'DELIVER' ? 'marketplace-delivery-jobs' : action === 'RETRY_DELIVERY' ? 'delivery-retry-jobs' : 'cancellation-jobs'
      const versionless = action === 'DELIVER' || action === 'RETRY_DELIVERY'
      return hubApi(`/invoices/${id}/${endpoint}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), ...(!versionless ? { 'If-Match': `"v${invoice.version}"` } : {}) }, ...(action === 'STAGE_CAPABILITY_PROBE' ? {} : { body: JSON.stringify({ confirmed }) }) })
    },
    onSuccess: (value, variables) => {
      if (variables.action === 'VALIDATE') setNotice(...localValidationNotice(value as InvoiceDetail | null))
      else setNotice(variables.action === 'RETRY_DELIVERY' ? 'Fatura yeniden gönderiliyor; sonuç gelince bildirilecek. Yeni fatura kesilmedi.' : 'İşlem başladı; sonuç gelince bildirilecek.', 'info')
      setConfirmed(false); void Promise.all(invoiceCopies(id).map(queryKey => client.invalidateQueries({ queryKey })))
      // A send is followed to its result (gönderildi / gönderilemedi with the reason); the page's own status follows too.
      const jobId = (value as { jobId?: string } | null)?.jobId
      const what = variables.action === 'SUBMIT' ? 'fatura kesimi' : variables.action === 'CANCEL' ? 'fatura iptali' : 'fatura iletimi'
      if (jobId && variables.action !== 'VALIDATE') followJobs([{ jobId, platformName: variables.action === 'SUBMIT' || variables.action === 'CANCEL' ? platformDisplayNames.TRENDYOL_EFATURAM : 'Pazaryeri', what }], { operation: what, subject: { kind: 'invoice', id: variables.invoice.id, label: variables.invoice.invoiceNumber ?? `#${variables.invoice.orderNumber} faturası` } })
    },
    onError: error => setNotice(error instanceof Error ? error.message : 'İşlem başarısız.', 'error')
  })
  const upload = useMutation({
    mutationFn: (file: File) => { const form = new FormData(); form.append('file', file); return sendInvoiceDocumentUpload(id, file, key => hubApi<ApiAnswer<'postInvoicesByIdDocumentsManual'>>(`/invoices/${id}/documents/manual`, { method: 'POST', headers: { 'Idempotency-Key': key }, body: form })) },
    onSuccess: async result => { setNotice(result.duplicate ? 'Bu fatura belgesi zaten güvenli arşivde bulunuyor.' : 'Fatura belgesi güvenli özel arşive yüklendi. Belge henüz pazaryerine veya E‑Faturam’a iletilmedi.', 'success'); setUploadFile(null); await Promise.all(invoiceCopies(id).map(queryKey => client.invalidateQueries({ queryKey }))) },
    onError: error => setNotice(error instanceof Error ? error.message : 'Fatura belgesi yüklenemedi.', 'error')
  })
  if (query.isLoading) return <section className="content"><Busy /></section>; if (query.isError || !query.data) return <section className="content"><ErrorBox error={query.error} onRetry={() => void query.refetch()} /></section>; const invoice = query.data
  const detailStatus = invoiceAwaitsProviderAnswer(invoice.status, invoice.lastErrorCode) ? providerAnswerAwaitedStatus : invoice.status
  const protectedActions = invoice.requiresSensitiveConfirmation ? invoice.allowedActions.filter(action => action !== 'VALIDATE' && action !== 'RECONCILE') : []
  return <section className="content f3">{!shellBack && <Link className="back" to="/invoices"><UiIcon name="arrowLeft" /> Faturalar</Link>}<div className="page-heading"><div><p className="eyebrow">Fatura Detayı</p><h1>{invoice.orderNumber}</h1><p className="lede">{invoice.invoiceNumber?.trim() ? `${invoice.invoiceNumber} · ` : ''}{statusLabel(invoice.invoiceType)}</p></div><InvoiceStatusBadge icon={<InvoiceGlyph kind={invoiceGlyphKind(detailStatus)} />} status={detailStatus} /></div>
    {notice && <NoticeToast key={`${noticeKind}:${notice}`} kind={noticeKind} message={notice} onClose={() => setNoticeState('')} durationMs={noticeKind === 'info' ? 7000 : 5500} />}
    <div className="grid"><article><small>Ödenecek</small><strong>{formatMoney(invoice.payableTotal, invoice.currency)}</strong><p>Vergi: {formatMoney(invoice.taxTotal, invoice.currency)}</p></article><article><small>ETTN / UUID</small><strong>{invoice.ettnUuid ?? 'Henüz atanmadı'}</strong><p>{invoice.sequencePurpose} · {invoice.issuedAt ? formatDateTime(invoice.issuedAt) : 'Henüz düzenlenmedi'}</p></article><article><small>Son Hata</small><strong title={invoice.lastErrorCode ?? undefined}>{invoiceErrorText(invoice.lastErrorCode)}</strong><p>{invoice.deliveryRetry ? invoiceDeliveryRetryText(invoice.deliveryRetry) : 'Bilinmeyen sonuç otomatik başarı sayılmaz.'}</p></article></div>
    {invoice.deliveryRetry && <div className="invoice-detail-callout invoice-delivery-retry" role="status"><UiIcon name="refresh" /><span><strong>{invoiceDeliveryRetryText(invoice.deliveryRetry)}</strong> {invoiceDeliveryRetryDetail(invoice.deliveryRetry)}</span></div>}
    {invoice.returnDocumentNote && <ReturnDocumentCallout note={invoice.returnDocumentNote} />}
     <div className="panel"><h2>Satırlar</h2><div className="data-table compact" role="table">{invoice.lines.map(line => <div role="row" key={line.id}><span><strong>{line.description}</strong><small><code className="technical-text sku-value">{line.sku ?? 'Stok kodu yok'}</code> · İndirim {formatMoney(line.discountAmount, invoice.currency)}</small></span><span>{line.quantity} {line.unit}</span><span>%{line.vatRate}</span><span>{formatMoney(line.lineTotal, invoice.currency)}</span></div>)}</div></div>
    <div className="split"><div className="panel"><h2>Fatura Sağlayıcısı Denemeleri</h2>{invoice.attempts.length ? <div className="card-list">{invoice.attempts.map(item => <div className="record-card" key={item.attemptNumber}><span><strong>Deneme #{item.attemptNumber}</strong><small>{item.errorCode ? invoiceErrorText(item.errorCode) : 'Hata yok'}</small></span><Badge value={item.outcome} /></div>)}</div> : <p>Henüz dış gönderim denemesi yok.</p>}</div><div className="panel"><h2>Pazaryeri Teslimleri<TitleHint label="Pazaryeri Teslimleri">Faturanın pazaryerindeki pakete gönderilip gönderilmediğini gösterir.</TitleHint></h2>{invoice.deliveries.length ? <div className="card-list">{invoice.deliveries.map(item => <div className="record-card" key={item.id}><span><strong>{statusLabel(item.deliveryType)}</strong><small>{item.externalReference ?? item.errorCode ?? 'Referans bekleniyor'}</small></span><Badge value={item.status} label={isLinkRevocationStatus(item.status) ? linkRevocationStatusLabel(item.status) : undefined} /></div>)}</div> : <p>Platforma aktarım henüz başlatılmadı. Belge hazır olduğunda aşağıdaki işlemlerden fatura linkini iletebilirsiniz.</p>}</div></div>
    <InvoiceLinkRevocationPanel invoiceId={invoice.id} invoiceNumber={invoice.invoiceNumber} items={invoice.linkRevocations ?? []} onNotice={setNotice} />
    <div className={`panel invoice-documents-panel ${searchParams.get('upload') === '1' ? 'invoice-upload-highlight' : ''}`}><div className="invoice-panel-heading"><div><h2>Belgeler<TitleHint label="Belgeler">Fatura sağlayıcısından gelen belge ve platforma iletilecek güvenli bağlantı.</TitleHint></h2></div>{invoice.documents.length > 0 && <a className="invoice-document-link" href={`/api/v1/invoices/${invoice.id}/documents/latest/content`} target="_blank" rel="noreferrer">Fatura Linkini Aç <UiIcon name="externalLink" /></a>}</div>{invoice.documents.length ? <div className="card-list">{invoice.documents.map(document => <a className="record-card" key={document.id} href={`/api/v1/invoices/${invoice.id}/documents/${document.id}/content`} target="_blank" rel="noreferrer"><span><strong>{statusLabel(document.documentType)}</strong><small>SHA-256 {document.sha256.slice(0, 16)}…</small></span><span>Güvenli Aç <UiIcon name="externalLink" /></span></a>)}</div> : <p>Henüz belge eklenmedi. Fatura sağlayıcısının belgesi alındığında ayrıca güvenli biçimde saklanır.</p>}<form className="invoice-document-upload" onSubmit={event => { event.preventDefault(); if (uploadFile) upload.mutate(uploadFile) }}><div><strong>Fatura Belgesi Yükle<TitleHint label="Fatura Belgesi Yükle">PDF, JPEG veya PNG · en fazla 10 MiB · sadece özel arşive kaydedilir.</TitleHint></strong></div><input type="file" accept="application/pdf,image/jpeg,image/png" onChange={event => setUploadFile(event.target.files?.[0] ?? null)} aria-label="Fatura belgesi seç" /><button type="submit" disabled={!uploadFile || upload.isPending}>{upload.isPending ? 'Yükleniyor…' : 'Belgeyi Yükle'}</button></form></div>
    {protectedActions.length > 0 && <form className="panel form-panel" onSubmit={event => event.preventDefault()}><h2>Dış Mali İşlem Onayı<TitleHint label="Dış Mali İşlem Onayı">Canlı ortamdaki mali işlemler açık onayınızı ister; bağlantı ve yazma ayarları da ayrıca denetlenir.</TitleHint></h2>{protectedActions.includes('CANCEL') && <p className="invoice-confirm-note is-warn invoice-cancel-warning" role="note"><UiIcon name="alert" />{invoiceCancellationWarning}</p>}<label className="check"><input type="checkbox" checked={confirmed} onChange={event => setConfirmed(event.target.checked)} /> Bu dış mali işlemi açıkça onaylıyorum.</label></form>}
    <div className="panel"><h2>Kullanılabilir İşlemler{invoice.allowedActions.length ? <TitleHint label="Kullanılabilir İşlemler">Belge hazırsa “Pazaryerine Fatura Linkini İlet”, güvenli bağlantıyı siparişin pazaryerindeki paketine gönderir.</TitleHint> : null}</h2>{invoice.allowedActions.length ? <><div className="button-row">{invoice.allowedActions.map(action => <button key={action} type="button" onClick={() => operation.mutate({ action, invoice })} disabled={operation.isPending || (protectedActions.includes(action) && !confirmed) || (!canSend && invoiceSendActions.has(action))} title={!canSend && invoiceSendActions.has(action) ? invoiceSendDeniedReason : undefined}>{invoiceDetailActionLabel(action, invoice.status)}</button>)}</div>{invoice.allowedActions.includes('CANCEL') && !protectedActions.includes('CANCEL') && <p className="invoice-confirm-note is-warn invoice-cancel-warning" role="note"><UiIcon name="alert" />{invoiceCancellationWarning}</p>}</> : <div className="unknown"><strong>Dış İşlemler Kapalı</strong><p>Bağlantı, teknik doğrulama ve güvenli yazma koşulları işlem öncesi denetlenir.</p></div>}</div>
  </section>
}

// "İade Belgesi Gerekli": some invoiced lines were returned; the invoice stays and is still delivered (InvoiceAdjustmentTracking).
function ReturnDocumentCallout({ note }: { note: string }) {
  return <div className="invoice-detail-callout invoice-return-document" role="status"><UiIcon name="alert" /><span><strong>İade Belgesi Gerekli</strong> {note}</span></div>
}

// Returns before the order was invoiced (owner's rule of 6 Nov 2026): every unit back, no sale invoice; some back, the
// invoice leaves them out. No return invoice is issued either way.
function SaleReturnCallout({ scope, note }: { scope: SaleReturnScope; note: string }) {
  return <div className="invoice-detail-callout invoice-return-document" role="status"><UiIcon name="alert" /><span><strong>{saleReturnTitle(scope)}</strong> {note}</span></div>
}
