import { useState } from 'react'
import { Link } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { ApiRequestError, hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { LoadingState } from '../../shared/components'
import { ViewTabsWithMore, viewTabLabel } from '../../shared/view-tabs'
import { SettingsNotice, type SettingsNoticeState } from '../settings/SettingsNotifications'
import { OneTimePasswordModal, type OneTimePassword } from '../settings/sections/OneTimePasswordModal'
import { copyText } from '../../shared/copy-text'
import { formatSettingsDate, SettingsCallout, SettingsGlyph, SettingsIcon } from '../settings/settings-ui'
import { ContactCard } from './ContactCard'
import { PackagesView } from './PackagesView'
import type { PackageList } from './platform-packages'
import { NewTenantWindow } from './NewTenantWindow'
import { TenantWindow } from './TenantWindow'
import { isClosed, roomFigure, roomLabel, roomValue, tenantState, type TenantList, type TenantRow } from './platform-tenants'
import '../settings/settings-sade.css'
import './platform.css'

const columns = ['Firma', 'Sahip', 'Paket', 'Mağaza', 'Bekleyen İş', 'Son Sipariş Okuması', 'Son Giriş', 'Durum']
const number = (value: number) => value.toLocaleString('tr-TR')

// Admin Paneli: the installation's workspaces, for the account that manages it (ApiGate.Platform). It shows how a workspace runs, never
// what it sells or to whom.
export function PlatformPage() {
  const query = useQuery({ queryKey: queryKeys.platformTenants(), queryFn: ({ signal }) => hubApi<TenantList>('/platform/tenants', { signal }), retry: false })
  const packages = useQuery({ queryKey: queryKeys.platformPackages(), queryFn: ({ signal }) => hubApi<PackageList>('/platform/packages', { signal }), retry: false })
  const [view, setView] = useState<'tenants' | 'packages'>('tenants')
  const [opened, setOpened] = useState<string | null>(null)
  const [adding, setAdding] = useState(false)
  const [oneTime, setOneTime] = useState<OneTimePassword | null>(null)
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  const list = query.data
  const refusal = query.error instanceof ApiRequestError ? query.error.code : undefined
  const full = list?.room.measures.filter(measure => measure.over) ?? []
  const openingOff = !list?.openingEnabled ? 'Yeni kiracı açma henüz kapalı; ilk kiracı için onayınız gelince açılır.' : full.length > 0 ? 'Sunucu doluluk sınırını aştı; değer sınırın altına inince açılır.' : undefined
  const openedRow = list?.items.find(row => row.id === opened)

  async function copyOneTime() {
    if (!oneTime) return
    setNotice(await copyText(oneTime.password) ? { kind: 'success', message: 'Tek kullanımlık parola panoya kopyalandı.' } : { kind: 'error', message: 'Parola kopyalanamadı; elle not alın.' })
  }

  return <section className="content ss-page pt-page">
    {notice && <SettingsNotice notice={notice} />}
    <div className="pt-head">
      <header className="ss-page-head"><span className="ss-crumb">Ravencia</span><h1>Admin Paneli</h1></header>
      {list && view === 'tenants' && <button type="button" className="ss-btn is-primary" disabled={Boolean(openingOff)} title={openingOff}
        onClick={() => setAdding(true)}><SettingsIcon name="plus" />Yeni Kiracı</button>}
    </div>
    {query.isPending ? <LoadingState>Kiracılar yükleniyor…</LoadingState>
      : refusal === 'MFA_ENROLLMENT_REQUIRED' ? <SettingsCallout icon="shield" tone="warn" role="alert">Admin Paneli iki adımlı doğrulama ister. <Link to="/settings?tab=auth">Authenticator kurun</Link>, sonra bu sayfaya dönün.</SettingsCallout>
        : !list ? <SettingsCallout tone="danger" role="alert">{refusal === 'PERMISSION_DENIED' ? 'Bu ekranı yalnız kurulumun yöneticisi görür.' : 'Kiracılar alınamadı.'}</SettingsCallout>
          : <>
            <ViewTabsWithMore className="pt-tabs" ariaLabel="Admin Paneli bölümleri" value={view} onChange={value => setView(value === 'packages' ? 'packages' : 'tenants')} items={[
              { value: 'tenants', label: viewTabLabel('all', 'Kiracılar'), count: number(list.total) },
              { value: 'packages', label: viewTabLabel('category', 'Paketler'), count: packages.data && number(packages.data.items.length) }
            ]} />
            {view === 'packages' ? packages.data ? <PackagesView list={packages.data} onDone={setNotice} /> : packages.isPending ? <LoadingState>Paketler yükleniyor…</LoadingState>
              : <SettingsCallout tone="danger" role="alert">Paketler alınamadı.</SettingsCallout> : <>
            <dl className="pt-cards">
              <div><dt>Toplam</dt><dd>{number(list.total)}</dd></div>
              <div><dt>Açık</dt><dd>{number(list.open)}</dd></div>
              <div><dt>Kapalı</dt><dd>{number(list.closed)}</dd></div>
              <div className={list.failing > 0 ? 'is-bad' : undefined}><dt>Sorunlu</dt><dd>{number(list.failing)}</dd></div>
            </dl>
            {full.length > 0 && <div className="pt-full"><SettingsCallout tone="warn" role="alert">
              Yeni kiracı alımı durdu. Sınırı aşan: {full.map(measure => `${roomLabel(measure.code)} ${roomValue(measure)}`).join(', ')}. Açık kiracılar çalışmaya devam eder.
            </SettingsCallout></div>}
            <dl className="pt-room" aria-label="Sunucu doluluğu">{list.room.measures.map(measure => <div key={measure.code} className={measure.over ? 'is-bad' : undefined}>
              <dt>{roomLabel(measure.code)}</dt><dd>{roomValue(measure)}<small>en çok {roomFigure(measure.code, measure.limit)}</small></dd>
            </div>)}</dl>
            <div className="ss-body is-flush"><div className="pt-list">
              <table className="ss-users">
                <thead><tr>{columns.map(column => <th key={column} scope="col">{column}</th>)}<th scope="col" aria-label="İşlemler" /></tr></thead>
                <tbody>{list.items.map(row => <Row key={row.id} row={row} onOpen={() => setOpened(row.id)} />)}</tbody>
              </table>
            </div></div>
            <ContactCard onDone={setNotice} />
            </>}
          </>}
    {openedRow && <TenantWindow row={openedRow} canDelete={list?.deletionEnabled ?? false} onClose={() => setOpened(null)} onDone={setNotice} onPassword={setOneTime} />}
    {adding && <NewTenantWindow onClose={() => setAdding(false)} onDone={setNotice} onPassword={setOneTime} />}
    <OneTimePasswordModal oneTime={oneTime} onCopy={() => void copyOneTime()} onClose={() => setOneTime(null)} />
  </section>
}

function Row({ row, onOpen }: { row: TenantRow; onOpen: () => void }) {
  const state = tenantState(row)
  return <tr className={isClosed(row.state) ? 'is-off' : undefined}>
    <td className="ss-users-name"><span><b title={row.displayName}>{row.displayName}</b>{row.own && <span className="ss-tag is-me">Siz</span>}</span><small>{row.code}</small></td>
    <td data-label="Sahip" className="pt-owner">{row.ownerName ? <span><b title={row.ownerName}>{row.ownerName}</b><small title={row.ownerEmail ?? undefined}>{row.ownerEmail}</small></span> : <span className="ss-faint">Henüz Yok</span>}</td>
    <td data-label="Paket">{!row.packageName ? <span className="ss-faint">Paket Dışı</span> : row.packageName}</td>
    <td data-label="Mağaza" className="is-num">{number(row.stores)}</td>
    <td data-label="Bekleyen İş" className="is-num">{number(row.waitingJobs)}</td>
    <td data-label="Son Sipariş Okuması" className="is-num">{row.lastOrderReadAt ? formatSettingsDate(row.lastOrderReadAt) : 'Hiç Okunmadı'}</td>
    <td data-label="Son Giriş" className="is-num">{row.lastLoginAt ? formatSettingsDate(row.lastLoginAt) : 'Hiç Girmedi'}</td>
    <td data-label="Durum"><span className={`ss-tag${state.tone}`} title={state.hint}><SettingsGlyph state={state.glyph} />{state.label}</span></td>
    <td className="ss-users-act"><button type="button" className="ss-btn is-xs" onClick={onOpen} aria-label={`${row.displayName} çalışma alanını yönet`}>Yönet</button></td>
  </tr>
}
