import { statusLabel } from '../../shared/status-labels'

const inProgressStatuses = new Set([
  'QUEUED',
  'UPDATE_QUEUED',
  'BATCH_SUBMITTED',
  'BATCH_IN_PROGRESS',
  'CREATE_RESULT_UNKNOWN',
  'UPDATE_SUBMITTED',
  // A product update's phases sent and waiting for the batch result (MarketplaceJobProcessor: UPDATE_{phase}_SUBMITTED).
  'UPDATE_UNAPPROVED_SUBMITTED',
  'UPDATE_CONTENT_SUBMITTED',
  'UPDATE_VARIANTS_SUBMITTED',
  'UPDATE_DELIVERY_SUBMITTED',
  'UPDATE_IN_PROGRESS',
  'IMPORT_SUBMITTED',
  'IMPORT_IN_PROGRESS',
  // Accepted by the marketplace and waiting for its approval: a send of it is still on its way ("Onay Bekliyor").
  'CREATE_ACCEPTED',
  'IMPORT_ACCEPTED',
  'SHOPIFY_SUBMITTED',
  'APPROVAL_PENDING',
  'APPROVAL_PARTIAL_PENDING',
  'ARCHIVE_QUEUED',
  'ARCHIVE_BATCH_SUBMITTED',
  'ARCHIVE_RECONCILING',
  'ARCHIVE_PARTIAL_PENDING',
  'UNARCHIVE_QUEUED'
])

const publicationLabels: Record<string, string> = {
  UNKNOWN: 'Henüz yayınlanmadı',
  QUEUED: 'Yayın kuyruğunda',
  UPDATE_QUEUED: 'Güncelleme kuyruğunda',
  BATCH_SUBMITTED: "Trendyol'a gönderildi",
  BATCH_IN_PROGRESS: 'Trendyol kontrol ediyor',
  CREATE_ACCEPTED: 'Trendyol kabul etti, onay bekleniyor',
  // The create batch ended without a line for this variant: its state is read by barcode in the approval check.
  CREATE_RESULT_UNKNOWN: 'Trendyol sonucu bekleniyor',
  UPDATE_SUBMITTED: "Güncelleme Trendyol'a gönderildi",
  UPDATE_UNAPPROVED_SUBMITTED: 'Onaya gönderildi, sonuç bekleniyor',
  UPDATE_CONTENT_SUBMITTED: "Güncelleme Trendyol'a gönderildi",
  UPDATE_VARIANTS_SUBMITTED: "Güncelleme Trendyol'a gönderildi",
  UPDATE_DELIVERY_SUBMITTED: "Güncelleme Trendyol'a gönderildi",
  UPDATE_IN_PROGRESS: 'Trendyol güncellemeyi kontrol ediyor',
  IMPORT_SUBMITTED: "Hepsiburada'ya gönderildi",
  IMPORT_IN_PROGRESS: 'Hepsiburada kontrol ediyor',
  IMPORT_ACCEPTED: 'Hepsiburada kabul etti, inceleniyor',
  SHOPIFY_SUBMITTED: "Shopify'a gönderildi",
  UPDATE_BLOCKED: 'Güncelleme engellendi',
  APPROVAL_PENDING: 'Onay bekliyor',
  APPROVAL_PARTIAL_PENDING: 'Kısmi onay bekliyor',
  LIVE: 'Yayında',
  PARTIAL_LIVE: 'Kısmen yayında',
  // Every variant once matched or published there is one the marketplace no longer knows (two full scans missed it).
  NOT_FOUND: 'Bulunamadı',
  REJECTED: 'Reddedildi',
  CREATE_REJECTED: 'Yayın reddedildi',
  UPDATE_REJECTED: 'Güncelleme reddedildi',
  PARTIAL_FAILURE: 'Yayın kısmen başarısız',
  PARTIAL_REJECTED: 'Bazı varyantlar reddedildi',
  UPDATE_PARTIAL_FAILURE: 'Güncelleme kısmen başarısız',
  ARCHIVE_QUEUED: 'Arşivleme kuyruğunda',
  ARCHIVE_ACCEPTED: 'Trendyol arşivlemeyi kabul etti',
  ARCHIVE_BATCH_SUBMITTED: 'Arşivleme gönderildi',
  ARCHIVE_RECONCILING: 'Arşiv durumu doğrulanıyor',
  ARCHIVE_PARTIAL_PENDING: 'Kısmi arşiv sonucu bekleniyor',
  ARCHIVE_REJECTED: 'Arşivleme reddedildi',
  ARCHIVE_PARTIAL_FAILURE: 'Arşivleme kısmen başarısız',
  ARCHIVED: 'Arşivlendi',
  UNARCHIVE_QUEUED: 'Yayına alma kuyruğunda',
  UNARCHIVE_ACCEPTED: 'Trendyol yayına almayı kabul etti',
  BLOCKED: 'İşlem engellendi',
  // PttAVM's variant product send is a dry run for now: the request was prepared and checked, not sent.
  DRY_RUN: 'Kuru çalıştırma, gönderilmedi',
  // PttAVM already held every variant of the family: nothing was sent, nothing failed.
  ALREADY_PRESENT: "PttAVM'de zaten var, gönderilmedi",
  MANUAL_REVIEW: 'İnceleme Bekliyor'
}

