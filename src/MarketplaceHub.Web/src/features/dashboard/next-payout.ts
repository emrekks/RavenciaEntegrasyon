import { formatIstanbul } from '../../shared/format-date'
import { nextPayout, type Payouts } from '../reports/payouts'

// The Gelecek Hakediş card (owner, 1 Dec 2026): the nearest payout to come across every marketplace, the very figure
// the Hakediş tab's Sıradaki Ödeme card shows (GET /reports/payouts, PayoutsService's Next: the first day to come that
// pays anything). The marketplaces paying that day are the ones whose own next payout (Platforms[].NextDay) is that
// day; their amounts add up to it. Unknown stays unknown: no answer is no figure, never 0.
export type NearestPayout =
  | { state: 'unknown' }
  // No store's payout records are read yet: whether anything is coming is not known.
  | { state: 'unread' }
  | { state: 'none' }
  | { state: 'known'; day: string; amount: number; platforms: Array<{ code: string; amount: number }> }

export function nearestPayout(data: Pick<Payouts, 'next' | 'regions' | 'platforms' | 'coverage'> | undefined): NearestPayout {
  if (!data) return { state: 'unknown' }
  const { day, amount } = nextPayout(data, 'ALL')
  if (day === null || amount === null) return data.coverage.some(store => store.state === 'READ') ? { state: 'none' } : { state: 'unread' }
  const paying = data.platforms.filter(item => item.nextDay === day && (item.nextAmount ?? 0) > 0)
    .map(item => ({ code: item.platformCode, amount: item.nextAmount ?? 0 }))
    .sort((left, right) => right.amount - left.amount)
  return { state: 'known', day, amount, platforms: paying.length ? paying : data.next ? [{ code: data.next.platformCode, amount }] : [] }
}

// "3 Aralık Çarşamba": a calendar day (yyyy-MM-dd) read as such; noon keeps its name in any clock.
export const payoutDayText = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'long', weekday: 'long' }).replace(',', '')
// "3 Ara Çar": the same day where the card is narrow.
export const payoutDayShort = (day: string) => formatIstanbul(`${day}T12:00:00Z`, { day: 'numeric', month: 'short', weekday: 'short' }).replace(',', '')
