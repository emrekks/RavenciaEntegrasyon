import { UiIcon } from '../shared/components'
import { formatIstanbul } from '../shared/format-date'
import { backgroundRunProgress, type BackgroundRun } from '../shared/background-runs'

// The bell's Çalışanlar tab (owner, 17 Dec 2026: "bildirimlerde Çalışanlar gibi bir sekme olsun, gerekirse oradan takip
// edilsin"): the background runs going on now (a bulk return decision first) with how far each got. A run that just ended
// stays a moment as Tamamlandı; its result is the bell's notice.
export function RunningWorkList({ runs, loading, onOpen }: { runs: readonly BackgroundRun[]; loading: boolean; onOpen: (href: string) => void }) {
  if (!runs.length) return <div className="rv-notification-history-empty">
    <UiIcon name="clock" size={28} /><strong>{loading ? 'Yükleniyor' : 'Çalışan İşlem Yok'}</strong>
    <p>Arka planda başlattığınız toplu işlemler burada izlenir; bittiğinde sonucu bildirim olarak gelir.</p>
  </div>
  return <div className="rv-running-list">
    {runs.map(run => {
      const progress = backgroundRunProgress(run)
      const finished = run.status === 'COMPLETED'
      const parts = [
        `${progress.done.toLocaleString('tr-TR')} / ${progress.total.toLocaleString('tr-TR')} iade sonuçlandı`,
        run.failed > 0 ? `${run.failed.toLocaleString('tr-TR')} hata` : '',
        run.unknown > 0 ? `${run.unknown.toLocaleString('tr-TR')} doğrulanıyor` : ''
      ].filter(Boolean)
      return <article key={run.id} className={`rv-running-card${finished ? ' is-finished' : ''}`}>
        <div className="rv-running-top"><strong>{run.title}</strong><span className="rv-running-state">{finished ? 'Tamamlandı' : 'Çalışıyor'}</span></div>
        <progress value={progress.done} max={Math.max(1, progress.total)} aria-label={`${run.title} ilerlemesi`} />
        <p className="rv-running-counts">{parts.join(', ')}</p>
        <div className="rv-running-foot">
          <time dateTime={run.startedAt}>Başlama: {formatIstanbul(run.startedAt, { hour: '2-digit', minute: '2-digit' })}</time>
          <button type="button" className="rv-notification-go" onClick={() => onOpen('/jobs?durum=calisiyor')}><span>İşlem Takibi</span><UiIcon name="arrowRight" size={14} /></button>
        </div>
      </article>
    })}
  </div>
}