const runningJobStatuses = new Set(['PENDING', 'RUNNING', 'LEASED', 'RETRY_SCHEDULED'])
const activelyRunningJobStatuses = new Set(['PENDING', 'RUNNING', 'LEASED'])

export function isPublicationStatusPending(actualStatus?: string | null, lastJobStatus?: string | null) {
  return inProgressStatuses.has(actualStatus?.trim().toUpperCase() ?? '')
    || runningJobStatuses.has(lastJobStatus?.trim().toUpperCase() ?? '')
}

export function isPublicationStatusJobRunning(lastJobStatus?: string | null) {
  return activelyRunningJobStatuses.has(lastJobStatus?.trim().toUpperCase() ?? '')
}

export function isPublicationLive(actualStatus?: string | null) {
  return actualStatus?.trim().toUpperCase() === 'LIVE'
}

export function shouldCheckPublicationAttributes(categoryId?: string | null, actualStatus?: string | null, lastJobStatus?: string | null) {
  return Boolean(categoryId) && !isPublicationLive(actualStatus) && !isPublicationStatusPending(actualStatus, lastJobStatus)
}

export function isPublicationSelectionDisabled(
  actualStatus: string | null | undefined,
  selected: boolean,
  statusPending: boolean,
  statusUnavailable: boolean,
  readinessBlocked: boolean
) {
  return isPublicationLive(actualStatus)
    || (!selected && (statusPending || statusUnavailable || readinessBlocked))
}

// The shared submit/check labels name Trendyol; another marketplace's card says its own name.
const platformNames: Record<string, { name: string; dative: string }> = {
  HEPSIBURADA: { name: 'Hepsiburada', dative: "Hepsiburada'ya" },
  N11: { name: 'N11', dative: "N11'e" },
  PAZARAMA: { name: 'Pazarama', dative: "Pazarama'ya" },
  PTTAVM: { name: 'PttAVM', dative: "PttAVM'ye" },
  SHOPIFY: { name: 'Shopify', dative: "Shopify'a" }
}

function forPlatform(label: string, platformCode?: string | null) {
  const platform = platformNames[platformCode?.trim().toUpperCase() ?? '']
  return platform ? label.replaceAll("Trendyol'a", platform.dative).replaceAll('Trendyol', platform.name) : label
}

// PttAVM has no approval step: a sent product goes live at once, so its wait is our own check of PttAVM.
export function isPttAvmChecking(platformCode?: string | null, actualStatus?: string | null) {
  return platformCode?.trim().toUpperCase() === 'PTTAVM' && ['APPROVAL_PENDING', 'APPROVAL_PARTIAL_PENDING'].includes(actualStatus?.trim().toUpperCase() ?? '')
}

