import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { copyText } from '../../shared/copy-text'
import { createPortal } from 'react-dom'
import { ValueBadge } from '../../shared/components/ValueBadge'
import { UiIcon } from '../../shared/components'
import { RrImagePreview } from '../../shared/ui/rr-components'
import { InvoiceGlyph, badgeGlyphKind } from '../../shared/ui/invoice-state-glyph'
import { formatMoney } from '../../shared/format-money'
import { returnedLineText, saleReturnTitle, type SaleReturnScope } from './invoice-copy'
import { adjustmentRequiredText } from './invoice-failure-reasons'
import { cancelledLineText } from './invoice-review-copy'
import { useDismissable } from '../../shared/hooks/useDismissable'
import { viewportBottomEdge } from '../../shared/viewport-clamp'
import { thumbnailImage, thumbnailSources } from '../../shared/product-thumbnail'
import { type InvoiceWorkspace, displayInvoiceOrderNumber } from './invoice-workspace-model'

export function InvoiceOrderNumber({ item }: { item: InvoiceWorkspace }) {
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
export function InvoiceProductSummary({ item }: { item: InvoiceWorkspace }) {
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

  // A line cancelled whole stays in the list below with quantity 0; it is neither counted as a piece nor as a product.
  const ordered = (item.lines ?? []).filter(line => line.quantity > 0)
  return <>
    {/* The product list opens on a click (not on hover) and closes on the next click, outside or with Escape. */}
    <button ref={triggerRef} type="button" className="invoice-reference-product-summary" aria-expanded={open} aria-controls={tooltipId} onClick={event => { event.stopPropagation(); setOpen(value => !value) }}>
      <small>{ordered.reduce((sum, line) => sum + line.quantity, 0)} adet, {ordered.length} çeşit</small><UiIcon name="chevronDown" size={12} />
    </button>
    {open && createPortal(<div ref={tooltipRef} className="invoice-reference-product-tooltip invoice-reference-product-tooltip-portal" id={tooltipId} role="dialog" aria-label="Paketteki ürünler" style={{ left: position.left, top: position.top }}>
      {item.lines?.length ? item.lines.map((line, index) => <article key={`${line.sku}-${index}`} className={line.quantity <= 0 && (line.cancelledQuantity ?? 0) > 0 ? 'invoice-line-cancelled' : undefined}>{line.imageUrl || (index === 0 ? item.primaryImageUrl : null) ? <InvoiceLineThumb url={(line.imageUrl || item.primaryImageUrl)!} frameWidth={40} height={60} /> : <span className="invoice-reference-product-image-placeholder"><UiIcon name="image" size={18} /></span>}<span><strong>{line.description || line.sku || 'Ürün'}</strong><small>{cancelledLineText(line) ?? `${line.quantity} adet, Birim ${formatMoney(line.unitPrice, item.currency)}`}</small>{returnedLineText(line) && <small className="invoice-line-returned">{returnedLineText(line)}</small>}<small>Stok Kodu: {line.sku || '—'}, Barkod: {line.barcode || '—'}</small></span></article>) : <p>Sipariş ürün ayrıntısı bu kayıtta bulunmuyor.</p>}
    </div>, document.body)}
  </>
}

export function Badge({ value, tone, label }: { value: string; tone?: 'good' | 'warn' | 'neutral'; label?: string }) { const normalized = value.trim().toUpperCase(); const resolvedTone = tone ?? (['READY', 'ACCEPTED', 'COMPLETED', 'ACTIVE', 'SUPPORTED', 'CANCELLED', 'DELIVERED', 'SUCCESS', 'CONFIRMED'].includes(normalized) ? 'good' : ['UNKNOWN_RESULT', 'VALIDATION_FAILED', 'MANUAL_REVIEW', 'UNAPPROVED', 'UNKNOWN', 'CANCELLATION_PENDING', 'FAILED', 'RETRYABLE_FAILURE', 'MARKETPLACE_FAILED'].includes(normalized) ? 'warn' : 'neutral'); return <ValueBadge value={value} tone={resolvedTone} label={label} icon={<InvoiceGlyph kind={badgeGlyphKind(value, resolvedTone)} />} /> }
// A product photo of an invoice line in a small frame (frameWidth CSS px): the small copy first (thumbnailImage), the original when that does not load.
export function InvoiceLineThumb({ url, frameWidth, height }: { url: string; frameWidth: number; height?: number }) {
  const [stage, setStage] = useState(0)
  useEffect(() => setStage(0), [url])
  const shown = thumbnailSources(url)[stage]
  if (!shown) return <UiIcon name="image" size={18} />
  const image = shown === url ? { src: url } : thumbnailImage(url, frameWidth)
  return <img key={shown} {...image} alt="" width={height ? frameWidth : undefined} height={height} loading="lazy" decoding="async" onError={() => setStage(value => value + 1)} />
}

export function InvoiceDetailLineImage({ url, title }: { url: string; title: string }) {
  const [previewOpen, setPreviewOpen] = useState(false)
  return <>
    <button type="button" className="invoice-detail-line-media invoice-detail-line-image-button" onClick={() => setPreviewOpen(true)} aria-label={`${title} görselini büyüt`} title="Büyütmek için tıklayın">
      <InvoiceLineThumb url={url} frameWidth={48} />
    </button>
    {previewOpen && <RrImagePreview title={title} sources={[url]} onClose={() => setPreviewOpen(false)} />}
  </>
}

// The whole sale of an issued invoice was cancelled or returned; what to do depends on the document (InvoiceAdjustmentTracking).
export function AdjustmentRequiredCallout({ invoiceType }: { invoiceType: string | null | undefined }) {
  const { reason, guidance } = adjustmentRequiredText(invoiceType)
  return <div className="invoice-detail-callout is-danger" role="alert"><UiIcon name="alert" /><span><strong>{reason}</strong> {guidance}</span></div>
}

// "İade Belgesi Gerekli": some invoiced lines were returned; the invoice stays and is still delivered (InvoiceAdjustmentTracking).
export function ReturnDocumentCallout({ note }: { note: string }) {
  return <div className="invoice-detail-callout invoice-return-document" role="status"><UiIcon name="alert" /><span><strong>İade Belgesi Gerekli</strong> {note}</span></div>
}

// Returns before the order was invoiced (owner's rule of 6 Nov 2026): every unit back, no sale invoice; some back, the
// invoice leaves them out. No return invoice is issued either way.
export function SaleReturnCallout({ scope, note }: { scope: SaleReturnScope; note: string }) {
  return <div className="invoice-detail-callout invoice-return-document" role="status"><UiIcon name="alert" /><span><strong>{saleReturnTitle(scope)}</strong> {note}</span></div>
}

/** The list's refresh failed: the rows are the last ones read. Its own row below the header, which phones hide. */
export function InvoiceListStale({ busy, onRetry }: { busy: boolean; onRetry: () => void }) {
  return <div className="rr invoice-list-stale" role="status">
    <span>Liste yenilenemedi.</span>
    <button type="button" className="rr-btn" disabled={busy} onClick={onRetry}>Tekrar Dene</button>
  </div>
}
