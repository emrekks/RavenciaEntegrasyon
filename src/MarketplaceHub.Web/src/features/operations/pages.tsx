import type { ApiAnswer } from '../../shared/api/api-answer'
import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { jobStatusLabel } from '../../shared/job-status-labels'
import { platformDisplayNames } from '../../shared/platform-names'
import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query'
import { Link, useSearchParams } from 'react-router'
import { hubApi, hubPoll, type Me } from '../../shared/api'
import { RrLogo, RrPageSize } from '../../shared/ui/rr-components'
import { ChoiceField, OpsFilterCard, SearchField, type FilterMenuGroup } from './filter-fields'
import { PlatformFilter } from '../../shared/PlatformFilter'
import { useUrlText } from '../../shared/list-url-state'
import { marketplacePlatformLabel } from '../marketplace/marketplace-platform-support'
import { Pagination, Tabs, TitleHint, UiIcon, type UiIconName, DialogSurface, useConfirmDialog } from '../../shared/components'
import { Busy } from '../../shared/components/AsyncState'
import { NoticeToast } from '../../shared/components/NoticeToast'
import { ListEmptyState } from '../../shared/components/EmptyState'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import { appendNotification, notificationError, notificationLinks, platformCodeFromName, type NotificationContext } from '../../shared/notifications'
import { statusLabel } from '../../shared/status-labels'
import { fallbackJobChange, jobRelatedLinks } from './job-change'
import { isProductLevelJob } from './job-write-summary'
import { useProblemCounts } from './problem-counts'
import { JobWriteDetail } from './JobWriteDetail'
import { JobSentDetail } from './JobSentDetail'
import { JobReadRecords } from './JobReadRecords'
import { jobHasChanges } from './job-changes-applies'
import { jobProgressPercent, keepsReadRecords, readProgressCounts, type JobReadSummary } from './job-read-summary'
import { jobDirections, jobPresentation, jobSubtitle, jobTitle, jobTypeCode, jobTypesForDirection, type JobDirection, type JobTypeIconName } from './job-presentation'
import { canOfferOneTimeInvoiceDelivery } from './one-time-invoice-delivery-visibility'
import { oneTimeInvoiceDeliveryIdempotencyKey } from './one-time-invoice-delivery-idempotency'
import { isJobIdSearch, isJobInTimeRange, jobLookupQueryString, jobLookupTerm, jobTimeRangeOptions, jobCountsQueryString, jobDetailPollInterval, jobListHeadPollInterval, jobListPollInterval, jobListPollMs, jobListServerPageSize, jobListSummary, jobPageQueryString, jobPlatformsFromSearch, jobPlatformOptions, withFreshFirstPage, type JobListTimeRange } from './job-list-query'
import { jobCategoryMatcher, jobCategoryTabs, jobTypesForCategoryTab, type JobCategory } from './job-categories'
import { jobPageSizes, jobsMainTab, readJobsViewState, withJobsMainTab, writeJobsViewState, type JobsMainTab, type JobStatusChip, type JobsViewState } from './jobs-url-state'
import type { IntegrationFeedback } from '../marketplace/shared'
import type { ToastAction } from '../../shared/toast-stack'

// The logs (Loglar: Ürün Hareketleri and the send log) and the sending health (API Sağlık) load with their own chunks the
// first time their tab opens.
// The job types that delete data (JobTypeRegistry.DestructiveJobTypes): Manuel Yeniden Dene is not offered for them.
const destructiveJobTypes: ReadonlySet<string> = new Set(['PANEL_FACTORY_RESET', 'CONNECTION_FULL_RESET'])

const OperationLogs = lazy(() => import('./OperationLogs'))
const ProblemsView = lazy(() => import('./ProblemsView'))
const ApiHealthView = lazy(() => import('./ApiHealthView').then(module => ({ default: module.ApiHealthView })))
const QueueQuotaView = lazy(() => import('./QueueQuotaView'))
const NotificationCenter = lazy(() => import('./NotificationCenter'))
const MarketplaceComparison = lazy(() => import('./MarketplaceComparison'))
// İş detayı › Gidenler ve Değişenler, loaded when a price/stock or product import job is opened.
const JobChanges = lazy(() => import('./JobChanges'))
// A model's colour cards of one send as one row (JobModelGroupRows), loaded the first time the list holds one.
const JobModelGroupRows = lazy(() => import('./JobModelGroupRows'))

// E-Faturam is the invoicing provider; every other code is a marketplace.
const jobPlatformLabel = (code: string) => code === 'TRENDYOL_EFATURAM' ? platformDisplayNames.TRENDYOL_EFATURAM : marketplacePlatformLabel(code)
import './jobs-responsive.css'
import './jobs-sade.css'
import './job-acknowledgement.css'
import { viewTabLabel } from '../../shared/view-tabs'
import { useRememberedTabCounts } from '../../shared/tab-counts'
import { formatDateTime, formatIstanbul, istanbulDateKey } from '../../shared/format-date'
import { formatMoney } from '../../shared/format-money'
import { formatPackageLabel } from '../../shared/package-label'
import { newIdempotencyKey } from '../../shared/idempotency'
import { jobAttemptDuration } from './job-duration'
import { isContinuingJob, isWaitingJob, queuedWait, jobAttemptOutcome, jobAttemptResultLabel, jobAttemptsText, waitingJobDescription, waitingJobLabel } from './job-waiting'
import { JobStateGlyph } from './job-state-glyph'
import { rowJobs } from './job-model-rows'
import { acknowledgedLine, acknowledgedTitle, isAcknowledgeable, isFailedStatus, isSeenFailure, isUnseenFailure, readJobAlertsInBell, withCountsMoved, withJobMark } from './job-acknowledgement'
import { jobCountTotal, jobStatusChip, jobStatusSummary } from './job-status-summary'
import { useJobListReads } from './job-list-reads'
import { jobActionNotice } from './job-action-notice'
import { JobAckControl, JobAckSeenLine } from './JobAckControl'
import type { JobAckActions } from './JobModelGroupRows'
import { useTabSlide } from '../../shared/tab-slide'
import { useLacksElevatedRole } from '../elevated-role'
import { connectionQueries, queryKeys } from '../../shared/api/query-keys'

const jobsMainTabOrder = ['jobs', 'logs', 'problems', 'health', 'queue', 'comparison', 'notifications']
// CONTINUING is the server's own name, in counts and filters, for a job that continues in windows (isContinuingJob).
type JobStatus = 'PENDING' | 'LEASED' | 'RETRY_SCHEDULED' | 'CONTINUING' | 'BLOCKED' | 'MANUAL_REVIEW' | 'SUCCEEDED' | 'DEAD' | 'CANCELLED'
// CONTRACT: the API declares a job's status as a string; JobOperationsService.JobStatusText writes one of JobStatus.
type JobSummary = Omit<ApiAnswer<'getJobsPage'>['items'][number], 'status'> & { status: JobStatus }
type JobScan = NonNullable<JobDetailAnswer['scan']>
type JobFailureReason = NonNullable<JobDetailAnswer['failureReasons']>[number]
type JobDetailAnswer = ApiAnswer<'getJobsById'>
// CONTRACT: relatedOrders is declared nullable (the record's default); JobOperationsService.GetAsync always sends a list.
type JobDetail = Omit<JobDetailAnswer, 'job' | 'relatedOrders'> & { job: JobSummary; relatedOrders: NonNullable<JobDetailAnswer['relatedOrders']> }
// The job a notice is about: its title ("Pazarama Ürün İşlemi"), number, marketplace and store.
function jobNotificationContext(job: Pick<JobSummary, 'id' | 'connectionId' | 'jobType' | 'marketplace' | 'resource'>): NotificationContext {
  const title = jobTitle(job.jobType, job.marketplace, job.resource)
  return { operation: title, platformCode: platformCodeFromName(job.marketplace), connectionId: job.connectionId ?? undefined, jobId: job.id, subject: { kind: 'job', id: job.id, label: title, href: notificationLinks.job(job.id) } }
}
// CONTRACT: as JobSummary, a count's status is one of JobStatus (CONTINUING included).
type JobCount = Omit<ApiAnswer<'getJobsCounts'>[number], 'status'> & { status: JobStatus }
type JobPage = Omit<ApiAnswer<'getJobsPage'>, 'items'> & { items: JobSummary[] }

// The Durum filter and the row badge name a status the same way (shared/job-status-labels).
const statuses: Array<{ value: '' | JobStatus; label: string }> = [
  { value: '', label: 'Tüm Durumlar' },
  ...(['PENDING', 'LEASED', 'CONTINUING', 'RETRY_SCHEDULED', 'BLOCKED', 'MANUAL_REVIEW', 'SUCCEEDED', 'DEAD', 'CANCELLED'] as const).map(value => ({ value, label: jobStatusLabel(value) }))
]


// A job that only waits for the marketplace to finish (a batch task, an approval) reads as waiting, not as a retry.
function jobStateLabel(job: JobSummary) {
  if (isContinuingJob(job)) return jobStatusLabel('CONTINUING')
  const queued = queuedWait(job)
  if (queued) return queued.label
  return isWaitingJob(job) ? waitingJobLabel(job) : jobStatusLabel(job.status)
}

function jobStateTone(job: JobSummary) {
  if (isContinuingJob(job)) return 'running'
  if (queuedWait(job)) return 'neutral'
  return isWaitingJob(job) ? 'neutral' : jobStatusTone(job.status)
}

function jobStatusTone(status: JobStatus) {
  if (status === 'SUCCEEDED') return 'success'
  if (status === 'LEASED' || status === 'CONTINUING') return 'running'
  if (status === 'RETRY_SCHEDULED') return 'retry'
  if (status === 'BLOCKED' || status === 'MANUAL_REVIEW' || status === 'DEAD') return 'error'
  return 'neutral'
}