export function publicationStatusLabel(actualStatus?: string | null, lastJobStatus?: string | null, platformCode?: string | null, statusCode?: string | null) {
  const status = actualStatus?.trim().toUpperCase() ?? ''
  if (isApprovalDeadlineExpired(status, statusCode)) return approvalDeadlineExpiredLabel
  if (isPttAvmChecking(platformCode, status)) return 'Kontrol ediliyor'
  if (status && status !== 'UNKNOWN') return forPlatform(publicationLabels[status] ?? statusLabel(status), platformCode)

  const jobStatus = lastJobStatus?.trim().toUpperCase() ?? ''
  if (runningJobStatuses.has(jobStatus)) return 'Yayın işi işleniyor'
  if (jobStatus === 'FAILED' || jobStatus === 'BLOCKED' || jobStatus === 'MANUAL_REVIEW') return 'Yayın işi başarısız'
  return publicationLabels.UNKNOWN
}

export function publicationStatusTone(actualStatus?: string | null, lastJobStatus?: string | null, statusCode?: string | null) {
  const status = actualStatus?.trim().toUpperCase() ?? ''
  if (isApprovalDeadlineExpired(status, statusCode)) return 'warning' as const
  if (['LIVE', 'PARTIAL_LIVE', 'APPROVED'].includes(status)) return 'success' as const
  if (status === 'DRY_RUN' || status === 'ALREADY_PRESENT') return 'info' as const
  if (status === 'NOT_FOUND') return 'danger' as const
  if (status.includes('REJECT') || status.includes('FAIL') || ['FAILED', 'BLOCKED', 'MANUAL_REVIEW'].includes(lastJobStatus?.trim().toUpperCase() ?? '')) return 'danger' as const
  if (isPublicationStatusPending(actualStatus, lastJobStatus)) return 'info' as const
  return 'neutral' as const
}

export const approvalDeadlineExpiredCode = 'PRODUCT_APPROVAL_DEADLINE_EXPIRED'

// The approval check ran out of time without the marketplace approving or refusing the card: not a refusal, so the
// card says the outcome is unknown and asks for a look, in the warning tone (audit 2026-11-06 Y2).
export function isApprovalDeadlineExpired(actualStatus?: string | null, statusCode?: string | null) {
  return actualStatus?.trim().toUpperCase() === 'MANUAL_REVIEW' && statusCode?.trim().toUpperCase() === approvalDeadlineExpiredCode
}

export const approvalDeadlineExpiredLabel = 'Onay Sonucu Bilinmiyor'

// Where an expired approval is looked up: the marketplace's own name, the key its check asks by (the server's
// KeyedByStockCode) and the screen. A code not listed gets no other marketplace's name.
const approvalLookups: Record<string, string> = {
  TRENDYOL: 'barkodları Trendyol satıcı panelinden',
  HEPSIBURADA: "stok kodlarını Merchant Panel > Aksiyon Bekleyen Ürünler'den",
  N11: 'stok kodlarını N11 satıcı panelinden',
  PAZARAMA: 'barkodları Pazarama satıcı panelinden',
  PTTAVM: 'barkodları PttAVM satıcı panelinden',
  SHOPIFY: 'stok kodlarını Shopify satıcı panelinden'
}
const unknownApprovalLookup = 'barkodları Pazaryeri satıcı panelinden'
const approvalNames: Record<string, string> = { TRENDYOL: 'Trendyol' }

export function approvalDeadlineExpiredNote(platformCode?: string | null) {
  const code = platformCode?.trim().toUpperCase() ?? ''
  const name = platformNames[code]?.name ?? approvalNames[code] ?? 'Pazaryeri'
  return `${name} onayı kontrol süresi içinde sonuçlanmadı ve onaylandığı ya da reddedildiği bilinmiyor; ${approvalLookups[code] ?? unknownApprovalLookup} kontrol edip yayın durumunu yeniden sorgulayın.`
}

