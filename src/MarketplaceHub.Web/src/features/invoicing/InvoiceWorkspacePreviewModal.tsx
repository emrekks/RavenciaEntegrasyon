import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useMemo, useState } from 'react'
import { hubApi, hubPoll } from '../../shared/api'
import { Busy, CargoProviderIcon, ErrorBox, Modal, UiIcon, DialogSurface } from '../../shared/components'
import { productImageFallbackUrls, productImageThumbnailLookup } from '../marketplace/product-image-lookups'
import { formatDate } from '../../shared/format-date'
import { formatMoney } from '../../shared/format-money'
import { formatPackageLabel } from '../../shared/package-label'
import { newIdempotencyKey } from '../../shared/idempotency'
import { invoiceSendDeniedReason, useCanSendInvoices } from '../../shared/hooks/useCanSendInvoices'
import { notificationError, notificationLinks, type NotificationContext } from '../../shared/notifications'
import { bulkInvoiceNotice, followPendingInvoices, invoiceReadState, jobReadState, type BulkInvoiceFollow, type BulkInvoiceRead } from './invoice-bulk-outcome'
import { hasInvoiceFailureReason, invoiceFailureReason } from './invoice-failure-reasons'
import { invoicePreviewSummary } from './invoice-preview-summary'
import { invoiceEnvironmentLabel, invoiceTypeLabel, taxpayerStatusLabel } from './invoice-copy'
import { personName } from '../../shared/person-name'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { noInvoiceDueAcknowledgedText, noInvoiceDueWarning, pendingNoInvoiceDue, type NoInvoiceDueRow } from './invoice-no-invoice-due'

export type InvoicePreviewTarget = { orderId: string; packageId: string; providerConnectionId: string }
type PreviewLine = { description: string; sku: string | null; quantity: number; unit: string; vatRate: number; unitPrice: number; discountAmount: number; vatAmount: number; total: number }
type PreviewItem = {
  orderId: string; packageId: string; providerConnectionId: string; orderNumber: string; platformCode: string; platformName: string; environment: string
  customerType: string; customerName: string; taxIdentityNumber: string; invoiceAddressJson: string; invoiceType: string; currency: string
  taxExclusiveTotal: number; discountTotal: number; taxTotal: number; payableTotal: number; lines: PreviewLine[]; canConfirm: boolean; blockedReason: string | null
  previewDigest: string; existingInvoiceId: string | null; existingInvoiceStatus: string | null; nextAction: string | null; includeInternetSalesInfo: boolean
  targetPackageNumbers?: string[] | null
  // Why the E-Arşiv internet sale info cannot be added yet (the carrier or the Shopify payment is not known); null when it can.
  internetSalesInfoBlockedReason?: string | null
  deliveryCarrierName?: string | null; deliverySentAt?: string | null; deliveryPackageNumber?: string | null
  taxpayerStatus?: string | null; taxpayerTitle?: string | null; targetAlias?: string | null
  // The returned units the invoice leaves out (owner's rule of 6 Nov 2026); empty when nothing came back.
  returnedLines?: PreviewReturnedLine[] | null
  // Every unit cancelled or returned and nothing issued (owner, 1 Dec 2026): the warning comes first.
  noInvoiceDue?: string | null
  noInvoiceDueAcknowledged?: boolean | null
}
type PreviewReturnedLine = { description: string; sku: string | null; quantity: number; returnedQuantity: number }
type ConfirmResult = { items: Array<{ packageId: string; invoiceId: string | null; jobId: string | null; status: string; action: string; message: string; errorCode?: string | null }> }

