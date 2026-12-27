import type { ApiAnswer } from '../../shared/api/api-answer'
import { lazy, Suspense, useEffect, useMemo, useRef, useState } from 'react'
import { hubApi, hubPoll } from '../../shared/api'
import { Busy, ErrorBox, UiIcon, DialogSurface } from '../../shared/components'
import { formatPackageLabel } from '../../shared/package-label'
import { isFinishedEarlier, newIdempotencyKey } from '../../shared/idempotency'
import { invoiceSendDeniedReason, useCanSendInvoices } from '../../shared/hooks/useCanSendInvoices'
import { notificationError, notificationLinks, type NotificationContext } from '../../shared/notifications'
import { bulkInvoiceNotice, confirmOutcomeUnknown, followPendingInvoices, invoiceReadState, invoiceSentence, jobReadState, openInvoiceNotices, statusUnrecognised, statusUnrecognisedTitle, type BulkInvoiceFollow, type BulkInvoiceRead } from './invoice-bulk-outcome'
import { hasInvoiceFailureReason, invoiceFailureReason } from './invoice-failure-reasons'
import { invoicePreviewSummary } from './invoice-preview-summary'
import { invoiceEnvironmentLabel, invoiceTypeLabel } from './invoice-copy'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { noInvoiceDueAcknowledgedText, pendingNoInvoiceDue } from './invoice-no-invoice-due'
import { InvoiceDraftDocument, type DraftInternetSale, type DraftLine, type DraftTotals } from './InvoiceDraftDocument'
import type { InvoiceRecipient } from './invoice-recipient'
import { vatRateChoice, type VatRateChoice, type VatRateConflict } from './invoice-vat-conflict'
import { includedChoices, type PreviewReturnedLine, type RemovedUnitChoice, type RemovedUnits } from './invoice-removed-units'
import { readRunsSoon, rememberStartedRun } from '../../shared/background-runs'

export type InvoicePreviewTarget = { orderId: string; packageId: string; providerConnectionId: string }
type PreviewLine = DraftLine
type PreviewItem = {
  // The invoice draft as it will be sent (owner, 18 Dec 2026): the recipient, the totals block, the internet sale info, the
  // dates, the type code and the E-Faturam connection that issues it (InvoiceWorkspacePreviewItem).
  recipient?: InvoiceRecipient | null; totals?: DraftTotals | null; internetSale?: DraftInternetSale | null
  orderDate?: string | null; issueDate?: string | null; invoiceTypeCode?: string | null; providerName?: string | null
  orderId: string; packageId: string; providerConnectionId: string; orderNumber: string; platformCode: string; platformName: string; environment: string
  customerType: string; customerName: string; taxIdentityNumber: string; invoiceAddressJson: string; invoiceType: string; currency: string
  taxExclusiveTotal: number; discountTotal: number; taxTotal: number; payableTotal: number; lines: PreviewLine[]; canConfirm: boolean; blockedReason: string | null
  previewDigest: string; existingInvoiceId: string | null; existingInvoiceStatus: string | null; nextAction: string | null; includeInternetSalesInfo: boolean
  targetPackageNumbers?: string[] | null
  // Why the E-Arşiv internet sale info cannot be added yet (the carrier or the Shopify payment is not known); null when it can.
  internetSalesInfoBlockedReason?: string | null
  deliveryCarrierName?: string | null; deliverySentAt?: string | null; deliveryPackageNumber?: string | null
  // B14A-09: which time stands in for the sent date when the package has no recorded "shipped" status, and why.
  deliverySentAtNote?: string | null
  taxpayerStatus?: string | null; taxpayerTitle?: string | null; targetAlias?: string | null
  // The returned units the invoice leaves out (owner's rule of 6 Nov 2026); empty when nothing came back.
  returnedLines?: PreviewReturnedLine[] | null
  // Every unit cancelled or returned and nothing issued (owner, 1 Dec 2026): the warning comes first.
  noInvoiceDue?: string | null
  noInvoiceDueAcknowledged?: boolean | null
  noInvoiceDueMayBeTemporary?: boolean | null
  noInvoiceDueForGood?: boolean | null
  // "KDV Oranı Uyuşmuyor" (owner, 26 Dec 2026): the lines whose rate he is asked; not confirmable while one has no pick.
  vatRateConflicts?: VatRateConflict[] | null
  // The returned or cancelled units he is asked about (owner, 27 Dec 2026); null when nothing is asked.
  removedUnits?: RemovedUnits[] | null
}
// The states of an invoice E-Faturam really issued; any other record may be a draft, a refusal or an unknown result.
const issuedInvoiceStatuses: ReadonlySet<string> = new Set(['ACCEPTED', 'MARKETPLACEPENDING', 'MARKETPLACEFAILED', 'COMPLETED', 'CANCELLATIONPENDING', 'CANCELLATIONREJECTED', 'ADJUSTMENTREQUIRED'])
type ConfirmResult = { items: Array<{ packageId: string; invoiceId: string | null; jobId: string | null; status: string; action: string; message: string; errorCode?: string | null }>; runId?: string | null }

