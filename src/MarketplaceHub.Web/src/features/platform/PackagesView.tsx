import { useState } from 'react'
import { SettingsCallout } from '../settings/settings-ui'
import type { SettingsNoticeState } from '../settings/SettingsNotifications'
import { PackageWindow } from './PackageWindow'
import { cadenceRows, cadenceSummary, fullStockLabel, limitRows, limitText, type PackageList } from './platform-packages'

type Item = PackageList['items'][number]

const readPaces = (item: Item) => [...cadenceRows.map(read => ({ label: read.label, text: cadenceSummary(item.cadences, read.type) })), { label: 'Stok ve Fiyat Kontrolü', text: fullStockLabel(item.fullStockFrequency) }]
const rows = (entries: ReadonlyArray<{ label: string; text: string }>) => entries.map(entry => <div key={entry.label}><dt>{entry.label}</dt><dd>{entry.text}</dd></div>)

/** Paketler: a card a package, beside each other; the four limits a customer asks for stand large on top. */
export function PackagesView({ list, onDone }: { list: PackageList; onDone: (notice: SettingsNoticeState) => void }) {
  const [opened, setOpened] = useState<string | null>(null)
  const editing = list.items.find(item => item.id === opened)
  const limits = (item: Item) => limitRows.map(limit => ({ label: limit.shortLabel ?? limit.label, text: limitText(limit, item.limits[limit.key]) }))
  return <>
    <div className="pt-packages">{list.items.map(item => <article key={item.id} className="pt-package" aria-label={`${item.name} paketi`}>
      <header>
        <div><h3>{item.name}</h3><small>{item.tenants === 0 ? 'Firma Yok' : `${item.tenants} Firma`}</small></div>
        <button type="button" className="ss-btn is-xs" onClick={() => setOpened(item.id)} aria-label={`${item.name} paketini düzenle`}>Düzenle</button>
      </header>
      <dl className="pt-package-main">{rows(limits(item).slice(0, 4))}</dl>
      <div className="pt-package-rest">
        <section><h4>Öteki Sınırlar</h4><dl>{rows(limits(item).slice(4))}</dl></section>
        <section><h4>Okuma Hızları</h4><dl>{rows(readPaces(item))}</dl></section>
      </div>
    </article>)}</div>
    <SettingsCallout icon="info">Kendi çalışma alanınız pakete bağlı değildir: sınırı yoktur, hızları Entegrasyonlar’da kaydettiğiniz gibi kalır.</SettingsCallout>
    {editing && <PackageWindow item={editing} rules={list.cadenceRules} onClose={() => setOpened(null)} onDone={onDone} />}
  </>
}