export function publicationStatusNote(statusCode?: string | null, platformCode?: string | null) {
  if (statusCode?.trim().toUpperCase() === approvalDeadlineExpiredCode) return approvalDeadlineExpiredNote(platformCode)
  // The dry run's job message, and the "already on PttAVM" status, say what happened; their codes are no rejection.
  if (['PRODUCT_APPROVAL_CONTENT_SPLIT', 'PTTAVM_VARIANT_SEND_DRY_RUN', 'PTTAVM_VARIANTS_ALREADY_PRESENT'].includes(statusCode?.trim().toUpperCase() ?? '')) return null
  // A code of ours (UPPER_SNAKE) is a code; anything else is the reason the marketplace wrote (Trendyol's
  // rejectReason, owner 14 Nov 2026).
  if (!statusCode?.trim()) return null
  return /^[A-Z0-9_.:-]+$/.test(statusCode.trim()) ? `Red kodu: ${statusCode.trim()}` : `Red nedeni: ${statusCode.trim()}`
}

// PttAVM can accept a model family send and still not add its variants (live 2026-10-28: MZ059YNC opened with no
// variants), so the cards wait for an approval that never comes. Such a family card, or one whose send stopped, says
// "Tekrar Deneyin", stays selectable and Yayınla sends it again: the send reads PttAVM first, adds only the variants
// it lacks and sends nothing when it holds them all; the card's waiting approval checks are closed. A card whose job is
// being worked on right now waits for that job.
const pttAvmRetryableStatuses = new Set(['APPROVAL_PENDING', 'APPROVAL_PARTIAL_PENDING', 'MANUAL_REVIEW', 'BLOCKED', 'CREATE_REJECTED', 'PARTIAL_FAILURE'])

export const pttAvmRetryLabel = 'Tekrar Deneyin'

export function isPttAvmFamilyRetryable(platformCode?: string | null, actualStatus?: string | null, lastJobStatus?: string | null) {
  return platformCode?.trim().toUpperCase() === 'PTTAVM'
    && pttAvmRetryableStatuses.has(actualStatus?.trim().toUpperCase() ?? '')
    && !['LEASED', 'RUNNING'].includes(lastJobStatus?.trim().toUpperCase() ?? '')
}

// Yayınla leaves a live card, and one still being published, as it is; a PttAVM family card to try again goes. A
// "live" card with a variant the marketplace no longer knows (Bulunamadı, Kısmen yayında) goes again.
export function isSkippedByPublish(platformCode: string | null | undefined, actualStatus: string | null | undefined, lastJobStatus: string | null | undefined, pttAvmFamily: boolean, hasMissingVariant = false) {
  if (isPublicationLive(actualStatus)) return !hasMissingVariant
  if (pttAvmFamily && isPttAvmFamilyRetryable(platformCode, actualStatus, lastJobStatus)) return false
  return isPublicationStatusPending(actualStatus, lastJobStatus)
}

// An approval check that is only waiting for the marketplace to approve: the card's status already says "Onay
// bekliyor", so it needs no job panel of its own. A check that failed or stopped still shows.
const approvalWaitCodes = new Set(['PRODUCT_APPROVAL_PENDING', 'HEPSIBURADA_PRODUCT_APPROVAL_PENDING'])

export function isApprovalWaitJob(job?: { jobType?: string | null; status?: string | null; lastErrorCode?: string | null } | null) {
  return job?.jobType?.trim().toUpperCase() === 'PRODUCT_APPROVAL_RECONCILE'
    && ['PENDING', 'RETRY_SCHEDULED'].includes(job.status?.trim().toUpperCase() ?? '')
    && approvalWaitCodes.has(job.lastErrorCode?.trim().toUpperCase() ?? '')
}
