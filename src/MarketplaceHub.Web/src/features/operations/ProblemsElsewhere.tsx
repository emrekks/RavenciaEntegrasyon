import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { formatDate } from '../../shared/format-date'
import { RrLogo } from '../../shared/ui/rr-components'
import { problemCountsQuery } from './problem-counts'
import './problems-elsewhere.css'

/**
 * What waits for the owner on another screen: refused prices and stocks, invoices. These are no problem records, so no counter holds
 * them; without these lines the problems page would look empty while Admin Paneli counts them.
 */
export default function ProblemsElsewhere() {
  const { data } = useQuery({
    queryKey: queryKeys.operationalIssues('elsewhere'),
    refetchInterval: problemCountsQuery.refetchInterval,
    queryFn: ({ signal }) => hubPoll<ApiAnswer<'getOperationalIssuesElsewhere'>>('/operational-issues/elsewhere', { signal })
  })
  if (!data?.length) return null
  return <div className="rr"><section className="rr-panel pe-box" aria-labelledby="pe-title">
    <h2 id="pe-title">Başka Ekranda Bekleyenler</h2>
    <ul>{data.map(item => <li key={`${item.kind}:${item.connectionId}`}>
      <RrLogo code={item.platformCode ?? ''} />
      <span className="pe-text"><b>{item.title}</b>{item.since && <span className="pe-since">{formatDate(item.since)} tarihinden beri</span>}</span>
      <Link className="rr-btn" to={item.href} aria-label={`${item.title}, aç`}>Aç</Link>
    </li>)}</ul>
  </section></div>
}
