import type { ApiAnswer } from '../../shared/api/api-answer'
import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { Navigate, useSearchParams } from 'react-router'
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError, hubApi, hubPoll } from '../../shared/api'
import { LoadingState, Modal } from '../../shared/components'
import { normalizeShippingLabelSettings, useShippingLabelSettings } from '../shipping'
import { SettingsNotice, type SettingsNoticeState } from './SettingsNotifications'
import { unknownCount, useRememberedTabCounts } from '../../shared/tab-counts'
import { isReauthRefusal, marketplaceResetCount, partialResetMessage, runMarketplaceResets, type BulkResetProgress } from './marketplace-bulk-reset'
import { connectionFullResetSupported } from '../marketplace/connection-data-reset'
import { dataResetConfirmWord, panelResetAlreadyRunning, panelResetAlreadyRunningMessage, panelResetConfirmed, togglePanelResetCategories } from './panel-factory-reset'
import type { Connection } from '../marketplace/shared'
import './settings-sade.css'
import '../../shared/view-tabs.css'
import { useTabSlideInPlace } from '../../shared/tab-slide'
import { useLacksElevatedRole } from '../elevated-role'
import { useIsHostWorkspace } from '../host-workspace'
import { reauthBody } from './user-management'
import { connectionQueries, queryKeys } from '../../shared/api/query-keys'
import { type SettingsSectionKey, type ShippingSection, type AppearanceSection, settingsSectionGroups, settingsSections, formatSettingsDate, SettingsIcon, SettingsGlyph, SettingsPaneHead } from './settings-ui'
import { scopedStorageKey } from '../../shared/storage-scope'
import { staticResetGroups } from './data-reset-inventory'
import { resetGroupsOf, type ResetMarketplace, SettingsDataReset } from './sections/DataResetSection'
import { AppearanceSettingsSection } from './sections/AppearanceSection'
import { ShippingLabelSettingsPanel } from './sections/ShippingLabelSection'
import { AlertEmailSettingsSection } from './sections/AlertEmailSection'
import { UserManagementSection } from './sections/UserManagementSection'
import { AuthenticatorSection } from './sections/AuthenticatorSection'
import { PackageSection } from './sections/PackageSection'
import { PasswordSection } from './sections/PasswordSection'
import { PushNotificationsSection } from './sections/PushNotificationsSection'
import { AiSettingsSection } from './sections/AiSettingsSection'
import { SecurityPolicyCard } from './sections/SecurityPolicySection'
import { AppLockSection } from './sections/AppLockSection'
import type { Me } from '../../shared/api'
import { inSupportView } from '../../shared/support-view'
import { messageOf } from '../../shared/message-of'

type SecuritySession = ApiAnswer<'getAuthSessions'>[number]
type SessionConfirmation = { action: 'revoke' | 'revoke-others' | 'delete' | 'delete-closed'; sessionId?: string }

const settingsSectionOrder = settingsSections.map(item => item.key)
// Links from before the section list still open the matching first section.
const legacySettingsSections: Record<string, SettingsSectionKey> = { security: 'auth', shipping: 'sender', appearance: 'read' }
const shippingSections: SettingsSectionKey[] = ['sender', 'dims', 'designer']
const appearanceSections: SettingsSectionKey[] = ['read', 'palette', 'themes', 'notify']

// The paid drawing belongs to the installation's own workspace; the server refuses it to every other.
const hostSections: SettingsSectionKey[] = ['ai']
// And it has no package of its own; its alarms are the server's (Admin Paneli › Sunucu).
const workspaceSections: SettingsSectionKey[] = ['package', 'alerts']
// In a firm's panel (support view) the signed-in person's own sections are closed: they are his in every workspace.
const personalSections: SettingsSectionKey[] = ['auth', 'password', 'sessions', 'push']
const hidden = (key: SettingsSectionKey, isHost: boolean) => (isHost ? workspaceSections : hostSections).includes(key) || inSupportView() && personalSections.includes(key)
const groupsFor = (isHost: boolean) => settingsSectionGroups.map(group => ({ ...group, items: group.items.filter(item => !hidden(item.key, isHost)) })).filter(group => group.items.length > 0)
const [hostSectionGroups, workspaceSectionGroups] = [groupsFor(true), groupsFor(false)]
const firstSection = (): SettingsSectionKey => inSupportView() ? 'users' : 'auth'

