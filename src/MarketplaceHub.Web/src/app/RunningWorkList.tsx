import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { UiIcon } from '../shared/components'
import './running-work.css'
import { formatIstanbul } from '../shared/format-date'
import { backgroundRunDetailQuery, backgroundRunProgress, type BackgroundRun } from '../shared/background-runs'

const itemStates: Record<string, string> = { QUEUED: 'Sırada', RUNNING: 'Gönderiliyor', SUCCEEDED: 'Tamamlandı', FAILED: 'Hata', UNKNOWN: 'Doğrulanıyor' }

// The returns of one run, read when its card is opened (GET /notifications/background-runs/{id}): each with where it stands
// and, when it could not be done, why.
function RunItems({ runId }: { runId: string }) {
  const detail = useQuery({ ...backgroundRunDetailQuery(runId), refetchInterval: 15_000 })
  if (!Array.isArray(detail.data?.items)) return <p className="rv-running-counts">{detail.isError ? 'İadeler okunamadı.' : 'İadeler yükleniyor…'}</p>
  return <ul className="rv-running-items">
    {detail.data.items.map(item => <li key={item.id} className={`is-${item.status.toLowerCase()}`}>
      <span className="rv-running-item-head"><b>{item.label}</b><span>{itemStates[item.status] ?? item.status}</span></span>
      {item.message && <small>{item.message}</small>}
    </li>)}
  </ul>
}

// The top bar's Çalışanlar popover (owner, 17 Dec 2026: "bildirimlerde Çalışanlar ... gerekirse oradan takip edilsin"; 18 Dec: an
// icon of its own right of the bell): the background runs going on now (a bulk return decision first) with how far each got; a card opens on its
// returns. A run that just ended stays a moment as Tamamlandı; its result is the bell's notice.
export function RunningWorkList({ runs, loading, onOpen }: { runs: readonly BackgroundRun[]; loading: boolean; onOpen: (href: string) => void }) {
  const [openId, setOpenId] = useState<string | null>(null)
  if (!runs.length) return <div className="rv-running-empty">
    <UiIcon name="refresh" size={28} /><strong>{loading ? 'Yükleniyor' : 'Çalışan İşlem Yok'}</strong>
    <p>Arka planda başlattığınız toplu işlemler burada izlenir; bittiğinde sonucu bildirim olarak gelir.</p>
  </div>
  return <div className="rv-running-list">
    {runs.map(run => {
      const progress = backgroundRunProgress(run)
      const finished = run.status === 'COMPLETED'
      const open = openId === run.id
      const parts = [
        `${progress.done.toLocaleString('tr-TR')} / ${progress.total.toLocaleString('tr-TR')} iade sonuçlandı`,
        run.failed > 0 ? `${run.failed.toLocaleString('tr-TR')} hata` : '',
        run.unknown > 0 ? `${run.unknown.toLocaleString('tr-TR')} doğrulanıyor` : ''
      ].filter(Boolean)
      return <article key={run.id} className={`rv-running-card${finished ? ' is-finished' : ''}`}>
        <div className="rv-running-top"><strong>{run.title}</strong><span className="rv-running-state">{finished ? 'Tamamlandı' : 'Çalışıyor'}</span></div>
        <progress value={progress.done} max={Math.max(1, progress.total)} aria-label={`${run.title} ilerlemesi`} />
        <p className="rv-running-counts">{parts.join(', ')}</p>
        {open && <RunItems runId={run.id} />}
        <div className="rv-running-foot">
          <time dateTime={run.startedAt}>Başlama: {formatIstanbul(run.startedAt, { hour: '2-digit', minute: '2-digit' })}</time>
          <span className="rv-running-actions">
            <button type="button" className="rv-running-more" aria-expanded={open} onClick={() => setOpenId(open ? null : run.id)}><span>{open ? 'Gizle' : 'İadeler'}</span><UiIcon name="chevronDown" size={14} /></button>
            <button type="button" className="rv-running-go" onClick={() => onOpen('/jobs?durum=calisiyor')}><span>İşlem Takibi</span><UiIcon name="arrowRight" size={14} /></button>
          </span>
        </div>
      </article>
    })}
  </div>
}
