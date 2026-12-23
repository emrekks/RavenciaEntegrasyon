// The Etiket filter's list (loaded with its stylesheet when the field first opens, product-tags-lazy.ts): Etiketsiz on top, the
// tags with a tick each, Herhangi Biri / Hepsi once two are picked, and the settings icon of Etiketleri Yönet in the head.
import { useState } from 'react'
import { RrIcon } from '../../../shared/ui/rr-components'
import { tagSearchKey } from './product-tag-edits'
import { UNTAGGED, UNTAGGED_LABEL, tagFilterValue, type ProductTag } from './product-tags'
import './product-tags-pop.css'
import { SearchInput } from '../../../shared/components/SearchInput'

export type ProductTagFilterPopProps = {
  list: readonly ProductTag[]
  /** The rows without a tag (the tag list's count); undefined while it is not known. */
  untaggedCount?: number
  ids: readonly string[]
  all: boolean
  loading: boolean
  /** The tag list could not be read: said so, never shown as no tags. */
  failed?: boolean
  onChange: (value: string) => void
  // Without it (the Toplu İşlemler panel's field) the list has no settings icon.
  onManage?: () => void
}

export function ProductTagFilterPop({ list, untaggedCount, ids, all, loading, failed = false, onChange, onManage }: ProductTagFilterPopProps) {
  const [search, setSearch] = useState('')
  const key = tagSearchKey(search)
  const shown = key ? list.filter(tag => tagSearchKey(tag.name).includes(key)) : list
  const toggle = (id: string) => onChange(tagFilterValue(ids.includes(id) ? ids.filter(item => item !== id) : [...ids, id], all))
  const untagged = ids.includes(UNTAGGED)
  // Etiketsiz is a choice once a tag exists (before that it is every row), or while it is picked.
  const showUntagged = !loading && (list.length > 0 || untagged) && (!key || tagSearchKey(UNTAGGED_LABEL).includes(key))
  return <div className="rr-pop ptag-fpop" role="dialog" aria-label="Etiket filtresi">
    <div className="rr-ph"><span>Etiket</span><div className="ptag-hacts">
      {ids.length > 0 && <button type="button" className="rr-btn rr-link" onClick={() => onChange('')}>Temizle</button>}
      {onManage && <button type="button" className="rr-icon-btn ptag-gear" aria-label="Etiketleri Yönet" title="Etiketleri Yönet" onClick={onManage}><RrIcon name="settings" /></button>}
    </div></div>
    {list.length > 6 && <div className="ptag-search"><RrIcon name="search" />
      <SearchInput className="rr-in" style={{ paddingLeft: 32 }} aria-label="Etiket ara" placeholder="Etiket ara" value={search} onChange={event => setSearch(event.target.value)} /></div>}
    {ids.length > 1 && <div className="ptag-mode" role="radiogroup" aria-label="Eşleşme">
      {([[false, 'Herhangi Biri'], [true, 'Hepsi']] as const).map(([mode, text]) => <button key={text} type="button" role="radio" aria-checked={all === mode} className={`rr-opt${all === mode ? ' rr-on' : ''}`}
        onClick={() => onChange(tagFilterValue(ids, mode))}><span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{text}</span></button>)}
    </div>}
    <div className="ptag-list" role="group" aria-label="Etiketler">
      {loading && <div className="ptag-note">Etiketler yükleniyor…</div>}
      {!loading && failed && !list.length && <div className="ptag-note" role="alert">Etiketler okunamadı. Sayfayı yenileyip yeniden deneyin.</div>}
      {!loading && !failed && !list.length && <div className="ptag-note">Henüz etiket yok. Ürün satırındaki etiket düğmesiyle ekleyin.</div>}
      {showUntagged && <label className={`ptag-opt ptag-none${untagged ? ' ptag-on' : ''}`}>
        <input type="checkbox" className="rr-cb" checked={untagged} onChange={() => toggle(UNTAGGED)} />
        <span className="ptag-name">{UNTAGGED_LABEL}</span>
        {untaggedCount !== undefined && <span className="ptag-count">{untaggedCount.toLocaleString('tr-TR')}</span>}
      </label>}
      {shown.map(tag => <label key={tag.id} className={`ptag-opt${ids.includes(tag.id) ? ' ptag-on' : ''}`}>
        <input type="checkbox" className="rr-cb" checked={ids.includes(tag.id)} onChange={() => toggle(tag.id)} />
        <span className="ptag-name" title={tag.name}>{tag.name}</span>
        <span className="ptag-count">{tag.modelCount.toLocaleString('tr-TR')}</span>
      </label>)}
    </div>
  </div>
}