// One status read of an invoice (or of the queued job that makes it): read-only, never a submission.
async function readInvoiceFollow(item: BulkInvoiceFollow): Promise<BulkInvoiceRead> {
  if (item.invoiceId) {
    const invoice = await hubPoll<ApiAnswer<'getInvoicesById'>>(`/invoices/${item.invoiceId}`)
    return invoiceReadState(invoice.status, invoice.lastErrorCode ? invoiceFailureReason(invoice.lastErrorCode) : null, invoice.issuedAtProvider, invoice.lastErrorCode)
  }
  if (item.jobId) {
    const detail = await hubPoll<ApiAnswer<'getJobsById'>>(`/jobs/${item.jobId}`)
    return jobReadState(detail.job.status, detail.job.lastErrorSummary)
  }
  return { state: 'pending' }
}

// Statuses of the "Fatura Kes" answer (InvoiceInlineRunner): nothing cut; cut and on its way (the server follows it); cut but
// not delivered. The ones that are not final yet: openInvoiceNotices.
const notCreatedStatuses = ['FAILED', 'BLOCKED', 'VALIDATION_FAILED', 'PREVIEW_STALE', 'CONFLICT']
const issuedStatus = 'ISSUED'
const submittedStatus = 'SUBMITTED'
const deliveryFailedStatus = 'DELIVERY_FAILED'
const settledStatuses = ['COMPLETED', issuedStatus, deliveryFailedStatus, ...notCreatedStatuses]
const isSettled = (result: ConfirmResult['items'][number]) => settledStatuses.includes(result.status) || statusUnrecognised(result)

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

