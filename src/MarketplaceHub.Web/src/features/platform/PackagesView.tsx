import { useState } from 'react'
import { SettingsCallout } from '../settings/settings-ui'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import { PackageWindow } from './PackageWindow'
import { cadenceRows, cadenceSummary, fullStockLabel, limitRows, limitText, type PackageList } from './platform-packages'

/** Paketler: the three packages side by side, a limit or a read a row. */
export function PackagesView({ list, onDone }: { list: PackageList; onDone: (notice: SettingsNoticeState) => void }) {
  const [opened, setOpened] = useState<string | null>(null)
  const editing = list.items.find(item => item.id === opened)
  const cells = (text: (item: PackageList['items'][number]) => string) => list.items.map(item => <td key={item.id} data-label={item.name}>{text(item)}</td>)
  return <>
    <div className="ss-body is-flush"><div className="pt-list">
      <table className="pt-packages">
        <thead><tr><th scope="col" aria-label="Sınır" />{list.items.map(item => <th key={item.id} scope="col">
          <span><b>{item.name}</b><small>{item.tenants === 0 ? 'Firma Yok' : `${item.tenants} Firma`}</small></span>
          <button type="button" className="ss-btn is-xs" onClick={() => setOpened(item.id)} aria-label={`${item.name} paketini düzenle`}>Düzenle</button></th>)}</tr></thead>
        <tbody>
          <tr className="pt-group"><th scope="rowgroup" colSpan={list.items.length + 1}>Sınırlar</th></tr>
          {limitRows.map(row => <tr key={row.key}><th scope="row">{row.label}</th>{cells(item => limitText(row, item.limits[row.key]))}</tr>)}
        </tbody>
        <tbody>
          <tr className="pt-group"><th scope="rowgroup" colSpan={list.items.length + 1}>Okuma Hızları</th></tr>
          {cadenceRows.map(row => <tr key={row.type}><th scope="row">{row.label}</th>{cells(item => cadenceSummary(item.cadences, row.type))}</tr>)}
          <tr><th scope="row">Stok ve Fiyat Kontrolü</th>{cells(item => fullStockLabel(item.fullStockFrequency))}</tr>
        </tbody>
      </table>
    </div></div>
    <SettingsCallout icon="info">Kendi çalışma alanınız pakete bağlı değildir: sınırı yoktur, hızları Entegrasyonlar’da kaydettiğiniz gibi kalır.</SettingsCallout>
    {editing && <PackageWindow item={editing} rules={list.cadenceRules} onClose={() => setOpened(null)} onDone={onDone} />}
  </>
}
