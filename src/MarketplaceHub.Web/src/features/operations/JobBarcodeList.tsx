import { useState } from 'react'
import { UiIcon, SearchInput } from '../../shared/components'
import { barcodeGroupingThreshold, filterBarcodes, groupBarcodes, unknownModelLabel, type BarcodeModel } from './job-barcode-groups'

// The barcodes one request carried. A short list is chips; a long one is a summary line, a search, a copy button and the
// models as rows that open in place (closed by default), each listing its barcodes as chips (by colour when known).
function Chips({ barcodes }: { barcodes: readonly string[] }) {
  return <div className="jobs-barcode-chips">{barcodes.map(barcode => <code key={barcode}>{barcode}</code>)}</div>
}

export function JobBarcodeList({ barcodes, models }: { barcodes: readonly string[]; models?: readonly BarcodeModel[] | null }) {
  const [query, setQuery] = useState('')
  const [opened, setOpened] = useState<ReadonlySet<string>>(new Set())
  const [copied, setCopied] = useState(false)
  if (barcodes.length <= barcodeGroupingThreshold) return <div className="jobs-barcodes"><small>Barkodlar</small><Chips barcodes={barcodes} /></div>
  const searching = query.trim() !== ''
  const groups = groupBarcodes(barcodes, models, query)
  const flat = groups ? null : filterBarcodes(barcodes, query)
  const modelCount = groupBarcodes(barcodes, models)?.length
  const toggle = (key: string) => setOpened(current => { const next = new Set(current); if (next.has(key)) next.delete(key); else next.add(key); return next })
  const copy = async () => {
    try { await navigator.clipboard.writeText(barcodes.join('\n')); setCopied(true); window.setTimeout(() => setCopied(false), 2000) } catch { setCopied(false) }
  }
  return <div className="jobs-barcodes">
    <div className="jobs-barcodes-bar">
      <small>Barkodlar</small>
      <b>{barcodes.length.toLocaleString('tr-TR')} barkod{modelCount ? ` · ${modelCount.toLocaleString('tr-TR')} model` : ''}</b>
      <button type="button" className="jobs-barcodes-copy" onClick={() => void copy()}>{copied ? 'Kopyalandı' : 'Tümünü Kopyala'}</button>
    </div>
    <SearchInput nativeClear className="jobs-barcodes-search" aria-label="Barkodlarda ara" placeholder={groups ? 'Barkod veya model kodu' : 'Barkod'} value={query} onChange={event => setQuery(event.target.value.slice(0, 100))} />
    <div className="jobs-barcodes-list">
      {flat && (flat.length > 0 ? <Chips barcodes={flat} /> : <p className="jobs-barcodes-empty">Eşleşen barkod yok.</p>)}
      {groups && groups.length === 0 && <p className="jobs-barcodes-empty">Eşleşen barkod yok.</p>}
      {groups?.map(group => {
        const open = searching || opened.has(group.key)
        return <div key={group.key} className="jobs-barcode-group">
          <button type="button" aria-expanded={open} onClick={() => toggle(group.key)}>
            <UiIcon name={open ? 'chevronDown' : 'chevronRight'} size={14} />
            <strong>{group.modelCode ?? unknownModelLabel}</strong>
            {group.title && <span className="jobs-barcode-title" title={group.title}>{group.title}</span>}
            <em>{group.barcodes.length.toLocaleString('tr-TR')} barkod</em>
          </button>
          {open && <div className="jobs-barcode-body">{group.colours.map(item => <div key={item.colour ?? ''}>
            {group.colours.length > 1 || item.colour ? <small>{item.colour ?? 'Renk bilgisi yok'}</small> : null}
            <Chips barcodes={item.barcodes} />
          </div>)}</div>}
        </div>
      })}
    </div>
  </div>
}
