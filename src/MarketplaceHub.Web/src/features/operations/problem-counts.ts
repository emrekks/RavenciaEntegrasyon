import { useQuery } from '@tanstack/react-query'
import { hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'

// The one problem count (plan 2 Dec 2026, stage 4): the Sorun cell, Sorunlu Bağlantı, the "N Konu Bekliyor" pill, the menu
// badge and İşlem Takibi › Sorunlar's Açık tab all read GET /operational-issues/counts (unseen open problems), so they
// always say the same number. Invoice reviews and unreadable orders keep their own counters. Kept apart from the list's
// presentation (problems.ts) so the menu reads it without loading the list's code.

export type ProblemCounts = ApiAnswer<'getOperationalIssuesCounts'>

export const problemCountsQuery = {
  queryKey: queryKeys.operationalIssues('counts'),
  queryFn: ({ signal }: { signal: AbortSignal }) => hubPoll<ProblemCounts>('/operational-issues/counts', { signal }),
  staleTime: 30_000,
  refetchInterval: 60_000,
  refetchIntervalInBackground: false,
  refetchOnWindowFocus: true
} as const

export function useProblemCounts() {
  return useQuery(problemCountsQuery)
}

/** A connection's two numbers (unseen open, seen open); unknown (null) until the count is read. */
export function connectionProblems(counts: ProblemCounts | undefined, connectionId: string): { open: number; seen: number } | null {
  if (!counts) return null
  const row = counts.connections.find(item => item.connectionId === connectionId)
  return { open: row?.open ?? 0, seen: row?.seen ?? 0 }
}

/** Sorunlu Bağlantı: the connections with an unseen open problem; unknown (null) until the count is read. */
export const problemConnections = (counts: ProblemCounts | undefined) => counts ? counts.connections.filter(item => item.open > 0).length : null