function settingsSectionFrom(value: string | null, isHost: boolean): SettingsSectionKey {
  if (value && legacySettingsSections[value] && !hidden(legacySettingsSections[value], isHost)) return legacySettingsSections[value]
  return settingsSections.find(item => item.key === value && !hidden(item.key, isHost))?.key ?? firstSection()
}

const reservedRowsKey = 'ravencia.reset-marketplace-rows'
const readReservedRows = () => { try { return Math.min(12, Math.max(0, Number(localStorage.getItem(scopedStorageKey(reservedRowsKey))) || 0)) } catch { return 0 } }
const writeReservedRows = (count: number) => { try { localStorage.setItem(scopedStorageKey(reservedRowsKey), String(count)) } catch { /* only the placeholder is lost */ } }

// The connections Tam Sıfırlama lists: not deleted or hidden, on a marketplace whose full reset the panel supports.
const resetConnectionsOf = (page: { items: Connection[] }) => page.items.filter(item => item.status !== 'DELETED' && item.status !== 'HIDDEN' && connectionFullResetSupported(item.platformCode))

function revealSelectedTab(row: HTMLElement | null) {
  const tab = row?.querySelector<HTMLElement>('[aria-selected="true"]')
  if (!row || !tab || row.scrollWidth <= row.clientWidth + 1) return
  const rowBox = row.getBoundingClientRect(); const tabBox = tab.getBoundingClientRect()
  row.scrollLeft += tabBox.left - rowBox.left - (rowBox.width - tabBox.width) / 2
}

/** An address from before the server's settings moved to Admin Paneli › Sunucu leads its administrator there; for anybody else it is an unknown tab. */
export function SystemSettingsPage() {
  const me = useQueryClient().getQueryData<Me>(queryKeys.me())
  const isHost = useIsHostWorkspace()
  const tab = useSearchParams()[0].get('tab')
  const moved = tab === 'offsite' ? 'yedek' : tab === 'alerts' && isHost ? 'alarm' : null
  return moved && me?.platformAdministrator ? <Navigate to={`/admin/sunucu?bolum=${moved}`} replace /> : <SettingsSections />
}

