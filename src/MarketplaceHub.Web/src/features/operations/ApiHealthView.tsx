import { cardCountText } from '../../shared/metric-value'
import { Link } from 'react-router'
import { Suspense, useState } from 'react'
import { lazyPage } from '../../shared/lazy-page'
import { useQuery } from '@tanstack/react-query'
import { CardBackgroundIcon, type CardIconName, type CardTone } from '../../shared/components/CardBackgroundIcon'
import { RrIcon } from '../../shared/ui/rr-components'
import { attentionSummary, dashboardBootstrapQuery, IntegrationStatusPanel, knownCount, useIntegrationHealth } from '../dashboard/IntegrationStatusPanel'
import { ApiHealthSignalsPanel } from './ApiHealthSignalsPanel'
// The detail windows load when a cell is opened.
const PriceStockProblemDialog = lazyPage(() => import('./MonitorDetailDialogs').then(module => ({ default: module.PriceStockProblemDialog })))
const ProblemsDialog = lazyPage(() => import('./ProblemsView').then(module => ({ default: module.ProblemsDialog })))
import { EmergencyStopButton, usePriceStockMonitor } from '../marketplace/integrations/PriceStockMonitorPanel'
import { useProblemCounts } from './problem-counts'
import type { IntegrationFeedback } from '../marketplace/shared'
import './api-health.css'

export type ApiHealthStat = { key: string; icon: CardIconName; label: string; value: number | null; tone?: CardTone; to?: string }

/**
 * The summary over the panel: stores that need a look (as Entegrasyon Durumu marks them) and the last 24 hours' jobs.
 * A figure not read yet stays unknown ("—"), never zero; a colour only shows when there is something to see.
 */
export function apiHealthStats(attention: number | null, recentJobs: number | null, deadJobs: number | null, manualReviewJobs: number | null): ApiHealthStat[] {
  return [
    { key: 'attention', icon: 'connect', label: 'Sorunlu Bağlantı', value: attention, tone: attention ? 'warn' : undefined },
    { key: 'recent', icon: 'activity', label: 'Son 24 Saatte İstek', value: recentJobs, to: '/jobs' },
    { key: 'dead', icon: 'jobs', label: 'Tamamlanamayan İş', value: deadJobs, tone: deadJobs ? 'bad' : undefined, to: '/jobs?statu=DEAD&aralik=tum' },
    { key: 'review', icon: 'clock', label: 'Karar Bekleyen İş', value: manualReviewJobs, tone: manualReviewJobs ? 'warn' : undefined, to: '/jobs?statu=MANUAL_REVIEW&aralik=tum' }
  ]
}

// İşlem Takibi › API Sağlık: Genel Bakış's figure cards as the summary, Genel Bakış's own Entegrasyon Durumu panel,
// with the automatic price/stock write state and sending problems folded into its rows. Each part is the shared one, so the two pages never drift apart.
export function ApiHealthView({ onFeedback, onOpenJob }: { onFeedback: (feedback: IntegrationFeedback) => void; onOpenJob?: (jobId: string) => void }) {
  const integration = useIntegrationHealth()
  const bootstrap = useQuery(dashboardBootstrapQuery)
  const metrics = bootstrap.data?.metrics
  const monitor = usePriceStockMonitor()
  const [problemOf, setProblemOf] = useState<string | null>(null)
  const [offersOf, setOffersOf] = useState<string | null>(null)
  const problemRow = problemOf ? monitor.rows?.find(row => row.connectionId === problemOf) : undefined
  const offersRow = offersOf ? monitor.rows?.find(row => row.connectionId === offersOf) : undefined
  // Sorunlu Bağlantı: the stores with an unseen open problem or a matrix mark (attentionSummary, the pill's own sources).
  const problemCounts = useProblemCounts()
  const attention = integration.matrix.isLoading || integration.matrix.isError ? null : attentionSummary(integration.health, problemCounts.data)?.stores ?? null
  const stats = apiHealthStats(attention,knownCount(bootstrap.isLoading, metrics?.recentJobCount), knownCount(bootstrap.isLoading, metrics?.deadJobCount), knownCount(bootstrap.isLoading, metrics?.manualReviewJobCount))
  return <div className="api-health">
    <div className="rr rr-dashboard api-health-rr">
      <section className="rr-dsect" aria-label="API sağlık özeti"><div className="rr-opgrid">
        {stats.map(stat => {
          const body = <><CardBackgroundIcon name={stat.icon} tone={stat.tone} /><span className="rr-op-t"><small>{stat.label}</small><strong className="rr-num">{cardCountText(stat.value)}</strong></span>{stat.to ? <RrIcon name="arrowR" /> : null}</>
          const className = `rr-opcard${stat.tone ? ` rr-${stat.tone}` : ''}`
          return stat.to ? <Link key={stat.key} className={className} to={stat.to}>{body}</Link> : <div key={stat.key} className={className}>{body}</div>
        })}
      </div></section>
      <IntegrationStatusPanel integration={integration} extras={monitor.extras} headerAction={<EmergencyStopButton anyOpen={monitor.anyOpen} onFeedback={onFeedback} />} onProblemOpen={setProblemOf} />
      {problemRow && <Suspense fallback={null}><ProblemsDialog connectionId={problemRow.connectionId} displayName={problemRow.displayName} onClose={() => setProblemOf(null)} onOpenJob={onOpenJob}
        links={problemRow.invalidOffers > 0 ? <button type="button" className="rr-btn" onClick={() => setOffersOf(problemRow.connectionId)}>Gönderilemeyen Teklifler ({problemRow.invalidOffers.toLocaleString('tr-TR')})</button> : null} /></Suspense>}
      {offersRow && <Suspense fallback={null}><PriceStockProblemDialog connectionId={offersRow.connectionId} displayName={offersRow.displayName} invalidOffers={offersRow.invalidOffers} onClose={() => setOffersOf(null)} /></Suspense>}
      <ApiHealthSignalsPanel onOpenJob={onOpenJob} />
    </div>
  </div>
}
