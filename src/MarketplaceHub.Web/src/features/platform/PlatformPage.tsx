import { useState } from 'react'
import { Link, useLocation, useSearchParams } from 'react-router'
import { useQuery } from '@tanstack/react-query'
import { ApiRequestError, hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { LoadingState } from '../../shared/components'
import { SettingsNotice, type SettingsNoticeState } from '../settings/SettingsNotifications'
import { OneTimePasswordModal, type OneTimePassword } from '../settings/sections/OneTimePasswordModal'
import { copyText } from '../../shared/copy-text'
import { formatSettingsDate, SettingsCallout, SettingsGlyph, SettingsIcon } from '../settings/settings-ui'
import { ContactCard } from './ContactCard'
import { PackagesView } from './PackagesView'
import type { PackageList } from './platform-packages'
import { NewTenantWindow } from './NewTenantWindow'
import { TenantWindow } from './TenantWindow'
import { ServerView } from './ServerView'
import { platformTenantsQuery } from './platform-queries'
import { isClosed, roomLabel, roomValue, tenantState, type TenantRow } from './platform-tenants'
import '../settings/settings-sade.css'
import './platform.css'

const columns = ['Firma', 'Sahip', 'Paket', 'Mağaza', 'Bekleyen İş', 'Son Sipariş Okuması', 'Son Giriş', 'Durum']
const number = (value: number) => value.toLocaleString('tr-TR')

type Page = 'firms' | 'packages' | 'server'
const pageTitles: Record<Page, string> = { firms: 'Firmalar', packages: 'Paketler', server: 'Sunucu' }

// Admin Paneli: the installation's firms, for the account that manages it (ApiGate.Platform). It shows how a firm runs, never what it sells
// or to whom. The menu stands in the shell (app/admin-panel.ts); /admin/bildirimler is the bell's own page (app/AdminNotices.tsx).
export function PlatformPage() {
  const { pathname } = useLocation()
  const page: Page = pathname.startsWith('/admin/paketler') ? 'packages' : pathname.startsWith('/admin/sunucu') ? 'server' : 'firms'
  const query = useQuery(platformTenantsQuery)
  const packages = useQuery({ queryKey: queryKeys.platformPackages(), queryFn: ({ signal }) => hubApi<PackageList>('/platform/packages', { signal }), retry: false, enabled: page === 'packages' })
  // A notice about a firm leads to its window: /admin?firma=<id>.
  const [params, setParams] = useSearchParams()
  const opened = params.get('firma')
  const open = (id: string | null) => setParams(id ? { firma: id } : {}, { replace: true })
  const [adding, setAdding] = useState(false)
  const [oneTime, setOneTime] = useState<OneTimePassword | null>(null)
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  const list = query.data
  const refusal = query.error instanceof ApiRequestError ? query.error.code : undefined
  const full = list?.room.measures.filter(measure => measure.over) ?? []
  const openingOff = !list?.openingEnabled ? 'Yeni firma açma henüz kapalı; ilk firma için onayınız gelince açılır.' : full.length > 0 ? 'Sunucu doluluk sınırını aştı; değer sınırın altına inince açılır.' : undefined
  const openedRow = page === 'firms' ? list?.items.find(row => row.id === opened) : undefined

  async function copyOneTime() {
    if (!oneTime) return
    setNotice(await copyText(oneTime.password) ? { kind: 'success', message: 'Tek kullanımlık parola panoya kopyalandı.' } : { kind: 'error', message: 'Parola kopyalanamadı; elle not alın.' })
  }

  return <section className="content ss-page pt-page">
    {notice && <SettingsNotice notice={notice} />}
    <div className="pt-head">
      <header className="ss-page-head"><span className="ss-crumb">Admin Paneli</span><h1>{pageTitles[page]}</h1></header>
      {list && page === 'firms' && <button type="button" className="ss-btn is-primary" disabled={Boolean(openingOff)} title={openingOff}
        onClick={() => setAdding(true)}><SettingsIcon name="plus" />Yeni Firma</button>}
    </div>
    {query.isPending ? <LoadingState>{pageTitles[page]} yükleniyor…</LoadingState>
      : refusal === 'MFA_ENROLLMENT_REQUIRED' ? <SettingsCallout icon="shield" tone="warn" role="alert">Admin Paneli iki adımlı doğrulama ister. <Link to="/settings?tab=auth">Authenticator kurun</Link>, sonra bu sayfaya dönün.</SettingsCallout>
        : !list ? <SettingsCallout tone="danger" role="alert">{refusal === 'PERMISSION_DENIED' ? 'Bu ekranı yalnız kurulumun yöneticisi görür.' : 'Firmalar alınamadı.'}</SettingsCallout>
          : page === 'packages' ? packages.data ? <PackagesView list={packages.data} onDone={setNotice} /> : packages.isPending ? <LoadingState>Paketler yükleniyor…</LoadingState>
            : <SettingsCallout tone="danger" role="alert">Paketler alınamadı.</SettingsCallout>
            : <>
              {full.length > 0 && <div className="pt-full"><SettingsCallout tone="warn" role="alert">
                Yeni firma alımı durdu. Sınırı aşan: {full.map(measure => `${roomLabel(measure.code)} ${roomValue(measure)}`).join(', ')}. Açık firmalar çalışmaya devam eder.
              </SettingsCallout></div>}
              {page === 'server' ? <ServerView room={list.room} /> : <>
                <dl className="pt-cards">
                  <div><dt>Toplam</dt><dd>{number(list.total)}</dd></div>
                  <div><dt>Açık</dt><dd>{number(list.open)}</dd></div>
                  <div><dt>Kapalı</dt><dd>{number(list.closed)}</dd></div>
                  <div className={list.failing > 0 ? 'is-bad' : undefined}><dt>Sorunlu</dt><dd>{number(list.failing)}</dd></div>
                </dl>
                <div className="ss-body is-flush"><div className="pt-list">
                  <table className="ss-users">
                    <thead><tr>{columns.map(column => <th key={column} scope="col">{column}</th>)}<th scope="col" aria-label="İşlemler" /></tr></thead>
                    <tbody>{list.items.map(row => <Row key={row.id} row={row} onOpen={() => open(row.id)} />)}</tbody>
                  </table>
                </div></div>
                <ContactCard onDone={setNotice} />
              </>}
            </>}
    {openedRow && <TenantWindow row={openedRow} canDelete={list?.deletionEnabled ?? false} canEnter={list?.supportEnabled ?? false} onClose={() => open(null)} onDone={setNotice} onPassword={setOneTime} />}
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
