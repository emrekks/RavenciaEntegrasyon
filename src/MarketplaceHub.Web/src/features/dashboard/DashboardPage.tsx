import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useLayoutEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent, type PointerEvent as ReactPointerEvent, type ReactNode } from 'react'
import { Link, useNavigate } from 'react-router'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { backgroundPollHeaders, hubApi, hubPoll } from '../../shared/api'
import { resentPendingParams } from '../marketplace/orders/daily-cards'
import { DateRangePicker } from '../../shared/DateRangePicker'
import { NoticeToast } from '../../shared/components/NoticeToast'
import { CardBackgroundIcon, type CardIconName } from '../../shared/components/CardBackgroundIcon'
import { CountUp } from '../../shared/components/CountUp'
import { UiIcon } from '../../shared/components/UiIcon'
import { dashboardOperationalLinks, dayCancellationsLink } from '../../shared/dashboard-operational-links'
import { pendingOrdersQuery } from '../../shared/order-navigation-count'
import { RrIcon, RrLogo } from '../../shared/ui/rr-components'
import { saveCancelled, saveFailedMessage, saveText } from '../../shared/save-file'
import { viewportBottomEdge } from '../../shared/viewport-clamp'
import './dashboard-sade.css'
import { formatIstanbul, istanbulDateKey } from '../../shared/format-date'
import { formatMoney } from '../../shared/format-money'
import { periodTrend as trend, channelTotals, dataStartsOn, daySeries, hourSeries, istanbulHour, otherCurrencies, periodDays, periodFigures, prefetchInTurn, presetLabels, presetOrder, primaryCurrency, revenueReport, whenPageQuiet, type DayPoint, type Range } from './dashboard-performance'
import { smoothPath } from './smooth-path'
import { useNearViewport } from './use-near-viewport'
import { lastPageLayout, sidebarPinnedSetting } from '../../shared/boot'
import { ChangePill, previousHasData, trendChange } from '../../shared/components/ChangePill'
import { useMetricSource } from '../marketplace/use-metric-source'
import { IntegrationStatusPanel, knownCount, useIntegrationHealth } from './IntegrationStatusPanel'
import { EmptyState } from '../../shared/components/EmptyState'
import { queryKeys } from '../../shared/api/query-keys'
import { readPayouts } from '../reports/payouts'
import { formatTl, platformName } from '../reports/report-format'
import { nearestPayout, payoutDayShort, payoutDayText, type NearestPayout } from './next-payout'

// The overview page, as drawn in docs/tasarim-onerileri/genel-bakis-yeni.html.

// GET /dashboard/cancellations: one store's cancellations of the day (DashboardCancellationRowView).
type CancellationRow = { connectionId: string; cancelledOrders: number; partialOrders: number; cancelledUnits: number; unknownTimeOrders: number; unknownTimeUnits: number }
// total: a summary line without a logo (Günün Toplamı).
type BreakdownRow = { key: string; code: string; name: string; value: ReactNode; to?: string; total?: boolean }

const PERIODS: Array<[Range, string]> = [...presetOrder.map(key => [key, presetLabels[key]] as [Range, string]), ['custom', 'Özel Tarih']]
const periodLabel = (range: Range) => PERIODS.find(([value]) => value === range)?.[1] ?? ''
const PLATFORMS: Array<[string, string, string]> = [['TRENDYOL', 'Trendyol', '#f27a1a'], ['HEPSIBURADA', 'Hepsiburada', '#f5b301'], ['N11', 'N11', '#7c5cff'], ['PAZARAMA', 'Pazarama', '#2f9bd8'], ['PTTAVM', 'PttAVM', '#1f3a8a'], ['SHOPIFY', 'Shopify', '#5e8e3e']]
const platformColor = (code: string, index: number) => PLATFORMS.find(([value]) => value === code.toUpperCase())?.[2] ?? ['#9b7aff', '#59d6bd', '#79a4ff', '#f0b15a'][index % 4]
// Refreshed while the page is on screen only; the polls say they are automatic so they do not keep an idle session alive.
const refresh = { refetchInterval: 60_000, refetchIntervalInBackground: false, refetchOnWindowFocus: true, staleTime: 30_000 } as const
const poll = { headers: backgroundPollHeaders }

const openingRange: Range = 'today'
// notForNextLoad: a period the page does not open with is not asked for ahead on the next load (shared/boot.ts).
const performanceQuery = (days: { from: string; to: string } | null, notForNextLoad: boolean) => ({
  queryKey: queryKeys.dashboard('performance', days?.from, days?.to),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubApi<ApiAnswer<'getDashboardPerformance'>>(`/dashboard/performance?dateFrom=${days!.from}&dateTo=${days!.to}`, { ...poll, signal, notForNextLoad }),
})


const money = (amount: number, currency = 'TRY') => formatMoney(amount, currency || 'TRY', { minimumFractionDigits: 0, maximumFractionDigits: 0 })
const count = (value: number) => value.toLocaleString('tr-TR', { maximumFractionDigits: 0 })
// The integration matrix's helpers live with the shared panel; the overview's tests read them from here.
export { matrixCellText, matrixJobsLink } from './IntegrationStatusPanel'
export { knownCount }
// Series days are Istanbul calendar days (YYYY-MM-DD) and read as such; noon keeps the name of the day in any clock.
const dayLong = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'long', year: 'numeric', weekday: 'long' })
const dayShort = (day: string) => { const dayOfMonth = Number(day.slice(8, 10)); return dayOfMonth === 1 ? formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'short' }).replace(/\.$/, '') : String(dayOfMonth) }
// A money axis in the currency the chart shows (the period's main currency), thousands as "B" (bin).
export function axisLabel(value: number, currency = 'TRY') {
  if (value >= 1000) return `${formatMoney(value / 1000, currency, { minimumFractionDigits: 0, maximumFractionDigits: 1 })} B`
  return formatMoney(value || 0, currency, { minimumFractionDigits: 0, maximumFractionDigits: 0 })
}
function niceStep(max: number) {
  const rough = Math.max(1, max) / 5
  const magnitude = 10 ** Math.floor(Math.log10(rough))
  return Math.ceil(rough / magnitude) * magnitude
}