// "Bu Sipariş İçin Fatura Gerekmiyor" (owner, 1 Dec 2026): its own chunk, loaded only when a preview names such an order.
const NoInvoiceDueWarningModal = lazy(() => import('./InvoiceNoInvoiceDueWarning').then(module => ({ default: module.NoInvoiceDueWarningModal })))
// "KDV Oranı Uyuşmuyor" (owner, 26 Dec 2026): loaded only when a preview asks about a rate.
const InvoiceVatRateConflicts = lazy(() => import('./InvoiceVatRateConflicts'))
// "İade edilen ürün faturaya dahil edilsin mi?" (owner, 27 Dec 2026): loaded only when a preview asks it.
const InvoiceRemovedUnitsQuestion = lazy(() => import('./InvoiceRemovedUnitsQuestion'))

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
  // The VAT rates picked per order; the preview is worked out again with them, its rows staying on screen meanwhile.
  const [vatRates, setVatRates] = useState<Record<string, VatRateChoice[]>>({})
  // The returned or cancelled units included per order; none until he answers, so the server's own default holds.
  const [removedUnits, setRemovedUnits] = useState<Record<string, RemovedUnitChoice[]>>({})
  const keepRows = useRef(false)
  const [attempt, setAttempt] = useState(0)
  const previewAgain = () => { keepRows.current = true; setAttempt(count => count + 1) }
  const targetPayload = useMemo(() => JSON.stringify(targets.map(target => ({
    ...target,
    ...(acknowledged.includes(target.orderId) ? { acknowledgeNoInvoiceDue: true } : {}),
    vatRateChoices: vatRates[target.orderId],
    removedUnitChoices: removedUnits[target.orderId]
  }))), [targets, acknowledged, vatRates, removedUnits])
  const previews = useMemo(() => allPreviews.filter(item => !skipped.includes(item.orderId)), [allPreviews, skipped])
  const pendingWarning = answered || loading ? [] : pendingNoInvoiceDue(allPreviews)
  // What the approval acts on, and whether it only delivers invoices already issued: the button and the texts then say so.
  // The rows left on screen after a failed request answer an earlier one: nothing is approved until a try succeeds.
  const eligible = error ? [] : previews.filter(item => item.canConfirm)
  const deliveryOnly = previews.length > 0 && (eligible.length ? eligible : previews).every(item => item.nextAction === 'DELIVERY_ONLY')

  useEffect(() => {
    let active = true
    const request = new AbortController()
    setLoading(true); setError(null)
    if (!keepRows.current) setPreviews([])
    keepRows.current = false
    void hubApi<ApiAnswer<'postInvoiceWorkspacePreview'>>('/invoice-workspace/preview', {
      method: 'POST', read: true, signal: request.signal, body: JSON.stringify({ items: JSON.parse(targetPayload) as InvoicePreviewTarget[], includeInternetSalesInfo })
    })
      .then(items => { if (active) setPreviews(items) })
      .catch(reason => { if (active) setError(reason) })
      .finally(() => { if (active) setLoading(false) })
    return () => { active = false; request.abort() }
  }, [targetPayload, includeInternetSalesInfo, attempt])

  // The write goes out immediately: the dialog closes right away and the outcome arrives as a notification.
  function confirm() {
    const body = JSON.stringify({ items: eligible.map(item => ({ orderId: item.orderId, packageId: item.packageId, providerConnectionId: item.providerConnectionId, previewDigest: item.previewDigest, ...(item.noInvoiceDueAcknowledged ? { acknowledgeNoInvoiceDue: true } : {}),
      vatRateChoices: item.vatRateConflicts?.map(conflict => vatRateChoice(conflict, conflict.chosenRate!)),
      removedUnitChoices: item.removedUnits ? includedChoices(item.removedUnits) : undefined })), includeInternetSalesInfo })
    const labels = new Map(eligible.map(item => [item.packageId, `#${item.orderNumber}`]))
    const previewsByPackage = new Map(eligible.map(item => [item.packageId, item]))
    // Each result names its order and marketplace; a completed one opens its invoice, a refused one its order.
    const resultContext = (result: ConfirmResult['items'][number], title: string): NotificationContext => {
      const preview = previewsByPackage.get(result.packageId)
      const orderNumber = preview?.orderNumber ?? ''
      const issued = result.status === 'COMPLETED' || result.status === issuedStatus || result.status === submittedStatus
      const subject = result.invoiceId && (issued || result.status === deliveryFailedStatus)
        ? { kind: 'invoice' as const, id: result.invoiceId, label: `#${orderNumber} faturası`, href: notificationLinks.invoice(result.invoiceId) }
        : orderNumber ? { kind: 'order' as const, id: orderNumber, label: `#${orderNumber}`, href: notificationLinks.order(orderNumber) } : undefined
      const failed = notCreatedStatuses.includes(result.status) || result.status === deliveryFailedStatus
      return { title, operation: 'Fatura kesme', platformCode: preview?.platformCode, subject, code: issued ? undefined : result.errorCode ?? (result.status === 'QUEUED' ? undefined : result.status), jobId: result.jobId ?? undefined, groupKey: failed ? `invoice-failed:${result.status}:${result.errorCode ?? result.message}` : undefined, groupMessage: result.status === deliveryFailedStatus ? '{count} siparişin faturası kesildi ama pazaryerine iletilemedi.' : '{count} siparişin faturası kesilemedi.' }
    }
    readRunsSoon()
    onClose()
    onNotice(`${eligible.length === 1 ? `#${eligible[0].orderNumber} nolu` : eligible.length} siparişin faturası ${deliveryOnly ? '' : 'oluşturuluyor ve '}pazaryerine iletiliyor…`, 'pending')
    void hubApi<ApiAnswer<'postInvoiceWorkspaceConfirm'>>('/invoice-workspace/confirm', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('invoice-workspace-confirm') }, body })
      .then(response => {
        let succeeded = 0
        // The server follows the queued invoices as one run and tells their end in the bell (InvoiceRunPolicy): what this window says of
        // them stays on screen only. Without a run (it could not be noted) the notices are kept here as before.
        const runId = response.runId
        const followed = (result: ConfirmResult['items'][number]): Pick<NotificationContext, 'toastOnly'> => runId && result.jobId ? { toastOnly: true } : {}
        // Cut and still on its way: the end comes later, as a toast here too.
        const tellIssued = (label: string, result: ConfirmResult['items'][number]) => {
          if (runId) rememberStartedRun(runId)
          onNotice(issuedText(label), 'info', resultContext({ ...result, status: issuedStatus }, 'Fatura Kesildi, İletiliyor'))
        }
        const tellCut = (text: string, result: ConfirmResult['items'][number]) => onNotice(text, 'success', { ...resultContext({ ...result, status: 'COMPLETED' }, 'Fatura Kesildi'), ...followed(result) })
        const tellUndelivered = (label: string, result: ConfirmResult['items'][number], reason?: string) =>
          onNotice(undeliveredText(label, reason), 'error', { ...resultContext({ ...result, status: deliveryFailedStatus }, 'Fatura İletilemedi'), ...followed(result) })
        readRunsSoon()
        // The server finishes at most five invoices while the window waits; the rest are queued as jobs and finish in
        // the background (the lists refresh as they complete), so they get one line instead of one notice each. An invoice
        // that left already is never told as queued (openInvoiceNotices).
        const notFinal = openInvoiceNotices(response.items, result => labels.get(result.packageId) ?? '#?')
        const told = new Set(notFinal.flatMap(notice => notice.items))
        const undeliveredNow: Array<{ label: string; reason?: string }> = []
        for (const result of response.items) {
          if (told.has(result)) continue
          const label = labels.get(result.packageId) ?? '#?'
          if (notCreatedStatuses.includes(result.status)) { onNotice(notCreatedText(label, confirmResultReason(result)), 'error', resultContext(result, 'Fatura Kesilemedi')) }
          else if (result.status === deliveryFailedStatus) {
            // Cut at the provider, not delivered: never "oluşturulamadı"; the bell keeps the follow-up (InvoiceProblemNoticePolicy).
            undeliveredNow.push({ label, reason: confirmResultReason(result) })
            tellUndelivered(label, result, confirmResultReason(result))
          }
          else if (result.status === issuedStatus) { succeeded++; tellIssued(label, result) }
          else if (result.status === 'COMPLETED') { succeeded++; tellCut(invoiceSentence(label, result.message), result) }
          else onNotice(`${label} nolu siparişin faturası: ${result.message}`, response.items.length === 1 ? 'pending' : 'info', resultContext(result, 'Fatura İşleniyor'))
        }
        for (const notice of notFinal)
          onNotice(notice.text, notice.followed && response.items.length === 1 ? 'pending' : 'info', { ...(notice.items.length === 1 ? { ...resultContext(notice.items[0], notice.title), ...followed(notice.items[0]) } : { title: notice.title, operation: 'Fatura kesme' }), record: notice.record })
        // E-Faturam's state was not recognised: told as unknown, neither cut nor refused, and kept in the bell's history.
        const tellUnknown = (item: BulkInvoiceFollow, result: BulkInvoiceRead, original: ConfirmResult['items'][number]) =>
          onNotice(invoiceSentence(item.label, result.reason ?? ''), 'info', { ...resultContext({ ...original, status: 'UNKNOWN_RESULT' }, statusUnrecognisedTitle), record: true, ...followed(original) })
        // How an invoice followed after the answer ended, for a single one and one of a bulk alike.
        const tellFollowed = (item: BulkInvoiceFollow, result: BulkInvoiceRead, original: ConfirmResult['items'][number]) => {
          const ended = { ...original, message: result.reason ?? '' }
          if (result.state === 'done') tellCut(`${item.label} nolu siparişin faturası kesildi.`, original)
          else if (result.state === 'issued') tellIssued(item.label, original)
          else if (result.state === 'undelivered') tellUndelivered(item.label, ended, result.reason)
          else if (result.state === 'unknown') tellUnknown(item, result, original)
          else onNotice(notCreatedText(item.label, result.reason), 'error', { ...resultContext({ ...ended, status: 'FAILED' }, 'Fatura Kesilemedi'), ...followed(original) })
        }
        // One order still going: the pending notice is read again until the invoice ends, then turns into its result.
        const single = response.items.length === 1 && !isSettled(response.items[0]) ? response.items[0] : null
        if (single && (single.invoiceId || single.jobId)) {
          const label = labels.get(single.packageId) ?? '#?'
          void followPendingInvoices([{ packageId: single.packageId, label, invoiceId: single.invoiceId, jobId: single.jobId }], readInvoiceFollow, (item, result) => {
            tellFollowed(item, result, single)
          }).then(unfinished => {
            if (unfinished.length) onNotice(`${label} nolu siparişin faturasının sonucu henüz bilinmiyor; Faturalar sayfasından kontrol edin.`, 'info', { title: 'Fatura Sonucu Bekleniyor', operation: 'Fatura kesme' })
          }).finally(onComplete)
        }
        if (response.items.length > 1) {
          const open = response.items.filter(result => !isSettled(result))
          const failures = response.items.filter(result => notCreatedStatuses.includes(result.status)).map(result => ({ label: labels.get(result.packageId) ?? '#?', reason: confirmResultReason(result) }))
          const unknown: Array<{ label: string; reason?: string }> = response.items.filter(statusUnrecognised)
            .map(result => ({ label: labels.get(result.packageId) ?? '#?', reason: confirmResultReason(result) }))
          const say = (ok: number, bad: ReadonlyArray<{ label: string; reason?: string }>, pending: number, undelivered: ReadonlyArray<{ label: string; reason?: string }>) => {
            const notice = bulkInvoiceNotice(response.items.length, ok, bad, pending, undelivered, unknown)
            onNotice(notice.text, notice.kind, { title: notice.title, operation: 'Toplu fatura kesme', ...(runId ? { toastOnly: true } : {}) })
          }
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
              if (result.state === 'done' || result.state === 'issued') ok++
              else (result.state === 'undelivered' ? undelivered : result.state === 'unknown' ? unknown : bad).push({ label: item.label, reason: result.reason })
              tellFollowed(item, result, original)
              if (left > 0) onNotice(bulkInvoiceNotice(response.items.length, ok, bad, left, undelivered, unknown).text, 'pending', { title: 'Toplu Fatura Gönderiliyor' })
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
        if (isFinishedEarlier(reason)) {
          const subject = single ? `${labels.get(single.packageId)} nolu siparişin fatura isteği` : 'Fatura isteği'
          onNotice(`${subject} tamamlandı ama yanıtı saklanmadı; sonucu Faturalar sayfasında görün.`, 'info', {
            title: 'Fatura İsteği Tamamlandı', operation: 'Fatura kesme', record: true, code: failure.code, platformCode: single?.platformCode,
          })
          return
        }
        const open = confirmOutcomeUnknown(reason)
        const what = single ? `${labels.get(single.packageId)} nolu siparişin faturası` : 'Faturalar'
        onNotice(open ? `${what} kesilmiş olabilir; sonucu henüz bilinmiyor. Yeniden kesmeden önce Faturalar sayfasından kontrol edin.` : `${what} oluşturulamadı: ${failure.message}`, open ? 'info' : 'error',
          { title: open ? 'Fatura Sonucu Henüz Bilinmiyor' : single ? 'Fatura Kesilemedi' : 'Faturalar Kesilemedi', operation: 'Fatura kesme', record: open || undefined, code: failure.code, platformCode: single?.platformCode, subject: single ? { kind: 'order', id: single.orderNumber, label: `#${single.orderNumber}`, href: notificationLinks.order(single.orderNumber) } : undefined })
      })
      .finally(onComplete)
  }

  const internetSalesInfoLocked = previews.length > 0 && previews.every(item => item.existingInvoiceId !== null && item.nextAction !== 'SUBMIT_RETRY')
  // Every selected order lacks what the internet sale info needs: the option stays off, with the reason.
  const internetSalesInfoBlockedReason = previews.length > 0 && previews.every(item => item.internetSalesInfoBlockedReason) ? previews[0].internetSalesInfoBlockedReason ?? null : null
  if (pendingWarning.length > 0) return <Suspense fallback={null}><NoInvoiceDueWarningModal pending={pendingWarning} total={allPreviews.length} onCancel={onClose}
    onSkip={() => { setSkipped(pendingWarning.map(item => item.orderId)); setAnswered(true) }}
    onInvoiceAnyway={ids => { setAcknowledged(ids); setSkipped(pendingWarning.map(item => item.orderId).filter(id => !ids.includes(id))); setAnswered(true) }} /></Suspense>
  return <div className="invoice-detail-backdrop invoice-workspace-preview-backdrop" role="presentation" onMouseDown={onClose}>
    <DialogSurface as="section" onClose={onClose} className="workspace-modal invoice-detail-modal invoice-workspace-preview-modal" aria-labelledby="invoice-workspace-preview-title" onMouseDown={event => event.stopPropagation()}>
      <header className="invoice-detail-header"><div><p className="eyebrow">Salt Okunur Fatura Kontrolü</p><h2 id="invoice-workspace-preview-title">Fatura Oluşturma Önizlemesi</h2><p>Bilgileri kontrol edin; onayladığınızda {deliveryOnly ? 'kesilmiş fatura pazaryerine iletilir' : 'fatura hemen kesilir'} ve sonuç bildirim olarak gelir.</p></div><button type="button" className="modal-close" onClick={onClose} aria-label="Önizlemeyi kapat"><UiIcon name="close" /></button></header>
      <div className="invoice-detail-body">
        {loading && !previews.length ? <Busy text="Sipariş ve fatura verileri okunuyor…" /> : error && !previews.length ? <ErrorBox error={error} onRetry={previewAgain} /> : <>
          {error && <ErrorBox error={error} onRetry={previewAgain} />}
          {previews.length > 0 && !error && <p className="invoice-detail-muted" role="status">{loading ? 'Fatura yeniden hesaplanıyor…' : invoicePreviewSummary(previews)}</p>}
          {previews.map(item => {
            return <article className="invoice-workspace-preview-card" key={item.orderId}>
              <div className="invoice-workspace-preview-heading"><div><strong><PlatformSquareMark code={item.platformCode} name={item.platformName} size="sm" /> {item.platformName} #{item.orderNumber}</strong><span>{[invoiceEnvironmentLabel(item.environment), item.customerType, item.invoiceType && invoiceTypeLabel(item.invoiceType)].filter(Boolean).join(', ')}</span></div><span className={`badge ${item.canConfirm ? 'good' : 'neutral'}`}><i aria-hidden="true" />{actionLabel(item.nextAction)}</span></div>
              <div className="invoice-workspace-preview-targets"><span className="invoice-workspace-preview-targets-label">{item.nextAction === 'DELIVERY_ONLY' ? 'Kesilmiş fatura' : 'Tek mali fatura kesilir ve'} {(item.targetPackageNumbers?.length ?? 0) || 1} pakete iletilir</span>{(item.targetPackageNumbers?.length ? item.targetPackageNumbers : []).filter(number => formatPackageLabel(number)).map(number => <span className="invoice-workspace-preview-package" key={number}><UiIcon name="box" size={14} />{formatPackageLabel(number)}</span>)}{!item.targetPackageNumbers?.length && <span className="invoice-workspace-preview-package">Paket numarası yok</span>}</div>
              {item.vatRateConflicts ? <Suspense fallback={null}>
                <InvoiceVatRateConflicts conflicts={item.vatRateConflicts} picks={vatRates[item.orderId]} loading={loading} failed={Boolean(error)}
                  onPick={picks => { previewAgain(); setVatRates({ ...vatRates, [item.orderId]: picks }) }} />
              </Suspense> : null}
              {item.removedUnits || item.returnedLines?.length ? <Suspense fallback={null}>
                <InvoiceRemovedUnitsQuestion rows={item.removedUnits} returned={item.returnedLines} choices={removedUnits[item.orderId]} loading={loading} failed={Boolean(error)}
                  onAnswer={choices => { previewAgain(); setRemovedUnits({ ...removedUnits, [item.orderId]: choices }) }} />
              </Suspense> : null}
              {item.lines.length > 0 && item.totals && !(error && (item.vatRateConflicts || item.removedUnits)) ? <InvoiceDraftDocument item={item} />
                : item.existingInvoiceId && !item.vatRateConflicts && !item.removedUnits && <p className="invoice-detail-muted">
                {issuedInvoiceStatuses.has(item.existingInvoiceStatus ?? '') ? 'Bu siparişin faturası daha önce kesildi' : 'Bu siparişte bir fatura kaydı var'}; alıcısı ve tutarları fatura kaydındadır, burada yeniden hesaplanmaz.</p>}
              {item.noInvoiceDueAcknowledged && <p className="invoice-workspace-preview-blocked" role="status">{noInvoiceDueAcknowledgedText}</p>}
              {item.blockedReason && <p className="invoice-workspace-preview-blocked" role="status">{item.blockedReason}</p>}
            </article>
          })}
        </>}
      </div>
      <footer className="invoice-detail-footer"><label className="invoice-workspace-internet-sales-toggle" title={internetSalesInfoBlockedReason ?? (internetSalesInfoLocked ? 'Bu siparişte bir fatura kaydı var; seçenek onu değiştirmez.' : 'Kapalıysa e-Arşiv faturasına web sitesi, ödeme ve aracı hizmet bilgileri eklenmez. Kargo bilgisi bundan etkilenmez.')}><input type="checkbox" checked={includeInternetSalesInfo && !internetSalesInfoBlockedReason} disabled={loading || internetSalesInfoLocked || Boolean(internetSalesInfoBlockedReason)} onChange={event => setIncludeInternetSalesInfo(event.target.checked)} /><span>İnternet Satış Bilgilerini Doldur</span></label>{!allowed && <small className="invoice-detail-muted">{invoiceSendDeniedReason}</small>}<button type="button" className="secondary" onClick={onClose}>Vazgeç</button><button type="button" disabled={!allowed || loading || !eligible.length} title={allowed ? undefined : invoiceSendDeniedReason} onClick={confirm}>{(deliveryOnly ? 'Platforma İletimi Başlat' : 'Onayla ve Faturayı Kes') + (eligible.length > 1 ? ` (${eligible.length})` : '')}</button></footer>
    </DialogSurface>
  </div>
}