// The statuses each state filter stands for; the list asks the server for them so older jobs past the newest 2.000 show too.
const jobChipStatuses: Record<JobStatusChip, JobStatus[]> = { success: ['SUCCEEDED'], running: ['LEASED', 'CONTINUING'], waiting: ['PENDING', 'RETRY_SCHEDULED'], error: ['BLOCKED', 'MANUAL_REVIEW', 'DEAD'], cancelled: ['CANCELLED'] }

// "Bugün" is the Istanbul day, as the time beside it, whatever the browser's clock says.
export function formatJobTime(value: string, now: Date = new Date()) {
  const date = new Date(value)
  if (Number.isNaN(date.getTime())) return { time: '—', day: '—' }
  const sameDay = istanbulDateKey(date) === istanbulDateKey(now)
  return {
    time: formatIstanbul(date, { hour: '2-digit', minute: '2-digit', second: '2-digit' }),
    day: sameDay ? 'Bugün' : formatIstanbul(date, { day: '2-digit', month: '2-digit', year: 'numeric' })
  }
}

function formatOptionalJobTime(value: string | null) {
  if (!value) return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? '—' : formatDateTime(date)
}

type JobTimeRange = JobListTimeRange

type JobsIconName = 'refresh' | JobTypeIconName

function JobsIcon({ name }: { name: JobsIconName }) {
  const iconNames: Record<JobsIconName, UiIconName> = {
    refresh: 'refresh',
    price: 'tag',
    order: 'orders',
    invoice: 'invoice',
    return: 'returns',
    product: 'products',
    connection: 'connect',
    generic: 'spark',
  }
  return <UiIcon name={iconNames[name]} className={`jobs-reference-icon jobs-reference-icon-${name}`} size={18} />
}

function JobScanSummary({ scan }: { scan: JobScan }) {
  return <section className={`jobs-reference-scan-summary jobs-reference-scan-${scan.mode.toLocaleLowerCase('tr-TR')}`} aria-labelledby="job-scan-title">
    <div className="jobs-reference-scan-content">
      <div>
        <span className="jobs-reference-section-kicker">Tarama Türü</span>
        <h3 id="job-scan-title">{scan.label}{scan.detail ? <TitleHint label={scan.label}>{scan.detail}</TitleHint> : null}</h3>
      </div>
      <div className="jobs-reference-scan-facts">
        {scan.window && <p><small>Kapsam:</small><strong>{scan.window}</strong></p>}
        <p><small>Planlanan Aralık:</small><strong>{scan.plannedIntervalLabel ?? 'Manuel / isteğe bağlı'}</strong></p>
        {scan.actualIntervalLabel && <p><small>Önceki Taramadan Geçen:</small><strong>{scan.actualIntervalLabel}</strong></p>}
        {scan.previousScheduledAt && <p><small>Önceki Planlama:</small><strong>{formatOptionalJobTime(scan.previousScheduledAt)}</strong></p>}
      </div>
    </div>
  </section>
}

// A store-wide product or catalog read; a job about one product card (publish, update, archive, approval check) is not.
function isProductSyncJob(job: JobSummary) {
  return /PRODUCT|CATALOG/i.test(job.jobType) && !isProductLevelJob(job.jobType)
}

function formatJobCount(value: number) {
  return value.toLocaleString('tr-TR')
}

function jobStatusDescription(job: JobSummary): string | null {
  const queued = queuedWait(job)
  if (queued) return queued.description
  if (isContinuingJob(job)) return job.lastErrorSummary?.trim() || 'Uzun işlem pencereler hâlinde okunuyor; sıradaki pencere birkaç saniye içinde çalışacak. Bu bir hata değil.'
  if (isWaitingJob(job)) return waitingJobDescription(job)
  if (job.status === 'MANUAL_REVIEW') return 'İşlem manuel inceleme bekliyor. Ayrıntıları kontrol edip yeniden deneyebilirsiniz.'
  if (job.status === 'DEAD') return 'İşlem deneme limitine ulaştı ve tamamlanamadı.'
  if (job.status === 'BLOCKED') return 'İşlem engellendi ve otomatik olarak devam etmiyor.'
  return null
}

function JobStatusSummary({ job }: { job: JobSummary }) {
  const tone = jobStateTone(job)
  const statusDescription = jobStatusDescription(job)
  const lastEventAt = job.status === 'LEASED'
    ? job.heartbeatAt ?? job.lastAttemptStartedAt ?? job.startedAt ?? job.createdAt
    : job.completedAt ?? job.startedAt ?? job.createdAt
  return <section className={`jobs-reference-status-hero jobs-reference-status-hero-${tone}`} aria-labelledby="job-status-title">
    <div>
      <span className="jobs-reference-section-kicker">İşlem Durumu</span>
      <h3 id="job-status-title"><JobStateGlyph tone={tone} />{jobStateLabel(job)}</h3>
      {statusDescription ? <p>{statusDescription}</p> : null}
    </div>
    <div className="jobs-reference-status-hero-time">
      <small>{job.status === 'LEASED' ? 'Son worker sinyali' : 'Son kayıt'}</small>
      <strong>{formatOptionalJobTime(lastEventAt)}</strong>
    </div>
  </section>
}

function JobProgressSummary({ job, read }: { job: JobSummary; read: JobReadSummary | null }) {
  const productSync = isProductSyncJob(job)
  const counts = readProgressCounts(job, read)
  const received = counts.received
  // A read that came back empty writes its label ("Pazaryerinden yeni kayıt gelmedi"), so it shows too.
  const hasCounters = productSync || Boolean(read) || received > 0 || job.progressProcessed > 0 || job.progressSkipped > 0 || job.progressFailed > 0 || job.progressTotal !== null || Boolean(job.progressLabel)
  if (!hasCounters) return null
  const percent = jobProgressPercent(job)
  const totalLabel = job.progressTotal === null
    ? job.status === 'SUCCEEDED' && received > 0 ? `${formatJobCount(received)} kayıt değerlendirildi` : 'Toplam kapsam henüz kesinleşmedi'
    : `${formatJobCount(job.progressTotal)} kayıtlık kapsam`
  return <section className="jobs-reference-progress-summary" aria-labelledby="job-progress-title">
    <div className="jobs-reference-progress-heading">
      <div>
        <span className="jobs-reference-section-kicker">{productSync ? 'Ürün Çekim Özeti' : 'İşlem İlerlemesi'}</span>
        <h3 id="job-progress-title">Pazaryerinden Alınan Kayıtların Sonucu</h3>
      </div>
      <strong>{percent === null ? '—' : `%${percent}`}</strong>
    </div>
    {job.progressLabel && <p className="jobs-reference-progress-label">{job.progressLabel}</p>}
    <div className="jobs-reference-progress-track" role="progressbar" aria-label="İşlem ilerlemesi" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent ?? 0}>
      <span style={{ width: `${percent ?? 0}%` }} />
    </div>
    <small className="jobs-reference-progress-total">{totalLabel}</small>
    <div className="jobs-reference-progress-grid">
      <p><small>Okunan / Çekilen</small><strong>{formatJobCount(received)}</strong><span>Pazaryerinden alınan</span></p>
      {counts.inserted === null
        ? <p><small>İşlenen</small><strong>{formatJobCount(counts.processed)}</strong><span>Yeni eklenen veya güncellenen</span></p>
        : <><p><small>Yeni</small><strong>{formatJobCount(counts.inserted)}</strong><span>Panele ilk kez eklenen</span></p><p><small>Güncellenen</small><strong>{formatJobCount(counts.updated ?? 0)}</strong><span>Durumu veya paketi değişen</span></p></>}
      <p><small>Değişmeyen</small><strong>{formatJobCount(counts.unchanged)}</strong><span>Panelde zaten güncel olan</span></p>
      <p><small>Atlanan</small><strong>{formatJobCount(counts.skipped)}</strong><span>Uygulanmayan kayıt</span></p>
      <p><small>Hatalı</small><strong>{formatJobCount(counts.failed)}</strong><span>İşlenemeyen kayıt</span></p>
    </div>
  </section>
}

function JobFailureReasons({ job, reasons }: { job: JobSummary; reasons: JobFailureReason[] | null }) {
  if (!isProductSyncJob(job) || (job.progressFailed === 0 && !reasons?.length)) return null
  const explained = reasons?.reduce((total, reason) => total + reason.affectedRecords, 0) ?? 0
  const unclassified = Math.max(0, job.progressFailed - explained)
  return <section className="jobs-reference-failure-reasons" aria-labelledby="job-failure-reasons-title">
    <div className="jobs-reference-section-heading"><div><span className="jobs-reference-section-kicker">Hata İncelemesi</span><h3 id="job-failure-reasons-title">Ürünler Neden Çekilemedi?</h3></div><span>{formatJobCount(job.progressFailed)} başarısız ürün</span></div>
    {reasons?.length ? <>
      <div className="jobs-reference-failure-reason-list">{reasons.map(reason => <article key={reason.key}>
        <div className="jobs-reference-failure-reason-heading"><strong>{reason.title}</strong><b>{formatJobCount(reason.affectedRecords)} ürün</b></div>
        <p>{reason.description}</p>
        {reason.sampleProductIds.length > 0 && <small>Örnek pazaryeri ürün no: {reason.sampleProductIds.join(', ')}</small>}
        <details><summary>Teknik Ayrıntı</summary><code>{reason.technicalDetail}</code></details>
      </article>)}</div>
      {unclassified > 0 && <p className="jobs-reference-failure-unclassified">{formatJobCount(unclassified)} ürün için ayrıntılı hata kaydı henüz bulunamadı. Hata sayısı, çekilemeyen ürün grupları ilerledikçe artar.</p>}
    </> : <p className="jobs-reference-failure-unclassified">Hata sayısı, ürünlerin model grupları veritabanına kaydedilirken yükseliyor. Bu işlem için ayrıntılı neden kaydı bulunamadı; sonraki denemelerde nedenler burada gösterilecek.</p>}
  </section>
}

