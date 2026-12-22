import type { ApiAnswer } from '../../shared/api/api-answer'
// The performance panel's arithmetic, kept apart from the page so it can be tested. The server sends one row per
// Istanbul calendar day × store × currency for the chosen period and the previous one of equal elapsed time
// (GET /dashboard/performance); everything here only adds those rows up.
// The server's amount leaves returned orders out; the panel's revenue (ciro) is everything sold, returns included,
// with the returned part still shown apart. The server's order count has the returned orders in it as well, so
// Ortalama Sepet is that ciro over those orders: the report's Satış Tutarı ÷ Tutarı Olan Sipariş, not its Net Ciro.

import { dateRangePresets } from '../../shared/date-range'
import { newChangeText } from '../../shared/components/ChangePill'
import { roundPercent } from '../../shared/percent-rounding'

export type PerformanceRow = { day: string; connectionId: string; currency: string; amount: number; orderCount: number; productQuantity: number; packageCount: number; returnedAmount: number; returnedOrderCount: number }
export type Performance = ApiAnswer<'getDashboardPerformance'>
export type HourRow = Omit<PerformanceRow, 'day'> & { hour: string }
// day is the calendar day, or the hour key ("yyyy-MM-ddTHH:00") of an hourly series; label is the axis text then.
export type DayPoint = { day: string; label?: string; amount: number; orderCount: number; productQuantity: number; packageCount: number; returnedAmount: number; returnedOrderCount: number }
// The ready periods are the shared date presets (shared/date-range.ts, the Raporlar list) plus a picked range.
export type Range = 'today' | 'yesterday' | 'week' | 'month' | 'lastMonth' | '30' | 'year' | 'custom'
export const presetLabels: Record<Exclude<Range, 'custom'>, string> = { today: 'Bugün', yesterday: 'Dün', week: 'Bu Hafta', month: 'Bu Ay', lastMonth: 'Geçen Ay', '30': 'Son 30 Gün', year: 'Bu Yıl' }
// The buttons' order (an object lists its numeric key first).
export const presetOrder = ['today', 'yesterday', 'week', 'month', 'lastMonth', '30', 'year'] as const satisfies ReadonlyArray<Exclude<Range, 'custom'>>

const dayPattern = /^\d{4}-\d{2}-\d{2}$/

/** A calendar day moved by whole days; plain date arithmetic, no time zone involved. */
export function addDays(day: string, days: number) {
  const date = new Date(`${day}T00:00:00Z`)
  date.setUTCDate(date.getUTCDate() + days)
  return date.toISOString().slice(0, 10)
}

export function dayKeys(from: string, to: string) {
  if (!dayPattern.test(from) || !dayPattern.test(to) || from > to) return []
  const days: string[] = []
  for (let day = from; day <= to && days.length <= 400; day = addDays(day, 1)) days.push(day)
  return days
}

/** The calendar days a period button asks for; null while a custom range is only half picked. `today` is Istanbul's. */
export function periodDays(range: Range, custom: { from: string; to: string }, today: string): { from: string; to: string } | null {
  if (range === 'custom') {
    if (!dayPattern.test(custom.from) || !dayPattern.test(custom.to)) return null
    return custom.from <= custom.to ? { from: custom.from, to: custom.to } : { from: custom.to, to: custom.from }
  }
  // The same ranges as every other date list (dateRangePresets): "Bugün" is today so far; "Dün" is yesterday's whole
  // Istanbul day (00:00-24:00); the others are whole Istanbul calendar days (a period ending today counts today as a
  // day). The server compares each with the whole days of equal length before it (no same-hour cut, except one day).
  return dateRangePresets(today).find(preset => preset.label === presetLabels[range])?.range ?? null
}

const revenue = (row: { amount: number; returnedAmount: number }) => row.amount + row.returnedAmount
const inChannel = (row: { connectionId: string }, channel: string) => channel === 'ALL' || row.connectionId === channel

/** The currency the panel totals in: Turkish lira whenever there is any, otherwise the largest one. Others are listed apart. */
export function primaryCurrency(rows: PerformanceRow[]) {
  if (!rows.length || rows.some(row => row.currency === 'TRY')) return 'TRY'
  const totals = new Map<string, number>()
  for (const row of rows) totals.set(row.currency, (totals.get(row.currency) ?? 0) + revenue(row))
  return [...totals.entries()].sort((left, right) => right[1] - left[1])[0][0]
}