function SettingsSections() {
  const client = useQueryClient()
  const [searchParams, setSearchParams] = useSearchParams()
  const isHost = useIsHostWorkspace()
  const sectionGroups = inSupportView() ? groupsFor(isHost) : isHost ? hostSectionGroups : workspaceSectionGroups
  const section = settingsSectionFrom(searchParams.get('tab'), isHost)
  const shippingSettings = useShippingLabelSettings()
  // The account's label settings are written by the owner and administrators only (PUT settings/shipping-label).
  const labelSaveDenied = useLacksElevatedRole()
  const labelSettings = shippingSettings.settings
  // Normalizing fills block defaults (font size, rotation) only on a second pass, so the saved copy is normalized twice
  // to compare like with like.
  const savedLabelSettings = shippingSettings.data ? normalizeShippingLabelSettings(normalizeShippingLabelSettings(shippingSettings.data.settings)) : null
  const shippingDirty = savedLabelSettings ? JSON.stringify(normalizeShippingLabelSettings(labelSettings)) !== JSON.stringify(savedLabelSettings) : false
  const [labelFormat, setLabelFormat] = useState<'a4' | 'sticker'>(() => labelSettings.defaultFormat)
  // The designer opens on the account's default format, which may arrive after this page mounted.
  const labelFormatSynced = useRef(shippingSettings.isSuccess)
  const serverDefaultFormat = shippingSettings.data?.settings != null ? normalizeShippingLabelSettings(shippingSettings.data.settings).defaultFormat : undefined
  useLayoutEffect(() => {
    if (labelFormatSynced.current || !shippingSettings.isSuccess) return
    labelFormatSynced.current = true
    if (serverDefaultFormat) setLabelFormat(serverDefaultFormat)
  }, [serverDefaultFormat, shippingSettings.isSuccess])
  const [labelSaving, setLabelSaving] = useState(false)
  const [appearanceStatus, setAppearanceStatus] = useState({ dirty: false, themeCount: 0 })
  const [resetScopes, setResetScopes] = useState<string[]>([])
  const [resetConfirmation, setResetConfirmation] = useState('')
  // Resets take the password again (and the authenticator code when it is on); one check covers the run's resets.
  const [resetPassword, setResetPassword] = useState('')
  const [resetFactor, setResetFactor] = useState('')
  const [resetBusy, setResetBusy] = useState(false)
  const [marketplacePicked, setMarketplacePicked] = useState<string[]>([])
  const [marketplaceProgress, setMarketplaceProgress] = useState<Record<string, BulkResetProgress>>({})
  const resetCancelled = useRef(false)
  useEffect(() => { resetCancelled.current = false; return () => { resetCancelled.current = true } }, [])
  // What each list holds now, the counts the reset reports when it is done. Owner and administrators only: for the
  // other roles the server answers 403 and the page asks nothing else.
  const resetView = useQuery({ queryKey: queryKeys.panelFactoryReset(), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getSettingsFactoryReset'>>('/settings/factory-reset', { signal }), enabled: section === 'database', staleTime: 0, retry: false })
  const resetForbidden = resetView.error instanceof ApiRequestError && resetView.error.status === 403
  // The static list stands in until the server's answer (same categories, plus the counts) arrives: no sections appear late.
  const resetGroups = resetGroupsOf(resetView.data ?? { groups: staticResetGroups })
  // The active marketplace connections, each with what its Tam Sıfırlama would remove (the same view its window shows).
  const resetConnections = useQuery({ ...connectionQueries.list<Connection>(), select: resetConnectionsOf, enabled: section === 'database' && resetView.isSuccess, staleTime: 0 })
  const resetViews = useQueries({ queries: (resetConnections.data ?? []).map(item => ({ queryKey: queryKeys.connectionFullReset(item.id), queryFn: ({ signal }) => hubPoll<ApiAnswer<'getConnectionsByIdFullReset'>>(`/connections/${item.id}/full-reset`, { signal }), enabled: section === 'database' && resetView.isSuccess, staleTime: 0 })) })
  // How many marketplaces the last visit listed: that many placeholder rows keep the page from jumping when the list arrives.
  const reservedMarketplaceRows = readReservedRows()
  useEffect(() => { if (resetConnections.data) writeReservedRows(resetConnections.data.length) }, [resetConnections.data])
  const resetMarketplaces: ResetMarketplace[] = (resetConnections.data ?? []).map((item, index) => ({ id: item.id, platformCode: item.platformCode, displayName: item.displayName, passive: item.status !== 'ACTIVE' && item.status !== 'VERIFIED', count: marketplaceResetCount(resetViews[index]?.data), counting: resetViews[index]?.isPending }))
  // Through hubApi: a session that ended shows the sign-in screen instead of an error box.
  const status = useQuery({ queryKey: queryKeys.security(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getAuthSecurityStatus'>>('/auth/security-status', { signal }), enabled: !inSupportView() })
  const sessions = useQuery({ queryKey: queryKeys.sessions(), queryFn: ({ signal }) => hubApi<ApiAnswer<'getAuthSessions'>>('/auth/sessions', { signal }), enabled: !inSupportView() })
  const [sessionCount] = useRememberedTabCounts('Ayarlar oturumlar', [{ value: 'sessions', count: sessions.isError ? unknownCount : sessions.data?.length }])
  const [notice, setNotice] = useState<SettingsNoticeState | null>(null)
  const succeed = (message: string) => setNotice({ kind: 'success', message })
  const fail = (message: string) => setNotice({ kind: 'error', message })
  const [sessionConfirmation, setSessionConfirmation] = useState<SessionConfirmation | null>(null)
  const [sessionActionBusy, setSessionActionBusy] = useState(false)
  const totpEnabled = status.data?.totpState === 'ENABLED'
  const actorRole = client.getQueryData<Me>(queryKeys.me())?.role
  // The current device leads the active list.
  const activeSessions = (sessions.data ?? []).filter(session => session.state === 'ACTIVE').sort((left, right) => Number(right.current) - Number(left.current))
  const activeOtherSessions = activeSessions.filter(session => !session.current)
  const closedSessions = (sessions.data ?? []).filter(session => !session.current && session.state !== 'ACTIVE')

  function selectSection(next: SettingsSectionKey) {
    setNotice(null)
    setSearchParams(next === firstSection() ? {} : { tab: next })
  }
  function toggleResetScopes(scopes: string[], checked: boolean) {
    // A category brings the ones it requires (orders bring their invoices, products their stock and prices).
    setResetScopes(current => togglePanelResetCategories(resetView.data?.groups ?? [], current, scopes, checked))
  }
  function toggleMarketplaces(ids: string[], checked: boolean) {
    setMarketplacePicked(current => checked ? Array.from(new Set([...current, ...ids])) : current.filter(value => !ids.includes(value)))
  }
  async function resetOperationalData() {
    // The page's own confirmation word is the gate for the marketplaces and the catalog alike.
    const resetConfirmWord = dataResetConfirmWord(resetView.data?.groups.length ?? 0, resetScopes.length)
    if ((!resetScopes.length && !marketplacePicked.length) || !panelResetConfirmed(resetConfirmation, resetConfirmWord)) return
    setResetBusy(true); setNotice(null)
    // The marketplaces first, one after the other; then the catalog cleanup.
    const chosen = (resetConnections.data ?? []).filter(item => marketplacePicked.includes(item.id))
    const resetIds: string[] = []
    const unwatchedIds: string[] = []
    let refused: unknown = null
    // A run that stopped part-way says exactly what was and was not reset. The reset marketplaces leave the choice, so a
    // second press resets only what is left; a refused authenticator code is emptied, since a code works once and the
    // next step needs a fresh one (the server's check is not relaxed for it).
    const stopped = (reason: unknown, panelLeft: boolean) => {
      setMarketplacePicked(current => current.filter(id => !resetIds.includes(id)))
      if (isReauthRefusal(reason)) setResetFactor('')
      const names = (keep: (id: string) => boolean) => chosen.filter(item => keep(item.id)).map(item => item.displayName)
      fail(partialResetMessage({ reset: names(id => resetIds.includes(id)), notReset: names(id => !resetIds.includes(id) && !unwatchedIds.includes(id)), unwatched: names(id => unwatchedIds.includes(id)), panelLeft, reason }))
    }
    try {
      if (chosen.length) {
        const ok = await runMarketplaceResets(chosen, {
          request: item => hubApi<ApiAnswer<'postConnectionsByIdFullReset'>>(`/connections/${item.id}/full-reset`, { method: 'POST', headers: { 'Idempotency-Key': crypto.randomUUID(), 'If-Match': `"v${item.version}"` }, body: JSON.stringify({ confirmation: item.displayName, ...reauthBody(resetPassword, resetFactor) }) })
            .catch((reason: unknown) => { refused = reason; throw reason }),
          poll: item => hubPoll<ApiAnswer<'getConnectionsByIdFullReset'>>(`/connections/${item.id}/full-reset`),
          sleep: ms => new Promise(resolve => window.setTimeout(resolve, ms)),
          onProgress: (id, state) => { if (state.state === 'done') resetIds.push(id); if (state.state === 'unknown') unwatchedIds.push(id); setMarketplaceProgress(current => ({ ...current, [id]: state })) },
          isCancelled: () => resetCancelled.current
        })
        // A cancelled run (the page left) takes the reset marketplaces off the choice too, so nothing resets them twice.
        if (!ok) { if (resetCancelled.current) setMarketplacePicked(current => current.filter(id => !resetIds.includes(id))); else stopped(refused ?? new Error('Pazaryeri sıfırlaması tamamlanamadı; ayrıntı ilgili satırda.'), resetScopes.length > 0); return }
        setMarketplacePicked([])
        if (!resetScopes.length) succeed(`${chosen.length} pazaryeri bağlantısı tam sıfırlandı. Otomatik eşitleme açıksa kayıtlar yeniden çekilir.`)
      }
      if (resetScopes.length) {
        // One job for every chosen category (the same one Paneli Tamamen Sıfırla runs); its steps show below.
        const next = await hubApi<ApiAnswer<'postSettingsFactoryReset'>>('/settings/factory-reset', { method: 'POST', headers: { 'Idempotency-Key': crypto.randomUUID() }, body: JSON.stringify({ categories: resetScopes, confirmation: resetConfirmation.trim(), ...reauthBody(resetPassword, resetFactor) }) })
        client.setQueryData(queryKeys.panelFactoryReset(), next)
        succeed('Seçilen veriler silinmeye başladı; adımlar sayfanın altındaki Sıfırlama İlerlemesi bölümünde.')
      }
      setResetScopes([]); setResetConfirmation(''); setResetPassword(''); setResetFactor('')
      await client.invalidateQueries()
    } catch (reason) {
      if (panelResetAlreadyRunning(reason)) { fail(panelResetAlreadyRunningMessage); await client.invalidateQueries({ queryKey: queryKeys.panelFactoryReset() }); return }
      // The marketplaces were reset and the catalog cleanup was refused: both said in one notice.
      if (resetIds.length) { stopped(reason, true); return }
      if (isReauthRefusal(reason)) setResetFactor('')
      fail(messageOf(reason, 'Seçili veriler sıfırlanamadı.'))
    } finally { setResetBusy(false) }
  }

  async function confirmSessionAction() {
    const confirmation = sessionConfirmation
    if (!confirmation || sessionActionBusy) return
    setSessionActionBusy(true); setNotice(null)
    try {
      if (confirmation.action === 'revoke' && confirmation.sessionId) {
        await hubApi(`/auth/sessions/${confirmation.sessionId}/revoke`, { method: 'POST' })
        succeed('Oturum sonlandırıldı.')
      } else if (confirmation.action === 'revoke-others') {
        await hubApi('/auth/sessions/revoke-others', { method: 'POST' })
        succeed('Diğer aktif oturumlar sonlandırıldı.')
      } else if (confirmation.action === 'delete' && confirmation.sessionId) {
        await hubApi(`/auth/sessions/${confirmation.sessionId}`, { method: 'DELETE' })
        succeed('Kapalı oturum silindi.')
      } else if (confirmation.action === 'delete-closed') {
        await hubApi('/auth/sessions/closed', { method: 'DELETE' })
        succeed('Kapalı oturumlar silindi.')
      }
      await client.invalidateQueries({ queryKey: queryKeys.sessions() })
    } catch {
      fail(confirmation.action.startsWith('delete') ? 'Kapalı oturum silinemedi.' : 'Oturumlar sonlandırılamadı.')
    } finally {
      setSessionActionBusy(false)
      setSessionConfirmation(null)
    }
  }
  async function saveLabelSettings(overwrite = false) {
    setLabelSaving(true); setNotice(null)
    try {
      await (overwrite ? shippingSettings.overwrite() : shippingSettings.save(labelSettings))
      succeed('Kargo etiketi ayarları hesaba kaydedildi.')
    } catch (reason) {
      fail(messageOf(reason, 'Kargo etiketi ayarları kaydedilemedi.'))
    } finally { setLabelSaving(false) }
  }

  function navMeta(key: SettingsSectionKey) {
    if (key === 'auth') return status.data ? <SettingsGlyph state={totpEnabled ? 'done' : 'none'} /> : <svg className="ss-st" aria-hidden="true" style={{ visibility: 'hidden' }} />
    if (key === 'sessions') return sessionCount.count !== undefined ? <span className="ss-count rv-tab-count">{sessionCount.count}</span> : null
    if (key === 'database') return resetScopes.length ? <span className="ss-count rv-tab-count is-warn">{resetScopes.length}</span> : null
    if (key === 'palette') return appearanceStatus.dirty ? <SettingsGlyph state="pending" /> : null
    return null
  }
  function sessionRow(session: SecuritySession) {
    return <div key={session.id} className={`ss-ses${session.current ? ' is-current' : ''}`}>
      <span className="ss-tile"><SettingsIcon name={session.current ? 'device' : 'phone'} /></span>
      <div className="ss-ses-who"><b>{session.current ? 'Bu Cihaz' : 'Diğer Oturum'}</b><small><SettingsGlyph state={session.state === 'ACTIVE' ? 'done' : 'none'} />{session.state === 'ACTIVE' ? 'Aktif' : 'Sonlandırıldı'}</small></div>
      <div className="ss-ses-when"><span>Son etkinlik {formatSettingsDate(session.lastSeenAt)}</span><small>Bitiş {formatSettingsDate(session.expiresAt)}</small></div>
      <div className="ss-ses-act">{session.current ? <span className="ss-tag is-ink is-lg"><SettingsGlyph state="done" />Mevcut Oturum</span> : session.state === 'ACTIVE' ? <button type="button" className="ss-btn is-danger" onClick={() => setSessionConfirmation({ action: 'revoke', sessionId: session.id })}><SettingsIcon name="logout" />Oturumu Sonlandır</button> : <button type="button" className="ss-btn is-danger is-quiet" onClick={() => setSessionConfirmation({ action: 'delete', sessionId: session.id })}><SettingsIcon name="trash" />Kaydı Sil</button>}</div>
    </div>
  }

  const sessionConfirmationCopy = sessionConfirmation?.action === 'revoke'
    ? { title: 'Oturumu Sonlandır', description: 'Bu cihazın bağlantısı sonlandırılacak; bu oturumdan kayıtlı telefona bildirim de gitmez. Devam etmek istiyor musunuz?', confirm: 'Oturumu Sonlandır' }
    : sessionConfirmation?.action === 'revoke-others'
      ? { title: 'Diğer Oturumları Kapat', description: `${activeOtherSessions.length} aktif oturum sonlandırılacak. Bu oturumlardan kayıtlı telefonlara bildirim de gitmez. Devam etmek istiyor musunuz?`, confirm: 'Oturumları Kapat' }
      : sessionConfirmation?.action === 'delete'
        ? { title: 'Kapalı Oturum Kaydını Sil', description: 'Bu kapalı oturum kaydı kalıcı olarak silinecek. Devam etmek istiyor musunuz?', confirm: 'Kaydı Sil' }
        : sessionConfirmation?.action === 'delete-closed'
          ? { title: 'Kapalı Oturumları Sil', description: `${closedSessions.length} kapalı oturum kaydı kalıcı olarak silinecek. Devam etmek istiyor musunuz?`, confirm: 'Kayıtları Sil' }
          : null
  const affectedSessions = !sessionConfirmation ? [] : sessionConfirmation.sessionId ? (sessions.data ?? []).filter(session => session.id === sessionConfirmation.sessionId) : sessionConfirmation.action === 'revoke-others' ? activeOtherSessions : closedSessions
  const activeGroup = sectionGroups.find(group => group.items.some(item => item.key === section)) ?? sectionGroups[0]
  const isShipping = shippingSections.includes(section)
  const isAppearance = appearanceSections.includes(section)
  // A group or section tab slides the pane in from its side and starts the page from its top (shared/tab-slide.tsx).
  // The pane stays mounted (the shipping and appearance forms keep their drafts), so the slide plays in place.
  const paneRef = useRef<HTMLDivElement>(null)
  useTabSlideInPlace(paneRef, section, settingsSectionOrder)
  // Phones: both tab rows scroll sideways; bring the selected tab into view (a deep link to Görünüm left it off-screen).
  const groupTabsRef = useRef<HTMLDivElement>(null)
  const sectionTabsRef = useRef<HTMLSpanElement>(null)
  useEffect(() => revealSelectedTab(groupTabsRef.current), [activeGroup])
  // The session count arrives later and widens its tab.
  useEffect(() => revealSelectedTab(sectionTabsRef.current), [section, sessionCount.count])

  return <section className="content ss-page">
    {notice && <SettingsNotice notice={notice} />}
    <header className="ss-page-head"><span className="ss-crumb">Ayarlar</span><h1>Sistem Ayarları</h1></header>
    <div ref={groupTabsRef} className="ss-gtabs rv-tabs rv-view-tabs" role="tablist" aria-label="Ayar grupları">{sectionGroups.map(group => <button type="button" role="tab" key={group.label} aria-selected={group === activeGroup} className={group === activeGroup ? 'is-on is-active' : undefined} onClick={() => selectSection(group.items[0].key)}><span className="rv-tab-label"><SettingsIcon name={group.icon} /><span className="rv-tab-text" data-text={group.label}>{group.label}</span></span></button>)}</div>
    <div className="ss-card">
      {activeGroup.items.length > 1 && <div className="ss-stabs"><span ref={sectionTabsRef} className="ss-seg rv-tabs rv-view-tabs" role="tablist" aria-label={`${activeGroup.label} bölümleri`}>{activeGroup.items.map(item => <button type="button" role="tab" key={item.key} aria-selected={section === item.key} className={section === item.key ? 'is-on is-active' : undefined} onClick={() => selectSection(item.key)}><span className="rv-tab-label"><SettingsIcon name={item.icon} />{item.short ? <><span className="rv-tab-text ss-lbl-long" data-text={item.label}>{item.label}</span><span className="rv-tab-text ss-lbl-short" data-text={item.short}>{item.short}</span></> : <span className="rv-tab-text" data-text={item.label}>{item.label}</span>}</span>{navMeta(item.key)}</button>)}</span></div>}
      <div ref={paneRef} className="ss-pane">
        {section === 'auth' && <>
          <SettingsPaneHead section="auth" description="İki adımlı doğrulama ile girişte telefonunuzdaki kod da istenir." />
          <div className="ss-body">{status.isLoading ? <LoadingState>Güvenlik durumu yükleniyor…</LoadingState> : !status.data ? <div role="alert" className="ss-callout is-danger"><SettingsIcon name="alert" /><span>Güvenlik durumu alınamadı.</span></div> : <>
            <AuthenticatorSection status={status.data} />
            {(actorRole === 'OWNER' || actorRole === 'ADMINISTRATOR') && <SecurityPolicyCard role={actorRole} totpEnabled={totpEnabled} />}
          </>}<AppLockSection /></div>
        </>}
        {section === 'password' && <PasswordSection />}
        {section === 'sessions' && <>
          <SettingsPaneHead section="sessions"actions={activeOtherSessions.length || closedSessions.length ? <>{activeOtherSessions.length > 0 && <button type="button" className="ss-btn is-danger" onClick={() => setSessionConfirmation({ action: 'revoke-others' })}><span className="ss-lbl-long">Diğer Tüm Oturumları Kapat</span><span className="ss-lbl-short">Diğerlerini Kapat</span> <span className="ss-count">{activeOtherSessions.length}</span></button>}{closedSessions.length > 0 && <button type="button" className="ss-btn" onClick={() => setSessionConfirmation({ action: 'delete-closed' })}><span className="ss-lbl-long">Kapalı Oturumları Sil</span><span className="ss-lbl-short">Kapalıları Sil</span> <span className="ss-count">{closedSessions.length}</span></button>}</> : undefined} />
          <div className="ss-body is-flush">{sessions.isLoading ? <div className="ss-pad"><LoadingState>Oturumlar yükleniyor…</LoadingState></div> : sessions.isError || !sessions.data ? <div className="ss-pad"><div role="alert" className="ss-callout is-danger"><SettingsIcon name="alert" /><span>Oturumlar alınamadı.</span></div></div> : <div className="ss-sess">
            <div className="ss-sess-sub">Aktif <span className="ss-count">{activeSessions.length}</span></div>
            {activeSessions.map(sessionRow)}
            {closedSessions.length ? <><div className="ss-sess-sub">Kapalı <span className="ss-count">{closedSessions.length}</span></div>{closedSessions.map(sessionRow)}</> : null}
          </div>}</div>
        </>}
        {section === 'push' && <PushNotificationsSection />}
        {section === 'users' && <UserManagementSection mfa={totpEnabled} />}
        {section === 'package' && <PackageSection />}
        {section === 'alerts' && <AlertEmailSettingsSection mfa={totpEnabled} />}
        {section === 'ai' && <AiSettingsSection />}
        {section === 'database' && <SettingsDataReset forbidden={resetForbidden} ownerOnlyLocked={actorRole != null && actorRole.toUpperCase() !== 'OWNER'} groups={resetGroups} counts={resetView.data ? Object.fromEntries(resetView.data.groups.map(entry => [entry.key, entry.count])) : undefined} countsFailed={resetView.isError} picked={resetScopes} onToggle={toggleResetScopes} marketplaces={resetMarketplaces} reservedMarketplaces={reservedMarketplaceRows} marketplacesPending={resetView.isPending || (resetView.isSuccess && resetConnections.isPending)} marketplacePicked={marketplacePicked} onToggleMarketplaces={toggleMarketplaces} progress={marketplaceProgress} confirmation={resetConfirmation} onConfirmation={setResetConfirmation} password={resetPassword} onPassword={setResetPassword} factor={resetFactor} onFactor={setResetFactor} mfa={totpEnabled} busy={resetBusy} onConfirm={() => void resetOperationalData()} />}
        <ShippingLabelSettingsPanel section={isShipping ? section as ShippingSection : null} settings={labelSettings} saved={savedLabelSettings} dirty={shippingDirty} saving={labelSaving} loadFailed={!shippingSettings.data} loading={shippingSettings.isPending} format={labelFormat} setFormat={setLabelFormat} onChange={shippingSettings.setSettings} onSave={() => void saveLabelSettings()} saveDenied={labelSaveDenied} conflict={shippingSettings.conflict} onAcceptServer={shippingSettings.acceptServer} onOverwrite={() => void saveLabelSettings(true)} />
        <AppearanceSettingsSection section={isAppearance ? section as AppearanceSection : null} onStatus={setAppearanceStatus} />
      </div>
    </div>

    {sessionConfirmationCopy && <Modal open title={sessionConfirmationCopy.title} description={sessionConfirmationCopy.description} className="ss-modal is-sm" onClose={() => { if (!sessionActionBusy) setSessionConfirmation(null) }} footer={<><button type="button" className="ss-btn" disabled={sessionActionBusy} onClick={() => setSessionConfirmation(null)}>Vazgeç</button><button type="button" className="ss-btn is-danger is-solid" disabled={sessionActionBusy} onClick={() => void confirmSessionAction()}>{sessionActionBusy ? 'İşlem Yapılıyor…' : sessionConfirmationCopy.confirm}</button></>}>
      <div className={`ss-callout${sessionConfirmation?.action.startsWith('delete') ? '' : ' is-warn'}`}><SettingsIcon name="alert" /><span><b>Bu işlem hesap oturumlarını etkiler.</b> Devam etmeden önce yapmak istediğiniz işlemi kontrol edin.</span></div>
      {affectedSessions.length ? <div className="ss-sum">{affectedSessions.map(session => <div key={session.id}><SettingsGlyph state={session.state === 'ACTIVE' ? 'done' : 'none'} /><span>Diğer Oturum<small>Son etkinlik {formatSettingsDate(session.lastSeenAt)}</small></span><span className="ss-sum-r">Bitiş {formatSettingsDate(session.expiresAt)}</span></div>)}</div> : null}
    </Modal>}

  </section>
}
