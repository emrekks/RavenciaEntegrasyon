// A marketplace card of the editor's publish step, with its status, gaps, refresh and job.
import { useEffect, useEffectEvent, useLayoutEffect, useRef, useState } from 'react'
import { useMutation, useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import { UiIcon } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { platformLogoClass, platformLogoSource } from '../../../shared/platform-logos'
import { appendNotification, notificationError } from '../../../shared/notifications'
import { connectionCapabilitiesQueryKey, loadConnectionCapabilities, shopifyCapabilityIssues, missingPublicationChecks, publicationBlockingIssues } from './publication-readiness'
import type { PublicationProductCheck } from './publication-readiness'
import { productGapHref } from './editor-gap-target'
import { gapNeedText, type PublishGapIssue } from './publish-gap-issues'
import type { PublishGapFix } from './use-publish-gap-fixes'
import { blockLeftOutWhenAdding, fixableValueMappings, withoutOwnWebColors, type PublicationAttributeIssue, type PublicationAttributeSelection } from '../publication-attribute-readiness'
import { MissingValueMappingDialog } from '../MissingValueMappingDialog'
import { CategoryMappingDialog } from '../CategoryMappingDialog'
import { attributeListWaitedOutNote } from '../publication-readiness-wait'
import { useMappingReadiness } from './use-mapping-readiness'
import { useSendCheck, warningsHeading } from './use-send-check'
import type { CheckingState } from './readiness-checking'
import { leftOutCountText } from '../publication-left-out-variants'
import { restReason } from './publish-rest-reason'
import { mappingFixOf } from '../mapping-fix'
import { CategoryFieldsFixWindow } from '../CategoryFieldsFixWindow'
import { PublishIssueBadge, type PublishIssueAction } from '../PublishIssueBadge'
import { PublishStatusSteps } from './PublishStatusSteps'
import { publishStatusSteps, publishStepsAriaLabel, publishStepsFit } from './publish-status-steps'
import { attributeIssueTip } from '../publish-issue-chips'
import { attributeMappingPlatform, mappingFocusItems } from '../../marketplace/mappings/mapping-focus'
import { PublicationJobDialog } from './PublicationJobDialog'
import { publishCardVariantPresence } from './publish-card-variants'
import { offSaleSummary } from '../sale-state'
import { statusLookupMessage } from '../status-lookup-message'
import { isApprovalDeadlineExpired, isPttAvmChecking, isPttAvmFamilyRetryable, isPublicationLive, isPublicationSelectionDisabled, isPublicationStatusJobRunning, publicationStatusLabel, publicationStatusNote, publicationStatusTone, pttAvmRetryLabel, shouldCheckPublicationAttributes } from '../publication-status'
import { publicationJobPollInterval } from '../publication-job-poll'
import { isRefreshJobRunning, publicationJobInline } from '../publication-job-inline'
import { statusLabel } from '../../../shared/status-labels'
import { publicationCancelMessage, publicationRefreshMessage } from '../product-publication-submit'
import { type OperationFeedback } from '../operation-feedback-toast'
import { AcceptedJob, MarketplaceConnection } from '../shared'
import { queryKeys } from '../../../shared/api/query-keys'
import { PublicationStatus, PublicationJobDetail } from './editor-types'
import { publishPlatformName } from './editor-helpers'
import { useCategoryFieldsFixRequests } from '../category-fields-fix'
import { messageOf } from '../../../shared/message-of'

// Opens the issue tooltip upwards when it would be clipped by the bottom of the viewport.
// A card with no publication record of its own (matched by an import, or never sent) is refreshed by looking the
// product up on the marketplace: Trendyol and N11 by model code, Pazarama and PttAVM by barcode, Shopify by barcode or
// stock code. Hepsiburada looks a single product up by its Hepsiburada product id, which the editor does not hold.
export function cardLookupKey(platformCode: string, keys: { modelCode: string; barcode: string; sku: string }) {
  const code = platformCode.trim().toUpperCase()
  const value = code === 'TRENDYOL' || code === 'N11' ? keys.modelCode
    : code === 'PAZARAMA' || code === 'PTTAVM' ? keys.barcode
      : code === 'SHOPIFY' ? keys.barcode || keys.sku
        : ''
  return value.trim() || null
}

// Live is green, being sent or awaiting the marketplace is yellow, refused is red; a card missing required fields is
// still unpublished (its pill names the gap).
export function publishCardState({ tone, jobRunning, requiredBlock, retryable }: { tone: string; jobRunning: boolean; requiredBlock: boolean; retryable: boolean }): 'unpublished' | 'error' | 'working' | 'live' {
  if (requiredBlock) return 'unpublished'
  if (jobRunning) return 'working'
  if (retryable || tone === 'danger') return 'error'
  if (tone === 'success') return 'live'
  if (tone === 'info' || tone === 'warning') return 'working'
  return 'unpublished'
}

// The connections are not in yet: blank card frames instead of "Aktif Bağlantı Bulunamadı" or a guessed set of cards.
export function PublishPlatformCardSkeletons() {
  return <>{[0, 1, 2].map(index => <article key={index} className="publish-platform-card is-state-settling is-settling is-skeleton" aria-busy="true" aria-label="Bağlantı yükleniyor">
    <div className="publish-platform-card-head"><span className="publish-platform-mark" /><span><strong>Platform</strong><small>Yayın durumu yükleniyor</small></span><i className="publish-platform-toggle" aria-hidden="true"><b /></i></div>
    <dl className="publish-platform-facts"><div><dt>Mağaza</dt><dd>—</dd></div><div><dt>Platform</dt><dd>—</dd></div><div><dt>Bağlantı</dt><dd>—</dd></div><div className="publish-platform-fact-publication"><dt>Yayın Durumu</dt><dd>—</dd></div></dl>
  </article>)}</>
}

// A card's gaps for a screen reader, each a sentence of its own.
const spokenLeftOut = (leftOut?: { heading: string; rows: ReadonlyArray<{ detail?: string }> }) => leftOut ? `${leftOut.heading}: ${leftOut.rows.map(row => row.detail).join(' ')} ` : ''
const spokenIssues = (issues: ReadonlyArray<{ attribute: string; detail: string }>) => issues.map(issue => `${issue.attribute}: ${issue.detail.trim().replace(/[.\s]+$/, '')}.`).join(' ')

// What a card says of its mapping gaps besides their names: the values with no marketplace value, and what is wrong with the field.
const mappingInfo = (issues: readonly PublicationAttributeIssue[]) => ({
  values: [...new Set(issues.flatMap(issue => issue.fix?.valueLabel ?? []))],
  tip: [...new Set(issues.flatMap(issue => attributeIssueTip(issue)))]
})

const readOnlyTitle = (platformCode: string) => platformCode.trim().toUpperCase() === 'N11'
  ? 'N11 ürün açma için Entegrasyonlar bölümünde N11 bağlantısının dış yazma anahtarını açın.'
  : 'Shopify ürün yayını için Entegrasyonlar bölümünde dış yazma anahtarını açın ve gerekli API izinlerini doğrulayın.'

// A Shopify card's write permissions (the server wants them verified before a publish); other marketplaces have none to read.
function useShopifyWriteCapabilities({ mode, connection }: { mode: 'PUBLISH' | 'READ_ONLY'; connection: MarketplaceConnection }) {
  // The platform code decides, not card.code (lower case: it also names the logo tone).
  const enabled = mode === 'PUBLISH' && connection.platformCode.trim().toUpperCase() === 'SHOPIFY'
  const capabilities = useQuery({
    queryKey: connectionCapabilitiesQueryKey(connection.id),
    queryFn: ({ signal }) => loadConnectionCapabilities(connection.id, signal),
    enabled,
    staleTime: 15_000,
    retry: false
  })
  return { capabilities, pending: enabled && capabilities.isPending }
}

// What the page learns of the card. A card with a required gap cannot be published: its toggle goes off as soon as the gap is known (a
// card picked before its check finished included), and the page learns the gap so Yayınla names it instead of saying nothing.
function useReportedState({ requiredGaps, checking, offline, selected, onDeselect, onBlockedChange, onCheckingChange }: {
  requiredGaps: number; checking: boolean; offline: boolean; selected: boolean; onDeselect: () => void
  onBlockedChange?: (requiredGaps: number) => void; onCheckingChange?: (checking: CheckingState | null) => void
}) {
  useEffect(() => {
    if (requiredGaps > 0 && selected) onDeselect()
  }, [requiredGaps, onDeselect, selected])
  useEffect(() => {
    onBlockedChange?.(requiredGaps)
  }, [requiredGaps, onBlockedChange])
  useLayoutEffect(() => {
    onCheckingChange?.(!checking ? null : offline ? 'offline' : 'checking')
  }, [checking, offline, onCheckingChange])
}

// The other colour cards' statuses are read only where the card's state rests on them: this card is live but no variant of the model
// is linked (then their count says "3/8 renk yayında"), or it has no PttAVM record of its own (pttAvmFamilySent). Everywhere else the
// variants' links, which the product carries, say it: a model of 17 colours on 6 stores was 96 reads as the window opened.
function restsOnFamilyStatuses(own: { ownLive: boolean; ownRecorded: boolean; isPttAvm: boolean; allLinked: boolean; someLinked: boolean; noneFound: boolean }) {
  return (own.ownLive && !own.allLinked && !own.someLinked && !own.noneFound) || (own.isPttAvm && !own.ownRecorded)
}

function useFamilyStatuses(ids: string[], connectionId: string, { decides, refreshing }: { decides: boolean; refreshing: boolean }) {
  const statuses = useQueries({
    queries: ids.map(id => ({
      queryKey: queryKeys.publicationStatus(id, connectionId),
      queryFn: ({ signal }) => hubPoll<PublicationStatus>(`/products/${id}/publication-status/${connectionId}`, { cache: 'no-store', signal }),
      // A refresh started here checks every card: they are followed until the last one ends (familyChecksRunning).
      enabled: decides || refreshing,
      // A sibling's own send or status check is followed until it ends, like this card's.
      refetchInterval: (query: { state: { data?: PublicationStatus } }) => isPublicationStatusJobRunning(query.state.data?.lastJobStatus) ? 3000 : false,
      refetchIntervalInBackground: true,
      retry: false,
      staleTime: 0
    }))
  })
  return { familyDecides: decides, familyStatuses: statuses }
}

export function PublishPlatformCard({ card, selected, settling: pageSettling = false, productId, unsaved = false, brandId = '', familyProductIds, variantLinks, lookupKeys, categoryId, categoryName = '', productChecks, selectedAttributes, onSelect, onDeselect, onBlockedChange, onCheckingChange, onFeedback: emitFeedback, fixGap }: {
  /** Where a gap of the product's own data is fixed (usePublishGapFixes); without it the gap links to its field on the product's page. */
  fixGap?: (issue: PublishGapIssue, platformName: string) => PublishGapFix
  /** The card's required gaps once known (0 when none, or while it is still reading them), so Yayınla can say why it left the card out. */
  onBlockedChange?: (requiredGaps: number) => void
  // Whether the card's readiness is being worked out: Yayınla waits for a chosen card's (the rule is stated in use-send-check.tsx).
  onCheckingChange?: (checking: CheckingState | null) => void
  /** The form holds edits not saved yet: the send's own answer is about the saved product, so only its brand is asked. */
  unsaved?: boolean
  brandId?: string
  familyProductIds?: string[] | null
  lookupKeys?: { modelCode: string; barcode: string; sku: string }
  // How many of the family's variants are present on this marketplace (matched or live), and how many it no longer knows.
  variantLinks?: { linked: number; total: number; missing?: number; offSale?: number; offSaleStockZero?: number; offSaleReasons?: Record<string, number> }
  card: { code: string; name: string; initial: string; tone: string; connection: MarketplaceConnection; mode: 'PUBLISH' | 'READ_ONLY' }
  selected: boolean
  /** The product (its variants and colour family) is still loading: the card's state is not known yet. */
  settling?: boolean
  productId?: string
  categoryId: string
  /** The panel category's name, for the "not mapped" gap and "Kategori Eşle". */
  categoryName?: string
  productChecks: PublicationProductCheck[]
  selectedAttributes: PublicationAttributeSelection[]
  onSelect: () => void
  onDeselect: () => void
  /** The page's toast: the refresh and stop controls say on screen what they started, naming the marketplace. */
  onFeedback: (feedback: OperationFeedback) => void
}) {
  const client = useQueryClient()
  const platformName = publishPlatformName(card.connection.platformCode)
  // Every notice of this card names the marketplace and the store it is about.
  const onFeedback = (feedback: OperationFeedback) => emitFeedback({ ...feedback, context: { platformCode: card.connection.platformCode, connectionId: card.connection.id, storeName: card.connection.displayName, ...feedback.context } })
  const statusKey = queryKeys.publicationStatus(productId, card.connection.id)
  // The other colour cards of the family (same model code): the card stays selectable while any of them is not live
  // here, and Yayınla then sends only those (live or in-progress cards are skipped).
  const otherFamilyIds = (familyProductIds ?? []).filter(id => id !== productId)
  const publication = useQuery({
    queryKey: statusKey,
    queryFn: ({ signal }) => hubPoll<PublicationStatus>(`/products/${productId}/publication-status/${card.connection.id}`, { cache: 'no-store', signal }),
    enabled: !!productId && card.mode === 'PUBLISH',
    refetchInterval: query => isPublicationStatusJobRunning(query.state.data?.lastJobStatus) ? 3000 : false,
    refetchIntervalInBackground: true,
    refetchOnWindowFocus: true,
    staleTime: 0,
    retry: false
  })
  // The job the card's refresh started (a status check or a product lookup): the icon turns while it runs, a stop
  // button sits beside it, and when it ends the card's, its family's and the variants' states are read again.
  const [refreshJobId, setRefreshJobId] = useState<string | null>(null)
  const refreshPublication = useMutation({
    mutationFn: async () => {
      if (!productId) throw new Error('Ürün kaydı bulunamadı.')
      return hubApi<AcceptedJob>(`/products/${productId}/publication-status/${card.connection.id}/refresh`, {
        method: 'POST',
        headers: { 'Idempotency-Key': newIdempotencyKey() },
        body: '{}'
      })
    },
    onSuccess: async accepted => {
      // The start is said before the statuses are read again, so a check that ends quickly never says it ended first.
      onFeedback({ title: 'Durum Sorgulanıyor', message: publicationRefreshMessage(platformName, card.connection.platformCode, (familyProductIds ?? []).filter(id => id !== productId).length + 1), kind: 'info' })
      setRefreshJobId(accepted?.jobId ?? null)
      // The refresh checks every colour card of the family: their statuses are read again too, not only this card's
      // (live 2026-10-28: all eight MZ054YNC cards LIVE on the server, the card showed "1/8 renk" from cached siblings).
      await Promise.all([statusKey, ...otherFamilyIds.map(id => queryKeys.publicationStatus(id, card.connection.id))]
        .map(queryKey => client.invalidateQueries({ queryKey })))
    },
    onError: reason => {
      // Several cards refused in one go (a family, repeated clicks) collapse into one notice listing the products.
      const failure = notificationError(reason, 'Pazaryeri yanıt vermedi.')
      onFeedback({ title: 'Yayın Durumu Sorgulanamadı', message: `${platformName} yayın durumu sorgulanamadı: ${failure.message}`, kind: 'error', persistent: true, context: { operation: 'Yayın durumu sorgulama', code: failure.code, groupKey: `publication-refresh-failed:${card.connection.id}:${failure.code ?? failure.message}`, groupMessage: `{count} ürün için ${platformName} yayın durumu sorgulanamadı.` } })
    }
  })

  const lookupKey = lookupKeys ? cardLookupKey(card.connection.platformCode, lookupKeys) : null
  const lookupProduct = useMutation({
    mutationFn: () => hubApi<AcceptedJob>(`/connections/${card.connection.id}/product-sync-jobs?${new URLSearchParams({ lookup: lookupKey ?? '', includeArchived: 'true' }).toString()}`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: async accepted => {
      onFeedback({ title: 'Ürün Pazaryerinde Aranıyor', message: statusLookupMessage(card.connection.platformCode, platformName, lookupKey), kind: 'info' })
      setRefreshJobId(accepted?.jobId ?? null)
      await client.invalidateQueries({ queryKey: statusKey })
    },
    onError: reason => {
      const failure = notificationError(reason, 'Pazaryeri yanıt vermedi.')
      onFeedback({ title: 'Ürün Aranamadı', message: `${platformName} mağazasında ürün aranamadı: ${failure.message}`, kind: 'error', persistent: true, context: { operation: 'Ürün arama', code: failure.code } })
    }
  })

  const publicationLabel = card.mode === 'READ_ONLY' ? 'Ürün Yayını Desteklenmiyor'
    : publication.isPending ? 'Yayın Durumu Yükleniyor…'
    : publication.isError ? 'Yayın Durumu Alınamadı'
      : publicationStatusLabel(publication.data?.actualStatus, publication.data?.lastJobStatus, card.connection.platformCode, publication.data?.lastRejectionCode)
  const publicationTone = publicationStatusTone(publication.data?.actualStatus, publication.data?.lastJobStatus, publication.data?.lastRejectionCode)
  const { allLinked, someLinked, noneFound } = publishCardVariantPresence(variantLinks)
  const ownLive = isPublicationLive(publication.data?.actualStatus)
  const ownRecorded = Boolean(publication.data?.profileId && publication.data.actualStatus && publication.data.actualStatus !== 'UNKNOWN')
  const isPttAvm = card.connection.platformCode.trim().toUpperCase() === 'PTTAVM'
  const { familyDecides, familyStatuses } = useFamilyStatuses(otherFamilyIds, card.connection.id, {
    decides: card.mode === 'PUBLISH' && !pageSettling && publication.isFetchedAfterMount && restsOnFamilyStatuses({ ownLive, ownRecorded, isPttAvm, allLinked, someLinked, noneFound }),
    refreshing: card.mode === 'PUBLISH' && Boolean(refreshJobId)
  })
  const refreshJob = useCardRefreshJob(refreshJobId, async job => {
    await Promise.all([statusKey, ...otherFamilyIds.map(id => queryKeys.publicationStatus(id, card.connection.id)), queryKeys.product(productId)]
      .map(queryKey => client.invalidateQueries({ queryKey })))
    const status = job?.status.trim().toUpperCase()
    // The start said "aranıyor" / "sorgulanıyor"; the end says so too, not only when it failed.
    if (status === 'SUCCEEDED')
      onFeedback({ title: 'Sorgu Tamamlandı', message: `${platformName} durumu güncellendi; kart ve varyantlar yeniden okundu.`, kind: 'success' })
    else if (status && status !== 'CANCELLED')
      onFeedback({ title: 'Sorgu Tamamlanamadı', message: `${platformName}: ${job?.lastErrorSummary?.trim() || statusLabel(status)}`, kind: 'error', persistent: true, context: { operation: 'Yayın durumu sorgulama', code: job?.lastErrorCode ?? undefined } })
  }, {
    onCancelled: () => onFeedback({ title: 'Sorgu Durduruldu', message: `${platformName} sorgusu durduruldu.`, kind: 'info' }),
    onCancelFailed: message => onFeedback({ title: 'Sorgu Durdurulamadı', message: `${platformName}: sorgu durdurulamadı — ${message}`, kind: 'error', persistent: true })
  })
  // A family refresh queues a status check for every colour card: the icon keeps turning until the last one ends,
  // not only this card's own check.
  const familyChecksRunning = Boolean(refreshJobId) && [publication, ...familyStatuses].some(status => isPublicationStatusJobRunning(status.data?.lastJobStatus))
  const refreshBusy = refreshJob.running || familyChecksRunning || refreshPublication.isPending || lookupProduct.isPending
  const familyLiveCount = (ownLive ? 1 : 0) + familyStatuses.filter(status => isPublicationLive(status.data?.actualStatus)).length
  const familyTotal = otherFamilyIds.length + 1
  // On PttAVM one request carries the whole family: a colour card the family's send carried has no record of its own
  // until the status refresh takes it into that send, so it refreshes (not looks up) once a sibling is out there.
  const pttAvmFamilySent = card.mode === 'PUBLISH' && isPttAvm
    && familyStatuses.some(status => Boolean(status.data?.profileId) && Boolean(status.data?.actualStatus) && status.data?.actualStatus !== 'UNKNOWN')
  // Matched variants are the truth when they exist: every variant matched = live and not selectable; some = partly
  // live and selectable (Yayınla then sends only the cards none of whose variants is matched here).
  // A variant the marketplace no longer knows (link NOT_FOUND or REJECTED) is not live there: the card is partly live, or
  // "Bulunamadı" when none is left, and stays selectable so Yayınla sends it again.
  const linkedTotal = variantLinks?.total ?? 0
  const linkedCount = variantLinks?.linked ?? 0
  const missingCount = variantLinks?.missing ?? 0
  // The sale state beside the publication, by the products list's rule (owner, 6 Nov 2026): a stock of 0 is never a
  // closure. A card whose every variant is there but closed for another reason reads "Satışa Kapalı, {reason}", one
  // with only some closed "Kısmen Satışta"; a blacklisted or locked variant is red. It never changes what Yayınla sends.
  const saleSummary = allLinked || someLinked ? offSaleSummary(linkedCount, variantLinks?.offSale ?? 0, variantLinks?.offSaleStockZero ?? 0, variantLinks?.offSaleReasons) : null
  const saleClosed = allLinked && Boolean(saleSummary?.allClosed)
  const salePartlyClosed = allLinked && Boolean(saleSummary) && !saleSummary?.allClosed
  const saleLabel = saleClosed && saleSummary ? saleSummary.label : salePartlyClosed ? 'Kısmen Satışta' : null
  // The closed variants are why such a card's frame is not green: said in the head, which every width shows.
  const liveLine = saleSummary ? saleClosed ? 'Zaten yayında, satışa kapalı' : `Zaten yayında, ${saleSummary.closed}/${saleSummary.matched} varyant satışa kapalı` : 'Zaten yayında, yeniden seçilemez'
  const saleTone = saleSummary?.blocking ? 'danger' : 'warning'
  const familyPartial = !noneFound && (someLinked || (!allLinked && ownLive && otherFamilyIds.length > 0 && familyLiveCount < familyTotal && familyStatuses.every(status => !status.isPending)))
  const alreadyPublished = missingCount === 0 && (allLinked || (ownLive && !familyPartial))
  const selectionStatus = noneFound || familyPartial ? null : allLinked ? 'LIVE' : publication.data?.actualStatus
  const partialLabel = someLinked ? `${linkedCount}/${linkedTotal} yayında` : `${familyLiveCount}/${familyTotal} renk yayında`
  // PttAVM keeps a product with variants as the whole model family under its model code: every colour card goes in
  // one request. The variant count is this card's when the family is this card alone.
  const isPttAvmFamily = card.mode === 'PUBLISH' && isPttAvm && (familyTotal > 1 || linkedTotal > 1)
  // A PttAVM family card waiting for an approval that never comes (or stopped) says "Tekrar Deneyin" and stays
  // selectable: Yayınla sends the family again.
  const pttAvmRetry = isPttAvmFamily && Boolean(productId) && isPttAvmFamilyRetryable(card.connection.platformCode, publication.data?.actualStatus, publication.data?.lastJobStatus)
  const publicationCheckPending = Boolean(card.mode === 'PUBLISH' && productId && publication.isPending)
  // Until the product is in and this open has read the card's own and its colour family's statuses, the card is masked:
  // a status cached from an earlier open, or a family not read yet, would show "Zaten yayında" or "Kısmen yayında, 1/8"
  // for a moment and then change ("değer flaşı yok").
  const statusSettling = pageSettling || (card.mode === 'PUBLISH' && Boolean(productId) && (!publication.isFetchedAfterMount || (familyDecides && familyStatuses.some(status => !status.isFetchedAfterMount))))
  const publicationCheckUnavailable = Boolean(card.mode === 'PUBLISH' && productId && publication.isError && !publication.data)
  const { capabilities: shopifyWriteCapabilities, pending: shopifyCapabilityCheckPending } = useShopifyWriteCapabilities(card)
  useEffect(() => {
    if (!statusSettling && alreadyPublished && selected) onDeselect()
  }, [alreadyPublished, onDeselect, selected, statusSettling])
  const publicationNote = publicationStatusNote(publication.data?.lastRejectionCode, card.connection.platformCode)
  const { view: jobView, cancel: cancelJob, jobType: lastJobType } = usePublicationJobInline(publication.data?.lastJobId, productId, card.connection.id, {
    onCancelled: status => onFeedback({ title: status?.trim().toUpperCase() === 'CANCELLED' ? 'Yayın İşi Durduruldu' : 'Durdurma İstendi', message: publicationCancelMessage(platformName, status), kind: 'info' }),
    onCancelFailed: message => onFeedback({ title: 'Yayın İşi Durdurulamadı', message: `${platformName}: yayın işi durdurulamadı — ${message}`, kind: 'error', persistent: true })
  })
  const jobRunning = jobView.state === 'running'
  const missingChecks = card.mode === 'PUBLISH' ? missingPublicationChecks(productChecks, card.connection.platformCode) : []
  const mappingReadinessEnabled = card.mode === 'PUBLISH' && (!productId || !publication.isPending)
    && (pttAvmRetry ? Boolean(categoryId) : shouldCheckPublicationAttributes(categoryId, selectionStatus, publication.data?.lastJobStatus))
  const readiness = useMappingReadiness(client, card, categoryId, categoryName, selectedAttributes, mappingReadinessEnabled, { selected, onDeselect })
  const { query: mappingReadiness, data: readinessRead, failed: mappingCheckFailed, pending: mappingCheckPending, fetching: mappingFetching, waitedOut: mappingWaitedOut, fetchingLine } = readiness
  const fieldsWindowPlatform = attributeMappingPlatform(card.connection.platformCode)
  // The category fields window ("Kategori Alanları ve Değerleri") opened from a gap: the marketplace field it opens on.
  const [fieldsFix, setFieldsFix] = useState<{ externalAttributeId?: string; fieldName?: string; missing: { title: string; detail: string } } | null>(null)
  const [categoryFixOpen, setCategoryFixOpen] = useState(false)
  // The send's own answer (Yayınla's build, run without sending): a store it refuses cannot be chosen, whatever the checks above know.
  const sendCheck = useSendCheck({
    card, brandId, unsaved: unsaved || !productId, productIds: productId ? [productId, ...otherFamilyIds] : [],
    enabled: card.mode === 'PUBLISH' && !statusSettling && !alreadyPublished && !isPublicationStatusJobRunning(publication.data?.lastJobStatus),
    onMapCategory: categoryId ? () => setCategoryFixOpen(true) : undefined,
    onMapField: fieldsWindowPlatform && categoryId
      ? (issue, gap) => setFieldsFix({ externalAttributeId: gap.externalAttributeId ?? undefined, fieldName: gap.attributeName ?? undefined, missing: { title: issue.attribute, detail: issue.detail } }) : undefined,
    onProductGap: issue => fixGap?.(issue, platformName) ?? (productId ? { href: productGapHref(productId, issue.field ?? '') } : {}),
    onSaved: (title, message) => { setFixNoticeTitle(title); setValueFixNotice(message) }
  })
  // Variants added to a card already on the store (some linked) cannot go without a left-out value the store may hold (its send
  // history, the publication status's attributeHistory, as the server decides): red there; yellow on a new card or a value never sent.
  const readinessData = withoutOwnWebColors(blockLeftOutWhenAdding(readinessRead, someLinked, publication.data?.attributeHistory), publication.data?.attributeHistory)
  const requiredMappingIssues = readinessData?.requiredIssues ?? []
  const optionalMappingWarnings = readinessData?.optionalWarnings ?? []
  // The card shows its state once, when everything it rests on is in: the publish statuses (also the colour family's), the
  // editor's product and category requirements, the mapping check and (Shopify) the write permissions. Until then it is
  // masked ("Yayın durumu yükleniyor"), so no first state turns into another a moment later.
  const settling = statusSettling || mappingCheckPending || shopifyCapabilityCheckPending || sendCheck.pending
  const valueMappingFixes = fixableValueMappings(readinessData)
  const readinessCategoryScope = readinessData?.categoryScope
  const [valueFixOpen, setValueFixOpen] = useState(false)
  const mappingFocus = mappingFocusItems(requiredMappingIssues, optionalMappingWarnings)
  // On close (saved or not) the card reads its publish check again, so the badge counts follow what was mapped.
  const closeFieldsFix = () => {
    setFieldsFix(null)
    void client.invalidateQueries({ queryKey: queryKeys.publicationAttributeReadiness() })
  }
  // A refusal toast's Düzelt (a publication refused over a field of this store) opens the same window on that field.
  useCategoryFieldsFixRequests(card.connection.id, Boolean(fieldsWindowPlatform && categoryId),
    request => setFieldsFix({ externalAttributeId: request.externalAttributeId, missing: { title: request.title, detail: request.detail } }))
  const categoryMappingGap = readinessData?.categoryMapping
  // The status opens the API job behind it; a card whose required fields are missing keeps its issue tooltip instead.
  const [jobDetailOpen, setJobDetailOpen] = useState(false)
  const [valueFixNotice, setValueFixNotice] = useState('')
  // The toast names what was saved: the category mapping, or the value mappings.
  const [fixNoticeTitle, setFixNoticeTitle] = useState('Değer Eşlemeleri Kaydedildi')
  const ownIssues = publicationBlockingIssues(missingChecks, shopifyCapabilityIssues(card.connection.platformCode, shopifyWriteCapabilities.data, shopifyWriteCapabilities.isError), requiredMappingIssues, mappingCheckFailed && !mappingFetching ? mappingReadiness.error : null, card.name)
    .map(issue => mappingWaitedOut && issue.attribute === `${card.name} özellik kontrolü` ? { ...issue, detail: `${issue.detail} ${attributeListWaitedOutNote}` } : issue)
  const blockedIssues = sendCheck.withSendGaps(ownIssues)
  // What is shown stays on screen while it is worked out again after a save; it cannot be chosen, or sent by, until then.
  const checking = card.mode === 'PUBLISH' && (settling || mappingFetching || readiness.checking || sendCheck.checking)
  const selectionBlocked = blockedIssues.length > 0 || checking
  const issueListId = `publish-issues-${card.connection.id}`
  const issueDescriptionIds = [
    blockedIssues.length ? `${issueListId}-required` : '',
    mappingCheckPending || mappingFetching ? `${issueListId}-pending` : '',
    shopifyCapabilityCheckPending ? `${issueListId}-shopify-pending` : '',
    optionalMappingWarnings.length || sendCheck.leftOut ? `${issueListId}-optional` : ''
  ].filter(Boolean).join(' ') || undefined
  const hasRequiredPublicationBlock = blockedIssues.length > 0 && !alreadyPublished
  const requiredGaps = !settling && card.mode === 'PUBLISH' && hasRequiredPublicationBlock ? blockedIssues.length : 0
  const offline = checking && (sendCheck.offline || readiness.offline)
  useReportedState({ requiredGaps, checking, offline, selected, onDeselect, onBlockedChange, onCheckingChange })
  // Each gap chip of the badge's popover is one field and opens its own fix: the category, the category fields window on the
  // gap's marketplace field (where the store has one), the value mappings, a new check, or (a field of the product itself)
  // what `fixGap` says: a small window that asks for the value, or the field in the form. The optional warnings (attributes
  // the store would get without a value) sit below the required gaps; with no required gap a yellow "N uyarı" badge stands
  // beside the status.
  // A mapping gap's chip says what is missing, from the publish check's own finding: the panel values with no marketplace
  // value (which colours, sizes, materials) and, in its accessible name, a field with no mapping or an outdated one.
  const mappingFix = (issue: PublicationAttributeIssue): PublishGapFix => {
    const fix = mappingFixOf(issue, { platformCode: card.connection.platformCode, categoryId, categoryScope: readinessCategoryScope })
    if (fix.kind === 'fields') return { onRun: () => setFieldsFix({ externalAttributeId: fix.externalAttributeId, missing: { title: issue.attribute, detail: issue.detail } }) }
    return fix.kind === 'values' ? { onRun: () => setValueFixOpen(true) } : { href: fix.href }
  }
  const issueFix = (issue: PublishGapIssue): PublishGapFix => {
    const sendFix = sendCheck.fixOf(issue)
    if (sendFix) return sendFix
    if (issue.attribute === 'Kategori eşlemesi' && categoryMappingGap && categoryId) return { onRun: () => setCategoryFixOpen(true) }
    if (mappingCheckFailed && issue.attribute === `${card.name} özellik kontrolü`) return { onRun: () => { void mappingReadiness.refetch() } }
    if (/^Shopify API izin/.test(issue.attribute)) return { href: '/integrations' }
    // Trendyol's Web Color without a mapping opens the window on Web Color, the Renk ↔ Web Color card.
    if (issue.gap?.field === 'webColor' && issue.gap.problem === 'setup' && fieldsWindowPlatform && categoryId && !categoryMappingGap)
      return { onRun: () => setFieldsFix({ fieldName: 'Web Color', missing: { title: issue.attribute, detail: issue.detail } }) }
    if (issue.field) return fixGap?.(issue, platformName) ?? (productId ? { href: productGapHref(productId, issue.field) } : {})
    if (issue.mappings.length) return mappingFix(issue.mappings[0])
    return categoryMappingGap && categoryId ? { onRun: () => setCategoryFixOpen(true) } : { href: '/mappings/categories' }
  }
  const { leftOut, leftOutVariants } = sendCheck
  const leftOutNote = leftOutVariants ? `, ${leftOutCountText(leftOutVariants)}` : ''
  const warningCount = optionalMappingWarnings.length + sendCheck.partialRows.length + leftOutVariants
  const optionalBadgeProps = { leftOut, optionalCount: warningCount || undefined, optionalHeading: warningsHeading(optionalMappingWarnings.length, sendCheck.partialRows.length),
    optionalRows: [...sendCheck.partialRows, ...optionalMappingWarnings.map((issue, index) => ({ key: `${issue.attribute}-${index}`, title: issue.attribute, detail: issue.detail, ...mappingInfo([issue]), ...mappingFix(issue) }))] }
  // Partly live: the Yayında step is a ring of the live share and the pill reads "21/42"; the popover's top line says what
  // the rest would meet if sent, read from the same publish check: "Kalan 21 varyant yayına hazır", or "Kalan 21
  // varyantta 2 eksik" above the gap chips.
  const partialRest = !familyPartial ? 0 : someLinked ? Math.max(0, linkedTotal - linkedCount) : Math.max(0, familyTotal - familyLiveCount)
  const partialUnit = someLinked ? 'varyant' : 'renk'
  const partialBlocked = familyPartial && hasRequiredPublicationBlock
  const partialReady = familyPartial && partialRest > 0 && card.mode === 'PUBLISH' && !hasRequiredPublicationBlock && !mappingCheckPending && !shopifyCapabilityCheckPending && !jobRunning
  const lastJobId = (!hasRequiredPublicationBlock || partialBlocked) && productId ? publication.data?.lastJobId ?? null : null
  const issueBadgeRows = blockedIssues.slice(0, 8).map(issue => {
    const asked = issue.mappings.some(mapping => mapping.state === 'no-value')
    const { values, tip } = mappingInfo(issue.mappings.filter(mapping => mapping.state !== 'no-value' || !issue.field))
    const own = asked && issue.field ? [gapNeedText(issue, platformName)] : issue.gap && issue.mappings.length ? [issue.gap.detail] : []
    return { key: issue.attribute, title: issue.attribute, detail: issue.detail, values, tip: [...own, ...tip], ...issueFix(issue) }
  })
  const issueBadgeHeading = blockedIssues.length === 1 ? 'Yayın için 1 eksik var' : `Yayın için ${blockedIssues.length} eksik var`
  const issueBadgeMore = blockedIssues.length > 8 ? `Ve ${blockedIssues.length - 8} eksik daha.` : undefined
  // A product that is not saved yet has no platform record: it shows what keeps it from publishing, or that it is not out yet.
  const displayedPublicationLabel = partialBlocked ? partialLabel : hasRequiredPublicationBlock ? 'Zorunlu Eksik' : noneFound ? 'Bulunamadı' : familyPartial ? partialLabel : saleLabel ? saleLabel : allLinked ? 'Yayında' : pttAvmRetry && !isPttAvmChecking(card.connection.platformCode, publication.data?.actualStatus) ? pttAvmRetryLabel : productId ? publicationLabel : 'Henüz yayınlanmadı'
  const missingVariantsTitle = noneFound ? 'Pazaryerinde Bulunamadı' : missingCount > 0 ? `${missingCount} varyant pazaryerinde bulunamadı` : undefined
  const displayedPublicationTone = partialBlocked ? 'info' : hasRequiredPublicationBlock ? 'danger' : noneFound ? 'danger' : familyPartial ? 'info' : saleLabel ? saleTone : allLinked ? 'success' : pttAvmRetry && !isPttAvmChecking(card.connection.platformCode, publication.data?.actualStatus) ? 'warning' : productId ? publicationTone : 'neutral'
  // The status as four steps (Hazırlık → Gönderim → Onay → Yayında) with the counts beside them, in one pill: hover or
  // focus shows the gaps popover, a press pins it; its top line says the state and why (the job's reason, a refusal
  // code), its foot holds the card's actions (stop, İş Ayrıntısı); the refresh sits in the header.
  const pttAvmChecking = isPttAvmChecking(card.connection.platformCode, publication.data?.actualStatus)
  const lastJobKind = lastJobType?.trim().toUpperCase() ?? ''
  const publishSteps = publishStatusSteps({
    readOnly: card.mode === 'READ_ONLY',
    settling: settling || mappingFetching,
    statusUnavailable: publicationCheckUnavailable,
    actualStatus: productId ? publication.data?.actualStatus : null,
    lastJobStatus: productId ? publication.data?.lastJobStatus : null,
    rejectionCode: productId ? publication.data?.lastRejectionCode : null,
    requiredGaps: hasRequiredPublicationBlock ? blockedIssues.length : 0,
    optionalWarnings: warningCount,
    live: alreadyPublished,
    saleClosedLabel: saleLabel,
    partial: familyPartial ? someLinked ? { live: linkedCount, total: linkedTotal, unit: 'varyant' } : { live: familyLiveCount, total: familyTotal, unit: 'renk' } : null,
    notFound: noneFound,
    missingVariants: missingCount,
    retry: Boolean(pttAvmRetry) && !pttAvmChecking,
    checking: pttAvmChecking,
    job: { running: jobRunning, failed: jobView.state === 'settled' && jobView.tone === 'danger', step: lastJobKind === 'PRODUCT_APPROVAL_RECONCILE' ? 'approval' : ['LISTING_VERIFY', 'LISTING_LOOKUP', 'PRODUCT_SYNC', 'PRODUCT_STATUS_REFRESH'].includes(lastJobKind) ? null : 'send' },
    fallbackLabel: displayedPublicationLabel
  })
  const stepsLabel = publishStepsAriaLabel(card.name, publishSteps, partialUnit)
  // The popover's top line: the state in words, then why (the running or failed job's reason, a refusal code, what the
  // rest of a partly live card would meet).
  const leadReasons = [
    jobView.state !== 'hidden' ? { key: 'job', text: jobView.message, tone: jobView.state === 'running' ? 'info' : jobView.tone } : null,
    publicationNote ? { key: 'note', text: publicationNote, tone: isApprovalDeadlineExpired(publication.data?.actualStatus, publication.data?.lastRejectionCode) ? 'warning' : 'danger' } : null,
    missingVariantsTitle && !noneFound ? { key: 'missing', text: missingVariantsTitle, tone: 'danger' } : null,
    saleSummary && !saleClosed ? { key: 'sale', text: saleSummary.allClosed ? `Yayındaki ${saleSummary.matched} varyantın tümü satışa kapalı${saleSummary.reasonLabel ? ` (${saleSummary.reasonLabel})` : ''}` : saleSummary.label, tone: saleTone } : null,
    saleClosed && saleSummary ? { key: 'sale', text: `Pazaryeri bu ürünü satışa kapalı gösteriyor${saleSummary.reasonLabel ? ` (${saleSummary.reasonLabel})` : ''}`, tone: saleTone } : null,
    restReason({ ready: partialReady, blocked: partialBlocked, rest: partialRest, unit: partialUnit, gaps: blockedIssues.length, leftOut: leftOutVariants })
  ].filter((reason): reason is { key: string; text: string; tone: string } => Boolean(reason))
  const leadTitle = familyPartial && someLinked ? `${linkedCount}/${linkedTotal} varyant yayında` : displayedPublicationLabel
  const statusLead = <><strong>{leadTitle}</strong>{leadReasons.map(reason => <span key={reason.key} className={`is-${reason.tone}`}>{reason.text}</span>)}</>
  const statusRecorded = ownRecorded || pttAvmFamilySent
  const stopIcon = <i className="publish-issue-action-stop" aria-hidden="true" />
  // The card's refresh (a status check, or a store lookup while no record is there): a borderless icon in the header,
  // beside the selection toggle, never inside it.
  const refreshAction: PublishIssueAction | null = statusRecorded
      ? { key: 'refresh', label: 'Durumu Yenile', icon: null, busy: refreshBusy, ariaLabel: refreshBusy ? `${card.name} yayın durumu sorgulanıyor` : `${card.name} yayın durumunu yenile`, title: refreshBusy ? 'Platformdaki durum sorgulanıyor…' : 'Platformdaki mevcut durumu yeniden sorgula', disabled: refreshBusy || isPublicationStatusJobRunning(publication.data?.lastJobStatus), onRun: () => refreshPublication.mutate() }
      : productId && card.mode !== 'READ_ONLY'
        ? { key: 'refresh', label: 'Durumu Yenile', icon: null, busy: refreshBusy, ariaLabel: refreshBusy ? `${card.name} mağazasında ürün aranıyor` : `${card.name} yayın durumunu yenile`, title: refreshBusy ? `${card.name} mağazasında ${lookupKey} aranıyor…` : lookupKey ? `${card.name} mağazasında ${lookupKey} ara ve varyantları eşleştir` : `${card.name} tek ürünü kendi ürün numarasıyla arar; bu ürün için o numara bilinmiyor. Ürün Aktar'dan arayın.`, disabled: !lookupKey || refreshBusy || publication.isPending, onRun: () => lookupProduct.mutate() }
        : null
  const statusActionSlots: Array<PublishIssueAction | null> = [
    refreshJob.running && !(jobRunning && publication.data?.lastJobId === refreshJobId)
      ? { key: 'stop-refresh', label: 'Sorguyu Durdur', icon: stopIcon, tone: 'danger', ariaLabel: refreshJob.cancel.isPending ? `${card.name} sorgusu durduruluyor` : `${card.name} sorgusunu durdur`, disabled: refreshJob.cancel.isPending, onRun: () => refreshJob.cancel.mutate() }
      : null,
    jobRunning
      ? { key: 'stop-job', label: 'Yayını Durdur', icon: stopIcon, tone: 'danger', ariaLabel: cancelJob.isPending ? `${card.name} yayın işlemi durduruluyor` : `${card.name} yayın işlemini durdur`, title: 'Durdur — platforma gönderilmiş bir isteği geri alamayabilir.', disabled: cancelJob.isPending, onRun: () => cancelJob.mutate() }
      : null,
    lastJobId ? { key: 'job', label: 'İş Ayrıntısı', icon: <UiIcon name="jobs" size={14} />, title: 'Bu yayın işinin ayrıntısını aç', onRun: () => setJobDetailOpen(true) } : null
  ]
  const statusActions = statusActionSlots.filter((action): action is PublishIssueAction => Boolean(action))
  // "Eksik kalmadı" where the card waits to be sent: no gap is left (also once the last one was fixed in the open popover).
  const stepsEmptyText = publishSteps.steps[1] === 'next' ? 'Eksik kalmadı.' : null
  // The card's frame and place in the grid: not yet published first, then refused, in progress, and live last.
  const cardState = publishCardState({ tone: displayedPublicationTone, jobRunning, requiredBlock: hasRequiredPublicationBlock, retryable: Boolean(pttAvmRetry) })
  return <article className={`publish-platform-card is-state-${settling ? 'settling' : cardState}${selected && !settling ? ' selected' : ''}${settling ? ' is-settling' : ''}${card.mode === 'READ_ONLY' ? ' is-read-only' : ''}`} aria-busy={settling || undefined}>
    <div className="publish-platform-card-top">
    <button type="button" className={`publish-platform-card-head${refreshAction ? ' has-refresh' : ''}`} onClick={onSelect} aria-pressed={selected} aria-describedby={issueDescriptionIds} title={card.mode === 'READ_ONLY' ? readOnlyTitle(card.connection.platformCode) : alreadyPublished ? 'Ürün bu platformda zaten yayında.' : undefined} disabled={settling || card.mode === 'READ_ONLY' || isPublicationSelectionDisabled(selectionStatus, selected, publicationCheckPending, publicationCheckUnavailable, selectionBlocked)}>
      <span className={`publish-platform-mark ${card.tone}`}><img className={`publish-platform-logo ${platformLogoClass(card.connection.platformCode)}`} src={platformLogoSource(card.connection.platformCode) ?? '/platforms/trendyol.webp'} alt="" aria-hidden="true" /></span>
      <span><strong>{card.name}</strong><small>{offline ? 'Bağlantı yok, kontrol bekliyor' : settling ? 'Yayın durumu yükleniyor' : mappingFetching ? fetchingLine : card.mode === 'READ_ONLY' ? 'Dış yazma kapalı, yayın kuyruğu devre dışı' : alreadyPublished ? liveLine : publicationCheckPending ? 'Yayın durumu kontrol ediliyor…' : publicationCheckUnavailable ? 'Yayın durumu doğrulanamadı' : shopifyCapabilityCheckPending ? 'Shopify yazma izinleri kontrol ediliyor…' : checking ? 'Zorunlu alanlar kontrol ediliyor…' : selected ? `Yayın için seçildi${leftOutNote}` : selectionBlocked ? 'Zorunlu eksikler giderilmeden seçilemez' : pttAvmRetry ? "Tekrar denemek için seçip Yayınla'ya basın" : `Yayın için seçilmedi${leftOutNote}`}</small></span>
      {refreshAction && <span className="publish-platform-head-gap" aria-hidden="true" />}
      <i className={`publish-platform-toggle ${selected && !settling ? 'on' : ''}`} aria-hidden="true"><b /></i>
    </button>
    {refreshAction && <button type="button" className={`publish-platform-card-refresh${refreshAction.busy ? ' is-busy' : ''}`} aria-label={refreshAction.ariaLabel} aria-busy={refreshAction.busy || undefined} title={refreshAction.title} disabled={refreshAction.disabled} onClick={refreshAction.onRun}><UiIcon name="refresh" size={16} /></button>}
    </div>
    <dl className="publish-platform-facts">
      <div><dt>Mağaza</dt><dd title={card.connection.externalStoreId ? `Mağaza no: ${card.connection.externalStoreId}` : undefined}>{card.connection.displayName || card.connection.externalStoreId || '—'}</dd></div>
      <div><dt>Platform</dt><dd>{publishPlatformName(card.connection.platformCode)}</dd></div>
      <div><dt>Bağlantı</dt><dd><span className="publish-platform-status active"><i aria-hidden="true" />Aktif Bağlantı</span></dd></div>
      {(productId || card.mode !== 'READ_ONLY') && <div className="publish-platform-fact-publication" aria-live="polite"><dt>Yayın Durumu</dt><dd><PublishIssueBadge variant="steps" id={`${issueListId}-popover`} label={stepsLabel} trigger={<PublishStatusSteps steps={publishSteps} fit={publishStepsFit(publishSteps)} unit={partialUnit} />} lead={statusLead} actions={statusActions} emptyText={stepsEmptyText} requiredCount={blockedIssues.length} heading={issueBadgeHeading} rows={hasRequiredPublicationBlock ? issueBadgeRows : []} moreText={hasRequiredPublicationBlock ? issueBadgeMore : undefined} {...optionalBadgeProps} />{jobRunning && <span className="sr-only">{jobView.message}</span>}</dd></div>}
    </dl>
    {categoryFixOpen && categoryId && <CategoryMappingDialog connectionId={card.connection.id} platformName={card.name} categoryId={categoryId} categoryName={categoryName || 'Ürün'} onClose={() => setCategoryFixOpen(false)} onSaved={message => { setFixNoticeTitle('Kategori Eşlemesi Kaydedildi'); setValueFixNotice(message); readiness.mappingSaved() }} />}
    {sendCheck.dialog}
    {valueFixOpen && readinessCategoryScope && <MissingValueMappingDialog connectionId={card.connection.id} platformName={card.name} categoryScope={readinessCategoryScope} fixes={valueMappingFixes} onClose={() => setValueFixOpen(false)} onSaved={message => { setFixNoticeTitle('Değer Eşlemeleri Kaydedildi'); setValueFixNotice(message); appendNotification({ title: 'Değer Eşlemeleri Kaydedildi', message, kind: 'success', operation: 'Özellik değeri eşleştirme', platformCode: card.connection.platformCode, connectionId: card.connection.id, storeName: card.connection.displayName, target: { href: '/mappings/attributes', label: 'Eşleştirmelere Git' } }) }} />}
    {fieldsFix && <CategoryFieldsFixWindow platformCode={card.connection.platformCode} connectionId={card.connection.id} categoryId={categoryId} items={mappingFocus} gap={{ externalAttributeId: fieldsFix.externalAttributeId, fieldName: fieldsFix.fieldName, ...fieldsFix.missing }} onClose={closeFieldsFix} />}
    {jobDetailOpen && lastJobId && <PublicationJobDialog jobId={lastJobId} platformCode={card.connection.platformCode} platformName={card.name} storeName={card.connection.displayName} onClose={() => setJobDetailOpen(false)} />}
    {valueFixNotice && <NoticeToast kind="success" title={fixNoticeTitle} message={valueFixNotice} onClose={() => setValueFixNotice('')} durationMs={5500} />}
    {card.mode === 'READ_ONLY' && <div className="publish-platform-warning" role="note"><UiIcon name="alert" /><div><strong>Shopify Dış Yazması Kapalı</strong><p>Ürün yayınını açmak için Entegrasyonlar bölümünde Shopify dış yazma anahtarını etkinleştirin; bağlantı testinde write_products, write_inventory, read_publications ve write_publications izinleri doğrulanmalıdır.</p></div></div>}
    {shopifyCapabilityCheckPending && <span id={`${issueListId}-shopify-pending`} className="sr-only">Shopify izinleri kontrol ediliyor.</span>}
    {blockedIssues.length > 0 && <span id={`${issueListId}-required`} className="sr-only">{spokenIssues(blockedIssues)}</span>}
    {mappingCheckPending && <span id={`${issueListId}-pending`} className="sr-only">Yayın gereksinimleri kontrol ediliyor. Güncel zorunlu özellik eşlemeleri doğrulanıyor.</span>}
    {mappingFetching && <span id={`${issueListId}-pending`} className="sr-only">{fetchingLine}</span>}
    {(optionalMappingWarnings.length > 0 || leftOut) && <span id={`${issueListId}-optional`} className="sr-only">{spokenLeftOut(leftOut)}{spokenIssues(optionalMappingWarnings)}</span>}
    
  </article>
}
// The card's last publication job, read while it runs; the card shows it inline so its height never changes.
export function usePublicationJobInline(jobId: string | null | undefined, productId: string | undefined, connectionId: string, notify: { onCancelled: (status: string | null | undefined) => void; onCancelFailed: (message: string) => void }) {
  const client = useQueryClient()
  const queryKey = queryKeys.publicationJob(jobId ?? '')
  const enabled = Boolean(productId && jobId)
  const job = useQuery({
    queryKey,
    queryFn: ({ signal }) => hubPoll<PublicationJobDetail>(`/jobs/${jobId}`, { cache: 'no-store', signal }),
    enabled,
    refetchInterval: query => publicationJobPollInterval(query.state.data?.job.status, query.state.status === 'error'),
    refetchIntervalInBackground: true,
    refetchOnWindowFocus: true,
    staleTime: 0,
    retry: false
  })
  const cancel = useMutation({
    mutationFn: () => hubApi<PublicationJobDetail>(`/jobs/${jobId}/cancel`, {
      method: 'POST',
      headers: { 'Idempotency-Key': newIdempotencyKey() },
      body: '{}'
    }),
    onSuccess: async result => {
      client.setQueryData(queryKey, result)
      notify.onCancelled(result?.job?.status)
      await Promise.all([
        client.invalidateQueries({ queryKey: queryKeys.publicationStatus(productId, connectionId) }),
        client.invalidateQueries({ queryKey })
      ])
    },
    onError: reason => notify.onCancelFailed(messageOf(reason, 'bilinmeyen hata.'))
  })
  return { view: enabled ? publicationJobInline(job.data?.job) : { state: 'hidden' as const }, cancel, jobType: enabled ? job.data?.job.jobType ?? null : null }
}
// The job a card's refresh started, read until it ends; onSettled runs once when it does (or when it can no longer be read).
export function useCardRefreshJob(jobId: string | null, onSettled: (job: PublicationJobDetail['job'] | undefined) => void | Promise<void>, notify: { onCancelled: () => void; onCancelFailed: (message: string) => void }) {
  const client = useQueryClient()
  const queryKey = queryKeys.publicationJob(jobId ?? '')
  const job = useQuery({
    queryKey,
    queryFn: ({ signal }) => hubPoll<PublicationJobDetail>(`/jobs/${jobId}`, { cache: 'no-store', signal }),
    enabled: Boolean(jobId),
    refetchInterval: query => publicationJobPollInterval(query.state.data?.job.status, query.state.status === 'error'),
    refetchIntervalInBackground: true,
    staleTime: 0,
    retry: false
  })
  const running = Boolean(jobId) && !job.isError && (job.isPending || isRefreshJobRunning(job.data?.job))
  const settledJobId = useRef<string | null>(null)
  const settle = useEffectEvent(() => { void onSettled(job.data?.job) })
  useEffect(() => {
    if (!jobId || running || settledJobId.current === jobId) return
    settledJobId.current = jobId
    settle()
  }, [jobId, running])
  const cancel = useMutation({
    mutationFn: () => hubApi<PublicationJobDetail>(`/jobs/${jobId}/cancel`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body: '{}' }),
    onSuccess: result => {
      client.setQueryData(queryKey, result)
      notify.onCancelled()
    },
    onError: reason => notify.onCancelFailed(messageOf(reason, 'bilinmeyen hata.'))
  })
  return { running, cancel }
}