type JobDetailQueryState = { isLoading: boolean; isError: boolean; data: JobDetail | undefined }
type JobActionVariables = { id: string; verb: 'retry' | 'cancel'; running?: boolean }
type JobActionState = { isPending: boolean; isError: boolean; variables?: JobActionVariables; mutate: (variables: JobActionVariables) => void }
type OneTimeInvoiceDeliveryActionState = { isPending: boolean; isError: boolean; mutate: (variables: { id: string; confirmed: boolean; orderNumber: string }) => void }

function JobDetailDrawer({ selected, detail, selectedIsRunning, elevated, retryable, cancellable, action, ack, oneTimeInvoiceDelivery, onClose, onOpenJob, overDialog = false }: { overDialog?: boolean; selected: JobSummary | undefined; detail: JobDetailQueryState; selectedIsRunning: boolean; elevated: boolean; retryable: boolean | undefined; cancellable: boolean | undefined; action: JobActionState; ack: JobAckActions; oneTimeInvoiceDelivery: OneTimeInvoiceDeliveryActionState; onClose: () => void; onOpenJob?: (jobId: string) => void }) {
  const [oneTimeDeliveryOpen, setOneTimeDeliveryOpen] = useState(false)
  const [oneTimeDeliveryConfirmed, setOneTimeDeliveryConfirmed] = useState(false)
  // Durdur, İptal Et and Manuel Yeniden Dene change a job at once: each one asks first (scan 25 Nov 2026, D-5).
  const [confirm, confirmDialog] = useConfirmDialog()
  async function confirmAction(id: string, verb: 'retry' | 'cancel') {
    const accepted = await confirm(verb === 'retry'
      ? { title: 'İşlem Yeniden Denensin mi?', message: 'İşlem yeniden kuyruğa alınır ve aynı adımları baştan dener; pazaryerine giden bir işlemse istek yeniden gönderilir.', confirmLabel: 'Yeniden Dene' }
      : selectedIsRunning
        ? { title: 'İşlem Durdurulsun mu?', message: 'Çalışan işlem durdurulur; yarıda kalan adımlar tamamlanmaz. Gerekirse sonra yeniden deneyebilirsiniz.', confirmLabel: 'Durdur', cancelLabel: 'Çalışmaya Devam Etsin', destructive: true }
        : { title: 'İşlem İptal Edilsin mi?', message: 'Sırada bekleyen işlem çalışmadan iptal edilir.', confirmLabel: 'İptal Et', cancelLabel: 'Vazgeç', destructive: true })
    if (accepted) action.mutate({ id, verb, running: verb === 'cancel' && selectedIsRunning })
  }
  // The confirmation sits beside the backdrop, not in it: a click in it must not reach the backdrop and close the drawer.
  return <>{confirmDialog}<div className={`job-detail-backdrop jobs-reference-drawer-backdrop${overDialog ? ' is-over-dialog' : ''}`} role="presentation" onMouseDown={onClose}><DialogSurface as="aside" onClose={onClose} className="job-detail-drawer jobs-reference-drawer panel" aria-labelledby="job-detail-title" onMouseDown={event => event.stopPropagation()}>
    <div className="jobs-reference-drawer-header">
      <div>
        <h2 id="job-detail-title">{selected ? jobTitle(selected.jobType, selected.marketplace, selected.resource) : 'İşlem Ayrıntısı'}</h2>
        <p>{selected ? `${jobSubtitle(selected.jobType, selected.resource)}${selected.batchCount > 1 && !isProductLevelJob(selected.jobType) ? `, Toplu işlem (${selected.batchCount} job)` : ''}` : 'İşlem ayrıntısı yükleniyor'}</p>
      </div>
      <button type="button" className="jobs-reference-drawer-close" aria-label="Detay panelini kapat" onClick={onClose}><UiIcon name="close" /></button>
    </div>
    {detail.isLoading ? <div className="jobs-reference-drawer-body"><Busy text="İşlem ayrıntısı yükleniyor…" /></div> : detail.isError || !detail.data ? <div role="alert" className="jobs-reference-state jobs-reference-state-error">İşlem ayrıntısı alınamadı.</div> : (() => {
      const job = detail.data.job
      const change = detail.data.change ?? fallbackJobChange(job.jobType)
      const relatedLinks = jobRelatedLinks(detail.data)
      const waiting = isWaitingJob(job)
      const hasError = job.status !== 'SUCCEEDED' && !waiting && Boolean(job.lastErrorCode || job.lastErrorSummary)
      const invoice = detail.data.invoice
      const canSendOneTimeInvoice = canOfferOneTimeInvoiceDelivery({ elevated, jobType: job.jobType, jobStatus: job.status, lastErrorCode: job.lastErrorCode, attempts: detail.data.attempts, invoice })
      // A retry or cancel still on its way locks (and a failed one is reported on) the job it was for only.
      const actionOnThisJob = action.variables?.id === job.id
      const actionPending = action.isPending && actionOnThisJob
      // A job about one product card shows the product, what each request carried and the answer per variant instead.
      const productDetail = isProductLevelJob(job.jobType) && Boolean(detail.data.write?.productTitle || detail.data.variantResults)
      return <div className="jobs-reference-drawer-body">
        <JobStatusSummary job={job} />
        {hasError && <div className="jobs-reference-error-alert"><strong>{job.lastErrorSummary ?? 'İşlem tamamlanamadı; nedeni kaydedilmedi.'}</strong>{job.lastErrorCode && <span>Kod: {job.lastErrorCode}</span>}</div>}
        {selectedIsRunning && actionPending && <p className="jobs-reference-cancel-note">Çalışan işlem durduruluyor. Dış API çağrısı tamamlanana kadar durum birkaç saniye daha “Çalışıyor” görünebilir.</p>}
        {productDetail ? <JobWriteDetail write={detail.data.write ?? null} variantResults={detail.data.variantResults ?? null} approvalCheck={job.jobType.toUpperCase() === 'PRODUCT_APPROVAL_RECONCILE'} running={!['SUCCEEDED', 'DEAD', 'CANCELLED'].includes(job.status)} links={relatedLinks} note={detail.data.write?.parts.length ? null : change.detail} /> : <section className="jobs-reference-change-summary" aria-labelledby="job-change-title"><div><span className="jobs-reference-section-kicker">İşlem Özeti</span><h3 id="job-change-title">{change.value}</h3></div><div><strong>{change.label}</strong><p>{change.detail ?? 'İşlem ayrıntısı mevcut.'}</p></div>{relatedLinks.length > 0 && <nav className="jobs-reference-related-links" aria-label="İlgili Kayıtlar">{relatedLinks.map(link => <Link key={link.href} to={link.href}>{link.label}</Link>)}</nav>}</section>}
        {!productDetail && detail.data.write && <JobSentDetail write={detail.data.write} />}
        {!productDetail && jobHasChanges(job.jobType) && <Suspense fallback={<Busy text="Gidenler ve değişenler yükleniyor…" />}><JobChanges jobId={job.id} jobType={job.jobType} onOpenJob={onOpenJob} /></Suspense>}
        {detail.data.invoice && <section className="jobs-reference-order-context" aria-labelledby="job-invoice-context-title"><div><span className="jobs-reference-section-kicker">Fatura Denemesi</span><h3 id="job-invoice-context-title">Sipariş #{detail.data.invoice.orderNumber}</h3></div><div className="jobs-reference-order-facts"><p><small>Fatura Kaydı</small><strong>{detail.data.invoice.invoiceId}</strong></p><p><small>Fatura Durumu</small><strong>{statusLabel(detail.data.invoice.status)}</strong></p><p><small>Fatura Türü</small><strong>{detail.data.invoice.invoiceType}</strong></p><p><small>Fatura Tutarı</small><strong>{formatMoney(detail.data.invoice.payableTotal, detail.data.invoice.currency)}</strong></p>{detail.data.invoice.invoiceNumber && <p><small>Fatura Numarası</small><strong>{detail.data.invoice.invoiceNumber}</strong></p>}{detail.data.invoice.externalPackageId && <p><small>Paket No</small><strong>{formatPackageLabel(detail.data.invoice.externalPackageId)}</strong></p>}</div></section>}
        {!productDetail && <JobProgressSummary job={job} read={detail.data.read ?? null} />}
        {!productDetail && <JobReadRecords jobId={job.id} read={detail.data.read ?? null} recordsKept={keepsReadRecords(job.jobType)} />}
        <JobFailureReasons job={job} reasons={detail.data.failureReasons ?? null} />
        {canSendOneTimeInvoice && invoice && <section className="jobs-reference-order-context jobs-reference-one-time-invoice"><div><span className="jobs-reference-section-kicker">Tek Seferlik Dış İşlem</span><h3>Faturayı Hepsiburada’ya İlet<TitleHint label="Faturayı Hepsiburada’ya İlet">Yalnız bu faturayı gönderir; fiyat, stok, sipariş veya iade yazma ayarlarını açmaz.</TitleHint></h3><p>Sipariş #{invoice.orderNumber}, Fatura {invoice.invoiceNumber}{formatPackageLabel(invoice.externalPackageId) && <>, Paket {formatPackageLabel(invoice.externalPackageId)}</>}</p>{!oneTimeDeliveryOpen ? <button type="button" disabled={oneTimeInvoiceDelivery.isPending} onClick={() => setOneTimeDeliveryOpen(true)}>Tek Seferlik Gönderimi Hazırla</button> : <form onSubmit={event => { event.preventDefault(); if (!oneTimeDeliveryConfirmed) return; oneTimeInvoiceDelivery.mutate({ id: job.id, confirmed: true, orderNumber: invoice.orderNumber }) }}><p>Hepsiburada canlı ortamındaki bu siparişe mevcut faturanın PDF bağlantısı iletilecek. Belirsiz bir yanıt olursa sistem otomatik tekrar göndermeyecek.</p><label className="check"><input type="checkbox" checked={oneTimeDeliveryConfirmed} onChange={event => setOneTimeDeliveryConfirmed(event.target.checked)} /> Yalnızca #{invoice.orderNumber} siparişine bu faturanın iletilmesini onaylıyorum.</label><div className="job-detail-actions"><button type="submit" disabled={oneTimeInvoiceDelivery.isPending || !oneTimeDeliveryConfirmed}>{oneTimeInvoiceDelivery.isPending ? 'Kuyruğa Alınıyor…' : 'Faturayı Bir Kez İlet'}</button><button type="button" className="secondary" disabled={oneTimeInvoiceDelivery.isPending} onClick={() => { setOneTimeDeliveryOpen(false); setOneTimeDeliveryConfirmed(false) }}>Vazgeç</button></div></form>}{oneTimeInvoiceDelivery.isError && <div role="alert" className="error">Tek seferlik fatura işlemi başlatılamadı. Hata ayrıntısı için işlemi yeniden yükleyin.</div>}</div></section>}
        {detail.data.scan && <JobScanSummary scan={detail.data.scan} />}
        {job.batchCount > 1 && !isProductLevelJob(job.jobType) ? <section className="jobs-reference-batch-context" aria-labelledby="job-batch-title"><div className="jobs-reference-batch-heading"><div><span className="jobs-reference-section-kicker">Toplu İşlem</span><h3 id="job-batch-title">{job.batchCount} İş, {detail.data.relatedOrders.length} Sipariş</h3></div><span className="jobs-reference-batch-note">Sonuçlar sipariş bazında</span></div><div className="jobs-reference-batch-list">{detail.data.relatedOrders.map(order => <article key={order.orderId}><div><strong>Sipariş #{order.orderNumber}</strong><small>{order.customerName ?? 'Müşteri bilgisi yok'}, {order.lineCount} ürün satırı</small></div><span>{order.cargoProvider ?? 'Kargo bilgisi yok'}</span><b>{statusLabel(order.status)}</b></article>)}{detail.data.relatedOrders.length === 0 && <p>Sipariş bağlantısı bulunamadı.</p>}</div></section> : detail.data.order && <section className="jobs-reference-order-context" aria-labelledby="job-order-context-title"><div><span className="jobs-reference-section-kicker">İlgili Sipariş</span><h3 id="job-order-context-title">Sipariş #{detail.data.order.orderNumber}</h3><p>{detail.data.order.customerName ?? 'Müşteri bilgisi yok'}, {detail.data.order.lineCount} ürün satırı</p></div><div className="jobs-reference-order-facts"><p><small>Dış Sipariş ID</small><strong>{detail.data.order.externalOrderId}</strong></p><p><small>Sipariş Durumu</small><strong>{statusLabel(detail.data.order.status)}</strong></p><p><small>Sipariş Tarihi</small><strong>{formatOptionalJobTime(detail.data.order.orderedAt)}</strong></p><p><small>Sipariş Tutarı</small><strong>{formatMoney(detail.data.order.netAmount, detail.data.order.currency)}</strong></p>{formatPackageLabel(detail.data.order.externalPackageId) && <p><small>Paket No</small><strong>{formatPackageLabel(detail.data.order.externalPackageId)}</strong></p>}{detail.data.order.cargoTrackingNumber && <p><small>Kargo Takip No</small><strong>{detail.data.order.cargoTrackingNumber}</strong></p>}</div></section>}
        <section className="jobs-reference-facts-section" aria-labelledby="job-facts-title"><div className="jobs-reference-section-heading"><div><span className="jobs-reference-section-kicker">Kayıt Ayrıntıları</span><h3 id="job-facts-title">Teknik Bilgiler</h3></div><span>İşlemin kimliği ve yürütme zamanları</span></div><div className="job-detail-facts"><p><small>Pazaryeri</small><strong><PlatformSquareMark code={platformCodeFromName(job.marketplace)} name={job.marketplace} size="sm" /> {job.marketplace}</strong></p><p><small>İşlem</small><strong>{jobTypeCode(job.jobType, job.marketplace)}</strong></p><p><small>Dış Kimlik</small><strong>{job.externalId ?? '—'}</strong></p><p><small>Deneme Sayısı</small><strong>{jobAttemptsText(job)}</strong></p>{(job.waitingChecks ?? 0) > 0 && <p><small>Durum Kontrolü</small><strong>{job.waitingChecks}</strong></p>}<p><small>Oluşturulma</small><strong>{formatOptionalJobTime(job.createdAt)}</strong></p><p><small>İlk Çalışma Başlangıcı</small><strong>{formatOptionalJobTime(job.startedAt)}</strong></p><p><small>Son Deneme Başlangıcı</small><strong>{formatOptionalJobTime(job.lastAttemptStartedAt ?? job.startedAt)}</strong></p>{job.status === 'LEASED' && <p><small>Son Worker Sinyali</small><strong>{formatOptionalJobTime(job.heartbeatAt)}</strong></p>}<p><small>Tamamlanma</small><strong>{formatOptionalJobTime(job.completedAt)}</strong></p><p><small>Son Deneme Süresi</small><strong>{jobAttemptDuration(job)}</strong></p><p><small>İlk Hata</small><strong>{formatOptionalJobTime(job.firstFailedAt)}</strong></p><p><small>Son Hata</small><strong>{formatOptionalJobTime(job.lastFailedAt)}</strong></p><p><small>{waiting ? 'Sonraki Kontrol' : 'Sonraki Deneme'}</small><strong>{formatOptionalJobTime(job.nextRetryAt)}</strong></p><p><small>Korelasyon No</small><strong>{job.correlationId}</strong></p></div></section>
        {isAcknowledgeable(job) && (job.acknowledgedAt || ack.allowed) && <div className="jobs-ack-drawer">{job.acknowledgedAt ? <span className="jobs-ack-chip">{acknowledgedTitle(job)}</span> : <span>Bu hatayı gördüyseniz işaretleyin: iş değişmez ve listede kalır, Genel Bakış’taki hata sayımından çıkar.</span>}{ack.allowed && (job.acknowledgedAt
          ? <button type="button" className="secondary" disabled={ack.pending} onClick={() => ack.onClear([job.id])}><UiIcon name="undo" size={16} />Geri Al</button>
          : <button type="button" className="secondary" disabled={ack.pending} onClick={() => ack.onMark([job.id])}><UiIcon name="eye" size={16} />Görüldü Olarak İşaretle</button>)}</div>}
        {elevated && <div className="job-detail-actions">{retryable &&<button type="button" disabled={actionPending} onClick={() => void confirmAction(job.id, 'retry')}>Manuel Yeniden Dene</button>}{cancellable && <button type="button" className="secondary" disabled={actionPending} onClick={() => void confirmAction(job.id, 'cancel')}>{actionPending ? selectedIsRunning ? 'Durduruluyor…' : 'İptal Ediliyor…' : selectedIsRunning ? 'Durdur' : 'İptal Et'}</button>}</div>}
        {action.isError && actionOnThisJob && <div role="alert" className="error">İşlem güncellenemedi.</div>}
        <section className="jobs-reference-attempts-section" aria-labelledby="job-attempts-title"><div className="jobs-reference-section-heading"><div><span className="jobs-reference-section-kicker">Yürütme Geçmişi</span><h3 id="job-attempts-title">Deneme Geçmişi</h3></div><span>{detail.data.attempts.length} kayıt</span></div><div className="table-wrap"><table><thead><tr><th scope="col">#</th><th scope="col">Başlangıç</th><th scope="col">Sonuç</th><th scope="col">Ayrıntı</th></tr></thead><tbody>{detail.data.attempts.map(attempt => <tr key={attempt.attemptNumber} data-outcome={jobAttemptOutcome(attempt).toLowerCase()}><td>{attempt.attemptNumber}</td><td>{formatDateTime(attempt.startedAt)}</td><td>{jobAttemptResultLabel(attempt)}</td><td>{attempt.errorCode ?? '—'}<small>{attempt.errorSummary ?? ''}</small></td></tr>)}{detail.data.attempts.length === 0 && <tr><td colSpan={4}>Henüz deneme yok.</td></tr>}</tbody></table></div></section>
      </div>
    })()}
  </DialogSurface></div></>
}

// One job of the list; a colour card inside a model row names its colour and variants instead of the job type. A failed
// job carries its "Görüldü" control beside its state (JobAckControl).
function JobListRow({ job, onOpen, card, ack }: { job: JobSummary; onOpen: (id: string) => void; card?: { colour: string; variantCount: number | null | undefined }; ack?: JobAckActions }) {
  const presentation = jobPresentation(job.jobType, job.resource)
  const time = formatJobTime(job.createdAt)
  const typeDescriptionId = `job-type-description-${job.id}`
  const cardLine = card ? [card.variantCount != null ? `${card.variantCount} Varyant` : null, job.externalId].filter(Boolean).join(', ') : ''
  // A failure marked "Görüldü" reads as seen at once (owner, 21 Dec 2026): the quiet tone, the label and who saw it when.
  const seen = isSeenFailure(job)
  return <tr className={`jobs-reference-row${card ? ' jobs-model-card-row' : ''}${seen ? ' is-seen' : ''}`} aria-describedby={typeDescriptionId} onClick={() => onOpen(job.id)} tabIndex={0} onKeyDown={event => { if (event.target === event.currentTarget && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); onOpen(job.id) } }}>
    <td><div className="jobs-reference-type"><span className="jobs-reference-type-icon" aria-hidden="true"><JobsIcon name={presentation.icon} /></span><span className="jobs-reference-type-content">{card
      ? <><strong>{card.colour}</strong><small>{cardLine || jobSubtitle(job.jobType, job.resource)}</small></>
      : <><strong title={jobTitle(job.jobType, job.marketplace, job.resource)}>{jobTitle(job.jobType, job.marketplace, job.resource)}</strong><small>{jobSubtitle(job.jobType, job.resource)}{job.externalId ? `, ${job.externalId}` : ''}{job.batchCount > 1 ? `, ${job.batchCount} kayıt birlikte` : ''}</small></>}<span id={typeDescriptionId} className="jobs-reference-type-tooltip" role="tooltip">{presentation.description}</span></span></div></td>
    <td><div className="jobs-model-group-state"><span className={`jobs-reference-status ${jobStateTone(job)}`}><JobStateGlyph tone={jobStateTone(job)} />{jobStateLabel(job)}</span>{ack && isAcknowledgeable(job) && <JobAckControl allowed={ack.allowed} pending={ack.pending} unseen={isUnseenFailure(job) ? [job.id] : []} seen={job.acknowledgedAt ? [job.id] : []} onMark={ack.onMark} onClear={ack.onClear} />}</div>{seen && <JobAckSeenLine title={acknowledgedTitle(job)} line={acknowledgedLine(job)} />}</td>
    <td className="jobs-reference-attempt">{jobAttemptsText(job)}</td>
    <td><div className="jobs-reference-time"><strong>{time.time}</strong><small>{time.day}, {isContinuingJob(job) ? 'sıradaki pencere okunuyor' : queuedWait(job) ? queuedWait(job)!.line : job.attemptCount > 0 ? `son deneme ${jobAttemptDuration(job)}` : 'çalışma başlamadı'}</small></div></td>
    <td><span className="jobs-reference-correlation" title={job.correlationId}>{job.correlationId}</span></td>
  </tr>
}

// The categories are the second level under İşler: one segmented strip of equal text buttons (the dashboard's period
// picker), every category in view with a quiet count; on a narrow screen the strip scrolls sideways.
function JobCategorySegment({ items: givenItems, value, onChange }: { items: Array<{ value: string; label: string; title?: string; count?: number }>; value: string; onChange: (value: string) => void }) {
  const items = useRememberedTabCounts('İşlem kategorileri', givenItems)
  const strip = useRef<HTMLDivElement>(null)
  // A category opened from a link may sit past the edge of a phone's strip: scroll the strip (only it) to show it.
  useEffect(() => {
    const element = strip.current
    const active = element?.querySelector<HTMLElement>('[aria-selected="true"]')
    if (!element || !active || element.scrollWidth <= element.clientWidth) return
    const box = element.getBoundingClientRect()
    const tab = active.getBoundingClientRect()
    if (tab.left < box.left || tab.right > box.right) element.scrollLeft += tab.left - box.left - (box.width - tab.width) / 2
  }, [value])
  return <div ref={strip} className="jobs-category-segment" role="tablist" aria-label="İşlem kategorileri">{items.map((item, index) => <button key={item.value} type="button" role="tab" tabIndex={item.value === value ? 0 : -1} aria-selected={item.value === value} title={item.title} aria-label={item.title ? `${item.title}${item.count !== undefined ? ` ${item.count}` : ''}` : undefined} className={item.value === value ? 'is-active' : undefined} onClick={() => onChange(item.value)} onKeyDown={event => {
    const next = event.key === 'Home' ? 0 : event.key === 'End' ? items.length - 1 : event.key === 'ArrowRight' ? (index + 1) % items.length : event.key === 'ArrowLeft' ? (index - 1 + items.length) % items.length : -1
    if (next < 0) return
    event.preventDefault()
    onChange(items[next].value)
    event.currentTarget.parentElement?.querySelectorAll<HTMLButtonElement>('[role="tab"]')[next]?.focus()
  }}><span className="jobs-category-segment-label" data-text={item.label}>{item.label}</span>{item.count !== undefined && <span className="jobs-category-segment-count">{item.count}</span>}</button>)}</div>
}

export function JobsPage({ me }: { me: Me }) {
  const client = useQueryClient()
  // Filters and the page live in the address (jobs-url-state.ts): Back, a refresh or a link opens the same view.
  // ?durum=hata opens the list with the error filter on (the overview's İncele link uses it); ?platform=trendyol keeps
  // the platforms (?platform=trendyol,N11), which the server applies to the list and the counts.
  const [searchParams, setSearchParams] = useSearchParams()
  const view = readJobsViewState(searchParams)
  const { category, direction, status, search, timeRange, pageSize, page: pageNumber, hideSeen } = view
  const statusChips = view.chips
  const platforms = jobPlatformsFromSearch(searchParams.get('platform'))
  // The server's comma list, or null for every platform; it also keys the list and the counts.
  const platform = platforms.length ? platforms.join(',') : null
  const updateView = (patch: Partial<JobsViewState>) => setSearchParams(current => writeJobsViewState(current, patch), { replace: true })
  // Three main tabs sit above the page body: İşler (the job list with its category tabs), Loglar (the price/stock
  // send log) and API Sağlık (the price/stock sending health per connection, with the emergency stop). Going back to İş
  // Takibi reopens the category the address still holds; the job list is not read while another tab is open.
  // Pazaryeri Karşılaştırması is the owner's and administrators' (the API refuses the other roles): hidden for them.
  const lacksElevatedRole = useLacksElevatedRole()
  const requestedTab = jobsMainTab(searchParams)
  const mainTab = requestedTab === 'comparison' && lacksElevatedRole ? 'jobs' : requestedTab
  const listHidden = mainTab !== 'jobs'
  const setMainTab = (next: string) => setSearchParams(current => withJobsMainTab(current, next as JobsMainTab), { replace: true })
  const showPanelFeedback = (next: IntegrationFeedback) => setFeedback({ message: next.message, tone: next.kind === 'error' ? 'danger' : next.kind, context: { ...next.context, title: next.title ?? next.context?.title } })
  // A category tab starts from a clean list (owner, 11 Nov 2026): the status counts, the card's fields and the platforms
  // go back to their defaults, and the list to its first page.
  const setCategory = (next: string) => clearFilters({ category: next as JobCategory, chips: [], page: 1 })
  const setStatus = (next: '' | JobStatus) => updateView({ status: next })
  const setDirection = (next: '' | JobDirection) => updateView({ direction: next })
  const searchText = useUrlText(search, next => updateView({ search: next }))
  const setTimeRange = (next: JobTimeRange) => updateView({ timeRange: next })
  const setPageSize = (next: number) => updateView({ pageSize: next })
  const setPageNumber = (next: number | ((current: number) => number)) => updateView({ page: typeof next === 'function' ? next(pageNumber) : next })
  const setStatusChips = (next: (current: JobStatusChip[]) => JobStatusChip[]) => updateView({ chips: next(statusChips) })
  const withPlatforms = (current: URLSearchParams, codes: readonly string[]) => {
    const next = new URLSearchParams(current)
    if (codes.length) next.set('platform', codes.map(code => code.toLowerCase()).join(','))
    else next.delete('platform')
    next.delete('sayfa')
    return next
  }
  const setPlatforms = (codes: string[]) => setSearchParams(current => withPlatforms(current, codes), { replace: true })
  // Temizle: the card's fields back to their defaults (the status counts above the list stay as they are).
  const clearFilters = (also: Partial<JobsViewState> = {}) => { searchText.reset(); setSearchParams(current => withPlatforms(writeJobsViewState(current, { direction: '', status: '', search: '', timeRange: '24h', ...also }), []), { replace: true }) }
  const connections = useQuery({ ...connectionQueries.list<{ platformCode: string }>(), staleTime: 60_000 })
  const connectionPlatforms = connections.data?.items
  const platformOptions = useMemo(() => jobPlatformOptions((connectionPlatforms ?? []).map(connection => connection.platformCode), platform ? platform.split(',') : []), [connectionPlatforms, platform])
  const platformGroups = useMemo<FilterMenuGroup[]>(() => [{ options: platformOptions.map(code => ({ value: code, label: jobPlatformLabel(code), mark: <RrLogo code={code} /> })) }], [platformOptions])
  const cardFilterCount = [platforms.length > 0, Boolean(direction), Boolean(status), timeRange !== '24h'].filter(Boolean).length
  const [selectedId, setSelectedId] = useState<string | null>(null)
  // The model rows opened to list their cards (by group key): a refresh keeps them open.
  const [openGroups, setOpenGroups] = useState<ReadonlySet<string>>(() => new Set())
  const toggleGroup = (key: string) => setOpenGroups(current => { const next = new Set(current); if (!next.delete(key)) next.add(key); return next })
  // A job opened from an API Sağlık detail window opens over that window, which stays open underneath.
  const [jobOverDialog, setJobOverDialog] = useState(false)
  // action: the toast's own button (the "Görüldü" toast's Geri Al).
  const [feedback, setFeedback] = useState<{ message: string; tone: 'success' | 'danger' | 'info' | 'warning'; context?: NotificationContext; action?: ToastAction } | null>(null)
  useEffect(() => {
    if (!feedback) return
    appendNotification({ ...feedback.context, message: feedback.message, kind: feedback.tone === 'danger' ? 'error' : feedback.tone })
    const timeout = window.setTimeout(() => setFeedback(null), 5500)
    return () => window.clearTimeout(timeout)
  }, [feedback])
  const elevated = ['OWNER', 'ADMINISTRATOR'].includes((me.role ?? '').toUpperCase())
  const serverStatus = status || [...statusChips].sort().flatMap(chip => jobChipStatuses[chip]).join(',')
  // The list holds only the jobs loaded so far, so the counts come from the server's real totals; until they arrive
  // the loaded list is counted instead.
  const serverCounts = useQuery({
    queryKey: queryKeys.jobs('counts', timeRange, platform),
    // Not read while the Loglar or API Sağlık tab is shown (the list itself is off then too).
    enabled: !listHidden,
    queryFn: ({ signal }) => hubPoll<JobCount[]>(`/jobs/counts${jobCountsQueryString(timeRange, platform)}`, { signal }),
    refetchInterval: jobListPollMs
  })
  // The tab's job types come from its fixed definition, never from the live counts, so a count refresh that brings a
  // new type cannot change the list key and send the list back to page 1 (G22).
  // Okuma / Yazma / Bildirim / Panel İçi narrows the tab's job types further; when no type is left, a type no job has
  // keeps the server list empty instead of unfiltered.
  const categoryJobTypes = useMemo(() => {
    const byCategory = jobTypesForCategoryTab(category)
    if (!direction) return byCategory
    const byDirection = jobTypesForDirection(direction)
    const both = byCategory ? byDirection.filter(type => byCategory.includes(type)) : byDirection
    return both.length ? both : ['NO_MATCHING_JOB_TYPE']
  }, [category, direction])
  // 50 jobs per server page, or one screen page when a bigger one is chosen (job-list-query.ts).
  const serverPageSize = jobListServerPageSize(pageSize)
  const list = useInfiniteQuery({
    queryKey: queryKeys.jobs('page', serverStatus, timeRange, category, direction, platform, serverPageSize, hideSeen),
    queryFn: context => hubPoll<JobPage>(`/jobs/page${jobPageQueryString(serverStatus, timeRange, { jobTypes: categoryJobTypes, after: context.pageParam, platform, limit: serverPageSize, groupBy: 'model', hideSeen })}`, { signal: context.signal }),
    initialPageParam: null as string | null,
    getNextPageParam: lastPage => lastPage.hasMore && lastPage.nextCursor ? lastPage.nextCursor : undefined,
    placeholderData: keepPreviousData,
    // The job list is not read while the Loglar tab shows the send log.
    enabled: !listHidden,
    refetchInterval: query => jobListPollInterval(query.state.data?.pages.length ?? 0)
  })
  // With older pages loaded the list itself stops polling; its first page is polled on its own and put in front.
  const loadedServerPages = list.data?.pages.length ?? 0
  const listHead = useQuery({
    queryKey: queryKeys.jobs('page-head', serverStatus, timeRange, category, direction, platform, serverPageSize, hideSeen),
    queryFn: ({ signal }) => hubPoll<JobPage>(`/jobs/page${jobPageQueryString(serverStatus, timeRange, { jobTypes: categoryJobTypes, platform, limit: serverPageSize, groupBy: 'model', hideSeen })}`, { signal }),
    enabled: loadedServerPages > 1 && !listHidden,
    refetchInterval: jobListHeadPollInterval(loadedServerPages)
  })
  useEffect(() => {
    if (listHead.data) client.setQueryData<InfiniteData<JobPage, string | null>>(queryKeys.jobs('page', serverStatus, timeRange, category, direction, platform, serverPageSize, hideSeen), current => withFreshFirstPage(current, listHead.data))
  }, [listHead.data, client, serverStatus, timeRange, category, direction, platform, serverPageSize, hideSeen])
  const detail = useQuery({
    queryKey: queryKeys.job(selectedId),
    queryFn: ({ signal }) => hubPoll<JobDetail>(`/jobs/${selectedId}`, { signal }),
    enabled: Boolean(selectedId),
    refetchInterval: query => selectedId ? jobDetailPollInterval(query.state.data?.job.status) : false
  })
  const action = useMutation({
    mutationFn: ({ id, verb }: JobActionVariables) => hubApi<JobDetail>(`/jobs/${id}/${verb}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(`${verb}-${id}`) } }),
    onSuccess: async (data, variables) => {
      // The answer moves the drawer only while it still shows the job the action was for: another job opened in the
      // meantime stays open.
      setSelectedId(current => current === variables.id ? data.job.id : current)
      const notice = jobActionNotice({ verb: variables.verb, wasRunning: Boolean(variables.running), status: data.job.status, title: jobTitle(data.job.jobType, data.job.marketplace, data.job.resource) })
      setFeedback({ message: notice.message, tone: notice.tone, context: { ...jobNotificationContext(data.job), title: notice.title } })
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.jobs() }), client.invalidateQueries({ queryKey: queryKeys.job(data.job.id) })])
    },
    onError: (error, variables) => {
      const failure = notificationError(error, 'İşlem güncellenemedi.')
      const job = rawJobs.flatMap(rowJobs).find(candidate => candidate.id === variables.id)
      setFeedback({ message: failure.message, tone: 'danger', context: { ...(job ? jobNotificationContext(job) : { jobId: variables.id }), title: variables.verb === 'retry' ? 'İşlem Yeniden Denenemedi' : variables.running ? 'İşlem Durdurulamadı' : 'İşlem İptal Edilemedi', code: failure.code } })
    }
  })
  // "Görüldü Olarak İşaretle" / "Geri Al" on failed jobs (a row, a model group's cards, the drawer's job): a mark only.
  // After a mark: the list, the counts, Genel Bakış's matrix and the marked jobs' details read the server again.
  const refreshAcknowledged = (ids: readonly string[]) => Promise.all([client.invalidateQueries({ queryKey: queryKeys.jobs() }), client.invalidateQueries({ queryKey: queryKeys.dashboard('integration-matrix') }), ...ids.map(id => client.invalidateQueries({ queryKey: queryKeys.job(id) }))])
  // "Tümü Görüldü" (owner, 21 Dec 2026: "toplu görüldü işaretlenmiyor"): every unseen failure the list's
  // filters hold, marked by the server in batches (period, platforms, the tab's job types, the status filter); the
  // answer says how many. Asked first, like the page's other actions.
  const [confirmBulk, confirmBulkDialog] = useConfirmDialog()
  const acknowledgeMatching = useMutation({
    mutationFn: () => hubApi<ApiAnswer<'postJobsAcknowledgementsMatching'>>(`/jobs/acknowledgements/matching${jobPageQueryString(serverStatus, timeRange, { jobTypes: categoryJobTypes, platform })}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey('job-ack-matching') } }),
    onSuccess: async result => {
      setFeedback(result.marked === 0
        ? { message: 'Bu filtrelerde görülmemiş hata kalmadı.', tone: 'info', context: { title: 'İşaretlenecek Hata Yok', operation: 'İşlem Takibi' } }
        : { message: `${result.marked.toLocaleString('tr-TR')} hata görüldü olarak işaretlendi.${result.more ? ' Kalanlar için yeniden basın.' : ''} İşler değişmez ve listede kalır.`, tone: 'success', context: { title: 'Görüldü Olarak İşaretlendi', operation: 'İşlem Takibi' } })
      await refreshAcknowledged([])
    },
    onError: error => {
      const failure = notificationError(error, 'Hatalar görüldü olarak işaretlenemedi.')
      setFeedback({ message: failure.message, tone: 'danger', context: { title: 'İşaretlenemedi', code: failure.code, operation: 'İşlem Takibi' } })
    }
  })
  // The row turns to its seen state and the Hata count moves at once (owner, 21 Dec 2026: "işaretli feedbacki yok"); a
  // refused request puts the server's state back. The toast says what changed and offers Geri Al.
  const acknowledge = useMutation({
    mutationFn: ({ ids, clear }: { ids: string[]; clear: boolean }) => hubApi<ApiAnswer<'postJobsAcknowledgements'> | ApiAnswer<'postJobsAcknowledgementsClear'>>(clear ? '/jobs/acknowledgements/clear' : '/jobs/acknowledgements', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(clear ? 'job-ack-clear' : 'job-ack') }, body: JSON.stringify({ jobIds: ids }) }),
    onMutate: async ({ ids, clear }) => {
      await client.cancelQueries({ queryKey: queryKeys.jobs() })
      const known = new Map(rawJobs.flatMap(rowJobs).map(job => [job.id, job]))
      const moved = ids.map(id => known.get(id)).filter((job): job is JobSummary => Boolean(job) && (clear ? isSeenFailure(job!) : isUnseenFailure(job!)))
      const mark = clear ? null : { at: new Date().toISOString(), by: me.displayName ?? null }
      client.setQueriesData({ queryKey: queryKeys.jobs() }, (data: unknown) => Array.isArray(data) ? data : withJobMark(data, ids, mark))
      client.setQueryData<JobCount[]>(queryKeys.jobs('counts', timeRange, platform), rows => rows ? withCountsMoved(rows, moved, !clear) : rows)
      for (const id of ids) client.setQueryData(queryKeys.job(id), (data: unknown) => withJobMark(data, [id], mark))
    },
    onSuccess: async (result, { ids, clear }) => {
      if (!clear) readJobAlertsInBell(ids)
      const one = ids.length === 1 ? rawJobs.flatMap(rowJobs).find(job => job.id === ids[0]) : undefined
      const what = one ? jobTitle(one.jobType, one.marketplace, one.resource) : `${ids.length} iş`
      const marked = 'marked' in result ? result.marked : 0
      setFeedback(clear
        ? { message: `${what}: görüldü işareti kaldırıldı, hata yeniden sayılır.`, tone: 'info', context: { title: 'İşaret Kaldırıldı', operation: 'İşlem Takibi' } }
        : { message: marked === 0 ? `${what} zaten görüldü olarak işaretliydi.` : `${what} görüldü olarak işaretlendi. İş değişmez ve listede kalır; hata sayımından çıkar.`, tone: 'success', context: { title: 'Görüldü Olarak İşaretlendi', operation: 'İşlem Takibi' },
          action: { label: 'Geri Al', run: () => acknowledge.mutate({ ids, clear: true }) } })
      await refreshAcknowledged(ids)
    },
    onError: async (error, { ids, clear }) => {
      const failure = notificationError(error, clear ? 'İşaret kaldırılamadı.' : 'İşler görüldü olarak işaretlenemedi.')
      setFeedback({ message: failure.message, tone: 'danger', context: { title: clear ? 'İşaret Kaldırılamadı' : 'İşaretlenemedi', code: failure.code, operation: 'İşlem Takibi' } })
      await refreshAcknowledged(ids)
    }
  })
  const ackActions: JobAckActions = { allowed: elevated, pending: acknowledge.isPending || acknowledgeMatching.isPending, onMark: ids => acknowledge.mutate({ ids, clear: false }), onClear: ids => acknowledge.mutate({ ids, clear: true }) }
  const oneTimeInvoiceDelivery = useMutation({
    mutationFn: ({ id, confirmed, orderNumber }: { id: string; confirmed: boolean; orderNumber: string }) => hubApi<ApiAnswer<'postJobsByIdInvoiceDeliveryOnce'>>(`/jobs/${id}/invoice-delivery-once`, {
      method: 'POST',
      headers: { 'Idempotency-Key': oneTimeInvoiceDeliveryIdempotencyKey(id) },
      body: JSON.stringify({ confirmed, orderNumber })
    }),
    onSuccess: async data => {
      setSelectedId(data.job.id)
      setFeedback({ message: 'Seçilen sipariş için tek seferlik fatura iletimi kuyruğa alındı. Genel dış yazma kapıları kapalı kaldı.', tone: 'info' })
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.jobs() }), client.invalidateQueries({ queryKey: queryKeys.job(data.job.id) })])
    },
    onError: error => setFeedback({ message: error instanceof Error ? error.message : 'Tek seferlik fatura işlemi başlatılamadı.', tone: 'danger' })
  })
  // A term that can be one identifier is also looked up by the server, so a job is found by its id, correlation id or
  // marketplace id even when it is older than the loaded pages or the selected range (notification links: ?ara=<job id>).
  const lookupTerm = listHidden ? null : jobLookupTerm(search)
  const lookup = useQuery({
    queryKey: queryKeys.jobs('lookup', lookupTerm),
    queryFn: ({ signal }) => hubPoll<JobPage>(`/jobs/page${jobLookupQueryString(lookupTerm ?? '')}`, { signal }),
    enabled: Boolean(lookupTerm)
  })
  const lookupItems = useMemo(() => lookupTerm ? lookup.data?.items ?? [] : [], [lookupTerm, lookup.data])
  const lookupIds = useMemo(() => new Set(lookupItems.map(job => job.id)), [lookupItems])
  // A whole job id opens its detail once the lookup found it (once per term, so closing the drawer keeps it closed).
  const openedLookup = useRef<string | null>(null)
  useEffect(() => {
    if (!lookupTerm || !isJobIdSearch(lookupTerm) || openedLookup.current === lookupTerm) return
    const job = lookupItems.find(item => item.id.toLowerCase() === lookupTerm.toLowerCase())
    if (!job) return
    openedLookup.current = lookupTerm
    setSelectedId(job.id)
  }, [lookupTerm, lookupItems])
  const rawJobs = useMemo(() => {
    // A refetch can shift rows between pages while new jobs arrive, so a job is shown once; a looked-up job already in
    // a model row stays in that row.
    const seen = new Set<string>()
    const loaded = (list.data?.pages ?? []).flatMap(page => page.items)
    const jobs = [...loaded, ...lookupItems].filter(row => {
      const ids = rowJobs(row).map(job => job.id)
      if (ids.some(id => seen.has(id))) return false
      for (const id of ids) seen.add(id)
      return true
    })
    return lookupItems.length ? jobs.sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt)) : jobs
  }, [list.data, lookupItems])
  const rangeFiltered = useMemo(() => {
    if (timeRange === 'all') return rawJobs
    const now = Date.now()
    // A model row stays while any of its jobs is in the range, as the server chose it.
    return rawJobs.filter(row => rowJobs(row).some(job => lookupIds.has(job.id) || isJobInTimeRange(job, timeRange, now)))
  }, [rawJobs, timeRange, lookupIds])
  const filtered = useMemo(() => {
    const term = search.trim().toLocaleLowerCase('tr-TR')
    const categoryMatcher = jobCategoryMatcher(category)
    // A model row's jobs share its type; a status or a search term keeps the row when any of its jobs matches.
    return rangeFiltered.filter(row => {
      const matchCategory = categoryMatcher(row.jobType)
      if (!matchCategory) return false
      if (direction && jobPresentation(row.jobType).direction !== direction) return false
      const jobs = rowJobs(row)
      // "Görülenleri Gizle": a row whose jobs are all seen failures goes (the server leaves them out too; a mark made
      // here takes its row away at once); a status chip looks at the jobs still shown.
      const shown = hideSeen ? jobs.filter(job => !isSeenFailure(job)) : jobs
      if (!shown.length) return false
      if (statusChips.length && !shown.some(job => statusChips.includes(jobStatusChip(isContinuingJob(job) ? 'CONTINUING' : job.status)))) return false
      if (!term || jobs.some(job => lookupIds.has(job.id))) return true
      const groupValues = row.modelGroup ? [row.modelGroup.modelCode, row.modelGroup.title] : []
      return [...groupValues, ...jobs.flatMap(job => [job.id, job.jobType, job.status, job.lastErrorCode, job.lastErrorSummary, job.correlationId, job.externalId])].some(value => value?.toLocaleLowerCase('tr-TR').includes(term))
    })
  }, [rangeFiltered, category, direction, search, statusChips, lookupIds, hideSeen])
  // A count toggles its filter; several can be on at once and tapping one again takes it off.
  const statusChipProps = (chip: JobStatusChip) => {
    const on = statusChips.includes(chip)
    const toggle = () => setStatusChips(current => current.includes(chip) ? current.filter(item => item !== chip) : [...current, chip])
    return { role: 'button', tabIndex: 0, 'aria-pressed': on, className: `${chip}${on ? ' is-on' : ''}`, onClick: toggle, onKeyDown: (event: React.KeyboardEvent) => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); toggle() } } } as const
  }
  // A page holds rows: a model row is one, however many cards it lists. The footer also says how many jobs they are.
  const filteredJobCount = useMemo(() => filtered.reduce((total, row) => total + rowJobs(row).length, 0), [filtered])
  const totalPages = Math.max(1, Math.ceil(filtered.length / pageSize))
  const currentPage = Math.min(pageNumber, totalPages)
  const pageJobs = filtered.slice((currentPage - 1) * pageSize, currentPage * pageSize)
  const showReadError = useCallback((message: string) => setFeedback({ message, tone: 'danger' }), [])
  const { moreOnServer, reading, goToNextPage } = useJobListReads({ list, hidden: listHidden, pageNumber, currentPage, totalPages,
    shownRows: pageJobs.length, pageSize, searching: Boolean(search.trim()), loadedPages: loadedServerPages, setPageNumber, onError: showReadError })
  const selected = detail.data?.job
  // A reset that deletes data is never run again from here: it starts anew with its confirmation (IND-004,
  // JobTypeRegistry.DestructiveJobTypes; the server refuses the retry too).
  const retryable = selected && ['BLOCKED', 'MANUAL_REVIEW', 'DEAD'].includes(selected.status) && !destructiveJobTypes.has(selected.jobType)
  const cancellable = selected && !['SUCCEEDED', 'DEAD', 'CANCELLED'].includes(selected.status)
  const selectedIsRunning = selected?.status === 'LEASED'
  const countRows = useMemo(() => {
    const rows = serverCounts.data ?? rangeFiltered.flatMap(rowJobs).map(job => ({ status: isContinuingJob(job) ? 'CONTINUING' as const : job.status, jobType: job.jobType, count: 1, acknowledged: Boolean(job.acknowledgedAt) }))
    return direction ? rows.filter(row => jobPresentation(row.jobType).direction === direction) : rows
  }, [serverCounts.data, rangeFiltered, direction])
  // The pager names the jobs from the server counts while older pages are unread (a search or ?durum= is counted only here).
  // With "Görülenleri Gizle" on, the seen failures are not in the list and not in its total either.
  const serverJobs = serverCounts.data && !search.trim() && !status ? jobCountTotal(hideSeen ? countRows.filter(row => !row.acknowledged) : countRows, jobCategoryMatcher(category), statusChips) : null
  // The unseen failures "Tümü Görüldü" would mark: those the server's filters hold (the tab, the direction,
  // the status filter or chips), from the same counts as the Hata number. Not offered while a search narrows the list
  // in the browser only: the button would mark more than is shown.
  const bulkSeenCount = useMemo(() => {
    if (search.trim()) return 0
    const matches = jobCategoryMatcher(category)
    return countRows.reduce((total, row) => {
      if (row.acknowledged || !isFailedStatus(row.status) || !matches(row.jobType)) return total
      if (status ? row.status !== status : statusChips.length > 0 && !statusChips.includes('error')) return total
      return total + row.count
    }, 0)
  }, [countRows, category, search, status, statusChips])
  const markMatching = async () => {
    const accepted = await confirmBulk({ title: 'Hatalar Görüldü Olarak İşaretlensin mi?', message: `Seçili filtrelerdeki ${bulkSeenCount.toLocaleString('tr-TR')} görülmemiş hata görüldü olarak işaretlenir. İşler değişmez ve listede kalır; hata sayımından çıkar. Tek tek Geri Al ile geri alınabilir.`, confirmLabel: 'Görüldü İşaretle' })
    if (accepted) acknowledgeMatching.mutate()
  }
  // The status counts cover the open category tab, as the list below them does (the tab counts cover every category).
  const statusSummary = useMemo(() => jobStatusSummary(countRows, jobCategoryMatcher(category)), [countRows, category])
  const [successCount, runningCount, waitingCount, errorCount] = useRememberedTabCounts('İşlem durum özeti', (['success', 'running', 'waiting', 'error'] as const).map(key => ({ value: key, count: list.isLoading ? undefined : statusSummary[key] })))
  const categoryCounts = useMemo(() => new Map(jobCategoryTabs.map(tab => [tab.key, countRows.reduce((total, row) => total + (tab.match(row.jobType) ? row.count : 0), 0)])), [countRows])
  const refreshJobs = () => {
    void Promise.all([
      client.invalidateQueries({ queryKey: queryKeys.jobs() }),
      selectedId ? client.invalidateQueries({ queryKey: queryKeys.job(selectedId) }) : Promise.resolve()
    ])
  }
  // A main tab slides its view in from its side and starts the page from its top (shared/tab-slide.tsx).
  // The Sorunlar tab's number is the one problem count (the menu badge, the Sorun cells and the pill read the same).
  const problemCounts = useProblemCounts()
  const mainSlide = useTabSlide(mainTab, jobsMainTabOrder)
  const [headSlot, setHeadSlot] = useState<HTMLElement | null>(null)

  return <section className="content jobs-page jobs-reference-page">
    <div className="jobs-reference-heading rv-page-head">
      <div>
        <p className="eyebrow">Sistem İzleme</p>
        <h1>İşlem Takibi</h1>
      </div>
      {mainTab === 'comparison' && <div className="jobs-reference-heading-actions" ref={setHeadSlot} />}
    </div>
    <Tabs className="rv-view-tabs jobs-reference-main-tabs" ariaLabel="İşlem Takibi görünümü" value={mainTab} onChange={setMainTab} items={[{ value: 'jobs', label: viewTabLabel('processing', 'İşler') }, { value: 'logs', label: viewTabLabel('log', 'Loglar') }, { value: 'problems', label: viewTabLabel('attention', 'Sorunlar'), count: problemCounts.data ? problemCounts.data.open.toLocaleString('tr-TR') : undefined }, { value: 'health', label: viewTabLabel('connected', 'API Sağlık') }, { value: 'queue', label: viewTabLabel('waiting', 'Kuyruk ve Kota') }, ...(lacksElevatedRole ? [] : [{ value: 'comparison', label: viewTabLabel('product', 'Pazaryeri Karşılaştırması') }]), { value: 'notifications', label: viewTabLabel('unread', 'Bildirimler') }]} />
    <div key={mainSlide.key} className={`jobs-reference-canvas${mainSlide.className ? ` ${mainSlide.className}` : ''}`}>
      {!listHidden && <JobCategorySegment value={category} onChange={setCategory} items={jobCategoryTabs.filter(tab => tab.key === 'ALL' || tab.key === category || categoryCounts.get(tab.key) !== 0).map(tab => ({ value: tab.key, label: tab.label, title: tab.title, count: list.isLoading ? undefined : categoryCounts.get(tab.key) ?? 0 }))} />}
      {mainTab === 'logs' ? <Suspense fallback={<Busy text="Loglar yükleniyor…" />}><OperationLogs platformOptions={platformOptions} onOpenJob={setSelectedId} /></Suspense>
        : mainTab === 'problems' ? <Suspense fallback={<Busy text="Sorunlar yükleniyor…" />}><ProblemsView onOpenJob={jobId => { setJobOverDialog(true); setSelectedId(jobId) }} /></Suspense>
        : mainTab === 'health' ? <Suspense fallback={<Busy text="API sağlığı yükleniyor…" />}><ApiHealthView onFeedback={showPanelFeedback} onOpenJob={jobId => { setJobOverDialog(true); setSelectedId(jobId) }} /></Suspense>
        : mainTab === 'queue' ? <Suspense fallback={<Busy text="Kuyruk ölçümleri yükleniyor…" />}><QueueQuotaView onOpenJob={jobId => { setJobOverDialog(true); setSelectedId(jobId) }} /></Suspense>
        : mainTab === 'comparison' ? <Suspense fallback={<Busy text="Karşılaştırmalar yükleniyor…" />}><MarketplaceComparison headSlot={headSlot} /></Suspense>
        : mainTab === 'notifications' ? <Suspense fallback={<Busy text="Bildirimler yükleniyor…" />}><NotificationCenter /></Suspense> : <>
      <OpsFilterCard label="İşlem filtreleri" active={cardFilterCount} clearCount={cardFilterCount + (searchText.value.trim() ? 1 : 0)} onClear={() => clearFilters()} onApply={refreshJobs}>
        <SearchField label="İşlem Ara" ariaLabel="Correlation ID ile işlem ara" placeholder="Correlation ID, iş numarası veya hata kodu" value={searchText.value} onChange={searchText.change} onEnter={searchText.applyNow} />
        <ChoiceField name="Zaman Aralığı" value={timeRange} options={jobTimeRangeOptions(timeRange)} onChange={value => setTimeRange(value as JobTimeRange)} />
        <PlatformFilter options={platformGroups[0]?.options ?? []} selected={platforms} onChange={setPlatforms} />
        <ChoiceField name="Yön" allValue="" value={direction} options={[{ value: '', label: 'Tüm Yönler' }, ...jobDirections.map(item => ({ value: item, label: item }))]} onChange={value => setDirection(value as '' | JobDirection)} />
        <ChoiceField name="Durum" allValue="" value={status} options={statuses} onChange={value => setStatus(value as '' | JobStatus)} />
      </OpsFilterCard>
      <div className="jobs-reference-toolbar">
        <div className="jobs-reference-status-summary" aria-label="İşlem durum özeti">
          <span {...statusChipProps('success')}><JobStateGlyph tone="success" />Başarılı <strong>{successCount.count ?? 0}</strong></span>
          <span {...statusChipProps('running')}><JobStateGlyph tone="running" />Çalışıyor <strong>{runningCount.count ?? 0}</strong></span>
          <span {...statusChipProps('waiting')}><JobStateGlyph tone="waiting" />Bekliyor <strong>{waitingCount.count ?? 0}</strong></span>
          <span {...statusChipProps('error')}><JobStateGlyph tone="error" />Hata <strong>{errorCount.count ?? 0}</strong>{!list.isLoading && statusSummary.seenErrors > 0 && <span title="Görüldü olarak işaretlenen hatalar Hata sayısına girmez; listede “Görüldü” etiketiyle durur; Görülenleri Gizle onları listeden çıkarır.">({statusSummary.seenErrors} görüldü)</span>}</span>
          {/* Always shown like the others: appearing once the counts arrive pushed the table down on phones. */}
          <span {...statusChipProps('cancelled')}><JobStateGlyph tone="cancelled" />İptal <strong>{statusSummary.cancelled}</strong></span>
        </div>
        <div className="jobs-reference-toolbar-actions">
          {/* "Tümü Görüldü" and "Görülenleri Gizle" (owner, 21 Dec 2026): the bulk mark of the filtered unseen
              failures, and the switch that leaves the seen ones out (?gorulen=gizle; off, everything is listed). */}
          {ackActions.allowed && bulkSeenCount > 0 && <button type="button" className="jobs-ack-bulk" disabled={ackActions.pending} aria-label={`Seçili filtrelerdeki ${bulkSeenCount} görülmemiş hatayı görüldü olarak işaretle`} title="Seçili filtrelerdeki görülmemiş hataların hepsini görüldü olarak işaretler; işler değişmez." onClick={() => void markMatching()}><UiIcon name="eye" size={16} />Tümü Görüldü <strong>{bulkSeenCount.toLocaleString('tr-TR')}</strong></button>}
          <label className="jobs-seen-toggle" title="Görüldü olarak işaretlenen hataları listede göstermez; Hata sayısı değişmez."><input type="checkbox" role="switch" checked={hideSeen} onChange={event => updateView({ hideSeen: event.target.checked })} />Görülenleri Gizle</label>
          <span className="rr ops-psize"><RrPageSize remember="jobs" value={pageSize} sizes={[...jobPageSizes]} onChange={setPageSize} /></span>
          <button type="button" className="jobs-reference-refresh" title="Yenile" aria-label="İşlemleri yenile" onClick={refreshJobs}><JobsIcon name="refresh" /></button>
        </div>
      </div>
      {list.isLoading ? <Busy text="İşlemler yükleniyor…" /> : list.isError && !list.data ? <div role="alert" className="jobs-reference-state jobs-reference-state-error">İşlem listesi alınamadı.</div> : <>
        <div className="jobs-reference-table-scroll"><table className="jobs-reference-table"><thead><tr><th scope="col">İşlem Türü</th><th scope="col">Durum</th><th scope="col">Deneme</th><th scope="col">Zaman</th><th scope="col">Correlation ID</th></tr></thead><tbody>
          {pageJobs.map(row => row.modelGroup
            // Until the model row's code arrives, its newest job shows as a plain row.
            ? <Suspense key={row.modelGroup.key} fallback={<JobListRow job={row} onOpen={setSelectedId} />}><JobModelGroupRows group={row.modelGroup} open={openGroups.has(row.modelGroup.key)} onToggle={toggleGroup} title={jobTitle(row.jobType, row.marketplace, row.resource)} attempts={jobAttemptsText(row)} time={formatJobTime(row.createdAt)} correlationId={row.correlationId} ack={ackActions} renderCard={(job, colour, variantCount) => <JobListRow key={job.id} job={job as JobSummary} onOpen={setSelectedId} card={{ colour, variantCount }} ack={ackActions} />} /></Suspense>
            : <JobListRow key={row.id} job={row} onOpen={setSelectedId} ack={ackActions} />)}
          {filtered.length === 0 && <tr><td className="jobs-reference-empty" colSpan={5}><ListEmptyState icon="jobs" noun="İşlem" hasActiveFilters={cardFilterCount > 0 || search.trim() !== '' || statusChips.length > 0 || moreOnServer} onClear={clearFilters} filteredHint={moreOnServer ? 'Yüklenen işlemlerde eşleşen yok; daha eskileri için sonraki sayfaya geçin.' : 'Seçili kategori ve filtrelerle eşleşen işlem yok.'} emptyHint="Pazaryeriyle yapılan okuma ve gönderim işleri burada listelenir." /></td></tr>}
        </tbody></table></div>
        {(filtered.length > 0 || moreOnServer) && <Pagination page={currentPage} totalPages={totalPages} openEnded={moreOnServer}
          loading={reading} onPageChange={setPageNumber} onNext={goToNextPage} ariaLabel="İş sayfaları"
          summary={jobListSummary({ page: currentPage, pageSize, shown: pageJobs.length, rows: filtered.length, jobs: filteredJobCount, moreOnServer, serverJobs })} />}
      </>}
      </>}
    </div>
     {selectedId && <JobDetailDrawer key={selectedId} selected={selected} detail={detail} selectedIsRunning={Boolean(selectedIsRunning)} elevated={elevated} retryable={retryable} cancellable={cancellable} action={action} ack={ackActions} oneTimeInvoiceDelivery={oneTimeInvoiceDelivery} overDialog={jobOverDialog} onClose={() => { setSelectedId(null); setJobOverDialog(false) }} onOpenJob={setSelectedId} />}
     {confirmBulkDialog}
     {feedback && <NoticeToast key={`${feedback.tone}:${feedback.message}`} kind={feedback.tone === 'danger' ? 'error' : feedback.tone} title={feedback.context?.title} message={feedback.message} action={feedback.action} onClose={() => setFeedback(null)} durationMs={5500} />}
  </section>
}
