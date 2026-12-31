import type { ApiAnswer } from '../../../shared/api/api-answer'
import { RrLogo } from '../../../shared/ui/rr-components'
import { productSyncLabel, productSyncPercent, productSyncWait } from '../product-sync-progress'

type Run = ApiAnswer<'getJobs'>[number]
type Connection = { id: string; platformCode: string; displayName: string }

// The product imports that are queued or running, in the import window. One that waits says what for: with counts of zero and a moving bar it
// read as an import that had started and brought nothing (31 Dec 2026).
export function ProductImportRuns({ jobs, connections, stopping, onStop }: { jobs: Run[]; connections: Connection[]; stopping: boolean; onStop: (jobId: string) => void }) {
  if (!jobs.length) return null
  return <section className="rr-dsec" aria-live="polite">
    <header><div className="rr-h3">Devam Eden Çekimler</div><p>{jobs.length} işlem</p></header>
    {jobs.map(job => <ImportRun key={job.id} job={job} connection={connections.find(item => item.id === job.connectionId)} stopping={stopping} onStop={onStop} />)}
  </section>
}

function ImportRun({ job, connection, stopping, onStop }: { job: Run; connection?: Connection; stopping: boolean; onStop: (jobId: string) => void }) {
  const wait = productSyncWait(job)
  const percent = productSyncPercent(job)
  const mapping = job.progressLabel?.includes('Eşlenen') ?? false
  const counts: [label: string, count: number, tone?: string][] = [
    ['Alınan', Math.max(0, job.progressReceived)], [mapping ? 'Eşlenen' : 'İşlenen', job.progressProcessed],
    [mapping ? 'Eşleşmeyen' : 'Atlanan', job.progressSkipped], ['Hatalı', job.progressFailed, ' rr-bad']
  ]
  return <div className="rr-job">
    <div className="rr-job-h">
      {connection && <RrLogo code={connection.platformCode} />}
      <b>{connection && <span className="rr-job-src">{connection.displayName}</span>}{wait ?? (job.progressLabel ? productSyncLabel(job.progressLabel) : 'Çekim çalışıyor')}</b>
      {!wait && <span className="rr-num">{percent == null ? '—' : `%${percent}`}</span>}
      <button type="button" className="rr-btn rr-quiet" style={{ height: 28 }} disabled={stopping} onClick={() => onStop(job.id)}>Durdur</button>
    </div>
    {!wait && <span className={percent == null ? 'rr-bar rr-bar-wait' : 'rr-bar'} role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent ?? undefined}>
      <i style={percent == null ? undefined : { width: `${percent}%` }} />
    </span>}
    {!wait && <div className="rr-job-c">{counts.map(([label, count, tone]) =>
      <span key={label}>{label} <b className={`rr-num${tone ?? ''}`}>{count.toLocaleString('tr-TR')}</b></span>)}</div>}
  </div>
}
