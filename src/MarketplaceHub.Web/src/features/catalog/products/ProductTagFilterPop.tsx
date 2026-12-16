// The Etiket filter's list (loaded with its stylesheet when the field first opens, product-tags-lazy.ts): the tags with a tick
// each, Herhangi Biri / Hepsi once two are picked, and Etiketleri Yönet.
import { useState } from 'react'
import { RrIcon } from '../../../shared/ui/rr-components'
import { tagSearchKey } from './product-tag-edits'
import { tagFilterValue, type ProductTag } from './product-tags'
import './product-tags-pop.css'
import { SearchInput } from '../../../shared/components/SearchInput'

export type ProductTagFilterPopProps = { list: readonly ProductTag[]; ids: readonly string[]; all: boolean; loading: boolean; onChange: (value: string) => void; onManage: () => void }

export function ProductTagFilterPop({ list, ids, all, loading, onChange, onManage }: ProductTagFilterPopProps) {
  const [search, setSearch] = useState('')
  const key = tagSearchKey(search)
  const shown = key ? list.filter(tag => tagSearchKey(tag.name).includes(key)) : list
  const toggle = (id: string) => onChange(tagFilterValue(ids.includes(id) ? ids.filter(item => item !== id) : [...ids, id], all))
  return <div className="rr-pop ptag-fpop" role="dialog" aria-label="Etiket filtresi">
    <div className="rr-ph"><span>Etiket</span>{ids.length > 0 && <button type="button" className="rr-btn rr-link" onClick={() => onChange('')}>Temizle</button>}</div>
    {list.length > 6 && <div className="ptag-search"><RrIcon name="search" />
      <SearchInput className="rr-in" style={{ paddingLeft: 32 }} aria-label="Etiket ara" placeholder="Etiket ara" value={search} onChange={event => setSearch(event.target.value)} /></div>}
    {ids.length > 1 && <div className="ptag-mode" role="radiogroup" aria-label="Eşleşme">
      {([[false, 'Herhangi Biri'], [true, 'Hepsi']] as const).map(([mode, text]) => <button key={text} type="button" role="radio" aria-checked={all === mode} className={`rr-opt${all === mode ? ' rr-on' : ''}`}
        onClick={() => onChange(tagFilterValue(ids, mode))}><span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{text}</span></button>)}
    </div>}
    <div className="ptag-list" role="group" aria-label="Etiketler">
      {loading && <div className="ptag-note">Etiketler yükleniyor…</div>}
      {!loading && !list.length && <div className="ptag-note">Henüz etiket yok. Ürün satırındaki etiket düğmesiyle ekleyin.</div>}
      {shown.map(tag => <label key={tag.id} className={`ptag-opt${ids.includes(tag.id) ? ' ptag-on' : ''}`}>
        <input type="checkbox" className="rr-cb" checked={ids.includes(tag.id)} onChange={() => toggle(tag.id)} />
        <span className="ptag-name" title={tag.name}>{tag.name}</span>
        <span className="ptag-count">{tag.modelCount.toLocaleString('tr-TR')}</span>
      </label>)}
    </div>
    <div className="ptag-foot"><button type="button" className="rr-btn rr-link" onClick={onManage}><RrIcon name="edit" /><span>Etiketleri Yönet</span></button></div>
  </div>
}