// The breakdown list is measured before it is placed: shown invisibly first, then put under the card, above it when
// the screen has no room below, and against the card's right edge when it would run off the screen's right side. Done on
// every hover or focus, so the very first opening already sits on the right side, fully visible; and when a touch screen's
// mark opens it (there the closed list cannot be measured). Room below ends at a phone's bottom dock.
function placeBreakdown(card: HTMLElement) {
  const tip = card.querySelector<HTMLElement>(':scope > .rr-bd')
  if (!tip) return
  tip.style.cssText = 'display:grid;visibility:hidden'
  const { width, height } = tip.getBoundingClientRect()
  const box = card.getBoundingClientRect()
  const below = viewportBottomEdge() - box.bottom - 14
  tip.style.cssText = !width ? '' : `${height > below && box.top > below ? 'top:auto;bottom:calc(100% + 6px);' : ''}${box.left + width > innerWidth - 8 ? 'left:auto;right:0' : ''}`
}

const placeTip = (event: { currentTarget: HTMLElement }) => placeBreakdown(event.currentTarget)
const placeOnHover = { onMouseEnter: placeTip, onFocus: placeTip }

// One breakdown per store, shown when the card is hovered.
function Breakdown({ rows, id }: { rows: BreakdownRow[]; id?: string }) {
  return rows.length ? <div id={id} className="rr-tip rr-bd" role="tooltip">{rows.map(row => <div className={`rr-bd-r${row.total ? ' rr-bd-total' : ''}`} key={row.key} data-to={row.to}>{row.code ? <RrLogo code={row.code} /> : <i aria-hidden="true" />}<span>{row.name}</span><b className="rr-num">{row.value}</b></div>)}</div> : null
}

// Daily revenue: area and line for this period, dashed line for the previous one. The day tooltip follows the
// pointer, above it when the page has room there, otherwise below.
// An hourly chart (a one-day period) compares each hour with the same hour of the previous day.
function RevenueChart({ points, previous, currency, value = point => point.amount, axis = amount => axisLabel(amount, currency), hourly = false }: { points: DayPoint[]; previous: DayPoint[]; currency: string; value?: (point: DayPoint) => number; axis?: (value: number) => string; hourly?: boolean }) {
  const [hover, setHover] = useState<{ index: number; x: number; y: number; touch?: boolean } | null>(null)
  const chartRef = useRef<HTMLDivElement>(null)
  const tipRef = useRef<HTMLDivElement>(null)
  const W = 760, H = 260, L = 64, R = 12, T = 12, B = 30
  const max = niceStep(Math.max(1, ...points.map(value), ...previous.map(value))) * 5
  const x = (index: number, length = points.length) => L + (length > 1 ? index / (length - 1) : 0) * (W - L - R)
  const y = (value: number) => T + (1 - value / max) * (H - T - B)
  const line = (series: DayPoint[]) => smoothPath(series.map((point, index) => [x(index, series.length), y(value(point))]))
  const labelStep = Math.max(1, Math.round(points.length / 6))
  useLayoutEffect(() => {
    const tip = tipRef.current, chart = chartRef.current
    if (!tip || !chart || !hover) return
    // A finger covers the point under it: on touch the window opens well above the fingertip, never under it.
    const box = chart.getBoundingClientRect(), width = tip.offsetWidth, height = tip.offsetHeight, gap = hover.touch ? 64 : 14
    const left = Math.max(0, Math.min(box.width - width, hover.x - box.left - width / 2))
    const above = hover.touch || hover.y - height - gap >= 8
    tip.style.left = `${left}px`
    tip.style.top = `${above ? hover.y - box.top - height - gap : hover.y - box.top + gap + 4}px`
    tip.style.visibility = ''
  }, [hover])
  // Mouse: the point under the pointer. Touch: the point stays shown while the finger is held on the chart and follows
  // it sideways (the chart keeps the page's vertical scroll); it closes when the finger lifts.
  const move = (event: ReactPointerEvent<HTMLDivElement>) => {
    if ((event.target as Element).closest('.rr-ctip')) return
    const box = event.currentTarget.getBoundingClientRect()
    const px = (event.clientX - box.left) / box.width * W
    const index = Math.max(0, Math.min(points.length - 1, Math.round((px - L) / (W - L - R) * (points.length - 1))))
    setHover({ index, x: event.clientX, y: event.clientY, touch: event.pointerType !== 'mouse' })
  }
  const point = hover ? points[hover.index] : null
  const before = hover ? (hourly ? previous[hover.index] ?? null : points[hover.index - 1] ?? previous[previous.length - 1]) : null
  return <div ref={chartRef} className="rr-chart" onPointerMove={move} onPointerDown={event => { if (event.pointerType !== 'mouse') { event.currentTarget.setPointerCapture?.(event.pointerId); move(event) } }} onPointerUp={event => { if (event.pointerType !== 'mouse') setHover(null) }} onPointerCancel={() => setHover(null)} onPointerLeave={event => { if (event.pointerType === 'mouse') setHover(null) }} onContextMenu={event => event.preventDefault()}>
    <svg viewBox={`0 0 ${W} ${H}`} role="img" aria-label={hourly ? 'Saatlik ciro grafiği' : 'Günlük ciro grafiği'}>
      <g className="rr-grid">{Array.from({ length: 6 }, (_, index) => { const value = max / 5 * index; return <g key={index}><line x1={L} x2={W - R} y1={y(value)} y2={y(value)} /><text x={L - 10} y={y(value) + 4} textAnchor="end">{axis(value)}</text></g> })}</g>
      <g className="rr-xax">{points.map((item, index) => index % labelStep === 0 || (!item.label && Number(item.day.slice(8, 10)) === 1) ? <text key={item.day} x={x(index)} y={H - 8} textAnchor="middle">{item.label ?? dayShort(item.day)}</text> : null)}</g>
      <path className="rr-area" d={`${line(points)} L${x(points.length - 1)} ${y(0)} L${x(0)} ${y(0)} Z`} />
      {previous.length > 0 && <path className="rr-prev" d={line(previous)} />}
      <path className="rr-cur" d={line(points)} />
      {/* A one-day period has no line to draw: its value (and the previous day's) shows as a point. */}
      {points.length === 1 && <circle className="rr-hp" cx={x(0)} cy={y(value(points[0]))} r="4.5" />}
      {previous.length === 1 && points.length === 1 && <circle className="rr-hp rr-hp-prev" cx={x(0)} cy={y(value(previous[0]))} r="3.5" />}
      {hover && point && <><line className="rr-hl" x1={x(hover.index)} x2={x(hover.index)} y1={T} y2={H - B} /><circle className="rr-hp" cx={x(hover.index)} cy={y(value(point))} r="4.5" /></>}
    </svg>
    {hover && point && <div ref={tipRef} className="rr-ctip" style={{ visibility: 'hidden' }}><b>{point.label ? `${dayLong(point.day.slice(0, 10))}, ${point.label}–${point.label.slice(0, 2)}:59` : dayLong(point.day)}</b><table><thead><tr><th scope="col" /><th scope="col">{hourly ? 'Bu Saat' : 'Seçilen Gün'}</th><th scope="col">{hourly ? 'Önceki Gün Aynı Saat' : 'Önceki Gün'}</th></tr></thead><tbody>
      <tr><td>Sipariş</td><td className="rr-num">{count(point.orderCount)}</td><td className="rr-num">{before ? count(before.orderCount) : '—'}</td></tr>
      <tr><td>Ürün (Adet)</td><td className="rr-num">{count(point.productQuantity)}</td><td className="rr-num">{before ? count(before.productQuantity) : '—'}</td></tr>
      <tr><td>Kargo (Paket)</td><td className="rr-num">{count(point.packageCount)}</td><td className="rr-num">{before ? count(before.packageCount) : '—'}</td></tr>
      <tr><td>Ciro</td><td className="rr-num"><b>{money(point.amount, currency)}</b></td><td className="rr-num">{before ? money(before.amount, currency) : '—'}</td></tr>
      {(point.returnedOrderCount > 0 || (before?.returnedOrderCount ?? 0) > 0) && <tr><td>Ciroya Dahil İade</td><td className="rr-num">{money(point.returnedAmount, currency)}</td><td className="rr-num">{before ? money(before.returnedAmount, currency) : '—'}</td></tr>}
    </tbody></table></div>}
  </div>
}

