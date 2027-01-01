// İadeler (/returns, /returns/:id).
import type { ApiAnswer } from '../../../shared/api/api-answer'
import { copyText } from '../../../shared/copy-text'
import { PanelSelect } from '../../../shared/PanelSelect'
import { observeUnitPriceAlignment } from '../unit-price-alignment'
import { Fragment, memo, useEffect, useEffectEvent, useLayoutEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { useStableHandlers } from '../../../shared/hooks/useStableHandlers'
import { Link, useNavigate, useParams, useSearchParams } from 'react-router'
import { keepPreviousData, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi, hubPoll } from '../../../shared/api'
import { CardBackgroundIcon, CargoLogoImg, cargoCarrier, cargoFilterOptions, cargoLabel, CountUp, StickyActionBar, TitleHint, useBackTarget, SearchInput } from '../../../shared/components'
import { newIdempotencyKey } from '../../../shared/idempotency'
import { sendStockDisposition, type PendingDispositionKeys } from './return-disposition-key'
import { RETURN_DISPOSITION_OPTIONS } from './return-disposition-options'
import { shortRemaining } from './return-remaining'
import { useMediaQuery } from '../../../shared/hooks/useMediaQuery'
import { useProductLines } from '../product-lines'
import { NoticeToast } from '../../../shared/components/NoticeToast'
import { Pager, pagerSummary } from '../../../shared/components/Pager'
import { statusLabel } from '../../../shared/status-labels'
import { DateRangePicker } from '../../../shared/DateRangePicker'
import { readUrlList, readUrlNumber, readUrlText, useListUrlSync } from '../../../shared/list-url-state'
import { initialSort, rememberSort, storedPageSize } from '../../../shared/sticky-sort'
import { isSellerFaultReturn, returnReasonPresentation, returnReasonSummary } from '../return-reference-presentation'
import { RrAnchor, RrBadge, RrError, RrFilterCard, RrIcon, RrImagePreview, RrLoading, RrModal, RrPageSize, RrRing, RrThumb, RrWordmark, titleTr, type RingTone } from '../../../shared/ui/rr-components'
import { appendNotification, integrationNotificationTarget, isExternalWriteMessage, notificationError, notificationLinks, type NotificationContext, type NotificationDetail, type NotificationTarget } from '../../../shared/notifications'
import { resolveReturnStatus } from '../../../shared/dashboard-operational-links'
import { code128Bars } from '../../shipping'
import { marketplacePlatformOptions } from '../marketplace-platform-support'
import { activeReturnSyncConnections, enqueueReturnSyncs } from '../return-sync'
import { decisionVerifying, openDecisionEnding } from '../return-decision-outcome'
import { bulkDecisionLimitText } from '../return-bulk-approve'
import { ReturnApproveDialog, type ReturnApproveRow } from '../ReturnApproveDialog'
import { ReturnBulkDecisionDialog, type BulkDecisionItem } from '../ReturnBulkDecisionDialog'
import { backgroundRunSubjectsQuery } from '../../../shared/background-runs'
import { isActionableReturnLine } from '../return-claim-visibility'
import { canPrintReturnLabel } from '../return-label-visibility'
import { ReturnMarketplaceHistory, acceptDetailText } from './ReturnMarketplaceHistory'
import { UnreadableReturnsLink } from './UnreadableReturnsLink'
import { formatMarketplaceBarcode, shouldShowReturnCountdown } from '../return-reference-presentation'
import { ViewTabsWithMore, viewTabLabel } from '../../../shared/view-tabs'
import { PendingRows, useProgressiveRows } from '../../../shared/progressive-rows'
import { useTabSlide } from '../../../shared/tab-slide'
import { formatMoney } from '../../../shared/format-money'
import { formatPackageLabel, isVirtualPackage } from '../../../shared/package-label'
import { returnLabelContent } from './return-label'
import { ReturnExchangeMarkDialog } from './ReturnExchangeMarkDialog'
import { useLacksElevatedRole } from '../../elevated-role'
import { EXCHANGE_APPROVED_LABEL, isExchangeRequest, isPanelApprovalBlocked, ReturnRequestTag, trendyolAutoAccept, TRENDYOL_EXCHANGE_ACCEPTED_NOTE, TRENDYOL_EXCHANGE_MARKED_NOTE, TRENDYOL_EXCHANGE_NOTE } from './return-request-tag'
import { DEFAULT_RETURN_SORT, effectiveReturnSort, returnShipmentCompaniesQuery, RETURN_SORTS, returnListParams, returnSortOptions, returnSummaryParams, type ReturnFilters, type ReturnRefinements, type ReturnSort } from './return-list-query'
import { finalizedWithFor, finalizedWithLabels, type FinalizedWith } from '../return-finalized-with'
import { ReturnFinalizedWithChoice } from '../ReturnFinalizedWithChoice'
import { Connection, Order, OrderLine, ProductTitleLink, RETURN_NO_PLATFORM, ReturnColumnPop, ReturnFactLines, ReturnHeadCell, ReturnInvoiceRing, ReturnLine, ReturnNoticeKind, ReturnPlatformPop, type ReturnAmounts, displayOrderNumber, orderDisplayShipment, productLineQuantity, remainingText, returnDateText, returnLineFacts, returnLineFieldValue, returnPlatformName, usableShipmentDueAt } from '../shared'
import { personName } from '../../../shared/person-name'
import { cardCountText, toneAbove } from '../../../shared/metric-value'
import { MetricStoreTip, MetricTipMark } from '../../../shared/ui/metric-store-tip'
import { actionPlatformRows } from './return-action-platforms'
import '../orders/order-metrics.css'
import { useMetricSource } from '../use-metric-source'
import { EmptyState } from '../../../shared/components/EmptyState'
import { connectionQueries, queryKeys } from '../../../shared/api/query-keys'
import { useCursorPager } from '../../../shared/list/useCursorPager'
import { useListSelection } from '../../../shared/list/useListSelection'
import { readFormCount } from '../../../shared/form-numbers'
import { trNumberInput } from '../../../shared/tr-number'
import { isNativeApp } from '../../../shared/native-app'
import { printHtml } from '../../../shared/native-windows'
import { usePrint } from '../use-print'
import { messageOf } from '../../../shared/message-of'

// Empty text of the tabs that list a special state, instead of the generic "sync the returns" line.
const tabEmptyCopy: Record<string, [string, string]> = {
  REVIEW: ['Analizde İade Yok', 'Panelin tanımadığı bir durumla gelen iadeler burada listelenir.'],
  DISPUTED: ['İhtilaflı İade Yok', 'Platformda ihtilafa düşen iadeler burada listelenir.'],
  SUSPENDED: ['Askıda İade Yok', 'Trendyol’un incelemeye aldığı iadeler, sonuç gelene kadar burada bekler.']
}
const PAZARAMA_RETURN_CODE_LABEL = 'İade Kargo Kodu'
const PAZARAMA_RETURN_CODE_HINT = "Pazarama'nın iade talebiyle verdiği anlaşmalı kargo kodu; paketin kargoya verildiğini göstermez."
const isPazarama = (platformCode: string | null | undefined) => platformCode?.toUpperCase() === 'PAZARAMA'

type ReturnClaim = ApiAnswer<'getReturns'>['items'][number]
// GET /returns/{id} sends the claim's decision facts, not the list row's: no connectionId, platformDisplayName,
// requestedAt or primaryImageUrl. The screens take those from the row where they have it.
type ReturnDetail = ApiAnswer<'getReturnsById'>
// N11 reason 41 ("İade Ürün Mağazaya Ulaşmadı") sends no shipment back; every other N11 denial names it (N11ReturnDenyRule).
const n11ProductNotReceivedReasonId = '41'
// The order's claims were decided both ways (N11 and Pazarama open one claim per product): shown beside a claim whose
// own status does not already say so.
function orderPartiallyApproved(item: Pick<ReturnClaim, 'status' | 'orderReturnStatus'>) { return item.orderReturnStatus?.toUpperCase() === 'PARTIALLY_APPROVED' && item.status.toUpperCase() !== 'PARTIALLY_APPROVED' }
function isUrgentReturnDeadline(value: string | null) { const usable = usableShipmentDueAt(value); return usable !== null && new Date(usable).getTime() - Date.now() <= 24 * 60 * 60 * 1000 }
function DispositionSelect() {
  const [kind, setKind] = useState('PASS')
  return <PanelSelect name="disposition" ariaLabel="Stok kabul kararı" value={kind} onChange={setKind} options={RETURN_DISPOSITION_OPTIONS} />
}
function returnLabelHtml(item: ReturnClaim, lines: OrderLine[]) {
  const label = returnLabelContent(item, lines)
  const bars = code128Bars(label.barcodeValue)
  const barcode = bars.map((isBar, index) => isBar ? `<rect x="${index}" y="0" width="1" height="48"/>` : '').join('')
  const escape = (value: string) => value.replace(/[&<>"']/g, char => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[char]!)
  const products = label.products.map(line => `<li>${escape(line.text)}</li>`).join('')
  const fields = label.fields.map(([name, value]) => `<div><small>${escape(name)}</small><strong>${escape(value)}</strong></div>`).join('')
  return `<!doctype html><html lang="tr"><head><meta charset="utf-8"><title>İade Etiketi ${escape(label.title)}</title><style>body{font:14px Arial,sans-serif;color:#111;margin:0;padding:24px}.label{width:100%;max-width:680px;margin:auto;border:2px solid #111;padding:20px;box-sizing:border-box}.head{display:flex;justify-content:space-between;gap:16px;border-bottom:1px solid #999;padding-bottom:12px}.eyebrow{font-size:11px;letter-spacing:1px;color:#555}h1{font-size:22px;margin:5px 0}.meta{display:grid;grid-template-columns:1fr 1fr;gap:14px;margin:18px 0}.meta div{display:grid;gap:5px}.meta small{color:#555}.barcode{width:100%;height:70px;margin:16px 0}.barcode rect{fill:#111}.number{text-align:center;font-size:18px;font-weight:700;letter-spacing:2px}.products{border-top:1px solid #999;padding-top:12px}.products ul{padding-left:18px;line-height:1.6}@media print{body{padding:0}.label{max-width:none;min-height:250mm;page-break-inside:avoid}}</style></head><body><main class="label"><div class="head"><div><span class="eyebrow">${escape(label.eyebrow)}</span><h1>${escape(label.title)}</h1></div><strong>${escape(label.status)}</strong></div><div class="meta">${fields}</div><svg class="barcode" viewBox="0 0 ${bars.length} 48" role="img" aria-label="${escape(label.barcodeValue)}">${barcode}</svg><div class="number">${escape(label.barcodeValue)}</div><section class="products"><strong>Ürünler</strong><ul>${products || '<li>Ürün Ayrıntısı Yok</li>'}</ul></section></main></body></html>`
}
function returnGroup(status: string) { const value = status.toUpperCase(); if (['APPROVED', 'COMPLETED', 'PARTIALLY_APPROVED', 'EXCHANGE_APPROVED'].includes(value)) return 'APPROVED'; if (['REJECTED', 'CANCELLED'].includes(value)) return 'REJECTED'; if (['REQUESTED', 'CREATED'].includes(value)) return 'REQUESTED'; if (['ACTION_REQUIRED', 'WAITING_FOR_SELLER_ACTION'].includes(value)) return 'ACTION_REQUIRED'; if (['AWAITING_SHIPMENT', 'WAITING_FOR_SHIPMENT', 'IN_TRANSIT', 'RETURN_IN_TRANSIT', 'SHIPPED'].includes(value)) return 'SHIPPING'; if (value === 'DISPUTED') return 'DISPUTED'; if (['SUSPENDED', 'ON_HOLD'].includes(value)) return 'SUSPENDED'; return 'REVIEW' }
function returnRemaining(value: string | null) { const text = remainingText(value); return /doldu|gelmedi/u.test(text) ? text : `${text.replace(/\s*kaldı$/u, '')} kaldı` }
function returnRingTone(status: string): [RingTone, number] {
  switch (returnGroup(status)) {
    case 'REQUESTED': return ['prog', 0.2]
    case 'SHIPPING': return ['move', 0.45]
    case 'ACTION_REQUIRED': return ['wait', 0.7]
    case 'APPROVED': return ['ok', 1]
    case 'REJECTED': return ['bad', 1]
    case 'DISPUTED': return ['bad', 0.66]
    case 'REVIEW': return ['move', 0.66]
    default: return ['off', 0]
  }
}
function ReturnImagePreview({ title, imageUrl, fallbackUrl, facts, onClose }: { title: string; imageUrl: string | null | undefined; fallbackUrl?: string | null; facts: Array<[string, string]>; onClose: () => void }) {
  const crumb = facts.filter(([label]) => label === 'Model Kodu' || label === 'Renk' || label === 'Beden').map(([label, value]) => `${label}: ${value}`).join(', ')
  // The marketplace's photo first, the catalog's when that one does not load.
  const sources = [...new Set([imageUrl, fallbackUrl].filter((value): value is string => Boolean(value)))]
  return <RrImagePreview crumb={crumb || undefined} title={title} sources={sources} onClose={onClose} />
}
function ReturnLabelPreview({ item, lines, onClose }: { item: ReturnClaim; lines: OrderLine[]; onClose: () => void }) {
  const label = returnLabelContent(item, lines)
  const { print, printNotice } = usePrint()
  // The window stays open when printing did not start (a blocked popup, the app without a printer): it holds the notice.
  const printLabel = async () => { if (await print(() => printHtml(returnLabelHtml(item, lines)))) onClose() }
  return <RrModal crumb="Yazdırma Önizlemesi" title="İade Etiketi Yazdır" desc={displayOrderNumber(item.orderNumber)} hint={isNativeApp() ? 'Yazdırma ekranı açılır.' : 'Etiket yeni pencerede açılır ve yazdırma başlar.'} size="md" onClose={onClose} foot={<>
    <span className="rr-note" /><button type="button" className="rr-btn" onClick={onClose}>Vazgeç</button><button data-write type="button" className="rr-btn rr-primary" onClick={() => void printLabel()}><RrIcon name="print" />Yazdır</button></>}>
    {printNotice}
    <div style={{ display: 'grid', placeItems: 'center' }}><div className="rr-rlabel"><div className="rr-hd"><div><small>{label.eyebrow}</small><h4>{label.title}</h4></div><b>{label.status}</b></div><div className="rr-mt">{label.fields.map(([name, value]) => <div key={name}><small>{name}</small><b>{value}</b></div>)}</div><div className="rr-bars" /><div className="rr-no">{label.barcodeValue}</div><ul>{label.products.length ? label.products.map(line => <li key={line.key}>{line.text}</li>) : <li>Ürün Ayrıntısı Yok</li>}</ul></div></div>
  </RrModal>
}
// The return's amounts as the marketplace wrote them for the returned lines (Trendyol and Hepsiburada: Satış, İndirim,
// Faturalanmış from the line's unit prices; Hepsiburada also its own refund amount), never calculated from the order's totals. An amount the marketplace did not write reads "—".
type ReturnAmountRow = { label: string; value: number | null; pay?: boolean }
const RETURN_AMOUNT_UNKNOWN = 'Pazaryeri iade tutarını bildirmedi.'
function returnAmountRows(amounts: ReturnAmounts | null | undefined): ReturnAmountRow[] {
  const sale = amounts?.saleAmount ?? null
  const discount = amounts?.discountAmount ?? null
  const invoiced = amounts?.invoicedAmount ?? null
  const refund = amounts?.refundAmount ?? null
  if (sale === null && discount === null && invoiced === null) return [{ label: 'İade Tutarı', value: refund, pay: true }]
  const rows: ReturnAmountRow[] = [{ label: 'Satış Tutarı', value: sale }, { label: 'İndirim Tutarı', value: discount }, { label: 'Faturalanmış Tutar', value: invoiced, pay: true }]
  return refund === null ? rows : [...rows, { label: 'İade Tutarı', value: refund, pay: true }]
}
// The unit price the marketplace sold the returned item at (as Trendyol shows it), else the line's stored unit price.
function returnUnitPrice(unitPrice: number, amounts: ReturnAmounts | null | undefined, quantity: number) {
  return amounts?.saleAmount != null && quantity > 0 ? amounts.saleAmount / quantity : unitPrice
}
function ReturnAmountValue({ value, money }: { value: number | null; money: (value: number) => string }) {
  return value === null ? <b className="rr-num rr-muted" title={RETURN_AMOUNT_UNKNOWN}>—</b> : <b className="rr-num">{money(value)}</b>
}
function ReturnAmountCells({ amounts, money }: { amounts: ReturnAmounts | null | undefined; money: (value: number) => string }) {
  return <>{returnAmountRows(amounts).map(row => <span key={row.label} className={`rr-m${row.pay ? ' rr-pay' : ''}`}><span>{row.label}</span><ReturnAmountValue value={row.value} money={money} /></span>)}</>
}
// Facts strip of the decision and detail popups.
function ReturnDetailFacts({ item, requestedAt, plain, money }: { item: ReturnClaim | ReturnDetail; requestedAt: string | null; plain?: boolean; money: (value: number) => string }) {
  const state = titleTr(statusLabel(item.status))
  const cargoIcon = cargoCarrier(item.cargoProviderName)?.iconUrl
  return <div className="rr-facts"><div><small>Durum</small>{plain ? <RrBadge label={state} /> : <b>{state}</b>}</div>{isExchangeRequest(item.customerRequest) && <div><small>Müşteri İsteği</small><ReturnRequestTag customerRequest={item.customerRequest} /></div>}{item.reasonText && <div className="rr-fact-wide"><small>İade Sebebi</small><b>{returnReasonPresentation(item).label}</b></div>}{(item.cargoTrackingNumber || item.cargoProviderName) && <div><small>Kargo</small>{cargoIcon ? <CargoLogoImg className="rr-cargo-img rr-fact-cargo" url={cargoIcon} alt={cargoLabel(item.cargoProviderName)} title={cargoLabel(item.cargoProviderName)} /> : item.cargoProviderName?.trim() && <b>{cargoLabel(item.cargoProviderName)}</b>}{item.cargoTrackingNumber && !isPazarama(item.platformCode) && <b className="rr-num rr-fact-track">{item.cargoTrackingNumber}</b>}</div>}{item.cargoTrackingNumber && isPazarama(item.platformCode) && <div title={PAZARAMA_RETURN_CODE_HINT}><small>{PAZARAMA_RETURN_CODE_LABEL}</small><b className="rr-num rr-fact-track">{item.cargoTrackingNumber}</b></div>}{returnAmountRows(item.returnAmounts).map(row => <div key={row.label}><small>{row.label}</small><ReturnAmountValue value={row.value} money={money} /></div>)}{requestedAt && <div><small>Talep Tarihi</small><b className="rr-num">{returnDateText(requestedAt)}</b></div>}{plain && item.approvedAt && <div><small>Onaylanma Tarihi</small><b className="rr-num">{returnDateText(item.approvedAt)}</b></div>}</div>
}
// A row of the İadeler list, drawn again only when its own inputs change (memo): a pick, a window or a poll that brought the
// A return held by a running bulk decision (owner, 17 Dec 2026): it takes no second decision until the run has its result.
const QUEUED_NOTE = 'Bu iade arka planda çalışan bir toplu kararda sırada; sonucu bildirimlere gelecek.'
// same returns leaves the other rows as they are (26 Nov 2026). selectable: the claim takes part in the bulk decision;
// onToggle and onNotice never change (useStableHandlers).
const ReturnReferenceRow = memo(function ReturnReferenceRow({ item, order, onNotice, selectable = false, selected = false, onToggle, selectColumn, noBuyer, queued = false }: { item: ReturnClaim; order: Order | null; onNotice?: ReturnNoticeHandler; selectable?: boolean; selected?: boolean; onToggle?: (id: string) => void; selectColumn?: boolean; noBuyer?: boolean; queued?: boolean }) {
  const [previewLine, setPreviewLine] = useState<OrderLine | null>(null)
  const [labelOpen, setLabelOpen] = useState(false)
  const [exchangeMark, setExchangeMark] = useState<boolean | null>(null)
  const lacksElevated = useLacksElevatedRole()
  const [copiedOrderNumber, setCopiedOrderNumber] = useState(false)
  const [dialogMode, setDialogMode] = useState<'DETAIL' | 'APPROVE' | 'REJECT' | null>(null)
  const [selectedReturnLineIds, setSelectedReturnLineIds] = useState<string[]>([])
  const rowRef = useRef<HTMLTableRowElement>(null)
  const detailQuery = useQuery({ queryKey: queryKeys.return(item.id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getReturnsById'>>(`/returns/${item.id}`, { signal }), enabled: dialogMode !== null, staleTime: 30_000 })
  const navigate = useNavigate()
  const lines = order?.lines?.length ? order.lines : item.lines ?? []
  const lineView = useProductLines(lines.length)
  const currency = order?.currency ?? item.currency
  const money = (value: number) => formatMoney(value, currency)
  const invoiceStatus = order?.invoiceStatus ?? item.invoiceStatus
  const orderShipment = order ? orderDisplayShipment(order) : null
  const rejected = returnGroup(item.status) === 'REJECTED'
  const hasOutboundShipment = rejected && Boolean(item.cargoTrackingNumber?.trim() || item.cargoTrackingLink?.trim())
  const pazaramaCode = isPazarama(item.platformCode)
  const trackingNumber = pazaramaCode ? item.cargoTrackingNumber : rejected ? item.cargoTrackingNumber : item.cargoTrackingNumber ?? orderShipment?.cargoTrackingNumber ?? item.orderCargoTrackingNumber
  const cargoProvider = rejected ? item.cargoProviderName : item.cargoProviderName ?? orderShipment?.cargoProviderName ?? item.orderCargoProviderName
  const canTrackReturn = !pazaramaCode && Boolean(item.cargoTrackingLink && /^https:\/\//i.test(item.cargoTrackingLink))
  const canTrackOrder = !rejected && Boolean(orderShipment?.id && trackingNumber?.trim())
  const detailItem = detailQuery.data ?? item
  // Drawn only once the claim is read; GET /returns/{id} always sends its lines (CONTRACT: declared nullable).
  const detailLines = detailQuery.data?.lines ?? []
  const detailCurrency = detailItem.currency ?? currency
  const detailMoney = (value: number) => formatMoney(value, detailCurrency)
  const reasonPresentation = returnReasonPresentation(item)
  const sellerFault = isSellerFaultReturn(item, reasonPresentation.label)
  const decisionAvailable = detailQuery.data?.allowedActions.some(value => value === 'APPROVE' || value === 'REJECT') === true
  const marketplaceName = returnPlatformName(detailItem.platformCode)
  // Approvals use the product-selection dialog; Hepsiburada adds its refund/change choice, and its pre-approval review keeps the older flow.
  const approveIsHepsiburada = detailItem.platformCode?.toUpperCase() === 'HEPSIBURADA'
  const useApproveDialog = !approveIsHepsiburada || detailItem.rawStatus.replace(/[_-]/gu, '').toUpperCase() !== 'AWAITINGPREAPPROVAL'
  const approveRows: ReturnApproveRow[] = (detailQuery.data?.lines ?? []).filter(isActionableReturnLine).map(line => ({ id: line.id, orderLineId: line.orderLineId, title: line.title, imageUrl: line.imageUrl, fallbackImageUrl: line.fallbackImageUrl ?? null, quantity: line.remainingQuantity > 0 ? line.remainingQuantity : line.quantity, sku: line.sku, barcode: formatMarketplaceBarcode(detailItem.platformCode, line.barcode) ?? line.barcode, color: returnLineFieldValue(line, ['renk', 'color'], 'color') ?? null, size: returnLineFieldValue(line, ['beden', 'size'], 'size') ?? null, modelCode: line.modelCode ?? null, hasInventoryMapping: line.hasInventoryMapping }))
  const actionRequired = returnGroup(item.status) === 'ACTION_REQUIRED'
  const approvalBlocked = isPanelApprovalBlocked(item)
  const urgentDeadline = isUrgentReturnDeadline(item.actionDueAt)
  const activeCountdown = shouldShowReturnCountdown(actionRequired || hasOutboundShipment, item.actionDueAt)
  const canPrint = canPrintReturnLabel(item.status, hasOutboundShipment)
  const [ringTone, ringProgress] = returnRingTone(item.status)
  const customer = order?.customerName ?? item.customerName
  const selectActionableLines = useEffectEvent(() => {
    if (!dialogMode || !detailQuery.data) return
    setSelectedReturnLineIds(detailQuery.data.lines?.filter(isActionableReturnLine).map(line => line.id) ?? [])
  })
  useEffect(() => selectActionableLines(), [dialogMode, detailQuery.data?.id])
  // Each unit price sits level with its product line (desktop table only).
  useLayoutEffect(() => {
    const row = rowRef.current
    return row ? observeUnitPriceAlignment(row) : undefined
  }, [lines.length, noBuyer])
  function toggleReturnLine(lineId: string) { setSelectedReturnLineIds(current => current.includes(lineId) ? current.filter(id => id !== lineId) : [...current, lineId]) }
  async function copyReturnOrderNumber() { try { if (!await copyText(item.orderNumber)) throw new Error('copy'); setCopiedOrderNumber(true); window.setTimeout(() => setCopiedOrderNumber(false), 1400) } catch { setCopiedOrderNumber(false) } }
  const menuItems: Array<[ 'check' | 'close' | 'open' | 'print', string, () => void, string?, boolean?, string?] | 'hr'> = actionRequired
    ? [queued ? ['check', 'Toplu Kararda Sırada', () => {}, '', true, QUEUED_NOTE] : approvalBlocked ? ['check', 'Değişim Trendyol Panelinde', () => {}, '', true, TRENDYOL_EXCHANGE_NOTE] : ['check', 'İadeyi Onayla', () => setDialogMode('APPROVE')], ['close', 'İade Ret Talebi', () => setDialogMode('REJECT'), 'rr-danger', queued, queued ? QUEUED_NOTE : undefined], 'hr', ['open', 'Detaylı Bilgi', () => setDialogMode('DETAIL')], ['print', 'İade Etiketi Yazdır', () => setLabelOpen(true), '', !canPrint]]
    : canPrint ? [['print', 'İade Etiketi Yazdır', () => setLabelOpen(true)], 'hr', ['open', 'Detaylı Bilgi', () => setDialogMode('DETAIL')]]
    : [['open', 'Detaylı Bilgi', () => setDialogMode('DETAIL')], 'hr', ['print', 'İade Etiketi Yazdır', () => setLabelOpen(true), '', true]]
  // Owner, 18 Nov 2026: the panel-only "Değişim Onaylandı" mark of a Trendyol exchange request Trendyol answered Rejected (owners and admins).
  const exchangeEntry: [ 'check' | 'close', string, () => void ] | null = lacksElevated ? null : item.exchangeMarkAvailable ? ['check', 'Değişim Onaylandı Olarak İşaretle', () => setExchangeMark(true)] : item.exchangeMarkedByOwner ? ['close', 'İşareti Kaldır', () => setExchangeMark(false)] : null
  const menu = exchangeEntry ? [exchangeEntry, 'hr' as const, ...menuItems] : menuItems
  const cargoIcon = cargoCarrier(cargoProvider)?.iconUrl
  const reasonNote = returnReasonSummary(item)?.note ?? null
  const closeDialog = () => setDialogMode(null)
  const statusRing = <RrRing tone={ringTone} progress={ringProgress} label={item.exchangeApproved ? EXCHANGE_APPROVED_LABEL : titleTr(statusLabel(item.status))} detail={activeCountdown ? shortRemaining(returnRemaining(item.actionDueAt)) : orderPartiallyApproved(item) ? 'Sipariş: Kısmen Onaylandı' : undefined} detailClass={activeCountdown && urgentDeadline ? 'crit' : undefined} detailTitle={activeCountdown ? `${trendyolAutoAccept(item) ? 'Trendyol otomatik onayına kalan süre: ' : ''}${returnRemaining(item.actionDueAt)}${item.actionDueAtEstimated ? ' (tahmini)' : ''}` : undefined} />
  return <><tr ref={rowRef} className={[selectable && selected ? 'rr-sel' : '', urgentDeadline && actionRequired ? 'rr-due' : ''].filter(Boolean).join(' ') || undefined}>
    <td className="rr-wide"><div className="rr-ordercell">{selectColumn && (selectable ? <input type="checkbox" className="rr-cb" checked={selected} onChange={() => onToggle?.(item.id)} aria-label={`${displayOrderNumber(item.orderNumber)} iadesini toplu onaya dahil et`} /> : queued ? <input type="checkbox" className="rr-cb" disabled title={QUEUED_NOTE} aria-label={`${displayOrderNumber(item.orderNumber)}: ${QUEUED_NOTE}`} /> : approvalBlocked && actionRequired ? <input type="checkbox" className="rr-cb" disabled title={TRENDYOL_EXCHANGE_NOTE} aria-label={`${displayOrderNumber(item.orderNumber)}: ${TRENDYOL_EXCHANGE_NOTE}`} /> : <span style={{ width: 16, flex: 'none' }} />)}<div><RrWordmark code={item.platformCode} name={item.platformDisplayName || returnPlatformName(item.platformCode)} /><span className={`rr-on-no${urgentDeadline && actionRequired ? ' rr-crit' : ''}${displayOrderNumber(item.orderNumber).length > 16 ? ' rr-on-long' : ''}`}>{displayOrderNumber(item.orderNumber)}<button type="button" className="rr-icon-btn" title={copiedOrderNumber ? 'Kopyalandı' : 'Kopyala'} aria-label={copiedOrderNumber ? `Sipariş numarası ${item.orderNumber} kopyalandı` : `Sipariş numarası ${item.orderNumber} kopyala`} onClick={() => void copyReturnOrderNumber()}><RrIcon name={copiedOrderNumber ? 'check' : 'copy'} size={14} /></button><ReturnRequestTag customerRequest={item.customerRequest} /></span>{noBuyer && <small className="rr-buyer-inline"><b>Alıcı:</b> {customer}</small>}<small className="rr-num"><b>Sipariş Tarihi:</b> {returnDateText(order?.orderedAt ?? item.orderedAt)}</small>{!isVirtualPackage(orderShipment?.externalPackageId ?? item.packageNumber) && <small className="rr-num"><b>Paket No:</b> {formatPackageLabel(orderShipment?.externalPackageId ?? item.packageNumber) ?? '—'}</small>}</div></div></td>
    {!noBuyer && <td className="rr-mid" data-l="Alıcı"><div className="rr-cust"><b title={personName(customer)}>{personName(customer).replace(/-/g, '‑')}</b></div></td>}
    <td className="rr-wide" data-l="Bilgiler"><div className="rr-plines">{lines.length ? lines.slice(0, lineView.limit).map(line => { const imageUrl = line.imageUrl ?? item.primaryImageUrl; const quantity = productLineQuantity(line); const facts = returnLineFacts(item.platformCode, line); return <div className="rr-pline" key={line.id}><RrThumb src={imageUrl} fallbackSrc={line.fallbackImageUrl} quantity={quantity} alt={line.title} onOpen={() => setPreviewLine(line)} /><div><b title={line.title}><ProductTitleLink platformCode={item.platformCode} line={line} /></b><small className="rr-card-only"><span>Birim Fiyatı:</span> <b className="rr-num">{money(line.unitPrice)}</b></small>{facts.map(([label, value]) => <small key={label} title={`${label}: ${value}`}><span>{label}:</span> <b className="rr-num">{value}</b></small>)}</div></div> }) : <div className="rr-pline"><RrThumb src={item.primaryImageUrl} alt={`${item.productCount} ürün`} /><div><b>{item.productCount} ürün</b><small><span>Barkod:</span> <b className="rr-num">{formatMarketplaceBarcode(item.platformCode, item.primaryBarcode) ?? '—'}</b></small></div></div>}</div>{lineView.phone && lineView.hiddenOnPhone > 0 && <button type="button" className="rr-btn rr-link rr-more-lines" aria-expanded={lineView.expanded} onClick={lineView.toggleExpanded}>{lineView.expanded ? 'Daha Az Göster' : `${lineView.hiddenOnPhone} Ürün Daha`}</button>}</td>
    <td className="rr-mid rr-price-col" data-l="Birim Fiyat"><div className="rr-prices">{lines.length ? lines.slice(0, lineView.limit).map(line => { const quantity = productLineQuantity(line); return <div className="rr-pr" key={line.id}><b className="rr-num">{money(returnUnitPrice(line.unitPrice, line.returnAmounts, quantity))}</b>{quantity > 1 && <small>{quantity} adet</small>}</div> }) : <div className="rr-pr"><b className="rr-num">{money(item.orderAmount)}</b></div>}</div></td>
    <td className="rr-mid" data-l="Kargo"><div className="rr-cargocell">{cargoIcon ? <CargoLogoImg className="rr-cargo-img" url={cargoIcon} alt={cargoLabel(cargoProvider)} title={cargoLabel(cargoProvider)} /> : <span className="rr-muted">{cargoProvider?.trim() ? cargoLabel(cargoProvider) : 'Kargo bilgisi bekleniyor'}</span>}{pazaramaCode && <small className="rr-cargo-lbl">{PAZARAMA_RETURN_CODE_LABEL}</small>}<small className="rr-num" title={pazaramaCode ? PAZARAMA_RETURN_CODE_HINT : undefined}>{trackingNumber?.trim() || '—'}</small>{canTrackReturn ? <a className="rr-btn rr-link" style={{ fontSize: 12 }} href={item.cargoTrackingLink!} target="_blank" rel="noopener noreferrer">Kargo Takip <RrIcon name="open" /></a> : canTrackOrder && orderShipment && <button type="button" className="rr-btn rr-link" style={{ fontSize: 12 }} onClick={() => navigate(`/shipments/${orderShipment.id}`)}>Paket Detayı <RrIcon name="open" /></button>}</div></td>
    <td data-l="Fatura"><div className="rr-invcell"><ReturnAmountCells amounts={item.returnAmounts} money={money} /><ReturnInvoiceRing status={invoiceStatus} isMicroExport={item.isMicroExport} /></div></td>
    <td data-l="İade Sebebi"><div className="rr-reasoncell"><b className={sellerFault ? 'rr-fault' : undefined} title={sellerFault ? `${reasonPresentation.label}: satıcı kaynaklı iade, iade masrafları satıcıya yansıtılır.` : reasonPresentation.label}>{reasonPresentation.label}</b>{reasonNote && <small title={reasonNote[1]}><strong>{reasonNote[0]}:</strong> {reasonNote[1]}</small>}</div></td>
    <td className="rr-mid" data-l="Durum">{statusRing}</td>
    <td className="rr-mid" data-l="İşlemler"><div className="rr-actcell"><RrAnchor className="rr-dropdown" trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="menu" aria-expanded={open} onClick={toggle}><span>İşlemler</span><RrIcon name="chev" /></button>}>{close => <div className="rr-menu" role="menu" aria-label={`${displayOrderNumber(item.orderNumber)} iade işlemleri`}>{menu.map((entry, index) => entry === 'hr' ? <hr key={`hr-${index}`} /> : <button key={entry[1]} data-write={entry[0] === 'open' ? undefined : true} type="button" role="menuitem" className={entry[3] || undefined} disabled={entry[4]} title={entry[4] ? entry[5] ?? 'Bu iade için etiket henüz oluşmadı.' : undefined} onClick={() => { close(); entry[2]() }}><RrIcon name={entry[0]} />{entry[1]}</button>)}</div>}</RrAnchor><button type="button" className="rr-btn rr-link" onClick={() => setDialogMode('DETAIL')}>Detayları Aç <RrIcon name="open" /></button></div></td>
  </tr>
    {previewLine && <ReturnImagePreview title={previewLine.title} imageUrl={previewLine.imageUrl ?? item.primaryImageUrl} fallbackUrl={previewLine.fallbackImageUrl} facts={returnLineFacts(item.platformCode, previewLine)} onClose={() => setPreviewLine(null)} />}
    {labelOpen && <ReturnLabelPreview item={item} lines={lines} onClose={() => setLabelOpen(false)} />}
    {exchangeMark !== null && <ReturnExchangeMarkDialog item={{ id: item.id, version: item.version, orderNumber: displayOrderNumber(item.orderNumber) }} marked={exchangeMark} onClose={() => setExchangeMark(null)} onDone={(message, kind) => notifyReturn(onNotice, message, kind)} />}
    {dialogMode === 'APPROVE' && useApproveDialog && <ReturnApproveDialog open claimId={item.id} version={detailItem.version} marketplaceName={marketplaceName} order={{ connectionId: item.connectionId ?? null, platformCode: detailItem.platformCode ?? item.platformCode, platformName: marketplaceName, orderNumber: displayOrderNumber(detailItem.orderNumber), customer: detailItem.customerName, orderedAt: detailItem.orderedAt, packageNumber: item.packageNumber, claimCode: item.externalClaimId, reason: reasonPresentation.label }} rows={approveRows} wholeClaim={detailQuery.data?.wholeClaimDecision === true} finalizedWithChoice={approveIsHepsiburada} customerRequest={detailItem.customerRequest ?? item.customerRequest ?? null} loading={detailQuery.isLoading} error={detailQuery.isError ? detailQuery.error : null} onClose={closeDialog} onDone={(message, kind, details, target, title) => notifyReturn(onNotice, message, kind, details, target?.href.startsWith('/integrations') ? target : undefined, { ...returnNotificationContext(detailItem), record: title ? true : undefined, title: title ?? (kind === 'error' ? 'İade Kabul Kararı İletilemedi' : 'İade Kabul Kararı İletildi'), operation: 'İade kabul kararı' })} />}
    {dialogMode && !(dialogMode === 'APPROVE' && useApproveDialog) && <RrModal crumb={`${marketplaceName} İade`} title={dialogMode === 'APPROVE' ? 'İade Onayı' : dialogMode === 'REJECT' ? 'İade Ret Talebi' : 'Detaylı Bilgi'} desc={`Sipariş ${displayOrderNumber(detailItem.orderNumber)}, ${detailItem.customerName}`} size="lg" onClose={closeDialog} foot={<><span className="rr-note" /><button type="button" className="rr-btn" onClick={closeDialog}>Kapat</button></>}>
      {detailQuery.isLoading ? <RrLoading text="İade detayları yükleniyor…" /> : detailQuery.isError || !detailQuery.data ? <RrError error={detailQuery.error} onRetry={() => void detailQuery.refetch()} /> : <>
        <ReturnDetailFacts item={detailItem} requestedAt={item.requestedAt} plain={dialogMode === 'DETAIL'} money={detailMoney} />
        <div className="rr-h3">Ürünler</div>
        {dialogMode === 'DETAIL' ? detailLines.map(line => {
          const approvedAt = returnLineFieldValue(line, ['onaylanma', 'approved'], 'approvedAt') ?? detailItem.approvedAt
          const systemNote = returnLineFieldValue(line, ['sistem notu', 'system'], 'systemNote')
          const reasonText = returnLineFieldValue(line, ['sebep', 'reason'], 'reasonText') ?? detailItem.reasonText
          const sellerDescription = returnLineFieldValue(line, ['satıcı açıklaması', 'seller'], 'sellerDescription')
          // Trendyol's settlement of the line (acceptDetail, note, resolved, acceptedBySeller) fills these rows when nothing else does.
          const settlement = line
          const platformReason = returnLineFieldValue(line, ['trendyol onay nedeni', 'approval reason'], 'platformApprovalReason') ?? acceptDetailText(settlement.acceptDetail)
          const platformDescription = returnLineFieldValue(line, ['trendyol açıklaması', 'platform description'], 'platformDescription') ?? (settlement.marketplaceNote?.trim() || null)
          const disputeState = settlement.resolved == null ? null : settlement.resolved ? 'Çözüldü' : 'Çözülmedi'
          const sellerAccepted = settlement.acceptedBySeller == null ? null : settlement.acceptedBySeller ? 'Evet' : 'Hayır'
          const fields: Array<[string, string, string?]> = [['Onaylanma Tarihi', approvedAt ? returnDateText(approvedAt) : '-', approvedAt ? undefined : 'rr-empty'], ['Sistem Notu', systemNote ?? '-', systemNote ? 'rr-sys' : 'rr-empty'], ['Sebep', reasonText ?? '-', reasonText ? undefined : 'rr-empty'], ['Satıcı Açıklaması', sellerDescription ?? '-', sellerDescription ? undefined : 'rr-empty'], [`${marketplaceName} Onay Nedeni`, platformReason ?? '-', platformReason ? undefined : 'rr-empty'], [`${marketplaceName} Açıklaması`, platformDescription ?? '-', platformDescription ? undefined : 'rr-empty'], ...(detailItem.platformCode === 'TRENDYOL' ? [['İhtilaf Durumu', disputeState ?? '-', disputeState ? undefined : 'rr-empty'], ['Satıcı Onayı', sellerAccepted ?? '-', sellerAccepted ? undefined : 'rr-empty']] as Array<[string, string, string?]> : [])]
          return <article className="rr-refline" key={line.id}><div className="rr-rh"><RrThumb src={line.imageUrl} fallbackSrc={line.fallbackImageUrl} quantity={productLineQuantity(line)} large alt={line.title} /><div><b>{line.title}<button type="button" className="rr-icon-btn" title="Ürün adını kopyala" aria-label="Ürün adını kopyala" onClick={() => { void navigator.clipboard?.writeText(line.title).catch(() => undefined) }}><RrIcon name="copy" /></button></b><ReturnFactLines facts={returnLineFacts(detailItem.platformCode, line)} /></div></div><dl className="rr-kv">{fields.map(([label, value, className]) => <Fragment key={label}><dt>{label}</dt><dd className={className}>{value}</dd></Fragment>)}</dl></article>
        }) : <div className="rr-pcards">{detailLines.map(line => {
          const selectable = decisionAvailable
          const selected = selectedReturnLineIds.includes(line.id)
          const facts = returnLineFacts(detailItem.platformCode, line)
          const ordered = ['Barkod', 'Stok Kodu', 'Renk', 'Beden', 'Model Kodu'].map(label => facts.find(fact => fact[0] === label)).filter((fact): fact is [string, string] => Boolean(fact))
          const reason = returnLineFieldValue(line, ['sebep', 'reason'], 'reasonText') ?? detailItem.reasonText
          // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions -- the whole card is a mouse target; the checkbox inside is the keyboard control
          return <article className={`rr-pcard${selectable && selected ? ' rr-on' : ''}`} key={line.id} onClick={selectable ? event => { if (!(event.target as Element).closest('.rr-cklabel')) toggleReturnLine(line.id) } : undefined} onKeyDown={selectable ? event => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); toggleReturnLine(line.id) } } : undefined} role={selectable ? 'button' : undefined} tabIndex={selectable ? 0 : undefined} aria-pressed={selectable ? selected : undefined}><div className="rr-pc-h"><RrThumb src={line.imageUrl} fallbackSrc={line.fallbackImageUrl} quantity={line.quantity} large alt={line.title} /><span className="rr-ptext"><b>{line.title}</b><small>{line.quantity} adet, {detailMoney(returnUnitPrice(line.unitPrice, line.returnAmounts, line.quantity ?? 0))}{line.returnAmounts?.invoicedAmount != null && <>, Faturalanmış Tutar {detailMoney(line.returnAmounts.invoicedAmount)}</>}{line.returnAmounts?.refundAmount != null && <>, İade Tutarı {detailMoney(line.returnAmounts.refundAmount)}</>}</small></span>{selectable && <label className="rr-cklabel"><input type="checkbox" className="rr-cb" checked={selected} onChange={() => toggleReturnLine(line.id)} />İşleme Dahil</label>}</div><dl className="rr-pairs">{ordered.map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}{reason && <div><dt>Sebep</dt><dd>{reason}</dd></div>}</dl></article>
        })}</div>}
        {dialogMode === 'DETAIL' && detailItem.platformCode === 'TRENDYOL' && <ReturnMarketplaceHistory returnId={detailItem.id} lines={detailLines} showSettlement={false} />}
        {dialogMode === 'DETAIL' ? <ReturnInlineActions item={detailQuery.data} onNotice={onNotice} /> : <ReturnDecisionActions item={detailQuery.data} selectedLineIds={selectedReturnLineIds} onSelectedLineIdsChange={setSelectedReturnLineIds} onNotice={onNotice} onComplete={closeDialog} initialAction={dialogMode} showActionPicker={false} />}
      </>}
    </RrModal>}
  </>
})
function returnPlatformStatusText(rawStatus: string | null | undefined, marketplaceName: string) {
  if (!rawStatus) return ''
  const normalized = rawStatus.trim().toUpperCase().replace(/[\s-]+/g, '_').replace(/[^A-Z0-9_]/g, '')
  const known: Record<string, string> = {
    WAITINGFRAUDCHECK: `${marketplaceName} incelemesi bekleniyor`,
    WAITING_FRAUD_CHECK: `${marketplaceName} incelemesi bekleniyor`,
    WAITING_APPROVAL: `${marketplaceName} onayı bekleniyor`,
    APPROVED: `${marketplaceName} tarafından onaylandı`,
    REJECTED: `${marketplaceName} tarafından reddedildi`,
  }
  return known[normalized] ?? statusLabel(rawStatus)
}
type ReturnNoticeHandler = (message: string, kind?: ReturnNoticeKind) => void
function returnPlatformStatusKind(rawStatus: string | null | undefined): ReturnNoticeKind {
  if (!rawStatus) return 'success'
  const normalized = rawStatus.trim().toUpperCase().replace(/[\s-]+/g, '_').replace(/[^A-Z0-9_]/g, '')
  if (/(WAITING|PENDING|PROCESS|FRAUD|REVIEW|APPROVAL)/u.test(normalized)) return 'info'
  if (/(REJECT|DECLIN|FAIL|ERROR)/u.test(normalized)) return 'error'
  if (/(APPROV|ACCEPT|COMPLETE|SUCCESS)/u.test(normalized)) return 'success'
  return 'info'
}
function notifyReturn(onNotice: ReturnNoticeHandler | undefined, message: string, kind: ReturnNoticeKind = 'info', details?: NotificationDetail[], target?: NotificationTarget | null, context?: NotificationContext) {
  appendNotification({ ...context, message, kind, target, details })
  onNotice?.(message, kind)
}
// The return a notice is about: its claim and order number (opening the return), its marketplace and store.
// A list row names its store; a claim read alone (GET /returns/{id}) does not, and its notice then goes without it.
function returnNotificationContext(item: Pick<ReturnDetail, 'id' | 'orderNumber' | 'externalClaimId' | 'platformCode'> & Partial<Pick<ReturnClaim, 'connectionId' | 'platformDisplayName'>>): NotificationContext {
  const claim = item.externalClaimId?.trim()
  return { platformCode: item.platformCode, connectionId: item.connectionId ?? undefined, storeName: item.platformDisplayName || undefined, subject: { kind: 'return', id: item.id, label: `${displayOrderNumber(item.orderNumber)}${claim ? `, Talep ${claim}` : ''}`, href: notificationLinks.return(item.id) } }
}
function ReturnReceiptButton({ item, onNotice }: { item: ReturnDetail; onNotice?: ReturnNoticeHandler }) {
  const client = useQueryClient()
  const receive = useMutation({
    mutationFn: () => hubApi(`/returns/${item.id}/received`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` } }),
    onSuccess: async () => {
      notifyReturn(onNotice, 'İade paketi teslim alındı. Onay veya ret işlemleri açıldı.', 'success', undefined, undefined, { ...returnNotificationContext(item), title: 'İade Paketi Teslim Alındı', operation: 'İade teslim alma' })
      await client.invalidateQueries({ queryKey: queryKeys.return(item.id) })
      await client.invalidateQueries({ queryKey: queryKeys.returns() })
    },
    onError: error => { const failure = notificationError(error, 'İade teslim alındı olarak işaretlenemedi.'); notifyReturn(onNotice, failure.message, 'error', undefined, undefined, { ...returnNotificationContext(item), title: 'İade Teslim Alınamadı', operation: 'İade teslim alma', code: failure.code }) }
  })
  if (!item.allowedActions.includes('RECEIVE')) return null
  return <section className="rr-dsec"><header><div className="rr-h3">Kargo Teslimi<TitleHint label="Kargo Teslimi">İade paketi elinize ulaştıysa teslim aldığınızı işaretleyin; ardından aynı pencereden onay veya ret kararı verebilirsiniz.</TitleHint></div></header><div><button data-write type="button" className="rr-btn" disabled={receive.isPending} onClick={() => receive.mutate()}><RrIcon name="box" />{receive.isPending ? 'Kaydediliyor…' : 'Teslim Aldım'}</button></div></section>
}
type ReturnDecisionDraft = { action: 'APPROVE' | 'REJECT' | 'PREAPPROVAL_CONFIRM'; reasonCode: string | null; explanation: string | null; evidenceAssetIds: string[]; returnLineIds: string[]; reasonLabel: string | null; finalizedWith: FinalizedWith | null; returnShipment: { shipmentCompanyId: string; trackingNumber: string; companyName: string } | null }
type ReturnDecisionActionsProps = { item: ReturnDetail; onNotice?: ReturnNoticeHandler; onComplete?: () => void; selectedLineIds?: string[]; onSelectedLineIdsChange?: (ids: string[]) => void; initialAction?: ReturnDecisionDraft['action']; showActionPicker?: boolean }
// The decision last sent for this return whose outcome the marketplace never confirmed: the buttons are open again, so the
// return says it before another decision goes.
function UnresolvedDecisionNote({ item }: { item: ReturnDetail }) {
  if (!item.unresolvedDecision) return null
  const marketplaceName = returnPlatformName(item.platformCode)
  const { action, sentAt } = item.unresolvedDecision
  const decision = action === 'APPROVE' ? 'onay' : action === 'REJECT' ? 'ret' : 'inceleme için geri gönderim'
  return <div className="rr-callout rr-warn" role="status">
    <RrIcon name="alert" />
    <span><b>Önceki Karar Doğrulanamadı.</b> {returnDateText(sentAt)} tarihinde gönderilen {decision} kararının sonucu {marketplaceName}’dan doğrulanamadı; işlenmiş olabilir.
      {' '}Yeni karar göndermeden önce {marketplaceName} panelinden kontrol edin.</span>
  </div>
}
function ReturnDecisionActions({ item, onNotice, onComplete, selectedLineIds: controlledSelectedLineIds, onSelectedLineIdsChange, initialAction, showActionPicker = true }: ReturnDecisionActionsProps) {
  const client = useQueryClient(); const lines = (item.lines ?? []).filter(isActionableReturnLine); const isHepsiburada = item.platformCode?.toUpperCase() === 'HEPSIBURADA'; const isAwaitingPreApproval = isHepsiburada && item.rawStatus.replace(/[_-]/gu, '').toUpperCase() === 'AWAITINGPREAPPROVAL'; const [action, setAction] = useState<ReturnDecisionDraft['action']>(() => initialAction ?? (isAwaitingPreApproval ? 'PREAPPROVAL_CONFIRM' : 'APPROVE')); const [reasonId, setReasonId] = useState(''); const [finalizedWith, setFinalizedWith] = useState<FinalizedWith | ''>(() => finalizedWithFor(item.customerRequest)); const [evidence, setEvidence] = useState<Array<{ id: string; name: string }>>([]); const [uploading, setUploading] = useState(0); const [localSelectedLineIds, setLocalSelectedLineIds] = useState<string[]>(() => lines.map(line => line.id)); const [confirmation, setConfirmation] = useState<ReturnDecisionDraft | null>(null); const isControlled = controlledSelectedLineIds !== undefined; const wholeClaim = item.wholeClaimDecision === true; const [shipmentCompanyId, setShipmentCompanyId] = useState(''); const [trackingNumber, setTrackingNumber] = useState(''); const selectedLineIds = controlledSelectedLineIds ?? localSelectedLineIds; const updateSelectedLineIds = onSelectedLineIdsChange ?? setLocalSelectedLineIds; const externalWritesDisabled = item.externalWritesEnabled !== true
  const marketplaceName = returnPlatformName(item.platformCode)
  const fileInput = useRef<HTMLInputElement>(null)
  const resetDecision = useEffectEvent(() => { if (!isControlled) setLocalSelectedLineIds(lines.map(line => line.id)); setConfirmation(null); setShipmentCompanyId(''); setTrackingNumber(''); setFinalizedWith(finalizedWithFor(item.customerRequest)); setAction(initialAction ?? (isAwaitingPreApproval ? 'PREAPPROVAL_CONFIRM' : 'APPROVE')) })
  useEffect(() => resetDecision(), [item.id, item.version, item.lines, item.customerRequest, isControlled, isAwaitingPreApproval, initialAction])
  const reasons = useQuery({ queryKey: queryKeys.returnReasons(item.id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getReturnsByIdRejectionReasons'>>(`/returns/${item.id}/rejection-reasons`, { signal }), enabled: item.allowedActions.includes('REJECT'), retry: false })
  // N11: a denial (other than reason 41) names the shipment of the product back to the buyer; CAMPAIGN is never offered.
  const needsReturnShipment = action === 'REJECT' && item.rejectNeedsReturnShipment === true && reasonId !== '' && reasonId !== n11ProductNotReceivedReasonId
  const shipmentCompanies = useQuery({ ...returnShipmentCompaniesQuery(item.id), enabled: action === 'REJECT' && item.rejectNeedsReturnShipment === true, retry: false, staleTime: 60 * 60_000 })
  const decision = useMutation({
    mutationFn: (payload: ReturnDecisionDraft) => hubApi<ApiAnswer<'postReturnsByIdActions'>>(`/returns/${item.id}/actions`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey(), 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ action: payload.action, reasonCode: payload.reasonCode, explanation: payload.explanation, evidenceAssetIds: payload.evidenceAssetIds, returnLineIds: payload.returnLineIds, finalizedWith: payload.finalizedWith, returnShipment: payload.returnShipment ? { shipmentCompanyId: payload.returnShipment.shipmentCompanyId, trackingNumber: payload.returnShipment.trackingNumber } : null }) }),
    onSuccess: async (result, payload) => {
      setConfirmation(null)
      const response = result.rawStatus ? ` ${marketplaceName} durumu: ${returnPlatformStatusText(result.rawStatus, marketplaceName)}.` : ''
      const message = payload.action === 'PREAPPROVAL_CONFIRM'
        ? `${displayOrderNumber(item.orderNumber)} siparişi için inceleme geri gönderim talebi ${marketplaceName}’a iletildi.${response}`
        : result.status === 'APPROVED'
        ? `${displayOrderNumber(item.orderNumber)} siparişinin iade kabul kararı ${marketplaceName}’a iletildi.${response}`
        : result.status === 'REJECTED'
          ? `${displayOrderNumber(item.orderNumber)} siparişinin iade ret kararı ${marketplaceName}’a iletildi.${response}`
          : result.rawStatus
            ? `${displayOrderNumber(item.orderNumber)} siparişinin iade kararı ${marketplaceName}’a iletildi; sonuç henüz kesinleşmedi.${response}`
            : `${displayOrderNumber(item.orderNumber)} siparişinin iade kararı iletildi ancak ${marketplaceName}’dan yanıt alınamadı.`
      const kind = payload.action === 'PREAPPROVAL_CONFIRM' ? 'info' : result.status === 'REJECTED' ? 'error' : result.status === 'APPROVED' ? returnPlatformStatusKind(result.rawStatus) : 'info'
      const title = payload.action === 'PREAPPROVAL_CONFIRM' ? 'İnceleme Talebi İletildi' : result.status === 'APPROVED' ? 'İade Kabul Kararı İletildi' : result.status === 'REJECTED' ? 'İade Ret Kararı İletildi' : 'İade Kararı İletildi'
      notifyReturn(onNotice, message, kind, [{ label: 'Müşteri', value: item.customerName }, ...(result.rawStatus ? [{ label: `${marketplaceName} Durumu`, value: returnPlatformStatusText(result.rawStatus, marketplaceName) }] : [])], undefined, { ...returnNotificationContext(item), title, operation: 'İade kararı' })
      await client.invalidateQueries({ queryKey: queryKeys.return(item.id) })
      await client.invalidateQueries({ queryKey: queryKeys.returns() })
      onComplete?.()
    },
    onError: error => {
      const failure = notificationError(error, 'İade kararı başlatılamadı.')
      const reason = failure.message
      const open = openDecisionEnding(error)
      notifyReturn(onNotice, `${displayOrderNumber(item.orderNumber)} siparişinin iade kararı${open ?? ` ${marketplaceName}’a iletilemedi`}: ${reason}`, open ? 'info' : 'error', [{ label: 'Müşteri', value: item.customerName }, { label: 'Neden', value: reason, tone: open ? undefined : 'error' }], isExternalWriteMessage(reason) ? integrationNotificationTarget(null, marketplaceName) : undefined, { ...returnNotificationContext(item), title: titleTr(`İade kararı${open ?? ' iletilemedi'}`), record: open ? true : undefined, operation: 'İade kararı', code: failure.code })
      // The server reads the result itself and holds the return meanwhile: nothing is left to press here.
      if (open !== decisionVerifying) return
      setConfirmation(null)
      void client.invalidateQueries({ queryKey: queryKeys.return(item.id) })
      void client.invalidateQueries({ queryKey: queryKeys.returns() })
      onComplete?.()
    }
  })
  async function uploadFile(file: File) {
    if (!file.size) return
    const body = new FormData(); body.set('file', file)
    // The rejection waits for the files still on their way, or it would be sent without them.
    setUploading(count => count + 1)
    try { const asset = await hubApi<ApiAnswer<'postFilesReturnEvidence'>>('/files/return-evidence', { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() }, body }); setEvidence(files => files.some(kept => kept.id === asset.id) ? files : [...files, { id: asset.id, name: file.name }]); notifyReturn(onNotice, 'İade kanıtı güvenli depoya yüklendi.', 'success') } catch (error) { notifyReturn(onNotice, messageOf(error, 'Kanıt yüklenemedi.'), 'error') } finally { setUploading(count => count - 1) }
  }
  const decisionActions = item.allowedActions.filter(value => value === 'APPROVE' || value === 'REJECT' || value === 'PREAPPROVAL_CONFIRM')
  const decisionLabel = (value: string) => value === 'PREAPPROVAL_CONFIRM' ? 'İnceleme İçin Geri Gönder' : value === 'APPROVE' ? 'Onayla' : value === 'REJECT' ? 'Reddet' : titleTr(statusLabel(value))
  if (!decisionActions.length) return null
  if (initialAction && !decisionActions.includes(initialAction)) return <section className="rr-dsec"><header><div className="rr-h3">Bu İşlem Kullanılamıyor</div><p>İade durumu, {marketplaceName} tarafında bu kararın gönderilmesine izin vermiyor.</p></header></section>
  const selectedReason = reasons.data?.find(reason => reason.id === reasonId)
  function requestDecision(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (externalWritesDisabled) { notifyReturn(onNotice, 'Dış yazma kapalı olduğu için iade kararı gönderilemez.', 'error'); return }
    if (wholeClaim ? !lines.length : !selectedLineIds.length) { notifyReturn(onNotice, 'İşlem yapılacak en az bir ürün seçin.', 'error'); return }
    if (needsReturnShipment && (!shipmentCompanyId || !trackingNumber.trim())) { notifyReturn(onNotice, 'N11 reddi için geri gönderimin kargo firmasını ve takip numarasını girin.', 'error'); return }
    const data = new FormData(event.currentTarget)
    if (isHepsiburada && action === 'APPROVE' && !finalizedWith) { notifyReturn(onNotice, 'Hepsiburada talebi için Para İadesi veya Değişim seçin.', 'error'); return }
    setConfirmation({ action, reasonCode: action === 'REJECT' ? reasonId : null, explanation: action === 'REJECT' ? String(data.get('explanation') ?? '') : null, evidenceAssetIds: evidence.map(file => file.id), returnLineIds: wholeClaim ? lines.map(line => line.id) : [...selectedLineIds], reasonLabel: action === 'REJECT' ? selectedReason?.name ?? null : null, finalizedWith: isHepsiburada && action === 'APPROVE' && finalizedWith ? finalizedWith : null, returnShipment: needsReturnShipment ? { shipmentCompanyId, trackingNumber: trackingNumber.trim(), companyName: shipmentCompanies.data?.find(company => company.id === shipmentCompanyId)?.name ?? shipmentCompanyId } : null })
  }
  const selectedLines = wholeClaim ? lines : lines.filter(line => selectedLineIds.includes(line.id))
  const allLinesSelected = lines.length > 0 && selectedLineIds.length === lines.length
  const reject = action === 'REJECT'
  const submitLabel = reject ? 'Ret Kararını Gönder' : action === 'PREAPPROVAL_CONFIRM' ? 'İnceleme Talebi Oluştur' : 'İadeyi Onayla'
  const confirmKind = confirmation?.action === 'REJECT' ? 'reject' : confirmation?.action === 'PREAPPROVAL_CONFIRM' ? 'pre' : 'approve'
  const confirmExtra: Array<[string, string]> = !confirmation ? [] : confirmation.action === 'REJECT' ? [['Ret Nedeni', confirmation.reasonLabel ?? '—'], ['Açıklama', confirmation.explanation || '—'], ...(confirmation.returnShipment ? [['Geri Gönderim Kargosu', confirmation.returnShipment.companyName], ['Takip Numarası', confirmation.returnShipment.trackingNumber]] as Array<[string, string]> : [])] : confirmation.action === 'PREAPPROVAL_CONFIRM' ? [['İnceleme Nedeni', 'Ürün incelemesi']] : confirmation.finalizedWith ? [['Para İadesi / Değişim', finalizedWithLabels[confirmation.finalizedWith]]] : []
  return <section className="rr-dsec">
    <header><div className="rr-h3">İade İşlemi<TitleHint label="İade İşlemi">{isAwaitingPreApproval ? 'Ön onay talebinde iade, değişim, ret veya inceleme için geri gönderim kararını seçin.' : 'İade paketi kontrol edildikten sonra kabul veya ret kararını buradan gönderin.'} Birden fazla ürün varsa işlenecekleri kartlara tıklayarak seçin; karar göndermeden önce özet penceresinde onaylarsınız.</TitleHint></div></header>
    <UnresolvedDecisionNote item={item} />
    {externalWritesDisabled && <div className="rr-callout rr-warn" role="status"><RrIcon name="alert" /><span><b>Dış Yazma Kapalı.</b> Bu iade için onay veya ret gönderilemez.</span></div>}
    {isControlled && <div className="rr-selnote"><strong>{selectedLineIds.length} / {lines.length} ürün seçildi</strong></div>}
    {!isControlled && lines.length > 1 && !wholeClaim && <div className="rr-selnote"><label className="rr-cklabel"><input type="checkbox" className="rr-cb" checked={allLinesSelected} onChange={event => updateSelectedLineIds(event.target.checked ? lines.map(line => line.id) : [])} /><strong>{selectedLineIds.length} / {lines.length} ürün seçildi</strong></label>{lines.map(line => <label key={line.id} className="rr-cklabel"><input type="checkbox" className="rr-cb" checked={selectedLineIds.includes(line.id)} onChange={event => updateSelectedLineIds(event.target.checked ? [...selectedLineIds, line.id] : selectedLineIds.filter(id => id !== line.id))} />{line.title}, {line.quantity.toLocaleString('tr-TR')} adet</label>)}</div>}
    <form style={{ display: 'contents' }} onSubmit={requestDecision}>
      <div className="rr-dgrid">
        {showActionPicker ? <label className="rr-fld"><small>Karar</small><PanelSelect ariaLabel="Karar" value={action} onChange={next => { setAction(next as ReturnDecisionDraft['action']); setReasonId(''); setFinalizedWith(finalizedWithFor(item.customerRequest)); setEvidence([]) }} options={decisionActions.map(value => ({ value, label: decisionLabel(value) }))} /></label> : <div className="rr-fld"><small>İşlem</small><b>{reject ? 'İade Ret Talebi' : action === 'PREAPPROVAL_CONFIRM' ? 'İnceleme İçin Geri Gönder' : 'İadeyi Onayla'}</b></div>}
        {isHepsiburada && action === 'APPROVE' && <ReturnFinalizedWithChoice value={finalizedWith} customerRequest={item.customerRequest} onChange={setFinalizedWith} />}
        {reject && <><label className="rr-fld"><small>{marketplaceName} Ret Nedeni</small><PanelSelect ariaLabel={`${marketplaceName} Ret Nedeni`} value={reasonId} onChange={next => { setReasonId(next); setShipmentCompanyId(''); setTrackingNumber('') }} disabled={reasons.isLoading || reasons.isError} placeholder={reasons.isLoading ? 'Ret Nedenleri Yükleniyor…' : reasons.isError ? 'Ret Nedenleri Alınamadı' : 'Seçin'} options={(reasons.data ?? []).map(reason => ({ value: reason.id, label: reason.name }))} />{reasons.isError ? <em className="rr-err">{marketplaceName} ret nedenleri alınamadı. İade detayını yenileyip tekrar deneyin.</em> : selectedReason && <em>{selectedReason.evidenceRequired ? 'Bu ret nedeni için kanıt dosyası zorunludur.' : 'Bu ret nedeni için açıklama zorunludur.'}</em>}</label>
          <label className="rr-fld rr-full"><small>{marketplaceName} Açıklaması</small><textarea className="rr-in" name="explanation" maxLength={500} placeholder="Ret kararının nedenini yazın" required /></label>
          {needsReturnShipment && <><label className="rr-fld"><small>Geri Gönderim Kargo Firması</small><PanelSelect ariaLabel="Geri Gönderim Kargo Firması" value={shipmentCompanyId} onChange={setShipmentCompanyId} disabled={shipmentCompanies.isLoading || shipmentCompanies.isError} placeholder={shipmentCompanies.isLoading ? 'Kargo Firmaları Yükleniyor…' : shipmentCompanies.isError ? 'Kargo Firmaları Alınamadı' : 'Seçin'} options={(shipmentCompanies.data ?? []).map(company => ({ value: company.id, label: company.name }))} /><em>Ürünü alıcıya geri gönderdiğiniz kargo. N11’e özel (CUSTOM) gönderim olarak iletilir.</em></label>
          <label className="rr-fld"><small>Geri Gönderim Takip Numarası</small><input className="rr-in" value={trackingNumber} maxLength={64} onChange={event => setTrackingNumber(event.target.value)} placeholder="Kargo takip numarası" required /></label></>}
          {!item.rejectNeedsReturnShipment && <div className="rr-fld rr-full"><small>Kanıt (PDF/JPEG/PNG, En Fazla 10 MiB)</small><div className="rr-drop" role="button" tabIndex={0} onClick={() => fileInput.current?.click()} onKeyDown={event => { if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); fileInput.current?.click() } }} onDragOver={event => event.preventDefault()} onDrop={event => { event.preventDefault(); const file = event.dataTransfer.files?.[0]; if (file) void uploadFile(file) }}><RrIcon name="upload" /><b>Dosya Seç veya Sürükle</b><small>PDF, JPEG veya PNG, en fazla 10 MiB</small><input ref={fileInput} type="file" hidden accept="application/pdf,image/jpeg,image/png" onChange={event => { const file = event.currentTarget.files?.[0]; if (file) void uploadFile(file); event.currentTarget.value = '' }} /></div><em>{evidence.length} kanıt hazır{selectedReason?.evidenceRequired ? ', bu neden için zorunlu' : ''}</em>
            {evidence.map(file => <button type="button" key={file.id} className="rr-btn" title="Dosyayı Kaldır"
              style={{ justifySelf: 'start', maxWidth: '100%', overflow: 'hidden' }} aria-label={`${file.name} dosyasını kaldır`}
              onClick={() => setEvidence(files => files.filter(kept => kept.id !== file.id))}><RrIcon name="close" />{file.name}</button>)}
          </div>}</>}
      </div>
      {wholeClaim && lines.length > 1 && <em className="rr-lead">{marketplaceName} kararı bu talepteki tüm ürün satırlarına uygulanır.</em>}
      {reject && item.rejectNeedsReturnShipment && reasonId === n11ProductNotReceivedReasonId && <em className="rr-lead">Bu nedenle geri gönderim bilgisi gönderilmez; N11 alıcının takip numarasını kullanır.</em>}
      {isAwaitingPreApproval && action === 'PREAPPROVAL_CONFIRM' && <em className="rr-lead">Hepsiburada’ya ürün incelemesi için geri gönderim ön onayı iletilecek.</em>}
      <div style={{ display: 'flex', justifyContent: 'flex-end' }}><button type="submit" className={`rr-btn ${reject ? 'rr-solid' : 'rr-primary'}`} disabled={externalWritesDisabled || decision.isPending || !lines.length || (reject && uploading > 0) || (isHepsiburada && action === 'APPROVE' && !finalizedWith) || (reject && (reasons.isLoading || reasons.isError || !reasonId || (!item.rejectNeedsReturnShipment && selectedReason?.evidenceRequired && !evidence.length) || (needsReturnShipment && (!shipmentCompanyId || !trackingNumber.trim()))))} title={externalWritesDisabled ? 'Dış yazma kapalı' : undefined}>{reject && uploading > 0 ? 'Yükleniyor…' : submitLabel}</button></div>
    </form>
    {confirmation && <RrModal title={confirmKind === 'reject' ? 'Ret Kararını Onayla' : confirmKind === 'pre' ? 'İnceleme İçin Geri Gönderimi Onayla' : 'İade Kararını Onayla'} desc={confirmKind === 'pre' ? 'Hepsiburada’ya ürün incelemesi için geri gönderim ön onayı iletilecek.' : 'Seçilen karar sağlayıcıya gönderilecek; yanıt alındığında durumu burada gösterilecek.'} size="md" onClose={() => { if (!decision.isPending) setConfirmation(null) }} foot={<><span className="rr-note" /><button type="button" className="rr-btn" disabled={decision.isPending} onClick={() => setConfirmation(null)}>Vazgeç</button><button data-write type="button" className={`rr-btn ${confirmKind === 'reject' ? 'rr-solid' : 'rr-primary'}`} disabled={externalWritesDisabled || decision.isPending} onClick={() => decision.mutate(confirmation)} title={externalWritesDisabled ? 'Dış yazma kapalı' : undefined}>{decision.isPending ? 'Gönderiliyor…' : 'Kararı Onayla'}</button></>}>
      <div><span className={`rr-decision-tag rr-${confirmKind === 'reject' ? 'reject' : 'approve'}`}>{confirmKind === 'reject' ? 'Reddet' : confirmKind === 'pre' ? 'İncelemeye Geri Gönder' : 'Onayla'}</span></div>
      <div className="rr-h3">Seçilen Ürünler</div>
      <div className="rr-sum">{selectedLines.map(line => { const color = returnLineFieldValue(line, ['renk', 'color'], 'color'); const size = returnLineFieldValue(line, ['beden', 'size'], 'size'); return <div key={line.id}><RrThumb src={line.imageUrl} fallbackSrc={line.fallbackImageUrl} quantity={line.quantity} alt={line.title} /><span>{line.title}<small>Stok Kodu: {line.sku || '—'}{color ? `, Renk: ${color}` : ''}{size ? `, Beden: ${size}` : ''}</small></span><b className="rr-num">{formatMoney(line.unitPrice, item.currency)}</b></div> })}</div>
      {confirmExtra.length > 0 && <dl className="rr-kv">{confirmExtra.map(([label, value]) => <Fragment key={label}><dt>{label}</dt><dd>{value}</dd></Fragment>)}</dl>}
      <p className="rr-lead">{selectedLines.length} ürün satırı işleme alınacak.</p>
      {confirmation.action === 'REJECT' && item.rejectNeedsReturnShipment && <div className="rr-callout rr-warn" role="status"><RrIcon name="alert" /><span><b>N11’e ret kararı gönderilecek.</b> Gönderilen ret geri alınamaz; {confirmation.returnShipment ? 'geri gönderim özel kargo (CUSTOM) olarak bildirilir, kampanya kodu kullanılmaz.' : 'geri gönderim bilgisi gönderilmez.'}</span></div>}
    </RrModal>}
  </section>
}
function ReturnInlineActions({ item, onNotice, selectedLineIds, onSelectedLineIdsChange, decisions = false }: { item: ReturnDetail; onNotice?: ReturnNoticeHandler; selectedLineIds?: string[]; onSelectedLineIdsChange?: (ids: string[]) => void; decisions?: boolean }) {
  const marketplaceName = returnPlatformName(item.platformCode)
  if (item.decisionPending) return <div className="rr-callout"><RrIcon name="info" /><span><b>Karar {marketplaceName}’a Gönderildi.</b> Bu iade kararı {marketplaceName}’a anlık olarak iletildi. {marketplaceName}’dan kesin durum yanıtı gelene kadar yeni bir karar gönderilemez.</span></div>
  return <>
    <ReturnReceiptButton item={item} onNotice={onNotice} />
    {!decisions && <UnresolvedDecisionNote item={item} />}
    {decisions && <ReturnDecisionActions item={item} onNotice={onNotice} selectedLineIds={selectedLineIds} onSelectedLineIdsChange={onSelectedLineIdsChange} />}
  </>
}
const returnPageSizes = [20, 50, 100, 200]

// The list state a returns address carries besides status and search (W16).
function returnListFromUrl(params: URLSearchParams) {
  return { from: readUrlText(params, 'from'), to: readUrlText(params, 'to'), pageSize: readUrlNumber(params, 'size', storedPageSize('returns', returnPageSizes, 20), returnPageSizes), pageNumber: readUrlNumber(params, 'page', 1), platforms: readUrlList(params, 'platforms'), cargo: readUrlText(params, 'cargo', 'ALL'), reason: readUrlText(params, 'reason', 'ALL'), invoice: readUrlText(params, 'invoice', 'ALL'), sort: initialSort('returns', RETURN_SORTS, DEFAULT_RETURN_SORT, params.get('sort')) }
}
export function ReturnsPage() {
  const tabs = [['ALL', 'Tüm İadeler'], ['REQUESTED', 'Talep Oluşturulan'], ['SHIPPING', 'Kargoya Verilen'], ['ACTION_REQUIRED', 'Aksiyon Bekleyen'], ['APPROVED', 'Onaylanan'], ['REJECTED', 'Reddedilen'], ['REVIEW', 'Analiz'], ['DISPUTED', 'İhtilaflı'], ['SUSPENDED', 'Askıda İadeler']] as const
  const [searchParams, setSearchParams] = useSearchParams()
  const requestedStatus = searchParams.get('status') ?? 'ALL'
  const initialStatus = resolveReturnStatus(requestedStatus)
  const [status, setStatus] = useState<string>(initialStatus); const [initialList] = useState(() => returnListFromUrl(searchParams)); const [search, setSearch] = useState(() => searchParams.get('search') ?? ''); const [from, setFrom] = useState(initialList.from); const [to, setTo] = useState(initialList.to); const [pageSize, setPageSize] = useState(initialList.pageSize); const [selectedPlatforms, setSelectedPlatforms] = useState<string[]>(initialList.platforms); const [cargoFilter, setCargoFilter] = useState(initialList.cargo); const [reasonFilter, setReasonFilter] = useState(initialList.reason); const [invoiceStatusFilter, setInvoiceStatusFilter] = useState(initialList.invoice); const [returnSort, setReturnSort] = useState<ReturnSort>(initialList.sort)
  const client = useQueryClient(); const [notice, setNoticeState] = useState(''); const [noticeKind, setNoticeKind] = useState<ReturnNoticeKind>('info')
  // A bulk approval that did not fully go through keeps its toast until it is closed: the popups are gone by then.
  const [noticeSticky, setNoticeSticky] = useState(false)
  function setNotice(message: string, kind: ReturnNoticeKind = 'info', sticky = false) { setNoticeState(message); setNoticeKind(kind); setNoticeSticky(sticky) }
  const handleNotice: ReturnNoticeHandler = (message, kind) => setNotice(message, kind)
  useEffect(() => {
    if (!notice || noticeSticky) return
    const timeout = window.setTimeout(() => setNoticeState(''), noticeKind === 'info' ? 7000 : 5500)
    return () => window.clearTimeout(timeout)
  }, [notice, noticeKind, noticeSticky])
  const returnFilters: ReturnFilters = { status, search, from, to }
  const [appliedFilters, setAppliedFilters] = useState<ReturnFilters>(returnFilters)
  useEffect(() => {
    setStatus(initialStatus)
    setAppliedFilters(current => current.status === initialStatus ? current : { ...current, status: initialStatus })
  }, [initialStatus])
  // The server splits, filters, counts and pages the cards; the page reads one page and the summary.
  const refinements: ReturnRefinements = { platforms: selectedPlatforms, cargo: cargoFilter, reason: reasonFilter, invoiceStatus: invoiceStatusFilter }
  // The server sorts by the default (the newest return request) when the address names no order.
  const sort = effectiveReturnSort(appliedFilters.status, returnSort)
  const listKey = JSON.stringify([appliedFilters, refinements, sort, pageSize])
  // Another tab, filter, sort or page size goes back to page 1 and forgets the cursors (useCursorPager).
  const pager = useCursorPager({ resetKey: listKey, initialPage: initialList.pageNumber })
  const pageNumber = pager.page
  const setPageNumber = pager.setPage
  const cursor = pager.cursor
  useListUrlSync({ status: appliedFilters.status, search: appliedFilters.search, from: appliedFilters.from, to: appliedFilters.to, platforms: selectedPlatforms, cargo: cargoFilter, reason: reasonFilter, invoice: invoiceStatusFilter, sort, size: pageSize, page: pageNumber }, { status: 'ALL', cargo: 'ALL', reason: 'ALL', invoice: 'ALL', sort: DEFAULT_RETURN_SORT, size: 20, page: 1 })
  const query = useQuery({ queryKey: queryKeys.returns('list', appliedFilters, refinements, sort, pageSize, pageNumber, cursor), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getReturns'>>(`/returns?${returnListParams(appliedFilters, refinements, { sort: sort === DEFAULT_RETURN_SORT ? null : sort, limit: pageSize, after: cursor, page: pageNumber }).toString()}`, { signal }), placeholderData: keepPreviousData, refetchInterval: 30_000 })
  const summary = useQuery({ queryKey: queryKeys.returns('summary', appliedFilters, refinements), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getReturnsSummary'>>(`/returns/summary?${returnSummaryParams(appliedFilters, refinements).toString()}`, { signal }), placeholderData: keepPreviousData, refetchInterval: 30_000 })
  const nextCursor = query.data?.nextCursor ?? null
  if (nextCursor && !query.isPlaceholderData) pager.rememberCursor(pageNumber + 1, nextCursor)
  const connections = useQuery(connectionQueries.list<Connection>())
  const returnConnections = activeReturnSyncConnections(connections.data?.items ?? [])
  const sync = useMutation({ mutationFn: () => enqueueReturnSyncs(returnConnections, connection => hubApi(`/connections/${connection.id}/return-sync-jobs`, { method: 'POST', headers: { 'Idempotency-Key': newIdempotencyKey() } })), onSuccess: async result => { notifyReturn(handleNotice, result.failed ? `${result.succeeded} bağlantıda iade eşitlemesi kuyruğa alındı; ${result.failed} bağlantıda başlatılamadı.` : `${result.succeeded} bağlantıda iade eşitlemesi kuyruğa alındı. İş tamamlandığında tüm iadeler otomatik yenilenir.`, result.failed ? 'error' : 'info'); await client.invalidateQueries({ queryKey: queryKeys.returns() }) }, onError: value => notifyReturn(handleNotice, messageOf(value, 'İade eşitlemesi başlatılamadı.'), 'error') })
  // Another tab, filter or page size starts the bulk selection empty; a page change keeps it (owner, 16 Nov 2026,
  // WEB-SAYFALAR-11): the returns picked on other pages count and are decided with the rest, from the copy taken when
  // they were picked; the decision sends each claim's version, so one changed since is refused with its own message.
  // The returns a running bulk decision holds (GET /notifications/background-runs/subjects): not selectable, no second decision.
  const queuedSubjects = useQuery({ ...backgroundRunSubjectsQuery, staleTime: 10_000 })
  const queuedIds = useMemo(() => new Set(Array.isArray(queuedSubjects.data) ? queuedSubjects.data : []), [queuedSubjects.data])
  const bulk = useListSelection<ReturnClaim>({ filterKey: listKey, rowOf: id => query.data?.items.find(claim => claim.id === id && bulkEligible(claim)) })
  const setBulkIds = bulk.set
  const [bulkMode, setBulkMode] = useState<'APPROVE' | 'REJECT' | null>(null)
  // On 1025-1240px screens the buyer column folds into the order cell so the remaining columns keep their room.
  const noBuyer = useMediaQuery('(min-width: 1025px) and (max-width: 1240px)')
  // One page of cards: a claim with accepted and waiting lines arrives as two cards, each in its own tab.
  const visibleItems = query.data?.items ?? []
  // The first rows are drawn in the frame that shows a tab or page, the rest right after it (shared/progressive-rows.tsx).
  // A status tab slides the list in from its side and starts the page from its top (shared/tab-slide.tsx).
  const statusSlide = useTabSlide(status, tabs.map(([value]) => value))
  // A tab's slide mounts the rows again, so it counts as a new list too.
  const progressiveReturns = useProgressiveRows(visibleItems, item => item.rowKey ?? item.id, statusSlide.key)
  const totalCount = query.data?.totalCount ?? visibleItems.length
  const invoiceStatuses = [['FATURA_BEKLIYOR', 'Fatura Bekliyor'], ['FATURA_ISLENIYOR', 'Fatura İletiliyor'], ['FATURA_PLATFORMA_AKTARILMADI', 'Fatura İletilemedi'], ['FATURA_KONTROLDE', 'Faturası Mevcut'], ['FATURA_INCELEME_GEREKLI', 'İnceleme Gerekli'], ['FATURA_REDDEDILDI', 'Fatura Oluşturulamadı ya da Alıcı Reddetti'], ['FATURA_BELIRSIZ', 'Fatura Sonucu Belirsiz'], ['FATURA_IPTAL', 'Fatura İptal']] as const
  // The filter choices come from the current tab (search and dates applied), as before.
  const reasons = (summary.data?.reasons ?? []).map(reason => ({ value: reason.value, label: returnReasonPresentation(reason).label }))
  const platformOptions = marketplacePlatformOptions(connections.data?.items ?? [], (summary.data?.platforms ?? []).map(platform => ({ platformCode: platform.platformCode, displayName: platform.displayName || returnPlatformName(platform.platformCode) })))
  const cargoOptions = [...(summary.data?.cargoProviders ?? [])].sort((left, right) => left.localeCompare(right, 'tr-TR'))
  // Bulk approval is offered only for returns that wait for the seller; Hepsiburada's pre-approval review keeps its own step.
  // A Trendyol exchange request is decided in Trendyol's seller panel, never in a bulk decision here.
  const bulkEligible = (claim: ReturnClaim) => status === 'ACTION_REQUIRED' && returnGroup(claim.status) === 'ACTION_REQUIRED' && claim.rawStatus.replace(/[_-]/gu, '').toUpperCase() !== 'AWAITINGPREAPPROVAL' && !isPanelApprovalBlocked(claim)
    && !queuedIds.has(claim.id)
  const bulkItems = visibleItems.filter(bulkEligible)
  const bulkSelected = bulk.selectedRows(visibleItems, claim => claim.id).filter(bulkEligible)
  const allBulkSelected = bulkItems.length > 0 && bulkItems.every(claim => bulk.has(claim.id))
  const bulkOverLimit = bulkDecisionLimitText(bulkSelected.length)
  const totalPages = Math.max(1, Math.ceil(totalCount / pageSize)); const currentPage = Math.min(pageNumber, totalPages)
  function applyFilters() { setAppliedFilters(returnFilters); setPageNumber(1) }
  // A tab keeps the applied search and dates: text typed without Enter or Filtrele stays unapplied.
  function selectStatus(value: string) { const next = { ...appliedFilters, status: value }; setStatus(value); setAppliedFilters(next); setSearchParams(current => { const params = new URLSearchParams(current); if (value === 'ALL') params.delete('status'); else params.set('status', value); return params }, { replace: true }); setPageNumber(1) }
  function selectInvoiceStatus(value: string) { setInvoiceStatusFilter(value); setPageNumber(1) }
  // Temizle is grey while every filter, applied or still typed in the card, is at its default (the approved list's sort is not reset by it).
  const hasFiltersToClear = status !== 'ALL' || Boolean(search.trim() || from || to) || selectedPlatforms.length > 0 || cargoFilter !== 'ALL' || reasonFilter !== 'ALL' || invoiceStatusFilter !== 'ALL' || appliedFilters.status !== 'ALL' || Boolean(appliedFilters.search || appliedFilters.from || appliedFilters.to)
  function clearFilters() { const next: ReturnFilters = { status: 'ALL', search: '', from: '', to: '' }; setStatus(next.status); setSearch(next.search); setFrom(next.from); setTo(next.to); setSelectedPlatforms([]); setCargoFilter('ALL'); setReasonFilter('ALL'); setInvoiceStatusFilter('ALL'); setAppliedFilters(next); setSearchParams(current => { const params = new URLSearchParams(current); params.delete('status'); return params }, { replace: true }); setPageNumber(1) }
  // The server writes every tab's count, a zero too: one it leaves out is not known ("—"), as a summary that failed.
  const tabCount = (value: string) => summary.isLoading ? '…' : summary.isError || !summary.data ? '—' : summary.data.tabCounts[value] ?? '—'
  // The Reddedilen and Bugün cards read the summary's metrics; no data for a card reads "—" (shared rule, shared/metric-value.ts).
  const metrics = summary.data?.metrics
  // Data source: an active connection that reads returns; without one the cards read a dash, with one a real zero reads 0 (shared rule, shared/metric-value.ts).
  const metricSource = useMetricSource({ kind: 'returns' })
  const metricValue = (count: number | undefined) => cardCountText(count, { loading: summary.isLoading, error: summary.isError || !summary.data, hasSource: metricSource })
  const actionRequired = summary.data?.tabCounts.ACTION_REQUIRED ?? 0
  // The platforms behind the Aksiyon Bekleyen card (hover, focus or a phone's "i"): the server's split of this very count; a card that counts none opens nothing.
  const actionPlatforms = actionRequired > 0 && !summary.isError ? actionPlatformRows(summary.data?.actionRequiredPlatforms) : []
  const todayApproved = metrics?.todayApproved ?? 0
  const todayRejected = metrics?.todayRejected ?? 0
  const rejectedAwaiting = metrics?.rejectedAwaitingCargo ?? 0
  const platformTriggerLabel = selectedPlatforms.length === 0 || selectedPlatforms.includes(RETURN_NO_PLATFORM) ? 'Tüm Platformlar' : selectedPlatforms.length === 1 ? platformOptions.find(option => option.value === selectedPlatforms[0])?.label ?? selectedPlatforms[0] : `${selectedPlatforms.length} Platform Seçili`
  // Each column filter's counts: the cards of the tab per choice under the other filters (null while they load).
  const optionCounts = (key: 'platformCounts' | 'cargoCounts' | 'reasonCounts' | 'invoiceStatusCounts') => summary.isError ? undefined : summary.isPlaceholderData || !summary.data ? null : summary.data[key]
  const cargoPopOptions = [{ value: 'ALL', label: 'Tüm Kargolar' }, ...cargoFilterOptions(cargoOptions)]
  const invoicePopOptions = [{ value: 'ALL', label: 'Tüm Fatura Durumları' }, ...invoiceStatuses.map(([value, label]) => ({ value, label }))]
  const reasonPopOptions = [{ value: 'ALL', label: 'Tüm Sebepler' }, ...reasons]
  const statusPopOptions = tabs.map(([value, label]) => ({ value, label }))
  const sortOptions = returnSortOptions(status)
  const shownSort = effectiveReturnSort(status, returnSort)
  const sheetField = (label: string, current: string, options: Array<{ value: string; label: string }>, pick: (value: string) => void, right?: boolean) => <div className="rr-fld rr-sheet-only"><small>{label}</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} onClick={toggle}><span>{options.find(option => option.value === current)?.label ?? options[0]?.label}</span><RrIcon name="chev" /></button>}>{close => <ReturnColumnPop label={label} options={options} value={current} right={right} onPick={value => { pick(value); close() }} />}</RrAnchor></div>
  const selectColumn = bulkItems.length > 0
  const tabLabel = tabs.find(tab => tab[0] === status)?.[1] ?? 'Tüm İadeler'
  // The rows' handlers as one object that never changes, so the memoised rows are not redrawn for new closures.
  const rowHandlers = useStableHandlers({ toggle: (id: string) => bulk.toggle(id), notice: (message: string, kind?: ReturnNoticeKind) => setNotice(message, kind) })
  return <section className="content f3 rr rr-returns">
    <div className="rr-ph"><div><div className="rr-crumb">Pazaryeri Operasyonu</div><h1>İadeler</h1></div><div className="rr-acts"><UnreadableReturnsLink /><button data-write type="button" className="rr-btn" disabled={returnConnections.length === 0 || sync.isPending} onClick={() => sync.mutate()}><RrIcon name="refresh" />{sync.isPending ? 'Eşitleniyor…' : 'İade Senkronizasyonu'}</button></div></div>
    <div className="rr-metrics"><article className={[actionRequired > 0 && 'rr-warn', actionPlatforms.length > 0 && 'rr-metric-tipped'].filter(Boolean).join(' ') || undefined}><CardBackgroundIcon name="packageReturn" tone={toneAbove(actionRequired, 'warn')} /><small>Aksiyon Bekleyen{actionPlatforms.length > 0 && <MetricTipMark label="Aksiyon Bekleyen" tipId="returns-action-tip" />}</small><strong><CountUp value={metricValue(summary.data?.tabCounts.ACTION_REQUIRED)} /></strong><MetricStoreTip id="returns-action-tip" rows={actionPlatforms} /></article><article className={rejectedAwaiting > 0 ? 'rr-metric-alarm' : undefined}><CardBackgroundIcon name="cancel" tone={rejectedAwaiting > 0 ? 'bad' : undefined} /><small>Kargolanmayı Bekleyen Red</small><strong><CountUp value={metricValue(metrics?.rejectedAwaitingCargo)} /></strong>{metrics?.rejectedCargoUnknown ? <span>{`${metrics.rejectedCargoUnknown.toLocaleString('tr-TR')} iadede kargo durumu bilinmiyor`}</span> : null}</article><article><CardBackgroundIcon name="circleCheck" tone={toneAbove(todayApproved, 'ok')} /><small>Bugün Onaylanan</small><strong className={todayApproved > 0 ? 'rr-metric-ok' : undefined}><CountUp value={metricValue(metrics?.todayApproved)} /></strong></article><article><CardBackgroundIcon name="close" tone={toneAbove(todayRejected, 'bad')} /><small>Bugün Reddedilen</small><strong className={todayRejected > 0 ? 'rr-metric-bad' : undefined}><CountUp value={metricValue(metrics?.todayRejected)} /></strong></article></div>
    <div className="rr-fshell">
      <ViewTabsWithMore className="return-reference-tabs" ariaLabel="İade durumları" value={status} onChange={selectStatus} items={tabs.map(([value, label]) => { const count = tabCount(value); return { value, label: viewTabLabel(({ ALL: 'all', REQUESTED: 'new', SHIPPING: 'shipping', ACTION_REQUIRED: 'waiting', APPROVED: 'done', REJECTED: 'cancelled', REVIEW: 'review', DISPUTED: 'disputed', SUSPENDED: 'paused' } as const)[value], label), count: typeof count === 'number' ? count.toLocaleString('tr-TR') : count, countTone: value === 'ACTION_REQUIRED' && typeof count === 'number' && count > 0 ? 'warn' as const : undefined } })} />
      <RrFilterCard active={[selectedPlatforms.length > 0, Boolean(from), cargoFilter !== 'ALL', invoiceStatusFilter !== 'ALL', reasonFilter !== 'ALL'].filter(Boolean).length}><div className="rr-filters rr-has-sort">
        <label className="rr-fld rr-search"><small>İade Ara</small><span style={{ position: 'relative' }}><RrIcon name="search" style={{ position: 'absolute', left: 11, top: 10, color: 'var(--rr-subtle)' }} /><SearchInput className="rr-in" style={{ paddingLeft: 34 }} aria-label="İadelerde ara" placeholder="Müşteri, sipariş, iade, barkod" value={search} onChange={event => setSearch(event.target.value)} onKeyDown={event => { if (event.key === 'Enter') applyFilters() }} /></span></label>
        <div className="rr-fld"><small>İade Platformu</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} onClick={toggle} disabled={!platformOptions.length}><span>{platformTriggerLabel}</span><RrIcon name="chev" /></button>}>{() => <ReturnPlatformPop options={platformOptions} counts={optionCounts('platformCounts')} selected={selectedPlatforms} onChange={setSelectedPlatforms} />}</RrAnchor></div>
        <DateRangePicker className="rr-fld rr-date" from={from} to={to} onChange={range => { setFrom(range.from); setTo(range.to) }} label="İade Talep Tarihi" placeholder="Başlangıç – Bitiş" icon={<RrIcon name="cal" />} chevron={<RrIcon name="chev" />} />
        <div className="rr-fld rr-return-sort"><small>Sıralama</small><RrAnchor trigger={(open, toggle) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="listbox" aria-expanded={open} aria-label={`Sıralama: ${sortOptions.find(option => option[0] === shownSort)?.[1] ?? ''}`} onClick={toggle}><span>{sortOptions.find(option => option[0] === shownSort)?.[1]}</span><RrIcon name="chev" /></button>}>{close => <div className="rr-pop" role="listbox" aria-label="Sıralama">{sortOptions.map(([value, label]) => { const on = value === shownSort; return <button key={value} type="button" className={`rr-opt${on ? ' rr-on' : ''}`} role="radio" aria-checked={on} onClick={() => { rememberSort('returns', value); setReturnSort(value); setPageNumber(1); close() }}><span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{label}</span></button> })}</div>}</RrAnchor></div>
        {sheetField('Kargo Firması', cargoFilter, cargoPopOptions, setCargoFilter)}
        {sheetField('Fatura Durumu', invoiceStatusFilter, invoicePopOptions, selectInvoiceStatus)}
        {sheetField('İade Sebebi', reasonFilter, reasonPopOptions, setReasonFilter)}
        {sheetField('İade Durumu', status, statusPopOptions, selectStatus)}
        <div className="rr-fbtns"><button type="button" className="rr-btn rr-clear" onClick={clearFilters} disabled={!hasFiltersToClear}>Temizle</button><button type="button" className="rr-btn rr-primary" onClick={applyFilters}>Filtrele</button></div>
      </div></RrFilterCard>
    </div>
    {notice && <NoticeToast key={`${noticeKind}:${notice}`} kind={noticeKind} message={notice} onClose={() => setNoticeState('')} durationMs={noticeSticky ? undefined : noticeKind === 'info' ? 7000 : 5500} />}
    <div key={statusSlide.key} className={`rr-panel${statusSlide.className ? ` ${statusSlide.className}` : ''}`}><div className="rr-panel-h"><div><h2>{tabLabel}</h2><p>Toplam {totalCount.toLocaleString('tr-TR')} iade bilgisi</p></div><RrPageSize remember="returns" value={pageSize} sizes={[20, 50, 100, 200]} onChange={setPageSize} /></div>
      <div className={`rr-tblwrap${query.isPlaceholderData ? ' is-stale-data' : ''}`} aria-busy={query.isPlaceholderData || undefined}>{query.isLoading ? <RrLoading /> : query.isError ? <RrError error={query.error} onRetry={() => void query.refetch()} /> : <table className={`rr-tbl${selectColumn ? ' rr-has-select' : ''}${noBuyer ? ' rr-no-buyer' : ''}`}>
        <colgroup><col className="rr-c-order" />{!noBuyer && <col className="rr-c-buyer" />}<col className="rr-c-prod" /><col className="rr-c-price" /><col className="rr-c-cargo" /><col className="rr-c-inv" /><col className="rr-c-reason" /><col className="rr-c-status" /><col className="rr-c-act" /></colgroup>
        <thead><tr>
          <ReturnHeadCell label="Sipariş Bilgileri" active={selectedPlatforms.length > 0} extra={selectColumn ? <input type="checkbox" className="rr-cb" checked={allBulkSelected} onChange={() => bulk.toggleMany(bulkItems.map(claim => claim.id), !allBulkSelected)} aria-label="Tüm iadeleri seç" style={{ marginRight: 8 }} /> : undefined} pop={() => <ReturnPlatformPop options={platformOptions} counts={optionCounts('platformCounts')} selected={selectedPlatforms} onChange={setSelectedPlatforms} />} />
          {!noBuyer && <ReturnHeadCell label="Alıcı" />}
          <ReturnHeadCell label="Bilgiler" />
          <ReturnHeadCell label="Birim Fiyat" />
          <ReturnHeadCell label="Kargo" active={cargoFilter !== 'ALL'} pop={close => <ReturnColumnPop label="Kargo Firması" width={280} options={cargoPopOptions} counts={optionCounts('cargoCounts')} value={cargoFilter} onPick={value => { setCargoFilter(value); close() }} />} />
          <ReturnHeadCell label="Fatura" active={invoiceStatusFilter !== 'ALL'} pop={close => <ReturnColumnPop label="Fatura Durumu" options={invoicePopOptions} counts={optionCounts('invoiceStatusCounts')} value={invoiceStatusFilter} onPick={value => { selectInvoiceStatus(value); close() }} />} />
          <ReturnHeadCell label="İade Sebebi" active={reasonFilter !== 'ALL'} pop={close => <ReturnColumnPop label="İade Sebebi" options={reasonPopOptions} counts={optionCounts('reasonCounts')} value={reasonFilter} right onPick={value => { setReasonFilter(value); close() }} />} />
          <ReturnHeadCell label="Durum" active={status !== 'ALL'} pop={close => <ReturnColumnPop label="İade Durumu" options={statusPopOptions} value={status} right onPick={value => { selectStatus(value); close() }} />} />
          <ReturnHeadCell label="İşlemler" />
        </tr></thead>
        <tbody ref={progressiveReturns.containerRef}>{progressiveReturns.rows.map(item => <ReturnReferenceRow key={item.rowKey ?? item.id} selectColumn={selectColumn} noBuyer={noBuyer} selectable={bulkEligible(item)} selected={bulk.has(item.id)} queued={queuedIds.has(item.id)} onToggle={rowHandlers.toggle} item={item} order={null} onNotice={rowHandlers.notice} />)}<PendingRows height={progressiveReturns.pendingHeight} colSpan={noBuyer ? 8 : 9} />{!visibleItems.length && <tr><td className="rr-empty-row" colSpan={noBuyer ? 8 : 9}><EmptyState icon="returns" title={summary.data?.unfilteredCount ? 'İade Bulunamadı' : tabEmptyCopy[status]?.[0] ?? 'Henüz İade Yok'} onClearFilters={summary.data?.unfilteredCount ? clearFilters : undefined}>{summary.data?.unfilteredCount ? 'Seçili filtreyle eşleşen gösterilebilir iade yok.' : tabEmptyCopy[status]?.[1] ?? "Güncel talepleri çekmek için İade Senkronizasyonu'na basın."}</EmptyState></td></tr>}</tbody>
      </table>}</div>
      {!query.isLoading && !query.isError && visibleItems.length > 0 && <Pager page={currentPage} totalPages={totalPages} onPageChange={setPageNumber} summary={pagerSummary({ page: currentPage, pageSize, shown: visibleItems.length, total: totalCount, noun: "iade" })} ariaLabel="İade sayfaları" />}
    </div>
    <StickyActionBar open={bulkSelected.length > 0} label="Toplu işlemler" className="rr-bulk" lead={<span className="rr-grow">{bulkSelected.length} iade seçildi{bulkOverLimit && <>, {bulkOverLimit}</>}</span>}><button type="button" className="rr-btn rr-quiet" data-dock-clear data-dock-count={bulkSelected.length} aria-label={`${bulkSelected.length} seçili, seçimi kaldır`} onClick={() => setBulkIds([])}>Vazgeç</button><button data-write type="button" className="rr-btn rr-danger" disabled={Boolean(bulkOverLimit)} title={bulkOverLimit ?? undefined} onClick={() => setBulkMode('REJECT')}><RrIcon name="close" />Reddet</button><button data-write type="button" className="rr-btn rr-primary" disabled={Boolean(bulkOverLimit)} title={bulkOverLimit ?? undefined} onClick={() => setBulkMode('APPROVE')}><RrIcon name="check" />Onayla</button></StickyActionBar>
    {bulkMode && <ReturnBulkDecisionDialog mode={bulkMode} items={bulkSelected.map((claim): BulkDecisionItem => ({ id: claim.id, version: claim.version, orderNumber: displayOrderNumber(claim.orderNumber), customerName: claim.customerName, orderedAt: claim.orderedAt, packageNumber: claim.packageNumber, connectionId: claim.connectionId, platformCode: claim.platformCode, customerRequest: claim.customerRequest ?? null, platformName: claim.platformDisplayName || returnPlatformName(claim.platformCode), reason: returnReasonSummary(claim), lines: (claim.lines ?? []).map(line => ({ id: line.id, title: line.title, imageUrl: line.imageUrl ?? claim.primaryImageUrl, fallbackImageUrl: line.fallbackImageUrl ?? null, quantity: productLineQuantity(line), sku: line.sku, barcode: formatMarketplaceBarcode(claim.platformCode, line.barcode) ?? line.barcode, color: returnLineFieldValue(line, ['renk', 'color'], 'color') ?? null, size: returnLineFieldValue(line, ['beden', 'size'], 'size') ?? null, modelCode: line.modelCode ?? null, reason: returnLineFieldValue(line, ['sebep', 'reason'], 'reasonText') })) }))} onClose={() => { setBulkMode(null); setBulkIds([]) }} onDone={(notice, details) => notifyReturn((text, tone) => setNotice(text, tone, tone !== 'success' && tone !== 'info'), notice.message, notice.kind, details, undefined, { title: notice.title, record: true, operation: bulkMode === 'APPROVE' ? 'Toplu iade kabulü' : 'Toplu iade reddi', platformCode: new Set(bulkSelected.map(claim => claim.platformCode)).size === 1 ? bulkSelected[0]?.platformCode : undefined })} />}
  </section>
}
// The separate detail route (/returns/:id), as the proposal's detail page.
export function ReturnDetailPage() {
  const shellBack = useBackTarget({ to: '/returns', label: 'İadeler' })
  const { id = '' } = useParams(); const client = useQueryClient(); const [notice, setNoticeState] = useState(''); const [noticeKind, setNoticeKind] = useState<ReturnNoticeKind>('info')
  function setNotice(message: string, kind: ReturnNoticeKind = 'info') { setNoticeState(message); setNoticeKind(kind) }
  useEffect(() => {
    if (!notice) return
    const timeout = window.setTimeout(() => setNoticeState(''), noticeKind === 'info' ? 7000 : 5500)
    return () => window.clearTimeout(timeout)
  }, [notice, noticeKind])
  const query = useQuery({ queryKey: queryKeys.return(id), queryFn: ({ signal }) => hubApi<ApiAnswer<'getReturnsById'>>(`/returns/${id}`, { signal }) })
  // A return held by a running bulk decision takes no decision here either until the run has its result.
  const queuedSubjects = useQuery({ ...backgroundRunSubjectsQuery, staleTime: 10_000 }).data
  const queued = Array.isArray(queuedSubjects) && queuedSubjects.includes(id)
  // Each stock decision is its own request: a decision does not change the return's version, so a key
  // made from the version and the body would replay the first of two equal decisions (audit 2026-10-20 W11).
  // The key is kept per pending decision instead (sendStockDisposition): a resend after a lost answer replays it.
  const dispositionRequest = useMutation({ mutationFn: ({ body, lineId }: { body: string; lineId: string }) => sendStockDisposition(pendingDispositionKeys.current, id, lineId, body, key => hubApi(`/returns/${id}/stock-dispositions`, { method: 'POST', headers: { 'Idempotency-Key': key }, body })) })
  const pendingDispositionKeys = useRef<PendingDispositionKeys>(new Map())
  const dispositionInFlight = useRef(false)
  async function disposition(event: FormEvent<HTMLFormElement>, line: ReturnLine) {
    event.preventDefault()
    if (!query.data || dispositionInFlight.current) return
    const data = new FormData(event.currentTarget)
    // A whole number of pieces read in Turkish (marketplaces return whole units; "1.000" is 1000, "1e3" refused), at most
    // what is left; the box as it opened (the remaining quantity, fractional if the server holds it so) is taken as is.
    const typed = String(data.get('quantity') ?? '')
    const quantity = typed === trNumberInput(line.remainingQuantity) ? { ok: true as const, value: line.remainingQuantity } : readFormCount(typed, 'Adet', { min: 1 })
    const refusal = !quantity.ok ? quantity.message : quantity.value > line.remainingQuantity ? `Adet en çok ${trNumberInput(line.remainingQuantity)} olabilir.` : ''
    if (refusal || !quantity.ok) { notifyReturn(setNotice, refusal, 'error', undefined, undefined, { ...returnNotificationContext(query.data), title: 'İade Stok Kararı Kaydedilmedi', operation: 'İade stok kararı' }); return }
    dispositionInFlight.current = true
    try {
      const kind = String(data.get('disposition'))
      await dispositionRequest.mutateAsync({ lineId: line.id, body: JSON.stringify({ returnLineId: line.id, disposition: kind, quantity: quantity.value, reason: data.get('reason') }) })
      notifyReturn(setNotice, kind === 'PASS' ? 'İade stok kararı kaydedildi; ürün stoğa eklendi.' : 'İade stok kararı kaydedildi; stok değişmedi.', 'success', undefined, undefined, { ...returnNotificationContext(query.data), title: 'İade Stok Kararı Kaydedildi', operation: 'İade stok kararı' })
      await Promise.all([client.invalidateQueries({ queryKey: queryKeys.return(id) }), ...(kind === 'PASS' ? [client.invalidateQueries({ queryKey: queryKeys.products() })] : [])])
    } catch (reason) { const failure = notificationError(reason, 'Stok kararı kaydedilemedi.'); notifyReturn(setNotice, failure.message, 'error', undefined, undefined, { ...returnNotificationContext(query.data), title: 'İade Stok Kararı Kaydedilemedi', operation: 'İade stok kararı', code: failure.code }) }
    finally { dispositionInFlight.current = false }
  }
  if (query.isLoading) return <section className="content f3 rr"><RrLoading /></section>; if (query.isError || !query.data) return <section className="content f3 rr"><RrError error={query.error} onRetry={() => void query.refetch()} /></section>; const item = query.data; const lines = item.lines ?? []; const marketplaceName = returnPlatformName(item.platformCode)
  const reason = returnReasonPresentation(item)
  const critical = Boolean(item.actionDueAt && new Date(item.actionDueAt).getTime() - Date.now() < 86_400_000)
  return <section className="content f3 rr"><div className="rr-dpage">
    <div className="rr-ph"><div>{!shellBack && <Link to="/returns" className="rr-btn rr-link"><RrIcon name="left" /> İadeler</Link>}<div className="rr-crumb" style={{ marginTop: 6 }}>İade Detayı, Claim {item.externalClaimId}</div><h1>{displayOrderNumber(item.orderNumber)}</h1><p>{item.customerName}, {formatMoney(item.orderAmount, item.currency)}</p></div><div className="rr-acts"><ReturnRequestTag customerRequest={item.customerRequest} /><RrBadge label={item.exchangeApproved ? EXCHANGE_APPROVED_LABEL : titleTr(statusLabel(item.status))} tone={item.exchangeApproved ? 'ok' : undefined} /></div></div>
    {notice && <NoticeToast key={`${noticeKind}:${notice}`} kind={noticeKind} message={notice} onClose={() => setNoticeState('')} durationMs={noticeKind === 'info' ? 7000 : 5500} />}
    <div className="rr-two"><article><div className="rr-h3">Talep ve Süre</div><dl className="rr-kv"><dt>Platform Durumu</dt><dd>{titleTr(statusLabel(item.rawStatus))}</dd><dt>Neden</dt><dd>{reason.label}{reason.explanation && <>, {reason.explanation}</>}</dd><dt>Sipariş Tarihi</dt><dd className="rr-num">{returnDateText(item.orderedAt)}</dd><dt>Otomatik İşlem</dt><dd style={critical ? { color: 'var(--rr-warn)' } : undefined}>{returnRemaining(item.actionDueAt)}{item.actionDueAtEstimated && item.actionDueAt ? ' (tahmini)' : ''}</dd><dt>Kargo</dt><dd className="rr-num">{cargoLabel(item.cargoProviderName)}{isPazarama(item.platformCode) ? '' : `, ${item.cargoTrackingNumber ?? '—'}`}</dd>{isPazarama(item.platformCode) && <><dt title={PAZARAMA_RETURN_CODE_HINT}>{PAZARAMA_RETURN_CODE_LABEL}</dt><dd className="rr-num" title={PAZARAMA_RETURN_CODE_HINT}>{item.cargoTrackingNumber ?? '—'}</dd></>}{returnAmountRows(item.returnAmounts).map(row => <Fragment key={row.label}><dt>{row.label}</dt><dd><ReturnAmountValue value={row.value} money={value => formatMoney(value, item.currency)} /></dd></Fragment>)}</dl></article>
      <article><div className="rr-h3">{marketplaceName} İade Kararı</div>{isPanelApprovalBlocked(item) && <div className="rr-callout" role="note"><RrIcon name="info" /><span><b>Değişim Talebi.</b> {item.exchangeApproved ? TRENDYOL_EXCHANGE_MARKED_NOTE : returnGroup(item.status) === 'APPROVED' ? TRENDYOL_EXCHANGE_ACCEPTED_NOTE : TRENDYOL_EXCHANGE_NOTE}</span></div>}{queued ? <div className="rr-callout" role="note"><RrIcon name="info" /><span><b>Toplu Kararda Sırada.</b> {QUEUED_NOTE}</span></div> : item.decisionPending ? <ReturnInlineActions item={item} onNotice={setNotice} /> : <>{item.allowedActions.includes('RECEIVE') && <ReturnReceiptButton item={item} onNotice={setNotice} />}{item.allowedActions.includes('APPROVE') || item.allowedActions.includes('REJECT') ? <ReturnDecisionActions item={item} onNotice={setNotice} /> : !item.allowedActions.includes('RECEIVE') && <div className="rr-callout"><RrIcon name="info" /><span><b>İade Aksiyonu Uygun Değil.</b> Pazaryerindeki iade durumu bu kayıtta henüz onay veya ret işlemine izin vermiyor.</span></div>}</>}</article></div>
    {item.platformCode === 'TRENDYOL' && <ReturnMarketplaceHistory returnId={item.id} lines={lines} />}
    {/* Stock intake: decided at approval, or afterwards here while units of an approved return are still undecided
        (the server accepts stock decisions only for approved lines, so a line approved on its own takes stock while the others wait). A rejected return has nothing to put back. */}
    {(item.stockDispositionAvailable ? lines.some(line => line.remainingQuantity > 0) : returnGroup(item.status) !== 'REJECTED' && returnGroup(item.status) !== 'APPROVED') && <>
    <article><div className="rr-h3">İade Paketi Ürünleri ve Stok Kabulü</div><div className="rr-callout rr-warn"><RrIcon name="alert" /><span><b>Stok otomatik artmaz.</b> Ürün fiziksel olarak kontrol edildikten sonra “Satılabilir” seçilirse stok artar; Karantina, Hasarlı ve Teslim Alınmadı seçimleri stoğu artırmaz.</span></div>
      {!lines.length ? <EmptyState icon="returns" title="İade Satırı Bulunamadı" /> : lines.map(line => <div className="rr-disp" key={line.id}><RrThumb src={line.imageUrl} fallbackSrc={line.fallbackImageUrl} quantity={line.quantity} large alt={line.title} /><span className="rr-ptext"><b>{line.title}</b><small>{line.sku}{line.barcode ? `, ${line.barcode}` : ''}</small><small>{line.quantity} adet, kalan karar {line.remainingQuantity}</small></span>{(line.stockDispositionAvailable ?? item.stockDispositionAvailable) && line.remainingQuantity > 0 ? <form onSubmit={event => disposition(event, line)}><DispositionSelect /><input className="rr-in rr-num" name="quantity" type="text" inputMode="numeric" autoComplete="off" defaultValue={trNumberInput(line.remainingQuantity)} required aria-label="Adet" /><input className="rr-in" name="reason" placeholder="Kontrol notu" required aria-label="Kontrol notu" /><button data-write type="submit" className="rr-btn rr-primary" disabled={dispositionRequest.isPending}>{dispositionRequest.isPending ? 'Kaydediliyor…' : 'Kararı Kaydet'}</button></form> : <div style={{ gridColumn: 2, display: 'flex', flexWrap: 'wrap', gap: 8 }}><RrBadge label={line.remainingQuantity === 0 ? 'Tamamlandı' : line.status?.toUpperCase() === 'REJECTED' ? 'Reddedildi' : line.stockPending ? 'Onay Kesinleşince Stoğa Eklenecek' : line.hasInventoryMapping ? 'Onay Bekliyor' : 'Stok Eşlemesi Gerekli'} /></div>}</div>)}
    </article>
    </>}
  </div></section>
}