// One status read of an invoice (or of the queued job that makes it): read-only, never a submission.
async function readInvoiceFollow(item: BulkInvoiceFollow): Promise<BulkInvoiceRead> {
  if (item.invoiceId) {
    const invoice = await hubPoll<ApiAnswer<'getInvoicesById'>>(`/invoices/${item.invoiceId}`)
    return invoiceReadState(invoice.status, invoice.lastErrorCode ? invoiceFailureReason(invoice.lastErrorCode) : null, invoice.issuedAtProvider)
  }
  if (item.jobId) {
    const detail = await hubPoll<ApiAnswer<'getJobsById'>>(`/jobs/${item.jobId}`)
    return jobReadState(detail.job.status, detail.job.lastErrorSummary)
  }
  return { state: 'pending' }
}

// Statuses of the "Fatura Kes" answer (InvoiceInlineRunner): nothing cut; cut and on its way (the server follows it); cut but
// not delivered.
const notCreatedStatuses = ['FAILED', 'BLOCKED', 'VALIDATION_FAILED', 'PREVIEW_STALE', 'CONFLICT']
const issuedStatus = 'ISSUED'
const deliveryFailedStatus = 'DELIVERY_FAILED'
const settledStatuses = ['COMPLETED', issuedStatus, deliveryFailedStatus, ...notCreatedStatuses]

/** Why an invoice of the answer stopped: the reasons table for its code, else the server's own sentence, never a bare code. */
export function confirmResultReason(result: { message: string; errorCode?: string | null }) {
  const code = result.errorCode?.trim()
  if (code && hasInvoiceFailureReason(code)) return invoiceFailureReason(code)
  const message = result.message?.trim()
  if (message && !/^Fatura (oluşturulamadı|işlemi tamamlanamadı)/u.test(message) && message !== code) return message
  return code ? invoiceFailureReason(code) : message || noReason
}
const noReason = 'neden bildirilmedi'
// The three endings the dialog tells besides "kesildi" (one wording for the first answer and the follow-up alike).
const issuedText = (label: string) => `${label} nolu siparişin faturası kesildi, pazaryerine iletiliyor; sonuç bildirimlerde görünecek.`
const undeliveredText = (label: string, reason?: string) => `${label} nolu siparişin faturası kesildi ama pazaryerine iletilemedi: ${reason ?? noReason}`
const notCreatedText = (label: string, reason?: string) => `${label} nolu siparişin faturası oluşturulamadı: ${reason ?? noReason}`

