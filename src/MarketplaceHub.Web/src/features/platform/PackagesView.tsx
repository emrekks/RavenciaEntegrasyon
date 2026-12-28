import { useState, type ReactNode } from 'react'
import { SettingsCallout } from '../settings/settings-ui'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import { PackageWindow } from './PackageWindow'
import { cadenceRows, cadenceSummary, fullStockLabel, limitRows, limitText, type PackageList } from './platform-packages'

type Item = PackageList['items'][number]

/** Paketler: the limits and the read paces as two tables beside each other, a package a column. */
export function PackagesView({ list, onDone }: { list: PackageList; onDone: (notice: SettingsNoticeState) => void }) {
  const [opened, setOpened] = useState<string | null>(null)
  const editing = list.items.find(item => item.id === opened)
  const row = (label: string, cell: (item: Item) => ReactNode, key = label) => <tr key={key}><th scope="row">{label}</th>{list.items.map(item => <td key={item.id}>{cell(item)}</td>)}</tr>
  const head = (title: string) => <thead><tr><th scope="col">{title}</th>{list.items.map(item => <th key={item.id} scope="col">{item.name}</th>)}</tr></thead>
  return <>
    <div className="pt-packages">
      <div className="pt-list"><table>{head('Sınırlar')}<tbody>
        {limitRows.map(limit => row(limit.label, item => limitText(limit, item.limits[limit.key]), limit.key))}
      </tbody></table></div>
      <div className="pt-list"><table>{head('Okuma Hızları')}<tbody>
        {cadenceRows.map(read => row(read.label, item => cadenceSummary(item.cadences, read.type), read.type))}
        {row('Stok ve Fiyat Kontrolü', item => fullStockLabel(item.fullStockFrequency))}
        {row('Firma', item => item.tenants === 0 ? 'Yok' : item.tenants)}
        {row('Paketi Düzenle', item => <button type="button" className="ss-btn is-xs" onClick={() => setOpened(item.id)} aria-label={`${item.name} paketini düzenle`}>Düzenle</button>)}
      </tbody></table></div>
    </div>
    <SettingsCallout icon="info">Kendi çalışma alanınız pakete bağlı değildir: sınırı yoktur, hızları Entegrasyonlar’da kaydettiğiniz gibi kalır.</SettingsCallout>
    {editing && <PackageWindow item={editing} rules={list.cadenceRules} onClose={() => setOpened(null)} onDone={onDone} />}
  </>
}
