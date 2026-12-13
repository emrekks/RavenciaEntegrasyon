import type { JobStatusChip } from './jobs-url-state'

// The status counts above the list double as filters; each job falls in exactly one of them, the same way they are counted.
export function jobStatusChip(status: string): JobStatusChip {
  if (status === 'SUCCEEDED') return 'success'
  if (status === 'LEASED' || status === 'CONTINUING') return 'running'
  if (status === 'PENDING' || status === 'RETRY_SCHEDULED') return 'waiting'
  if (status === 'CANCELLED') return 'cancelled'
  return 'error'
}

type CountRow = { status: string; jobType: string; count: number; acknowledged?: boolean | null }

// The counts of the open category tab, the jobs its list shows. Hata is the failures nobody marked as seen; the marked
// ones are counted apart (seenErrors) and shown beside it, while the Hata filter lists both (a seen one carries its mark).
export function jobStatusSummary(rows: readonly CountRow[], matchesCategory: (jobType: string) => boolean) {
  const summary = { success: 0, running: 0, waiting: 0, error: 0, cancelled: 0, seenErrors: 0 }
  for (const row of rows) {
    if (!matchesCategory(row.jobType)) continue
    const chip = jobStatusChip(row.status)
    if (chip === 'error' && row.acknowledged) summary.seenErrors += row.count
    else summary[chip] += row.count
  }
  return summary
}

// The jobs the list holds under the open tab and the picked status filters, from the server's counts: the job total of
// the pager summary while older pages are not read yet.
export function jobCountTotal(rows: readonly CountRow[], matchesCategory: (jobType: string) => boolean, chips: readonly JobStatusChip[]) {
  return rows.reduce((total, row) => matchesCategory(row.jobType) && (!chips.length || chips.includes(jobStatusChip(row.status))) ? total + row.count : total, 0)
}