/** One point per day of [from, to] in one currency, zero for days without orders. */
export function daySeries(rows: PerformanceRow[], from: string, to: string, channel: string, currency: string): DayPoint[] {
  const byDay = new Map<string, DayPoint>()
  for (const row of rows) {
    if (!inChannel(row, channel) || row.currency !== currency) continue
    const point = byDay.get(row.day) ?? { day: row.day, amount: 0, orderCount: 0, productQuantity: 0, packageCount: 0, returnedAmount: 0, returnedOrderCount: 0 }
    point.amount += revenue(row); point.orderCount += row.orderCount; point.productQuantity += row.productQuantity
    point.packageCount += row.packageCount; point.returnedAmount += row.returnedAmount; point.returnedOrderCount += row.returnedOrderCount
    byDay.set(row.day, point)
  }
  return dayKeys(from, to).map(day => byDay.get(day) ?? { day, amount: 0, orderCount: 0, productQuantity: 0, packageCount: 0, returnedAmount: 0, returnedOrderCount: 0 })
}

/** The Ciro, Toplam Sipariş and Ortalama Sepet tiles of a series: one basis, returns included in all three. */
export function periodFigures(points: DayPoint[]) {
  const amount = points.reduce((total, point) => total + point.amount, 0)
  const orders = points.reduce((total, point) => total + point.orderCount, 0)
  const units = points.reduce((total, point) => total + point.productQuantity, 0)
  return { amount, orders, units, basket: orders ? amount / orders : 0 }
}

/** Revenue in currencies other than the panel's, which is never added into its total. */
export function otherCurrencies(rows: PerformanceRow[], channel: string, primary: string) {
  const totals = new Map<string, { amount: number; orders: number }>()
  for (const row of rows) {
    if (!inChannel(row, channel) || row.currency === primary) continue
    const total = totals.get(row.currency) ?? { amount: 0, orders: 0 }
    total.amount += revenue(row); total.orders += row.orderCount
    totals.set(row.currency, total)
  }
  return [...totals.entries()].filter(([, total]) => total.amount > 0 || total.orders > 0).map(([currency, total]) => ({ currency, ...total }))
}

export type ChannelTotal = { connectionId: string; platformCode: string; name: string; amount: number; orders: number; previousAmount: number }

/** Revenue per store, keyed by connection: two stores of one marketplace stay two rows. */
export function channelTotals(performance: Performance, currency: string): ChannelTotal[] {
  const sum = (rows: PerformanceRow[], connectionId: string) => rows.filter(row => row.connectionId === connectionId && row.currency === currency)
  const known = new Map(performance.channels.map(channel => [channel.connectionId, channel]))
  const ids = new Set([...performance.current.map(row => row.connectionId), ...performance.channels.map(channel => channel.connectionId)])
  return [...ids].map(connectionId => {
    const current = sum(performance.current, connectionId)
    const channel = known.get(connectionId)
    return {
      connectionId,
      platformCode: channel?.platformCode ?? '',
      name: channel?.displayName ?? 'Kaldırılmış mağaza',
      amount: current.reduce((total, row) => total + revenue(row), 0),
      orders: current.reduce((total, row) => total + row.orderCount, 0),
      previousAmount: sum(performance.previous, connectionId).reduce((total, row) => total + revenue(row), 0),
    }
  }).filter(channel => channel.amount > 0 || channel.orders > 0).sort((left, right) => right.amount - left.amount || right.orders - left.orders)
}

const csvCell = (value: string | number) => `"${String(value).replace(/"/g, '""')}"`
const amountText = (value: number) => value.toLocaleString('tr-TR', { minimumFractionDigits: 2, maximumFractionDigits: 2 })
const slug = (value: string) => value.toLocaleLowerCase('tr-TR').replace(/[ıİ]/g, 'i').replace(/ğ/g, 'g').replace(/ü/g, 'u').replace(/ş/g, 's').replace(/ö/g, 'o').replace(/ç/g, 'c').replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '') || 'magaza'

/** The report file: one row per day and currency of the chosen period and store, the day exactly as the server sent it. */
export function revenueReport(performance: Performance, channel: string, channelName: string) {
  const currencies = [...new Set(performance.current.filter(row => inChannel(row, channel)).map(row => row.currency))].sort()
  if (!currencies.length) currencies.push('TRY')
  const header = ['Tarih', 'Para Birimi', 'Ciro (İadeler Dahil)', 'Sipariş (İadeler Dahil)', 'Ürün Adedi', 'Paket', 'İade Tutarı', 'İade Sipariş']
  const rows = currencies.flatMap(currency => daySeries(performance.current, performance.from, performance.to, channel, currency)
    .map(point => [point.day.slice(0, 10), currency, amountText(point.amount), point.orderCount, point.productQuantity, point.packageCount, amountText(point.returnedAmount), point.returnedOrderCount]))
  rows.sort((left, right) => String(left[0]).localeCompare(String(right[0])) || String(left[1]).localeCompare(String(right[1])))
  const content = String.fromCharCode(0xfeff) + `${[header, ...rows].map(row => row.map(csvCell).join(';')).join('\r\n')}`
  const name = `ravencia-ciro-${performance.from}_${performance.to}-${channel === 'ALL' ? 'tum-platformlar' : slug(channelName)}.csv`
  return { name, content, columns: header }
}