// Option A of genel-bakis-platform-sekmeleri.html: one metric of the performance card. The cells that can be drawn
// pick the chart's metric; the bar shows where the latest day sits between the weakest and the strongest one.
// hint is a word or two beside the label ("İadeler Dahil"); tip says under the pointer how the figure is worked out.
function KpiCell({ icon: cardIcon, label, hint, tip, value: readValue, noSource, noPrevious, delta, note, avgLabel = 'Günlük Ortalama', avg, min, max, position, on, onPick, loading, unit }: { icon: CardIconName; loading?: boolean; unit?: ReactNode; label: string; hint?: string; tip?: string; value: string; noSource?: boolean; noPrevious?: boolean; delta: [string, boolean] | null; note?: string; avgLabel?: string; avg: string; min: string; max: string; position: number; on?: boolean; onPick?: () => void }) {
  const value = noSource ? '—' : readValue
  return <div className={`rr-kc${on ? ' rr-on' : ''}${onPick ? ' rr-pick' : ''}${loading ? ' rr-kc-wait' : ''}`} title={tip} role={onPick ? 'tab' : undefined} aria-selected={onPick ? Boolean(on) : undefined} tabIndex={onPick ? 0 : undefined} onClick={onPick} onKeyDown={event => { if (onPick && (event.key === 'Enter' || event.key === ' ')) { event.preventDefault(); onPick() } }}>
    <CardBackgroundIcon name={cardIcon} />
    <small>{label}{hint && <span className="rr-kc-hint">, {hint}</span>}</small><strong className={value === '—' ? 'rr-num rr-op-empty' : 'rr-num'}>{loading ? <span className="rr-kc-skel" role="status" aria-label="Yükleniyor" /> : <><CountUp value={value} />{unit && value !== '—' && <span className="rr-op-x">{unit}</span>}</>}</strong>
    {noPrevious ? <span className="rr-trend"><ChangePill change={null} noData /></span>
      : delta ? <span className="rr-trend"><ChangePill change={trendChange(delta)} title="Önceki döneme göre" /></span>
      : note !== undefined ? <span className="rr-trend"><em>{note}</em></span> : <span className="rr-trend"><ChangePill change={null} /><em>önceki dönem</em></span>}
    <span className="rr-avg">{avgLabel} <b className="rr-num">{avg}</b></span>
    <div className="rr-krange" role="img" aria-label={`${min} – ${max}`}><span className="rr-kbar"><i style={{ left: `${Math.max(0, Math.min(1, position)) * 100}%` }} /></span><span className="rr-kends"><span className="rr-num">{min}</span><span className="rr-num">{max}</span></span></div>
  </div>
}

// What a cell shows while its figures are not read: no average, no range, no change against the previous period.
const unreadFigures = { value: '—', delta: null, note: '—', avg: '—', min: '—', max: '—' }

function dailyStats(values: number[], format: (value: number) => string, average: number) {
  if (!values.length) return { avg: format(0), min: format(0), max: format(0), position: 0.5 }
  const low = Math.min(...values), high = Math.max(...values), today = values[values.length - 1]
  return { avg: format(average), min: format(low), max: format(high), position: high > low ? (today - low) / (high - low) : 0.5 }
}

