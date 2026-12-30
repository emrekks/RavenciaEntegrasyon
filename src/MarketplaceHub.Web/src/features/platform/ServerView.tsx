import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { formatSettingsDate } from '../settings/settings-ui'
import { roomFigure, roomLabel, roomValue, type TenantList } from './platform-tenants'

type BackupView = ApiAnswer<'getSettingsOffsiteBackup'>

// How far a measure stands to its own limit's scale: a percentage as it is, the queue's wait against its limit.
const filled = ({ code, value, limit }: TenantList['room']['measures'][number]) => value == null ? 0 : Math.min(100, code === 'QUEUE' ? value / limit * 100 : value)

function backupRows(backup: BackupView): Array<{ label: string; text: string; bad?: boolean }> {
  if (!backup.enabled || !backup.connected) return [{ label: 'Google Drive yedeği', text: 'Kapalı', bad: true }]
  return [
    { label: 'Google Drive, tam yedek', text: backup.runningSince ? 'Şimdi Kopyalanıyor' : backup.lastSuccessAt ? formatSettingsDate(backup.lastSuccessAt) : 'Henüz Yok', bad: backup.consecutiveFailures > 0 || backup.authorizationInvalid },
    ...(backup.lastDeltaAt ? [{ label: 'Google Drive, 15 dakikalık', text: formatSettingsDate(backup.lastDeltaAt) }] : []),
    ...(backup.nextRunAt ? [{ label: 'Sıradaki tam yedek', text: formatSettingsDate(backup.nextRunAt) }] : [])
  ]
}

/** Admin Paneli › Sunucu: how full the server is, and when its last copies went to Drive. */
export function ServerView({ room }: { room: TenantList['room'] }) {
  const backup = useQuery({ queryKey: queryKeys.offsiteBackup(), queryFn: ({ signal }) => hubPoll<BackupView>('/settings/offsite-backup', { signal }), retry: false })
  return <div className="pt-server">
    <section className="pt-part"><h3>Doluluk</h3><dl className="pt-box pt-room" aria-label="Sunucu doluluğu">{room.measures.map(measure => <div key={measure.code} className={measure.over ? 'is-bad' : undefined}>
      <dt>{roomLabel(measure.code)}</dt><i aria-hidden="true"><u style={{ width: `${filled(measure)}%` }} /></i><dd>{roomValue(measure)}<small>en çok {roomFigure(measure.code, measure.limit)}</small></dd>
    </div>)}</dl></section>
    <section className="pt-part"><h3>Yedekler</h3><dl className="pt-box pt-backups">
      {backup.data ? backupRows(backup.data).map(row => <div key={row.label} className={row.bad ? 'is-bad' : undefined}><dt>{row.label}</dt><dd>{row.text}</dd></div>)
        : <div><dt>Google Drive yedeği</dt><dd>{backup.isPending ? 'Okunuyor…' : 'Okunamadı'}</dd></div>}
      <div><dt>Yedek ayarları</dt><dd><Link className="ss-btn is-xs" to="/settings?tab=offsite" aria-label="Yedek ayarlarını aç">Aç</Link></dd></div>
      <div><dt>Alarm e-postası ayarları</dt><dd><Link className="ss-btn is-xs" to="/settings?tab=alerts" aria-label="Alarm e-postası ayarlarını aç">Aç</Link></dd></div>
    </dl></section>
  </div>
}
