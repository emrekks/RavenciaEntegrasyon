import { formatIstanbul } from '../../shared/format-date'
import { paysByRegion } from '../../shared/platform-names'
import { nextPayout, regionLabel, regionLabels, type Payouts } from '../reports/payouts'

// The Gelecek Hakediş card (owner, 1 Dec 2026): the nearest payout to come across every marketplace, the very figure
// the Hakediş tab's Sıradaki Ödeme card shows (GET /reports/payouts, PayoutsService's Next: the first day to come that
// pays anything). The marketplaces paying that day are the ones whose own next payout (Platforms[].NextDay) is that
// day; their amounts add up to it. Unknown stays unknown: no answer is no figure, never 0.
export type NearestPayout =
  | { state: 'unknown' }
  // No store's payout records are read yet: whether anything is coming is not known.
  | { state: 'unread' }
  | { state: 'none' }
  // amount: the headline figure: the pending amount of the next day, or, on a payout day that is today (todayDay), the whole day (paid + pending).
  // platforms: the pending payers with their amounts, Trendyol's one per payout region (label: its name); payers: every marketplace of the shown day (pending and paid, one per marketplace).
  // paid: what the report's Geçmiş Ödemeler lists as paid on that same day, or null.
  | { state: 'known'; day: string; amount: number; todayDay: boolean; platforms: PendingPart[]; payers: string[]; paid: PaidPart | null }
export type PendingPart = { key: string; code: string; label: string; amount: number }
// pending and total: the day's pending amount (the report's Gelecek figure) and paid + pending, computed once here for the card and its breakdown.
export type PaidPart = { amount: number; pending: number; total: number; today: boolean; groups: Array<{ key: string; code: string; label: string; amount: number }> }

// The same-day paid part: the past groups of that day with status PAID, summed (the day's paid total in Geçmiş Ödemeler, kuruş for kuruş).
export function paidOnDay(data: Pick<Payouts, 'past'>, day: string, pending: number, today: string): PaidPart | null {
  const groups = data.past.filter(group => group.day === day && group.status === 'PAID' && group.amount > 0)
  if (!groups.length) return null
  const amount = Math.round(groups.reduce((sum, group) => sum + group.amount * 100, 0)) / 100
  return { amount, pending, total: Math.round((amount + pending) * 100) / 100, today: today === day, groups: groups.map(group => ({ key: group.key, code: group.platformCode, label: regionLabel(group), amount: group.amount })) }
}

// Trendyol pays each region apart, so its pending amount of the day is told region by region, as its paid payouts are (owner, 28 Dec 2026:
// "Trendyol" beside "Trendyol Avrupa" did not say what it held). Only when the regions paying that day add up to it; else one unnamed part.
function pendingParts(data: Pick<Payouts, 'regions'>, day: string, code: string, amount: number): PendingPart[] {
  const regions = paysByRegion(code) ? data.regions.filter(item => item.nextDay === day && (item.nextAmount ?? 0) > 0) : []
  const kurus = (value: number) => Math.round(value * 100)
  if (!regions.length || regions.reduce((sum, item) => sum + kurus(item.nextAmount ?? 0), 0) !== kurus(amount)) return [{ key: code, code, label: '', amount }]
  return regions.map(item => ({ key: `${code}:${item.region}`, code, label: regionLabels[item.region], amount: item.nextAmount ?? 0 })).sort((left, right) => right.amount - left.amount)
}

// today: the Istanbul calendar day now (istanbulDateKey()). While it is a payout day (something pays today, paid or still pending) the card
// shows the whole day until it ends; at Istanbul midnight it moves on to the next payout day.
export function nearestPayout(data: Pick<Payouts, 'next' | 'regions' | 'platforms' | 'coverage' | 'past'> | undefined, today: string): NearestPayout {
  if (!data) return { state: 'unknown' }
  const { day: nextDay, amount: nextAmount } = nextPayout(data, 'ALL')
  const pendingToday = nextDay === today && nextAmount !== null ? nextAmount : 0
  const paidToday = paidOnDay(data, today, pendingToday, today)
  const pendingPlatforms = (day: string, amount: number) => {
    const paying = data.platforms.filter(item => item.nextDay === day && (item.nextAmount ?? 0) > 0)
      .map(item => ({ code: item.platformCode, amount: item.nextAmount ?? 0 }))
      .sort((left, right) => right.amount - left.amount)
    return (paying.length ? paying : data.next ? [{ code: data.next.platformCode, amount }] : []).flatMap(item => pendingParts(data, day, item.code, item.amount))
  }
  const unique = (codes: string[]) => [...new Set(codes)]
  if (paidToday || (nextDay === today && nextAmount !== null)) {
    const platforms = pendingToday > 0 ? pendingPlatforms(today, pendingToday) : []
    return { state: 'known', day: today, amount: paidToday ? paidToday.total : pendingToday, todayDay: true, platforms, payers: unique([...platforms.map(item => item.code), ...(paidToday?.groups.map(group => group.code) ?? [])]), paid: paidToday }
  }
  if (nextDay === null || nextAmount === null) return data.coverage.some(store => store.state === 'READ') ? { state: 'none' } : { state: 'unread' }
  const platforms = pendingPlatforms(nextDay, nextAmount)
  return { state: 'known', day: nextDay, amount: nextAmount, todayDay: false, platforms, payers: unique(platforms.map(item => item.code)), paid: paidOnDay(data, nextDay, nextAmount, today) }
}

// "3 Aralık Çarşamba": a calendar day (yyyy-MM-dd) read as such; noon keeps its name in any clock.
export const payoutDayText = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'long', weekday: 'long' }).replace(',', '')
// "3 Ara Çar": the same day where the card is narrow.
export const payoutDayShort = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'short', weekday: 'short' }).replace(',', '')