const identifier = /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\s*[,;:-]?\s*/gi
// "Bu Sipariş İçin Fatura Gerekmiyor" (owner, 1 Dec 2026): asked before the preview of an order whose units were all
// cancelled or returned and that has no invoice. Alone: "Vazgeç" is the default; "Yine de Kes" (a returned order only) opens
// the preview for the whole sale. In a selection: "Bunları Atla ve Diğerlerini Kes" is the default, "Hepsini Kes" keeps the
// returned ones (a cancelled one cannot be invoiced), "Vazgeç" closes. Nothing is issued here: the preview still asks.
function NoInvoiceDueWarningModal({ pending, total, onCancel, onSkip, onInvoiceAnyway }: { pending: NoInvoiceDueRow[]; total: number; onCancel: () => void; onSkip: () => void; onInvoiceAnyway: (orderIds: string[]) => void }) {
  const warning = noInvoiceDueWarning(pending, total)
  const single = total === 1
  const skipFirst = !single && warning.others > 0
  return <Modal open title={warning.title} description={warning.text} className="invoice-confirm-modal" onClose={onCancel} footer={single
    ? <>{warning.returnedIds.length > 0 && <button type="button" className="secondary" onClick={() => onInvoiceAnyway(warning.returnedIds)}>Yine de Kes</button>}<button type="button" className="primary" data-autofocus onClick={onCancel}>Vazgeç</button></>
    : <><button type="button" className="secondary" data-autofocus={skipFirst ? undefined : true} onClick={onCancel}>Vazgeç</button>{warning.returnedIds.length > 0 && <button type="button" className="secondary" onClick={() => onInvoiceAnyway(warning.returnedIds)}>Hepsini Kes</button>}{skipFirst && <button type="button" className="primary" data-autofocus onClick={onSkip}>Bunları Atla ve Diğerlerini Kes</button>}</>}>
    {!single && <ul aria-label="Fatura gerekmeyen siparişler">{pending.map(row => <li key={row.orderId}>#{row.orderNumber} · {row.noInvoiceDue === 'RETURNED' ? 'Bütün ürünleri iade edildi' : 'Bütün ürünleri iptal edildi'}</li>)}</ul>}
  </Modal>
}

// Mirrors the fiscal payload: one street text (by the same field priority), then district, city, country and postal code.
export function addressLines(json: string) {
  try {
    const root = JSON.parse(json) as unknown
    const find = (names: string[]): string | null => {
      const queue: unknown[] = [root]
      while (queue.length) {
        const node = queue.shift()
        if (Array.isArray(node)) { queue.push(...node); continue }
        if (typeof node !== 'object' || node === null) continue
        const record = node as Record<string, unknown>
        for (const name of names) {
          const value = Object.entries(record).find(([key, child]) => key.toLowerCase() === name.toLowerCase() && typeof child === 'string' && child.trim())?.[1]
          if (typeof value === 'string') { const text = value.replace(identifier, '').trim(); if (text) return text }
        }
        queue.push(...Object.values(record).filter(child => typeof child === 'object' && child !== null))
      }
      return null
    }
    const lines = [find(['fullAddress', 'address1', 'addressText', 'address']), find(['district']), find(['city']), find(['countryCode', 'country']), find(['postalCode'])]
    return [...new Set(lines.filter((value): value is string => Boolean(value)))]
  } catch { return [] }
}
function PreviewLineImage({ sku, name }: { sku: string | null; name: string }) {
  // The 44x66 frame asks for the CDN's small copy first (~10 KB instead of the ~145 KB full photo), then the original.
  const sources = useMemo(() => [...new Set(productImageFallbackUrls([sku], null, name).flatMap(url => [productImageThumbnailLookup(url), url]))], [sku, name])
  const [index, setIndex] = useState(0)
  useEffect(() => setIndex(0), [sources])
  const src = sources[index]
  return <span className="invoice-workspace-preview-thumb">{src ? <img src={src} alt={`${name} görseli`} loading="lazy" decoding="async" referrerPolicy="no-referrer" onError={() => setIndex(current => current + 1)} /> : <UiIcon name="image" size={18} />}</span>
}
function actionLabel(action: string | null) {
  return action === 'DELIVERY_ONLY' ? 'Yalnız Platforma İletim'
    : action === 'SUBMIT_RETRY' ? 'Reddedilen Mali İsteği Tekrar Sıraya Al'
      : action === 'CREATE_AND_SUBMIT' ? 'Mali Faturayı Oluştur ve Platforma İlet'
        : action === 'WAIT' ? 'Mevcut İşlem Sonuçlanıyor' : action === 'NONE' ? 'İşlem Tamamlandı'
          : action === 'REFRESH_PREVIEW' ? 'Önizlemeyi Yenileyin' : 'İnceleme Gerekiyor'
}

export function InvoiceWorkspacePreviewModal({ targets, onClose, onComplete, onNotice }: { targets: InvoicePreviewTarget[]; onClose: () => void; onComplete: () => void; onNotice: (message: string, kind: 'success' | 'error' | 'info' | 'pending', context?: NotificationContext) => void }) {
  const allowed = useCanSendInvoices()
  const [allPreviews, setPreviews] = useState<PreviewItem[]>([])
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<unknown>(null)
  const [includeInternetSalesInfo, setIncludeInternetSalesInfo] = useState(false)
  // "Bu Sipariş İçin Fatura Gerekmiyor" (owner, 1 Dec 2026): the orders the owner still wants invoiced ("Yine de Kes" /
  // "Hepsini Kes", sent as acknowledgeNoInvoiceDue), the ones he skipped, and whether he answered the warning.
  const [acknowledged, setAcknowledged] = useState<string[]>([])
  const [skipped, setSkipped] = useState<string[]>([])
  const [answered, setAnswered] = useState(false)
  const targetPayload = useMemo(() => JSON.stringify(targets.map(target => acknowledged.includes(target.orderId) ? { ...target, acknowledgeNoInvoiceDue: true } : target)), [targets, acknowledged])
  const previews = useMemo(() => allPreviews.filter(item => !skipped.includes(item.orderId)), [allPreviews, skipped])
  const pendingWarning = answered || loading ? [] : pendingNoInvoiceDue(allPreviews)

  useEffect(() => {
    let active = true
    setLoading(true); setError(null); setPreviews([])
    void hubApi<ApiAnswer<'postInvoiceWorkspacePreview'>>('/invoice-workspace/preview', { method: 'POST', body: JSON.stringify({ items: JSON.parse(targetPayload) as InvoicePreviewTarget[], includeInternetSalesInfo }) })
      .then(items => { if (active) setPreviews(items) })
      .catch(reason => { if (active) setError(reason) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false }
  }, [targetPayload, includeInternetSalesInfo])

  // The write goes out immediately: the dialog closes right away and the outcome arrives as a notification.
  function confirm() {
    const eligible = previews.filter(item => item.canConfirm)
    const body = JSON.stringify({ items: eligible.map(item => ({ orderId: item.orderId, packageId: item.packageId, providerConnectionId: item.providerConnectionId, previewDigest: item.previewDigest, ...(item.noInvoiceDueAcknowledged ? { acknowledgeNoInvoiceDue: true } : {}) })), includeInternetSalesInfo })
    const labels = new Map(eligible.map(item => [item.packageId, `#${item.orderNumber}`]))
    const previewsByPackage = new Map(eligible.map(item => [item.packageId, item]))
    // Each result names its order and marketplace; a completed one opens its invoice, a refused one its order.
    const resultContext = (result: ConfirmResult['items'][number], title: string): NotificationContext => {
      const preview = previewsByPackage.get(result.packageId)
      const orderNumber = preview?.orderNumber ?? ''
      const issued = result.status === 'COMPLETED' || result.status === issuedStatus
      const subject = result.invoiceId && (issued || result.status === deliveryFailedStatus)
        ? { kind: 'invoice' as const, id: result.invoiceId, label: `#${orderNumber} faturası`, href: notificationLinks.invoice(result.invoiceId) }
        : orderNumber ? { kind: 'order' as const, id: orderNumber, label: `#${orderNumber}`, href: notificationLinks.order(orderNumber) } : undefined
      const failed = notCreatedStatuses.includes(result.status) || result.status === deliveryFailedStatus
      return { title, operation: 'Fatura kesme', platformCode: preview?.platformCode, subject, code: issued ? undefined : result.errorCode ?? result.status, jobId: result.jobId ?? undefined, groupKey: failed ? `invoice-failed:${result.status}:${result.errorCode ?? result.message}` : undefined, groupMessage: result.status === deliveryFailedStatus ? '{count} siparişin faturası kesildi ama pazaryerine iletilemedi.' : '{count} siparişin faturası kesilemedi.' }
    }
    onClose()
    onNotice(eligible.length === 1 ? `${labels.get(eligible[0].packageId)} nolu siparişin faturası oluşturuluyor ve pazaryerine iletiliyor…` : `${eligible.length} siparişin faturası oluşturuluyor ve pazaryerine iletiliyor…`, 'pending')
    void hubApi<ApiAnswer<'postInvoiceWorkspaceConfirm'>>('/invoice-workspace/confirm', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-workspace-confirm') }, body })
      .then(response => {
        let succeeded = 0

        // The server finishes at most five invoices while the window waits; the rest are queued as jobs and finish in
        // the background (the lists refresh as they complete), so they get one line instead of one notice each.
        const queued = response.items.filter(result => result.status === 'QUEUED')
        const undeliveredNow: Array<{ label: string; reason?: string }> = []
        for (const result of response.items) {
          if (result.status === 'QUEUED') continue
          const label = labels.get(result.packageId) ?? '#?'
          if (notCreatedStatuses.includes(result.status)) { onNotice(notCreatedText(label, confirmResultReason(result)), 'error', resultContext(result, 'Fatura Kesilemedi')) }
          else if (result.status === deliveryFailedStatus) {
            // Cut at the provider, not delivered: never "oluşturulamadı"; the bell keeps the follow-up (InvoiceProblemNoticePolicy).
            undeliveredNow.push({ label, reason: confirmResultReason(result) })
            onNotice(undeliveredText(label, confirmResultReason(result)), 'error', resultContext(result, 'Fatura İletilemedi'))
          }
          else if (result.status === issuedStatus) { succeeded++; onNotice(issuedText(label), 'info', resultContext(result, 'Fatura Kesildi, İletiliyor')) }
          else if (result.status === 'COMPLETED') { succeeded++; onNotice(/^Fatura (kesildi|E-Faturam)/u.test(result.message) ? `${label} nolu siparişin faturası ${result.message.replace(/^Fatura /u, '')}` : `${label} nolu sipariş: ${result.message}`, 'success', resultContext(result, 'Fatura Kesildi')) }
          else onNotice(`${label} nolu siparişin faturası: ${result.message}`, response.items.length === 1 ? 'pending' : 'info', resultContext(result, 'Fatura İşleniyor'))
        }
        if (queued.length) onNotice(`${queued.length} siparişin faturası sıraya alındı; arka planda kesilecek. İlerlemeyi İşlem Takibi’nde görebilirsiniz.`, 'info')
        // One order still going: the pending notice is read again until the invoice ends, then turns into its result.
        const single = response.items.length === 1 && !settledStatuses.includes(response.items[0].status) ? response.items[0] : null
        if (single && (single.invoiceId || single.jobId)) {
          const label = labels.get(single.packageId) ?? '#?'
          void followPendingInvoices([{ packageId: single.packageId, label, invoiceId: single.invoiceId, jobId: single.jobId }], readInvoiceFollow, (item, result) => {
            if (result.state === 'done') onNotice(`${item.label} nolu siparişin faturası kesildi.`, 'success', resultContext({ ...single, status: 'COMPLETED' }, 'Fatura Kesildi'))
            else if (result.state === 'issued') onNotice(issuedText(item.label), 'info', resultContext({ ...single, status: issuedStatus }, 'Fatura Kesildi, İletiliyor'))
            else if (result.state === 'undelivered') onNotice(undeliveredText(item.label, result.reason), 'error', resultContext({ ...single, status: deliveryFailedStatus, message: result.reason ?? '' }, 'Fatura İletilemedi'))
            else onNotice(notCreatedText(item.label, result.reason), 'error', resultContext({ ...single, status: 'FAILED', message: result.reason ?? '' }, 'Fatura Kesilemedi'))
          }).then(unfinished => {
            if (unfinished.length) onNotice(`${label} nolu siparişin faturasının sonucu henüz bilinmiyor; Faturalar sayfasından kontrol edin.`, 'info', { title: 'Fatura Sonucu Bekleniyor', operation: 'Fatura kesme' })
          }).finally(onComplete)
        }
        if (response.items.length > 1) {
          const open = response.items.filter(result => !settledStatuses.includes(result.status))
          const failures = response.items.filter(result => notCreatedStatuses.includes(result.status)).map(result => ({ label: labels.get(result.packageId) ?? '#?', reason: confirmResultReason(result) }))
          const say = (ok: number, bad: ReadonlyArray<{ label: string; reason?: string }>, pending: number, undelivered: ReadonlyArray<{ label: string; reason?: string }>) => { const notice = bulkInvoiceNotice(response.items.length, ok, bad, pending, undelivered); onNotice(notice.text, notice.kind, { title: notice.title, operation: 'Toplu fatura kesme' }) }
          say(succeeded, failures, open.length, undeliveredNow)
          // The ones still going are read until they end (status reads only; nothing is submitted again) and the same notice
          // then turns into the final result.
          if (open.length) {
            let ok = succeeded
            const bad: Array<{ label: string; reason?: string }> = [...failures]
            const undelivered: Array<{ label: string; reason?: string }> = [...undeliveredNow]
            let left = open.length
            const follow: BulkInvoiceFollow[] = open.map(result => ({ packageId: result.packageId, label: labels.get(result.packageId) ?? '#?', invoiceId: result.invoiceId, jobId: result.jobId }))
            void followPendingInvoices(follow, readInvoiceFollow, (item, result) => {
              const original = open.find(entry => entry.packageId === item.packageId)
              if (!original) return
              left--
              if (result.state === 'done') { ok++; onNotice(`${item.label} nolu siparişin faturası kesildi.`, 'success', resultContext({ ...original, status: 'COMPLETED' }, 'Fatura Kesildi')) }
              else if (result.state === 'issued') { ok++; onNotice(issuedText(item.label), 'info', resultContext({ ...original, status: issuedStatus }, 'Fatura Kesildi, İletiliyor')) }
              else if (result.state === 'undelivered') { undelivered.push({ label: item.label, reason: result.reason }); onNotice(undeliveredText(item.label, result.reason), 'error', resultContext({ ...original, status: deliveryFailedStatus, message: result.reason ?? '' }, 'Fatura İletilemedi')) }
              else { bad.push({ label: item.label, reason: result.reason }); onNotice(notCreatedText(item.label, result.reason), 'error', resultContext({ ...original, status: 'FAILED', message: result.reason ?? '' }, 'Fatura Kesilemedi')) }
              if (left > 0) onNotice(bulkInvoiceNotice(response.items.length, ok, bad, left, undelivered).text, 'pending', { title: 'Toplu Fatura Gönderiliyor' })
              else say(ok, bad, 0, undelivered)
            }).then(unfinished => {
              if (unfinished.length) onNotice(`${unfinished.length} siparişin faturasının sonucu henüz bilinmiyor; Faturalar sayfasından kontrol edin.`, 'info', { title: 'Toplu Fatura Sonucu Bekleniyor', operation: 'Toplu fatura kesme' })
            }).finally(onComplete)
          }
        }
      })
      .catch(reason => {
        const failure = notificationError(reason, 'Bilinmeyen hata')
        const single = eligible.length === 1 ? eligible[0] : null
        onNotice(`${single ? `${labels.get(single.packageId)} nolu siparişin faturası` : 'Faturalar'} oluşturulamadı: ${failure.message}`, 'error', { title: single ? 'Fatura Kesilemedi' : 'Faturalar Kesilemedi', operation: 'Fatura kesme', code: failure.code, platformCode: single?.platformCode, subject: single ? { kind: 'order', id: single.orderNumber, label: `#${single.orderNumber}`, href: notificationLinks.order(single.orderNumber) } : undefined })
      })
      .finally(onComplete)
  }

  const eligibleCount = previews.filter(item => item.canConfirm).length
  const internetSalesInfoLocked = previews.length > 0 && previews.every(item => item.existingInvoiceId !== null && item.nextAction !== 'SUBMIT_RETRY')
  // Every selected order lacks what the internet sale info needs: the option stays off, with the reason.
  const internetSalesInfoBlockedReason = previews.length > 0 && previews.every(item => item.internetSalesInfoBlockedReason) ? previews[0].internetSalesInfoBlockedReason ?? null : null
  if (pendingWarning.length > 0) return <NoInvoiceDueWarningModal pending={pendingWarning} total={allPreviews.length} onCancel={onClose}
    onSkip={() => { setSkipped(pendingWarning.map(item => item.orderId)); setAnswered(true) }}
    onInvoiceAnyway={ids => { setAcknowledged(ids); setAnswered(true) }} />
  return <div className="invoice-detail-backdrop invoice-workspace-preview-backdrop" role="presentation" onMouseDown={onClose}>
    <DialogSurface as="section" onClose={onClose} className="workspace-modal invoice-detail-modal invoice-workspace-preview-modal" aria-labelledby="invoice-workspace-preview-title" onMouseDown={event => event.stopPropagation()}>
      <header className="invoice-detail-header"><div><p className="eyebrow">Salt Okunur Fatura Kontrolü</p><h2 id="invoice-workspace-preview-title">Fatura Oluşturma Önizlemesi</h2><p>Bilgileri kontrol edin; onayladığınızda fatura hemen kesilir ve sonuç bildirim olarak gelir.</p></div><button type="button" className="modal-close" onClick={onClose} aria-label="Önizlemeyi kapat"><UiIcon name="close" /></button></header>
      <div className="invoice-detail-body">
        {loading ? <Busy text="Sipariş ve fatura verileri okunuyor…" /> : error && !previews.length ? <ErrorBox error={error} /> : <>
          {error && <ErrorBox error={error} />}
          {previews.length > 0 && <p className="invoice-detail-muted" role="status">{invoicePreviewSummary(previews)}</p>}
          {previews.map(item => {
            const address = addressLines(item.invoiceAddressJson)
            return <article className="invoice-workspace-preview-card" key={item.orderId}>
              <div className="invoice-workspace-preview-heading"><div><strong><PlatformSquareMark code={item.platformCode} name={item.platformName} size="sm" /> {item.platformName} · #{item.orderNumber}</strong><span>{invoiceEnvironmentLabel(item.environment)} · {item.customerType} · {invoiceTypeLabel(item.invoiceType)}</span></div><span className={`badge ${item.canConfirm ? 'good' : 'neutral'}`}><i aria-hidden="true" />{actionLabel(item.nextAction)}</span></div>
              <div className="invoice-workspace-preview-targets"><span className="invoice-workspace-preview-targets-label">Tek mali fatura kesilir ve {(item.targetPackageNumbers?.length ?? 0) || 1} pakete iletilir</span>{(item.targetPackageNumbers?.length ? item.targetPackageNumbers : []).map(number => <span className="invoice-workspace-preview-package" key={number}><UiIcon name="box" size={14} />{formatPackageLabel(number)}</span>)}{!item.targetPackageNumbers?.length && <span className="invoice-workspace-preview-package">Paket numarası yok</span>}</div>
              <dl className="invoice-workspace-preview-facts"><div className="is-name"><dt>Alıcı / Unvan</dt><dd>{personName(item.customerName) || '—'}</dd></div><div className="is-tax"><dt>TC / Vergi No</dt><dd>{item.taxIdentityNumber || '—'}</dd></div><div className="is-address"><dt>Fatura Adresi</dt><dd>{address.length ? address.join(', ') : 'Adres bilgisi yok'}</dd></div><div className="is-type"><dt>Fatura Türü</dt><dd>{invoiceTypeLabel(item.invoiceType)}</dd></div>{taxpayerStatusLabel(item.taxpayerStatus) && <div className="is-taxpayer"><dt>e-Fatura Sorgusu</dt><dd>{taxpayerStatusLabel(item.taxpayerStatus)}{item.targetAlias && <small className="invoice-workspace-preview-alias">Etiket: {item.targetAlias}</small>}</dd></div>}{item.deliveryPackageNumber && <div className="is-package"><dt>Gönderi Paketi</dt><dd>{formatPackageLabel(item.deliveryPackageNumber)}</dd></div>}{item.deliveryCarrierName && <div className="is-carrier"><dt>Kargo Firması</dt><dd className="invoice-workspace-preview-carrier"><CargoProviderIcon value={item.deliveryCarrierName} fallbackText /></dd></div>}{item.deliverySentAt && <div className="is-date"><dt>Gönderim Tarihi</dt><dd>{formatDate(item.deliverySentAt)}</dd></div>}</dl>
              <div className="invoice-workspace-preview-lines" role="table" aria-label={`Sipariş ${item.orderNumber} fatura kalemleri`}><div role="row" className="invoice-workspace-preview-line invoice-workspace-preview-line-head"><strong>Ürün</strong><strong>Miktar</strong><strong>Birim Fiyat</strong><strong>İndirim</strong><strong>KDV</strong><strong>Toplam</strong></div>{item.lines.map((line, index) => <div role="row" className="invoice-workspace-preview-line" key={`${line.sku ?? line.description}-${index}`}><span className="invoice-workspace-preview-product"><PreviewLineImage sku={line.sku} name={line.description} /><span><strong>{line.description}</strong><small>{line.sku || 'Stok kodu yok'} · %{line.vatRate} KDV</small></span></span><span>{line.quantity} {line.unit}</span><span>{formatMoney(line.unitPrice, item.currency)}</span><span>{formatMoney(line.discountAmount, item.currency)}</span><span>{formatMoney(line.vatAmount, item.currency)}</span><strong>{formatMoney(line.total, item.currency)}</strong></div>)}</div>
              <div className="invoice-workspace-preview-total"><span>Ara Toplam <strong>{formatMoney(item.taxExclusiveTotal, item.currency)}</strong></span><span>KDV <strong>{formatMoney(item.taxTotal, item.currency)}</strong></span><span>İndirim <strong>{formatMoney(item.discountTotal, item.currency)}</strong></span><span>Fatura Toplamı <strong>{formatMoney(item.payableTotal, item.currency)}</strong></span></div>
              {item.returnedLines && item.returnedLines.length > 0 && <div className="invoice-workspace-preview-returned" role="status"><strong>İade Edilenler Faturaya Girmez</strong><ul>{item.returnedLines.map((line, index) => <li key={`${line.sku ?? line.description}-${index}`}>{line.description} · {line.returnedQuantity >= line.quantity ? `${line.quantity} adedin tümü iade edildi` : `${line.quantity} adetten ${line.returnedQuantity} adet iade edildi`}</li>)}</ul></div>}
              {item.noInvoiceDueAcknowledged && <p className="invoice-workspace-preview-blocked" role="status">{noInvoiceDueAcknowledgedText}</p>}
              {item.blockedReason && <p className="invoice-workspace-preview-blocked" role="status">{item.blockedReason}</p>}
            </article>
          })}
        </>}
      </div>
      <footer className="invoice-detail-footer"><label className="invoice-workspace-internet-sales-toggle" title={internetSalesInfoBlockedReason ?? (internetSalesInfoLocked ? 'Bu kayıtta mali fatura daha önce oluşturulmuş; seçenek mevcut faturayı değiştirmez.' : 'Kapalıysa e-Arşiv faturasına web sitesi, ödeme ve aracı hizmet bilgileri eklenmez. Kargo bilgisi bundan etkilenmez.')}><input type="checkbox" checked={includeInternetSalesInfo && !internetSalesInfoBlockedReason} disabled={loading || internetSalesInfoLocked || Boolean(internetSalesInfoBlockedReason)} onChange={event => setIncludeInternetSalesInfo(event.target.checked)} /><span>İnternet Satış Bilgilerini Doldur</span></label>{!allowed && <small className="invoice-detail-muted">{invoiceSendDeniedReason}</small>}<button type="button" className="secondary" onClick={onClose}>Vazgeç</button><button type="button" disabled={!allowed || loading || eligibleCount === 0} title={allowed ? undefined : invoiceSendDeniedReason} onClick={confirm}>{eligibleCount > 1 ? `Onayla ve Faturayı Kes (${eligibleCount})` : previews[0]?.nextAction === 'DELIVERY_ONLY' ? 'Platforma İletimi Başlat' : 'Onayla ve Faturayı Kes'}</button></footer>
    </DialogSurface>
  </div>
}
