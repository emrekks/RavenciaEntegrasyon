// Ürünler filter bar: Etiket. A list of the tags with a tick each (several may be picked); with two or more picked, "Herhangi
// Biri" keeps the rows carrying any of them and "Hepsi" those carrying all. A pick applies at once, like the other fields.
// Etiketleri Yönet opens the tag list for renaming and deleting.
import { useEffect, useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { RrAnchor, RrIcon } from '../../../shared/ui/rr-components'
import { ProductTagManageDialog } from './ProductTagManageDialog'
import { compareTagNames, loadProductTags, parseTagFilter, tagFilterValue, tagListKey, tagNameKey, tagSelectAllLabel } from './product-tags'
import './product-tags.css'

export function ProductTagFilterField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const tags = useQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTags(signal), staleTime: 30_000 })
  const [managing, setManaging] = useState(false)
  const [search, setSearch] = useState('')
  const { ids, all } = parseTagFilter(value)
  const list = useMemo(() => [...(tags.data ?? [])].sort((left, right) => compareTagNames(left.name, right.name)), [tags.data])
  // A deleted tag leaves the filter.
  useEffect(() => {
    if (!tags.data || !ids.length) return
    const known = ids.filter(id => tags.data.some(tag => tag.id === id))
    if (known.length !== ids.length) onChange(tagFilterValue(known, all))
  }, [all, ids, onChange, tags.data])
  const picked = ids.map(id => list.find(tag => tag.id === id)?.name).filter((name): name is string => Boolean(name))
  const label = !picked.length ? 'Tümü' : picked.length === 1 ? picked[0] : `${picked.length} Etiket (${all ? 'Hepsi' : 'Herhangi Biri'})`
  const key = tagNameKey(search)
  const shown = key ? list.filter(tag => tagNameKey(tag.name).includes(key)) : list
  const toggle = (id: string) => onChange(tagFilterValue(ids.includes(id) ? ids.filter(item => item !== id) : [...ids, id], all))

  return <div className="rr-fld ptag-fld"><small>Etiket</small>
    <RrAnchor trigger={(open, toggleOpen) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`} aria-haspopup="dialog" aria-expanded={open} onClick={toggleOpen}
      title={picked.join(', ') || undefined}><span>{label}</span><RrIcon name="chev" /></button>}>
      {close => <div className="rr-pop ptag-fpop" role="dialog" aria-label="Etiket filtresi">
        <div className="rr-ph"><span>Etiket</span>{ids.length > 0 && <button type="button" className="rr-btn rr-link" onClick={() => onChange('')}>Temizle</button>}</div>
        {list.length > 6 && <div className="ptag-search"><RrIcon name="search" /><input className="rr-in" style={{ paddingLeft: 32 }} aria-label="Etiket ara" placeholder="Etiket ara" value={search} onChange={event => setSearch(event.target.value)} /></div>}
        {ids.length > 1 && <div className="ptag-mode" role="radiogroup" aria-label="Eşleşme">
          {([[false, 'Herhangi Biri'], [true, 'Hepsi']] as const).map(([mode, text]) => <button key={text} type="button" role="radio" aria-checked={all === mode} className={`rr-opt${all === mode ? ' rr-on' : ''}`}
            onClick={() => onChange(tagFilterValue(ids, mode))}><span className="rr-radio" aria-hidden="true" /><span className="rr-grow">{text}</span></button>)}
        </div>}
        <div className="ptag-list" role="group" aria-label="Etiketler">
          {tags.isLoading && <p className="ptag-note">Etiketler yükleniyor…</p>}
          {!tags.isLoading && !list.length && <p className="ptag-note">Henüz etiket yok. Ürün satırındaki etiket düğmesiyle ekleyin.</p>}
          {shown.map(tag => <label key={tag.id} className={`ptag-opt${ids.includes(tag.id) ? ' ptag-on' : ''}`}>
            <input type="checkbox" className="rr-cb" checked={ids.includes(tag.id)} onChange={() => toggle(tag.id)} />
            <span className="ptag-name" title={tag.name}>{tag.name}</span>
            <span className="ptag-count">{tag.modelCount.toLocaleString('tr-TR')}</span>
          </label>)}
        </div>
        <div className="ptag-foot"><button type="button" className="rr-btn rr-link" onClick={() => { close(); setManaging(true) }}><RrIcon name="edit" />Etiketleri Yönet</button></div>
      </div>}
    </RrAnchor>
    {managing && <ProductTagManageDialog onClose={() => setManaging(false)} />}
  </div>
}

// "Bu Etikete Sahip Tüm Ürünleri Seç (N)" beside the list's count while a tag filter is on: the list's own Tümünü Seç over
// the filtered list (every page), so the bulk actions run on exactly the rows that carry the tag.
export function TagSelectAllLink({ tags, count, done, busy, onSelect }: { tags: string; count: number; done: boolean; busy: boolean; onSelect: () => void }) {
  if (!tags || !count || done) return null
  return <button type="button" className="rr-btn rr-link ptag-selall" disabled={busy} onClick={onSelect}>{busy ? 'Seçiliyor…' : tagSelectAllLabel(tags, count)}</button>
}