export function DashboardPage() {
  const navigate = useNavigate()
  // Periods are Istanbul calendar days, whatever the browser's clock says.
  const today = istanbulDateKey()
  // The panel opens on today (owner's call, 1 Nov 2026): hour by hour, against yesterday up to the same hour.
  const [range, setRange] = useState<Range>(openingRange)
  const [custom, setCustom] = useState({ from: today, to: today })
  // The store picked in the channel list filters the whole performance card; the metric picks what the chart draws.
  const [channel, setChannel] = useState('ALL')
  // Touch screens: the operation card whose store breakdown is open from its "?" (a tap on the card itself opens its list).
  const [breakdownOpen, setBreakdownOpen] = useState<string | null>(null)
  useEffect(() => {
    if (!breakdownOpen) return
    const card = document.querySelector<HTMLElement>('.rr-opcard.rr-bd-open')
    if (card) placeBreakdown(card)
    const close = (event: Event) => { if (!(event.target instanceof Element && event.target.closest('.rr-op-q'))) setBreakdownOpen(null) }
    const escape = (event: KeyboardEvent) => { if (event.key === 'Escape') setBreakdownOpen(null) }
    document.addEventListener('pointerdown', close)
    document.addEventListener('keydown', escape)
    window.addEventListener('scroll', close, { passive: true })
    return () => { document.removeEventListener('pointerdown', close); document.removeEventListener('keydown', escape); window.removeEventListener('scroll', close) }
  }, [breakdownOpen])
  // The Yeniden Gönderim card: the same query and the same figure as the Siparişler page's card (resends not handed to the carrier,
  // hand-added ones included; an old typed count is not added since 23 Nov 2026).
  const resentSummary = useQuery({ queryKey: queryKeys.orders('summary', 'resent-not-shipped'), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getOrdersSummary'>>(`/orders/summary?${resentPendingParams()}`, { signal }), staleTime: 30_000, refetchInterval: 60_000 })
  const resentWaiting = resentSummary.isError || resentSummary.data === undefined ? undefined : resentSummary.data.resent ?? 0
  const [metric, setMetric] = useState<0 | 1 | 2>(0)
  const [noticeClosed, setNoticeClosed] = useState(false)
  const [toast, setToast] = useState<{ kind: 'success' | 'error'; message: string } | null>(null)
  // Bekleyen Siparişler reads the menu badge's own query (the Siparişler page's Bekleyen tab), not the worker's snapshot:
  // the badge and the card are one answer and refresh together on every order change.
  const pendingSummary = useQuery(pendingOrdersQuery)
  const bootstrap = useQuery({ queryKey: queryKeys.dashboardBootstrap(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getDashboardBootstrap'>>('/dashboard/bootstrap', { ...poll, signal }), ...refresh })
  const invoiceSummary = useQuery({ queryKey: queryKeys.invoiceWorkspaceSummary(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getInvoiceWorkspaceSummary'>>('/invoice-workspace/summary', { ...poll, signal }), ...refresh })
  const productSummary = useQuery({ queryKey: queryKeys.products('summary'), queryFn: ({ signal }) => hubApi<ApiAnswer<'getProductsSummary'>>('/products/summary', { ...poll, signal }), ...refresh })
  // The Hakediş tab's own read (same key, same reader, all marketplaces): the card and the tab show one figure.
  const payouts = useQuery({ queryKey: queryKeys.reportsPayouts(''), queryFn: async ({ signal }) => readPayouts(await hubApi<ApiAnswer<'getReportsPayouts'>>('/reports/payouts?', { ...poll, signal })), refetchInterval: 300_000, refetchIntervalInBackground: false, refetchOnWindowFocus: true, staleTime: 60_000 })
  // No active connection (or not the chosen store) feeds the cards: their big numbers read a dash (shared rule, shared/metric-value.ts).
  const noSource = useMetricSource({ connectionId: channel }) === false
  // A custom range picked only halfway asks for nothing until its end is picked too.
  const days = periodDays(range, custom, today)
  // Today's cancellations, each counted on the day the marketplace says it happened.
  const cancellations = useQuery({ queryKey: queryKeys.dashboard('cancellations', today), queryFn: ({ signal }) => hubApi<ApiAnswer<'getDashboardCancellations'>>(`/dashboard/cancellations?day=${today}`, { ...poll, signal }), ...refresh })
  const performance = useQuery({ placeholderData: keepPreviousData, ...performanceQuery(days, range !== openingRange), enabled: days !== null, ...refresh })
  // The other ready-made periods are not part of the page's start: one is read as soon as its button is pressed or focused,
  // and all of them, one at a time, once the page has been left alone for 5 s after the first period came.
  const queryClient = useQueryClient()
  const readAhead = async (other: Range) => {
    const span = other === 'custom' ? null : periodDays(other, custom, today)
    if (span) await queryClient.prefetchQuery({ ...performanceQuery(span, true), staleTime: 60_000 })
  }
  const readAheadOnTouch = (other: Range) => { if (other !== range) void readAhead(other) }
  const performanceReady = performance.isSuccess
  useEffect(() => {
    if (!performanceReady) return
    let cancelled = false
    const stop = whenPageQuiet(() => void prefetchInTurn(presetOrder.map(other => () => readAhead(other)), () => cancelled))
    return () => { cancelled = true; stop() }
  // eslint-disable-next-line react-hooks/exhaustive-deps -- once per day, after the first period has loaded
  }, [performanceReady, today])

  const metrics = bootstrap.data?.metrics
  // Entegrasyon Durumu stands at the page's end: its stores, their webhooks (some ask the marketplace) and the nightly check
  // are read when it comes near the screen, after the cards above it.
  const integrationPanel = useRef<HTMLElement>(null)
  const integration = useIntegrationHealth(useNearViewport(integrationPanel, performance.isFetched))
  const [integrationHeight] = useState(() => lastPageLayout(window.location.pathname + window.location.search, sidebarPinnedSetting())?.at(-1)?.[1])
  // The report also names stores that are switched off or wait for new credentials; the live list wins where both have one.
  const channels = new Map([...(performance.data?.channels ?? []), ...(bootstrap.data?.channels ?? [])].map(item => [item.connectionId, item]))
  const data = performance.data
  // The previous period's figures, kept on screen while a new period loads, would show under the new period's name.
  const loading = performance.isLoading || performance.isPlaceholderData
  // Not read (the request failed): the figures are unknown and read a dash, never 0 (shared/metric-value.ts).
  const unread = !loading && !data
  const currency = primaryCurrency(data?.current ?? [])
  // A one-day period is drawn and measured hour by hour, up to the hour the day has reached.
  const hourly = Boolean(data && data.from === data.to && data.currentHours)
  const lastHour = data && data.partialDay ? istanbulHour(data.currentEnd) : 23
  const series = data ? (hourly ? hourSeries(data.currentHours ?? [], data.from, channel, currency, lastHour) : daySeries(data.current, data.from, data.to, channel, currency)) : []
  const previousSeries = data ? (hourly ? hourSeries(data.previousHours ?? [], data.previousFrom, channel, currency, lastHour) : daySeries(data.previous, data.previousFrom, data.previousTo, channel, currency)) : []
  // Ciro, Toplam Sipariş and Ortalama Sepet on one basis, returns included (the report's Kâr Hesabı Satış Tutarı is the same figure; its Net Ciro takes returns off).
  const { amount: total, orders, units, basket } = periodFigures(series)
  const { amount: previousTotal, orders: previousOrders, basket: previousBasket } = periodFigures(previousSeries)
  // A previous period starting before the chosen stores' first order has no data source for part of it: no comparison.
  const noPrevious = data ? !previousHasData(data.previousFrom, dataStartsOn(data, channel)) : false
  const foreign = data ? otherCurrencies(data.current, channel, currency) : []
  const dayCount = Math.max(1, series.length)
  const storeTotals = data ? channelTotals(data, currency) : []
  const channelAmount = storeTotals.reduce((sum, item) => sum + item.amount, 0)
  const channelOrders = storeTotals.reduce((sum, item) => sum + item.orders, 0)
  const channelShares = storeTotals.map((item, index) => ({ ...item, color: platformColor(item.platformCode, index), share: channelAmount > 0 ? item.amount / channelAmount * 100 : channelOrders > 0 ? item.orders / channelOrders * 100 : 0 }))
  const selected = channel === 'ALL' ? null : channels.get(channel) ?? null
  const selectedName = selected?.displayName ?? storeTotals.find(item => item.connectionId === channel)?.name ?? ''
  const periodText = range === 'custom' ? 'Seçilen dönem' : periodLabel(range)
  const chartValues: Array<[(point: DayPoint) => number, (value: number) => string, string]> = [
    [point => point.amount, value => axisLabel(value, currency), hourly ? 'Saatlik Ciro' : 'Günlük Ciro'],
    [point => point.orderCount, value => count(value), hourly ? 'Saatlik Sipariş' : 'Günlük Sipariş'],
    [point => point.orderCount ? point.amount / point.orderCount : 0, value => axisLabel(value, currency), hourly ? 'Saatlik Ortalama Sepet' : 'Günlük Ortalama Sepet'],
  ]
  const errors = [bootstrap.error, pendingSummary.error, invoiceSummary.error, cancellations.error, resentSummary.error, payouts.error, productSummary.error, performance.error, integration.matrix.error].filter(Boolean)
  const loadingValue = (busy: boolean, value: number | undefined) => { const known = knownCount(busy, value); return known === null ? '—' : count(known) }
  // The bar places the latest finished day (or hour) between the weakest and strongest ones. The day still running
  // is left out: just after midnight it is near zero, which pinned the low end to 0 and the dot to the left.
  const finished = data?.partialDay && series.length > 1 ? series.slice(0, -1) : series
  const revenueStats = dailyStats(finished.map(point => point.amount), value => money(value, currency), total / dayCount)
  const orderStats = dailyStats(finished.map(point => point.orderCount), count, orders / dayCount)
  const basketStats = dailyStats(finished.filter(point => point.orderCount > 0).map(point => point.amount / point.orderCount), value => money(value, currency), basket)
  const products = productSummary.data
  // The products of the pending orders (ordered less cancelled), from the same orders the Bekleyen Siparişler card counts.
  const pending = pendingSummary.data
  const pendingUnits = pending?.pendingUnitsByConnection ?? undefined
  const pendingUnitTotal = pendingUnits ? Object.values(pendingUnits).reduce((sum, value) => sum + value, 0) : undefined
  // Per store "N paket · M adet": the orders and their products; what is not known is left out, never shown as 0.
  const pendingRows: BreakdownRow[] = [...new Set([...Object.keys(pending?.pendingByConnection ?? {}), ...Object.keys(pendingUnits ?? {})])]
    .map(key => ({ key, orders: pending?.pendingByConnection?.[key], units: pendingUnits?.[key] }))
    .filter(item => (item.orders ?? 0) > 0 || (item.units ?? 0) > 0)
    .sort((left, right) => (right.orders ?? 0) - (left.orders ?? 0) || (right.units ?? 0) - (left.units ?? 0))
    .map(item => { const shop = channels.get(item.key); return { key: item.key, code: shop?.platformCode ?? '', name: shop?.displayName ?? 'Kaldırılmış mağaza', value: [item.orders === undefined ? '' : `${count(item.orders)} paket`, item.units === undefined ? '' : `${count(item.units)} adet`].filter(Boolean).join(', ') } })
  const breakdown = (counts: Record<string, number> | undefined) => Object.entries(counts ?? {}).filter(([, value]) => value > 0).sort((left, right) => right[1] - left[1])
    .map(([connectionId, value]) => { const store = channels.get(connectionId); return { key: connectionId, code: store?.platformCode ?? '', name: store?.displayName ?? 'Kaldırılmış mağaza', value: `${count(value)} adet` } })
  const store = (connectionId: string) => channels.get(connectionId)
  const cancelled = cancellations.data?.stores
  const cancelTotal = (pick: (row: CancellationRow) => number) => (cancelled ?? []).reduce((total, row) => total + pick(row), 0)
  // Whole cancellations are the card's number under "İptal"; orders left open with fewer products follow as
  // "N Kısmi İptal" only when there are some. Cancellations whose time the marketplace does not give are listed apart.
  // A store's row says how many orders were cancelled whole and how many in part, the part that is 0 left out; the
  // cancelled units are not shown (owner, 9 Nov 2026: the orders matter, not their products).
  const partialCancels = cancelTotal(row => row.partialOrders)
  // Whole cancellations open the İptal tab, partial ones Kısmi İptal: neither tab lists the other's.
  const partialLink = (platform?: string) => dayCancellationsLink(today, true, platform)
  // The card title stays "İptal"; the partial cancellations sit beside the number (owner, 9 Nov 2026).
  const cancelRows: BreakdownRow[] = (cancelled ?? []).flatMap(row => {
    const name = store(row.connectionId)?.displayName ?? 'Kaldırılmış mağaza', code = store(row.connectionId)?.platformCode ?? ''
    const known = row.cancelledOrders + row.partialOrders
    return [
      ...(known ? [{
        key: row.connectionId, code, name, to: dayCancellationsLink(today, !row.cancelledOrders, code),
        value: <>{row.cancelledOrders ? `${count(row.cancelledOrders)} sipariş` : ''}{row.cancelledOrders && row.partialOrders ? ', ' : ''}{row.partialOrders ? <span data-to={partialLink(code)}>{count(row.partialOrders)} kısmi</span> : null}</>,
      }] : []),
      ...(row.unknownTimeOrders ? [{ key: `${row.connectionId}-unknown`, code, name: `${name} (Zamanı Bilinmiyor)`, value: `${count(row.unknownTimeOrders)} sipariş` }] : []),
    ]
  })
  // A figure inside a card with a list of its own (data-to) opens that one: a link cannot hold another link.
  const openPart = (event: ReactMouseEvent | ReactKeyboardEvent) => {
    const to = (event.target as Element).closest<HTMLElement>('[data-to]')?.dataset.to
    if (!to || ('key' in event && event.key !== 'Enter')) return
    event.preventDefault()
    if (event.ctrlKey || event.metaKey) window.open(to)
    else void navigate(to)
  }
  const dueSoon = knownCount(invoiceSummary.isLoading, invoiceSummary.data?.dueSoonCount)
  const opsRead: Array<[CardIconName, string, number | null, 'warn' | 'bad' | '', string, Record<string, number> | BreakdownRow[] | undefined, ReactNode?]> = [
    // "N Paket | M Adet Ürün": the units are left out while they are not known (an older API), never shown as 0.
    ['orders', 'Bekleyen Siparişler', knownCount(pendingSummary.isPending, pendingSummary.isError ? undefined : pending?.pending), 'warn', dashboardOperationalLinks.pendingOrders, pendingRows, <><span className="rr-op-unit">Paket</span>{pendingUnitTotal !== undefined && <span className="rr-op-2nd">{' '}<span className="rr-op-sep" aria-hidden="true">|</span>{' '}{count(pendingUnitTotal)} <span className="rr-op-adet">Adet </span>Ürün</span>}</>],
    ['clock', 'Geciken Siparişler', knownCount(bootstrap.isLoading, metrics?.lateOrders), 'bad', dashboardOperationalLinks.lateOrders, metrics?.lateByConnection],
    ['returns', 'Bekleyen İadeler', knownCount(bootstrap.isLoading, metrics?.pendingReturns), 'warn', dashboardOperationalLinks.pendingReturns, metrics?.pendingReturnsByConnection],
    // "N Bekleyen | M Yaklaşan": M is the former Yaklaşan Faturalar count (delivered 4+ days ago, still awaiting an invoice;
    // DashboardMetricPolicy.InvoiceReminderStartDays),
    // left out while it is not known, never shown as 0. The card opens the pending list; the due list is a tab there.
    ['invoicePending', 'Faturalar', knownCount(invoiceSummary.isLoading, invoiceSummary.data?.uninvoicedCount), '', dashboardOperationalLinks.pendingInvoices, undefined, <><span className="rr-op-x-part"><span className="rr-op-x-word rr-op-unit">Bekleyen</span>{dueSoon !== null && <span className="rr-op-2nd">{' '}<span className="rr-op-sep" aria-hidden="true">|</span></span>}</span>{dueSoon !== null && <span className="rr-op-2nd">{' '}<span className="rr-op-x-part">{count(dueSoon)} Yaklaşan</span></span>}</>],
    // Today's cancellations; the section is about today, so the label does not repeat it.
    ['packageX', 'İptal', knownCount(cancellations.isLoading, cancelled ? cancelTotal(row => row.cancelledOrders + row.partialOrders) : undefined), 'bad', dayCancellationsLink(today, partialCancels > 0 && !cancelTotal(row => row.cancelledOrders)), cancelRows, cancelled ? <><span className="rr-op-unit">Sipariş</span>{partialCancels ? <span className="rr-op-2nd">{' '}<span className="rr-op-sep" aria-hidden="true">|</span>{' '}<span className="rr-op-partial" role="link" tabIndex={0} data-to={partialLink()}>{count(partialCancels)} Kısmi İptal</span></span> : null}</> : undefined],
    // Resends waiting for the carrier (exchanges included): the Siparişler card's count; it opens the Yeniden Gönderimler tab and turns orange while any wait.
    ['refresh', 'Yeniden Gönderim', knownCount(resentSummary.isPending, resentWaiting), (resentWaiting ?? 0) > 0 ? 'warn' : '', dashboardOperationalLinks.resentOrders, undefined, <span className="rr-op-unit">Paket</span>],
  ]
  const payout: NearestPayout = noSource ? { state: 'unknown' } : nearestPayout(payouts.isError ? undefined : payouts.data, today)
  const ops = noSource ?opsRead.map(row => { const next = [...row] as typeof row; next[2] = null; next[6] = undefined; return next }) : opsRead
  // The file is made from the data on screen only once it belongs to the chosen period and store.
  const reportReady = Boolean(data) && days !== null && !performance.isPlaceholderData && !performance.isFetching && data!.from === days.from && data!.to === days.to
  async function downloadReport() {
    if (!reportReady || !data) return
    const report = revenueReport(data, channel, selectedName)
    try {
      await saveText(report.content, report.name, 'text/csv;charset=utf-8')
      setToast({ kind: 'success', message: `${report.name} indirildi (${report.columns.join(', ')}).` })
    } catch (reason) { if (!saveCancelled(reason)) setToast({ kind: 'error', message: saveFailedMessage }) }
  }

  return <section className="content f3 rr rr-dashboard" aria-label="Genel Bakış">
    <div className="rr-ph"><div><div className="rr-crumb">Operasyon Merkezi</div><h1>Genel Bakış</h1></div><div className="rr-acts">
      <button type="button" className="rr-btn" onClick={() => void downloadReport()} disabled={!reportReady} title={reportReady ? undefined : 'Rapor verisi hazırlanıyor'}><RrIcon name="download" />Raporu İndir</button>
    </div></div>
    {errors.length > 0 && !noticeClosed && <div className="rr-callout rr-warn" role="status"><RrIcon name="alert" /><span><b>Bazı rapor verileri alınamadı.</b> Görünen değerler kısmi olabilir; birkaç dakika içinde tekrar denenir.</span><button type="button" className="rr-icon-btn" onClick={() => setNoticeClosed(true)} aria-label="Uyarıyı kapat"><RrIcon name="close" /></button></div>}
    <section className="rr-dsect" aria-label="Operasyon Metrikleri"><div className="rr-opgrid">{ops.map(([kind, label, value, tone, to, byConnection, detail]) => {
      const breakdownRows = Array.isArray(byConnection) ? byConnection : breakdown(byConnection)
      const toggleBreakdown = (event: ReactMouseEvent | ReactKeyboardEvent) => { event.preventDefault(); event.stopPropagation(); setBreakdownOpen(open => open === kind ? null : kind) }
      // On touch screens the card's "?" shows which stores the figure comes from, without opening the card's list.
      const mark = breakdownRows.length ? <span className="rr-op-q" role="button" tabIndex={0} aria-label={`${label}: mağazalara göre`} aria-controls={`rr-bd-${kind}`} aria-expanded={breakdownOpen === kind} onClick={toggleBreakdown} onKeyDown={event => { if (event.key === 'Enter' || event.key === ' ') toggleBreakdown(event) }}><UiIcon name="alert" size={14} /></span> : null
      const body = <><CardBackgroundIcon name={kind} tone={tone && value ? tone : undefined} /><span className="rr-op-t"><small>{label}{mark}</small><strong className={value == null ? 'rr-num rr-op-empty' : 'rr-num'}>{value == null ? '—' : <CountUp value={count(value)} />}{value != null && detail && <span className="rr-op-x">{detail}</span>}</strong></span><RrIcon name="arrowR" /><Breakdown rows={breakdownRows} id={`rr-bd-${kind}`} /></>
      // The İptal card is red when it counts any, but its pulsing dot only marks orders cancelled in part.
      const className = `rr-opcard${tone && value ? ` rr-${tone}` : ''}${kind === 'packageX' && !partialCancels ? ' rr-nodot' : ''}${breakdownOpen === kind ? ' rr-bd-open' : ''}`
      // A narrow four-column grid leaves the second figure out (dashboard-sade.css); Faturalar keeps both under the pointer.
      const title = kind === 'invoicePending' && value != null && dueSoon !== null ? `${count(value)} Bekleyen | ${count(dueSoon)} Yaklaşan` : undefined
      return <Link key={kind} className={className} to={to} title={title} onClick={openPart} onKeyDown={openPart} {...placeOnHover}>{body}</Link>
    })}{(() => {
      // Gelecek Hakediş: the nearest payout to come, as the Hakediş tab's Sıradaki Ödeme shows it; two columns wide.
      const label = payout.state === 'known' && payout.todayDay ? 'Bugünkü Hakediş' : 'Gelecek Hakediş'
      // Every marketplace of the day, Trendyol's regions apart (pending payers, then the ones already paid), closed by the day's total.
      const paid = payout.state === 'known' ? payout.paid : null
      const rows: BreakdownRow[] = payout.state === 'known' && (payout.platforms.length > 1 || paid || payout.payers.length > 1) ? [
        ...payout.platforms.map(item => ({ key: item.key, code: item.code, name: `${platformName(item.code)}${item.label ? ` ${item.label}` : ''}`, value: formatTl(item.amount) })),
        ...(paid ? [
          ...paid.groups.map(group => ({ key: `paid:${group.key}`, code: group.code, name: `${platformName(group.code)}${group.label ? ` ${group.label}` : ''}`, value: formatTl(group.amount) })),
          { key: 'total-day', code: '', name: 'Günün Toplamı', value: formatTl(paid.total), total: true },
      ] : []),
      ] : []
      const toggle = (event: ReactMouseEvent | ReactKeyboardEvent) => { event.preventDefault(); event.stopPropagation(); setBreakdownOpen(open => open === 'payout' ? null : 'payout') }
      const mark = rows.length ? <span className="rr-op-q" role="button" tabIndex={0} aria-label={`${label}: pazaryerlerine göre`} aria-controls="rr-bd-payout" aria-expanded={breakdownOpen === 'payout'} onClick={toggle} onKeyDown={event => { if (event.key === 'Enter' || event.key === ' ') toggle(event) }}><UiIcon name="alert" size={14} /></span> : null
      const note = payout.state === 'none' ? 'Bekleyen Hakediş Yok' : payout.state === 'unread' ? 'Hakediş Kayıtları Okunmadı' : null
      return <Link key="payout" className={`rr-opcard rr-op-payout${breakdownOpen === 'payout' ? ' rr-bd-open' : ''}`} to="/reports?view=payouts" {...placeOnHover}>
        <CardBackgroundIcon name="wallet" /><span className="rr-op-t"><small>{label}{mark}</small>
          {payout.state === 'known'
            ? <strong className="rr-num"><CountUp value={formatTl(payout.amount)} /><span className="rr-op-x"><span className="rr-op-day" data-short={payoutDayShort(payout.day)}><span>{payoutDayText(payout.day)}</span></span>{payout.payers.length > 0 && <>{' '}<span className="rr-op-sep" aria-hidden="true">|</span>{' '}<span className="rr-op-mp">{payout.payers.map(code => <RrLogo key={code} code={code} />)}{payout.payers.length === 1 ? <span className="rr-op-mp-n">{platformName(payout.payers[0])}</span> : <span className="rr-op-mp-n">{payout.payers.length} Pazaryeri</span>}</span></>}</span></strong>
            : <strong className="rr-num rr-op-empty">—{note && <span className="rr-op-x">{note}</span>}</strong>}
        </span><RrIcon name="arrowR" /><Breakdown rows={rows} id="rr-bd-payout" />
      </Link>
    })()}</div></section>
    <section className="rr-panel rr-pf" style={selected ? { ['--pf-accent' as string]: platformColor(selected.platformCode, 0) } : undefined}>
      <div className="rr-pf-h"><div><h2>Performans</h2><p>{periodText}, {channel === 'ALL' ? 'Tüm Platformlar' : selectedName}</p></div><div className="rr-pf-tools">
        {range === 'custom' && <DateRangePicker className="rr-date" from={custom.from} to={custom.to} onChange={value => setCustom({ from: value.from, to: value.to })} label="Rapor Tarihi" placeholder="Başlangıç – Bitiş" chevron={<RrIcon name="chev" />} />}
        <div className="rr-seg" role="radiogroup" aria-label="Dönem">{PERIODS.map(([value, label]) => <button key={value} type="button" role="radio" aria-checked={range === value} className={range === value ? 'rr-on' : undefined} onPointerDown={() => readAheadOnTouch(value)} onFocus={() => readAheadOnTouch(value)} onClick={() => setRange(value)}><span>{value === 'custom' ? 'Özel' : label}</span></button>)}</div>
      </div></div>
      {days === null && <p className="rr-pf-note" role="status">Raporu görmek için bitiş tarihini de seçin.</p>}
      <div className="rr-kgrid" role="tablist" aria-label="Grafikte gösterilecek metrik">
        <KpiCell noSource={noSource} noPrevious={noPrevious} icon="lira" loading={loading} label="Satış" tip={'Dönemde satılan her şey, iadeler dahil; iptaller hariç.\nRaporlar’daki Net Ciro bu tutardan iadeleri düşer; Kâr Hesabı’ndaki Satış Tutarı ile aynı kuralla hesaplanır (mağaza seçiliyken, Raporlar’da platform süzgeci varken ya da TL dışında satış olduğunda iki tutar farklıdır).'} avgLabel={hourly ? 'Saatlik Ortalama' : 'Günlük Ortalama'} value={loading ? '—' : money(total, currency)} delta={trend(total, previousTotal)} {...revenueStats} {...(unread ? unreadFigures : {})} on={metric === 0} onPick={() => setMetric(0)} />
        <KpiCell noSource={noSource} noPrevious={noPrevious} icon="orders" loading={loading} unit={<><span className="rr-op-unit">Sipariş</span>{' '}<span className="rr-op-sep" aria-hidden="true">|</span>{' '}<CountUp value={count(units)} /> Net Adet</>} label="Toplam Sipariş" tip={'Tutarı olan siparişler, iade edilenler dahil; iptaller hariç.\nNet Adet: müşteride kalan ürün adedi (iptaller ve iadeler düşülür), Raporlar’daki Net Satılan Adet gibi.\nRaporlar’daki Sipariş tutarı okunmayan ve TL dışındaki siparişleri de sayar.'} avgLabel={hourly ? 'Saatlik Ortalama' : 'Günlük Ortalama'} value={loadingValue(loading, orders)} delta={trend(orders, previousOrders)} {...orderStats} {...(unread ? unreadFigures : {})} on={metric === 1} onPick={() => setMetric(1)} />
        <KpiCell noSource={noSource} noPrevious={noPrevious} icon="bag" loading={loading} label="Ortalama Sepet" tip={'Ciro ÷ Toplam Sipariş, ikisi de iadeler dahil.'} avgLabel={hourly ? 'Saatlik Ortalama' : 'Günlük Ortalama'} value={loading || !basket ? '—' : money(basket, currency)} delta={trend(basket, previousBasket)} {...basketStats} {...(unread ? unreadFigures : {})} on={metric === 2} onPick={() => setMetric(2)} />
        <KpiCell noSource={noSource} noPrevious={noPrevious} icon="products" loading={productSummary.isLoading} label="Aktif Ürün" value={loadingValue(productSummary.isLoading, products?.activeCount)} delta={null} note={channel === 'ALL' ? 'Katalogdaki güncel durum' : 'Tüm platformlar'} avgLabel="Stoksuz ürün" avg={loadingValue(productSummary.isLoading, products?.outOfStockCount)} min={`Düşük stok ${loadingValue(productSummary.isLoading, products?.lowStockCount)}`} max={`Toplam ${loadingValue(productSummary.isLoading, products?.totalCount)}`} position={products?.totalCount ? products.activeCount / products.totalCount : 0} />
      </div>
      {!loading && foreign.length > 0 && <p className="rr-pf-note">
        {foreign.length > 0 && <span>Diğer para birimleri: {foreign.map(item => <b key={item.currency} className="rr-num">{money(item.amount, item.currency)} ({count(item.orders)} sipariş) </b>)}</span>}
      </p>}
      {!loading && (data?.unreadableLineOrders ?? 0) > 0 && <p className="rr-pf-note" role="status">
        <span>Tüm mağazalarda <b className="rr-num">{count(data!.unreadableLineOrders!)}</b> siparişte okunamayan ürün satırı var; bu siparişlerin adetleri eksik, PttAVM&apos;de tutarı da eksik olabilir. Siparişler yeniden okunuyor.</span>
      </p>}
      <div className="rr-pf-body">
        <div className="rr-pf-chart"><b className="rr-pf-label">{chartValues[metric][2]}{channel === 'ALL' ? '' : `: ${selectedName}`}</b>
          {loading ? <div className="rr-chart rr-chart-wait" aria-hidden="true" style={{ aspectRatio: '760 / 260' }} /> : series.some(point => chartValues[metric][0](point) > 0) ? <RevenueChart key={metric} hourly={hourly} points={series} previous={previousSeries} currency={currency} value={chartValues[metric][0]} axis={chartValues[metric][1]} /> : unread ? <EmptyState icon="chart" title="Gelir Verisi Okunamadı">Bu dönemin gelir verisi okunamadı.</EmptyState> : <EmptyState icon="chart" title="Gelir Verisi Yok">Bu dönem için gelir verisi bulunmuyor.</EmptyState>}
          <div className="rr-legend"><span><i className="rr-lg-cur" />Bu Dönem</span><span><i className="rr-lg-prev" />Önceki Dönem</span></div></div>
        <div className="rr-pf-chan">
          <div className="rr-pf-chan-h"><b>Kanallara Göre Ciro</b>{selected && <span className="rr-ftag"><RrLogo code={selected.platformCode} />{selectedName}<button type="button" onClick={() => setChannel('ALL')} aria-label="Mağaza süzgecini kaldır"><RrIcon name="close" /></button></span>}</div>
          {channelShares.length ? <>
            <span className="rr-stack" aria-hidden="true">{channelShares.map(item => <i key={item.connectionId} style={{ width: `${item.share}%`, background: item.color }} />)}</span>
            <div className={`rr-crows${performance.isPlaceholderData ? ' rr-crows-wait' : ''}`}>{channelShares.map(item => { const on = channel === item.connectionId; const delta = trend(item.amount, item.previousAmount); return <button key={item.connectionId} type="button" className={`rr-crow${on ? ' rr-on' : channel !== 'ALL' ? ' rr-dim' : ''}`} aria-pressed={on} onClick={() => setChannel(on ? 'ALL' : item.connectionId)}><RrLogo code={item.platformCode} /><span className="rr-ct"><span><b>{item.name}</b><small className="rr-num">{money(item.amount, currency)}</small></span><span className="rr-cbar"><i style={{ width: `${item.share}%`, background: item.color }} /></span></span><span className="rr-cv"><b className="rr-num">%{item.share.toLocaleString('tr-TR', { maximumFractionDigits: 0 })}</b>{data && !previousHasData(data.previousFrom, dataStartsOn(data, item.connectionId)) ? <ChangePill change={null} noData /> : delta ? <ChangePill change={trendChange(delta)} title="Önceki döneme göre" /> : <ChangePill change={null} />}</span></button> })}</div>
          </> : unread ? <EmptyState icon="platforms" title="Kanal Dağılımı Okunamadı">Bu dönemin kanal dağılımı okunamadı.</EmptyState> : <EmptyState icon="platforms" title="Kanal Dağılımı Yok">Bu dönem için kanal dağılımı bulunmuyor.</EmptyState>}
          <Link className="rr-btn rr-link" to="/integrations">Kanalları Yönet <RrIcon name="arrowR" /></Link>
        </div>
      </div>
    </section>
    <IntegrationStatusPanel integration={integration} panelRef={integrationPanel} reservedHeight={integrationHeight} />
    {toast && <NoticeToast kind={toast.kind} title={toast.kind === 'error' ? 'Rapor İndirilemedi' : 'Rapor İndirildi'} message={toast.message} onClose={() => setToast(null)} durationMs={6000} />}
  </section>
}
