import { Suspense } from 'react'
import { useSearchParams } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { hubPoll } from '../../shared/api'
import type { ApiAnswer } from '../../shared/api/api-answer'
import { queryKeys } from '../../shared/api/query-keys'
import { LoadingState } from '../../shared/components'
import { lazyPage } from '../../shared/lazy-page'
import { TabSlidePanel } from '../../shared/tab-slide'
import { ViewTabsWithMore } from '../../shared/view-tabs'
import { useIsHostWorkspace } from '../host-workspace'
import { formatSettingsDate, HostWorkspaceOnly, SettingsIcon, type SettingsIconName } from '../settings/settings-ui'
import { roomFigure, roomLabel, roomValue, type TenantList } from './platform-tenants'

type BackupView = ApiAnswer<'getSettingsOffsiteBackup'>
type Room = TenantList['room']

const waiting = <LoadingState>Bölüm yükleniyor…</LoadingState>
export const serverParts = {
  kuyruk: lazyPage(() => import('../operations/QueueQuotaView').then(module => ({ default: module.QueueQuotaView }))),
  yedek: lazyPage(() => import('../settings/sections/OffsiteBackupSection').then(module => ({ default: module.OffsiteBackupSection }))),
  alarm: lazyPage(() => import('../settings/sections/AlertEmailSection').then(module => ({ default: module.AlertEmailSettingsSection })))
}
type Part = 'durum' | keyof typeof serverParts
const tabs = ([['durum', 'Durum', 'db'], ['kuyruk', 'Kuyruk ve Kota', 'queue'], ['yedek', 'Yedek', 'cloud'], ['alarm', 'Alarm E-postası', 'bell']] satisfies Array<[Part, string, SettingsIconName]>)
  .map(([value, text, icon]) => ({ value, label: <><SettingsIcon name={icon} /><span className="rv-tab-text" data-text={text}>{text}</span></> }))
const partOrder = tabs.map(({ value }) => value)

/** Admin Paneli › Sunucu: how the server is, its queue, its backup and who hears of its alarms; the open tab is the address's `bolum`. */
export function ServerView({ room }: { room: Room }) {
  const [params, setParams] = useSearchParams()
  const part = partOrder.find(key => key === params.get('bolum')) ?? 'durum'
  const open = (next: string) => setParams(current => {
    const changed = new URLSearchParams(current)
    if (next === 'durum') changed.delete('bolum')
    else changed.set('bolum', next)
    return changed
  })
  return <>
    <ViewTabsWithMore ariaLabel="Sunucu bölümleri" value={part} onChange={open} items={tabs} />
    <TabSlidePanel className="pt-tab" active={part} order={partOrder}>{part === 'durum' ? <Status room={room} /> : <ServerPart part={part} />}</TabSlidePanel>
  </>
}

function ServerPart({ part }: { part: keyof typeof serverParts }) {
  // The server answers these to its administrator in the installation's own workspace only; in another firm's session the alarm settings
  // would be that firm's.
  if (!useIsHostWorkspace()) return <HostWorkspaceOnly />
  if (part === 'kuyruk') return <Suspense fallback={waiting}><serverParts.kuyruk /></Suspense>
  // The Admin Paneli opens with an authenticator only, so a save here always takes its code.
  return <div className="ss-card"><div className="ss-pane"><Suspense fallback={waiting}>{part === 'yedek' ? <serverParts.yedek /> : <serverParts.alarm mfa />}</Suspense></div></div>
}

// How far a measure stands to its own limit's scale: a percentage as it is, the queue's wait against its limit.
const filled = ({ code, value, limit }: Room['measures'][number]) => value == null ? 0 : Math.min(100, code === 'QUEUE' ? value / limit * 100 : value)

function backupRows(backup: BackupView): Array<{ label: string; text: string; bad?: boolean }> {
  if (!backup.enabled || !backup.connected) return [{ label: 'Google Drive yedeği', text: 'Kapalı', bad: true }]
  return [
    { label: 'Google Drive, tam yedek', text: backup.runningSince ? 'Şimdi Kopyalanıyor' : backup.lastSuccessAt ? formatSettingsDate(backup.lastSuccessAt) : 'Henüz Yok', bad: backup.consecutiveFailures > 0 || backup.authorizationInvalid },
    ...(backup.lastDeltaAt ? [{ label: 'Google Drive, 15 dakikalık', text: formatSettingsDate(backup.lastDeltaAt) }] : []),
    ...(backup.nextRunAt ? [{ label: 'Sıradaki tam yedek', text: formatSettingsDate(backup.nextRunAt) }] : [])
  ]
}

/** How full the server is, and when its last copies went to Drive. */
function Status({ room }: { room: Room }) {
  // Another firm's session is refused the backup: its part is not drawn there.
  const isHost = useIsHostWorkspace()
  const backup = useQuery({ queryKey: queryKeys.offsiteBackup(), queryFn: ({ signal }) => hubPoll<BackupView>('/settings/offsite-backup', { signal }), retry: false, enabled: isHost })
  return <div className="pt-server">
    <section className="pt-part"><h3>Doluluk</h3><dl className="pt-box pt-room" aria-label="Sunucu doluluğu">{room.measures.map(measure => <div key={measure.code} className={measure.over ? 'is-bad' : undefined}>
      <dt>{roomLabel(measure.code)}</dt><i aria-hidden="true"><u style={{ width: `${filled(measure)}%` }} /></i><dd>{roomValue(measure)}<small>en çok {roomFigure(measure.code, measure.limit)}</small></dd>
    </div>)}</dl></section>
    {isHost && <section className="pt-part"><h3>Yedekler</h3><dl className="pt-box pt-backups">
      {backup.data ? backupRows(backup.data).map(row => <div key={row.label} className={row.bad ? 'is-bad' : undefined}><dt>{row.label}</dt><dd>{row.text}</dd></div>)
        : <div><dt>Google Drive yedeği</dt><dd>{backup.isPending ? 'Okunuyor…' : 'Okunamadı'}</dd></div>}
    </dl></section>}
  </div>
}