/** Hours 00..lastHour of one Istanbul day, the hourly rows of the chosen store and currency added up. */
export function hourSeries(rows: HourRow[], day: string, channel: string, currency: string, lastHour: number): DayPoint[] {
  const byHour = new Map<string, DayPoint>()
  for (const row of rows) {
    if (!inChannel(row, channel) || row.currency !== currency) continue
    const point = byHour.get(row.hour) ?? { day: row.hour, amount: 0, orderCount: 0, productQuantity: 0, packageCount: 0, returnedAmount: 0, returnedOrderCount: 0 }
    point.amount += revenue(row); point.orderCount += row.orderCount; point.productQuantity += row.productQuantity
    point.packageCount += row.packageCount; point.returnedAmount += row.returnedAmount; point.returnedOrderCount += row.returnedOrderCount
    byHour.set(row.hour, point)
  }
  return Array.from({ length: Math.max(0, Math.min(23, lastHour)) + 1 }, (_, hour) => {
    const label = `${String(hour).padStart(2, '0')}:00`
    const key = `${day}T${label}`
    return { ...(byHour.get(key) ?? { day: key, amount: 0, orderCount: 0, productQuantity: 0, packageCount: 0, returnedAmount: 0, returnedOrderCount: 0 }), label }
  })
}

/** The Istanbul hour (0-23) of an instant: the last hour a partial "today" report has reached. */
export function istanbulHour(instant: string) {
  const date = new Date(instant)
  if (Number.isNaN(date.getTime())) return 23
  const hour = Number(new Intl.DateTimeFormat('en-GB', { timeZone: 'Europe/Istanbul', hour: '2-digit', hourCycle: 'h23' }).format(date))
  return Number.isFinite(hour) ? hour : 23
}

// The change against the previous period: "Yeni" (the pill's "▲ Yeni") when it rose from nothing, none (the pill's
// "■ %0") when both are nothing.
export function periodTrend(current: number, previous: number): [string, boolean] | null {
  if (previous <= 0) return current > 0 ? [newChangeText, true] : null
  // Rounded to the one decimal shown first, so a change that shows as %0 carries no minus and no falling colour.
  const delta = roundPercent(((current - previous) / previous) * 100, 1)
  return [`${delta < 0 ? '-' : ''}%${Math.abs(delta).toLocaleString('tr-TR', { maximumFractionDigits: 1 })}`, delta >= 0]
}

// Waits until the browser is idle (or a short while where it cannot say), so a background read never competes with the
// screen the user is looking at.
function whenIdle() {
  return new Promise<void>(resolve => {
    if (typeof window !== 'undefined' && typeof window.requestIdleCallback === 'function') window.requestIdleCallback(() => resolve(), { timeout: 2000 })
    else setTimeout(resolve, 50)
  })
}

/** How long nobody has to touch the open page before the other ready periods are read. */
export const quietBeforePrefetchMs = 5_000

/** Calls `run` once, when nobody has touched, typed or scrolled for `quietBeforePrefetchMs`. Returns the stop. */
export function whenPageQuiet(run: () => void) {
  const signs = ['pointerdown', 'keydown', 'scroll'] as const
  const options = { capture: true, passive: true }
  let timer = 0
  const stop = () => { window.clearTimeout(timer); signs.forEach(sign => window.removeEventListener(sign, wait, options)) }
  function wait() { window.clearTimeout(timer); timer = window.setTimeout(() => { stop(); run() }, quietBeforePrefetchMs) }
  signs.forEach(sign => window.addEventListener(sign, wait, options))
  wait()
  return stop
}

/**
 * Reads the other ready periods one after another, each when the browser is idle, instead of all at once: seven
 * parallel /dashboard/performance reads right after the first one held the server and the connection busy (Nov 2026).
 * Stops when cancelled() says the page left or the day changed; a failed read does not stop the rest.
 */
export async function prefetchInTurn(reads: ReadonlyArray<() => Promise<unknown>>, cancelled: () => boolean, idle: () => Promise<void> = whenIdle) {
  for (const read of reads) {
    await idle()
    if (cancelled()) return
    await read().catch(() => undefined)
  }
}

/**
 * The first order day of the chosen store (or of every store, ALL) by the performance answer: undefined when the server
 * does not say (an older API), null when the chosen stores have no order.
 */
export function dataStartsOn(data: Performance, channel: string): string | null | undefined {
  if (!data.firstOrderDays) return undefined
  const days = channel === 'ALL' ? Object.values(data.firstOrderDays) : [data.firstOrderDays[channel]].filter((day): day is string => Boolean(day))
  return days.length ? days.reduce((first, day) => day < first ? day : first) : null
}
