import { useState, type FormEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { FieldHelp, Modal } from '../../shared/components'
import { notPersonalField } from '../../shared/not-personal-field'
import { PanelSelect } from '../../shared/PanelSelect'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import { ReauthFields, SettingsError, SettingsGlyph } from '../settings/settings-ui'
import { reauthBody } from '../settings/user-management'
import type { TenantDetail } from './platform-tenants'
import { cadenceRows, cadenceSummary, limitRows, limitText, type LimitKey, type PackageList } from './platform-packages'
import { messageOf } from '../../shared/message-of'

type TenantPackage = NonNullable<TenantDetail['package']>
const counted = ['stores', 'products', 'users', 'storageGb'] as const
const ownLimits = (given: TenantPackage) => limitRows.filter(row => given.own[row.key] !== null)
/** A gigabyte figure keeps one decimal below ten, so a workspace with a few pictures does not read as an empty one. */
const gigabytes = (bytes: number) => (bytes / 1024 ** 3).toLocaleString('tr-TR', { maximumFractionDigits: bytes < 10 * 1024 ** 3 ? 1 : 0 })

/** The workspace's package with what it uses of it. */
export function PackagePart({ given, onEdit }: { given: TenantPackage; onEdit: () => void }) {
  return <section className="pt-part"><h3>Paket</h3><div className="pt-rows">
    <div className="pt-package-row"><SettingsGlyph state="done" /><span><span className="pt-name">{given.packageName}</span>{ownLimits(given).length > 0 && <span className="pt-sub">{ownLimits(given).length} sınır bu firmaya özel</span>}</span>
      <span className="pt-side"><button type="button" className="ss-btn is-xs" onClick={onEdit}>Paketi Değiştir</button></span></div>
    <div className="pt-uses">{counted.map(key => {
      const row = limitRows.find(entry => entry.key === key)!
      const limit = Number(given.limits[key])
      const full = key === 'storageGb' ? given.used.storageBytes >= limit * 1024 ** 3 : given.used[key] >= limit
      return <span key={key} className={full ? 'is-full' : undefined}><small>{row.label}</small><b>{key === 'storageGb' ? gigabytes(given.used.storageBytes) : given.used[key].toLocaleString('tr-TR')}</b><small>/ {limitText(row, limit)}</small></span>
    })}</div>
  </div></section>
}

/** Paketi Değiştir: another package, or a limit of this workspace's own. */
export function TenantPackageWindow({ detail, given, onClose, onDone }: { detail: TenantDetail; given: TenantPackage; onClose: () => void; onDone: (notice: SettingsNoticeState) => void }) {
  const client = useQueryClient()
  const packages = useQuery({ queryKey: queryKeys.platformPackages(), queryFn: ({ signal }) => hubApi<PackageList>('/platform/packages', { signal }), retry: false })
  const [chosen, setChosen] = useState(given.packageId)
  const [own, setOwn] = useState<Partial<Record<LimitKey, string>>>(() => Object.fromEntries(ownLimits(given).map(row => [row.key, String(given.own[row.key])])))
  const [password, setPassword] = useState('')
  const [factor, setFactor] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const item = packages.data?.items.find(entry => entry.id === chosen)

  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true); setError('')
    try {
      await hubApi(`/platform/tenants/${detail.tenant.id}/package`, { method: 'PUT', headers: { 'If-Match': `"v${given.version}"` }, body: JSON.stringify({
        packageId: chosen, own: Object.fromEntries(limitRows.map(row => [row.key, own[row.key] ? Number(own[row.key]) : null])), ...reauthBody(password, factor)
      }) })
      await client.invalidateQueries({ queryKey: queryKeys.platformTenant(detail.tenant.id) })
      onClose()
      onDone({ kind: 'success', message: `${detail.tenant.displayName} için paket kaydedildi.` })
      void client.invalidateQueries({ queryKey: queryKeys.platformTenants() })
      void client.invalidateQueries({ queryKey: queryKeys.platformPackages() })
    } catch (failure) {
      // The server may have used the code up, and a code works once: the next try needs a fresh one.
      setFactor('')
      setError(messageOf(failure, 'Paket kaydedilemedi.'))
    } finally { setBusy(false) }
  }

  return <Modal open title="Paketi Değiştir" description={detail.tenant.displayName} className="ss-modal is-md" onClose={() => { if (!busy) onClose() }}
    footer={<><button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button>
      <button type="submit" form="pt-tenant-package" className="ss-btn is-primary" disabled={busy || !item}>{busy ? 'Kaydediliyor…' : 'Kaydet'}</button></>}>
    <form id="pt-tenant-package" className="ss-stack pt-form" onSubmit={event => void submit(event)}>
      <div className="ss-fld"><small>Paket</small><PanelSelect ariaLabel="Paket" value={chosen} options={(packages.data?.items ?? []).map(entry => ({ value: entry.id, label: entry.name }))} onChange={setChosen} /></div>
      <h3 className="ss-users-step pt-step">Bu Firmaya Özel<FieldHelp label="Bu Firmaya Özel">Boş bırakılan sınır paketinkidir. Yazılan sayı, paket sonradan değişse de bu firmada kalır.</FieldHelp></h3>
      {item && <div className="pt-limits is-two">{limitRows.map(row => <label key={row.key} className="ss-fld"><small>{row.label}</small>
        <span className="pt-unit"><input {...notPersonalField} className="ss-in" type="number" min={1} value={own[row.key] ?? ''} placeholder={item.limits[row.key].toLocaleString('tr-TR')}
          onChange={event => setOwn({ ...own, [row.key]: event.target.value })} />{row.unit && <span>{row.unit}</span>}</span></label>)}</div>}
      {item && <p className="ss-faint pt-reads">Okuma hızları paketten gelir: {cadenceRows.map(row => `${row.label.toLocaleLowerCase('tr-TR')} ${cadenceSummary(item.cadences, row.type)}`).join(', ')}.</p>}
      <ReauthFields password={password} onPassword={setPassword} factor={factor} onFactor={setFactor} mfa />
      <SettingsError>{error}</SettingsError>
    </form>
  </Modal>
}
