import { useState, type FormEvent } from 'react'
import { useQueryClient } from '@tanstack/react-query'
import { hubApi } from '../../shared/api'
import { queryKeys } from '../../shared/api/query-keys'
import { FieldHelp, Modal } from '../../shared/components'
import { notPersonalField } from '../../shared/not-personal-field'
import { PanelSelect } from '../../shared/PanelSelect'
import { platformDisplayName } from '../../shared/platform-names'
import { PlatformSquareMark } from '../../shared/platform-square-mark'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import { SettingsCallout, SettingsError } from '../settings/settings-ui'
import { backgroundCadenceRows, cadenceChoices, cadenceLabel, cadencePlatforms, cadenceRows, fullStockChoices, limitRows, secondsText, type CadenceRule, type LimitKey, type Package } from './platform-packages'
import { messageOf } from '../../shared/message-of'

type Props = { item: Package; rules: CadenceRule[]; onClose: () => void; onDone: (notice: SettingsNoticeState) => void }

/** Düzenle: a package's limits and how often its firms' marketplaces are read. */
export function PackageWindow({ item, rules, onClose, onDone }: Props) {
  const client = useQueryClient()
  const [name, setName] = useState(item.name)
  const [limits, setLimits] = useState<Record<LimitKey, string>>(() => Object.fromEntries(limitRows.map(row => [row.key, String(item.limits[row.key])])) as Record<LimitKey, string>)
  const [cadences, setCadences] = useState(item.cadences)
  const [fullStock, setFullStock] = useState(item.fullStockFrequency)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const saved = (platform: string, type: string) => item.cadences.find(entry => entry.platformCode === platform && entry.resourceType === type)?.seconds
  const now = (platform: string, type: string) => cadences.find(entry => entry.platformCode === platform && entry.resourceType === type)?.seconds
  const changed = cadences.filter(entry => entry.seconds !== saved(entry.platformCode, entry.resourceType))
  const change = (platform: string, type: string, seconds: number) => setCadences(current => current.map(entry => entry.platformCode === platform && entry.resourceType === type ? { ...entry, seconds } : entry))

  const paceRow = (row: { type: string; label: string }) => <tr key={row.type}><th scope="row">{row.label}</th>{cadencePlatforms.map(platform => {
    const rule = rules.find(entry => entry.platformCode === platform && entry.resourceType === row.type)
    const value = now(platform, row.type)
    return <td key={platform} data-label={platformDisplayName(platform)}>{rule && value !== undefined
      ? <PanelSelect ariaLabel={`${platformDisplayName(platform)}, ${row.label}`} width={90} value={String(value)} options={cadenceChoices(rule, value).map(seconds => ({ value: String(seconds), label: secondsText(seconds) }))}
        onChange={next => change(platform, row.type, Number(next))} />
      : <span className="ss-faint">Okunmaz</span>}</td>
  })}</tr>

  async function submit(event: FormEvent) {
    event.preventDefault()
    setBusy(true); setError('')
    try {
      await hubApi(`/platform/packages/${item.id}`, { method: 'PUT', headers: { 'If-Match': `"v${item.version}"` }, body: JSON.stringify({
        name: name.trim(), limits: Object.fromEntries(limitRows.map(row => [row.key, Number(limits[row.key])])), cadences, fullStockFrequency: fullStock
      }) })
      await client.invalidateQueries({ queryKey: queryKeys.platformPackages() })
      onClose()
      onDone({ kind: 'success', message: `${name.trim()} paketi kaydedildi.` })
      void client.invalidateQueries({ queryKey: queryKeys.platformTenants() })
    } catch (failure) { setError(messageOf(failure, 'Paket kaydedilemedi.')) } finally { setBusy(false) }
  }

  return <Modal open title={`${item.name} Paketi`} description={item.tenants === 0 ? 'Bu pakette firma yok.' : `Kaydedince bu paketteki ${item.tenants} firma için geçerli olur.`} className="ss-modal is-lg pt-package"
    onClose={() => { if (!busy) onClose() }}
    footer={<><button type="button" className="ss-btn" disabled={busy} onClick={onClose}>Vazgeç</button><button type="submit" form="pt-package" className="ss-btn is-primary" disabled={busy}>{busy ? 'Kaydediliyor…' : 'Kaydet'}</button></>}>
    <form id="pt-package" className="ss-stack pt-form" onSubmit={event => void submit(event)}>
      <label className="ss-fld pt-package-name"><small>Paket Adı</small><input {...notPersonalField} className="ss-in" required maxLength={40} value={name} onChange={event => setName(event.target.value)} /></label>
      <h3 className="ss-users-step">Sınırlar</h3>
      <div className="pt-limits">{limitRows.map(row => <label key={row.key} className="ss-fld"><small>{row.label}<FieldHelp label={row.label}>{row.hint}</FieldHelp></small>
        <span className="pt-unit"><input {...notPersonalField} className="ss-in" type="number" min={1} required value={limits[row.key]}
          onChange={event => setLimits({ ...limits, [row.key]: event.target.value })} />{row.unit && <span>{row.unit}</span>}</span></label>)}</div>
      <h3 className="ss-users-step">Okuma Hızları</h3>
      <div className="pt-cadences">
        <table>
          <thead><tr><th scope="col" aria-label="Okuma" />{cadencePlatforms.map(platform => <th key={platform} scope="col"><span><PlatformSquareMark code={platform} size="sm" />{platformDisplayName(platform)}</span></th>)}</tr></thead>
          <tbody>{cadenceRows.map(paceRow)}</tbody>
          <tbody><tr><th scope="rowgroup" colSpan={cadencePlatforms.length + 1}>Yedek Kontroller ve Listeler</th></tr>{backgroundCadenceRows.map(paceRow)}</tbody>
        </table>
      </div>
      <div className="ss-fld pt-package-name"><small>Stok ve Fiyat Kontrolü
        <FieldHelp label="Stok ve Fiyat Kontrolü">Bütün ilanları baştan okur. PTT AVM stok okutmadığı için orada her pakette günde birdir. Firmanın kapattığı kontrol açılmaz.</FieldHelp></small>
        <PanelSelect ariaLabel="Stok ve Fiyat Kontrolü" value={fullStock} options={fullStockChoices} onChange={setFullStock} /></div>
      {changed.length > 0 && <SettingsCallout>{changed.map(entry => {
        const rule = rules.find(candidate => candidate.platformCode === entry.platformCode && candidate.resourceType === entry.resourceType)
        const cost = rule?.requestsPerRun ? Math.max(1, Math.round(rule.requestsPerRun * 60 / entry.seconds)) : null
        return <span key={`${entry.platformCode}-${entry.resourceType}`} className="pt-cost">
          <b>{platformDisplayName(entry.platformCode)}, {cadenceLabel(entry.resourceType)}:</b> {secondsText(saved(entry.platformCode, entry.resourceType) ?? 0)} yerine {secondsText(entry.seconds)}.
          {cost !== null && rule?.requestsPerMinute ? ` Mağaza başına dakikada yaklaşık ${cost.toLocaleString('tr-TR')} istek; pazaryerinin sınırı ${rule.requestsPerMinute.toLocaleString('tr-TR')}.` : ''}</span>
      })}</SettingsCallout>}
      <SettingsError>{error}</SettingsError>
    </form>
  </Modal>
}
