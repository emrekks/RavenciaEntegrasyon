import { formatIstanbul } from '../../shared/format-date'
import { nextPayout, regionLabel, type Payouts } from '../reports/payouts'

// The Gelecek Hakediş card (owner, 1 Dec 2026): the nearest payout to come across every marketplace, the very figure
// the Hakediş tab's Sıradaki Ödeme card shows (GET /reports/payouts, PayoutsService's Next: the first day to come that
// pays anything). The marketplaces paying that day are the ones whose own next payout (Platforms[].NextDay) is that
// day; their amounts add up to it. Unknown stays unknown: no answer is no figure, never 0.
export type NearestPayout =
  | { state: 'unknown' }
  // No store's payout records are read yet: whether anything is coming is not known.
  | { state: 'unread' }
  | { state: 'none' }
  // paid: what the report's Geçmiş Ödemeler already lists as paid on that same day (the day's first payers; owner, 3 Dec 2026), or null.
  | { state: 'known'; day: string; amount: number; platforms: Array<{ code: string; amount: number }>; paid: PaidPart | null }
// pending and total: the day's pending amount (the report's Gelecek figure) and paid + pending, computed once here for the card and its breakdown.
export type PaidPart = { amount: number; pending: number; total: number; today: boolean; groups: Array<{ key: string; code: string; label: string; amount: number }> }

// The same-day paid part: the past groups of that day with status PAID, summed (the day's paid total in Geçmiş Ödemeler, kuruş for kuruş).
export function paidOnDay(data: Pick<Payouts, 'past' | 'today'>, day: string, pending: number): PaidPart | null {
  const groups = data.past.filter(group => group.day === day && group.status === 'PAID' && group.amount > 0)
  if (!groups.length) return null
  const amount = Math.round(groups.reduce((sum, group) => sum + group.amount * 100, 0)) / 100
  return { amount, pending, total: Math.round((amount + pending) * 100) / 100, today: data.today === day, groups: groups.map(group => ({ key: group.key, code: group.platformCode, label: regionLabel(group), amount: group.amount })) }
}

export function nearestPayout(data: Pick<Payouts, 'next' | 'regions' | 'platforms' | 'coverage' | 'past' | 'today'> | undefined): NearestPayout {
  if (!data) return { state: 'unknown' }
  const { day, amount } = nextPayout(data, 'ALL')
  if (day === null || amount === null) return data.coverage.some(store => store.state === 'READ') ? { state: 'none' } : { state: 'unread' }
  const paying = data.platforms.filter(item => item.nextDay === day && (item.nextAmount ?? 0) > 0)
    .map(item => ({ code: item.platformCode, amount: item.nextAmount ?? 0 }))
    .sort((left, right) => right.amount - left.amount)
  return { state: 'known', day, amount, platforms: paying.length ? paying : data.next ? [{ code: data.next.platformCode, amount }] : [], paid: paidOnDay(data, day, amount) }
}

// "3 Aralık Çarşamba": a calendar day (yyyy-MM-dd) read as such; noon keeps its name in any clock.
export const payoutDayText = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'long', weekday: 'long' }).replace(',', '')
// "3 Ara Çar": the same day where the card is narrow.
export const payoutDayShort = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'short', weekday: 'short' }).replace(',', '')
