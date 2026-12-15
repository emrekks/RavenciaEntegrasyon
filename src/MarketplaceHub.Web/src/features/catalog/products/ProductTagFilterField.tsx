// Ürünler filter bar: Etiket. A list of the tags with a tick each (several may be picked); with two or more picked, "Herhangi
// Biri" keeps the rows carrying any of them and "Hepsi" those carrying all. A pick applies at once, like the other fields.
// Etiketleri Yönet opens the tag list for renaming and deleting.
import { Suspense, useEffect, useMemo, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { lazyPage } from '../../../shared/lazy-page'
import { RrAnchor, RrIcon } from '../../../shared/ui/rr-components'
import { compareTagNames, loadProductTags, parseTagFilter, tagFilterValue, tagListKey, tagSelectAllLabel } from './product-tags'
import { loadedFilter, tagLoadFailedToast, whenOpen } from './product-tags-lazy'
import './product-tags.css'

// lazyPage: a dropped connection is tried again and a build a deploy replaced reloads once, as for a screen's code.
const ProductTagManageDialog = lazyPage(() => import('./ProductTagManageDialog').then(module => ({ default: module.ProductTagManageDialog })))

export function ProductTagFilterField({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const tags = useQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTags(signal), staleTime: 30_000 })
  const [managing, setManaging] = useState(false)
  const toast = useToastStack()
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

  return <div className="rr-fld ptag-fld"><small>Etiket</small>
    <RrAnchor trigger={(open, toggleOpen) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`}
      aria-haspopup="dialog" aria-expanded={open} onClick={() => open ? toggleOpen() : whenOpen('filter', toggleOpen, () => toast.show(tagLoadFailedToast))} title={picked.join(', ') || undefined}><span>{label}</span><RrIcon name="chev" /></button>}>
      {close => { const Pop = loadedFilter()?.ProductTagFilterPop
        return Pop ? <Pop list={list} ids={ids} all={all} loading={tags.isLoading} onChange={onChange} onManage={() => { close(); setManaging(true) }} /> : null }}
    </RrAnchor>
    {managing && <Suspense fallback={null}><ProductTagManageDialog onClose={() => setManaging(false)} /></Suspense>}
  </div>
}

// "Bu Etikete Sahip Tüm Ürünleri Seç (N)" beside the list's count while a tag filter is on: the list's own Tümünü Seç over
// the filtered list (every page), so the bulk actions run on exactly the rows that carry the tag.
export function TagSelectAllLink({ tags, count, done, busy, onSelect }: { tags: string; count: number; done: boolean; busy: boolean; onSelect: () => void }) {
  if (!tags || !count || done) return null
  return <button type="button" className="rr-btn rr-link ptag-selall" disabled={busy} onClick={onSelect}>{busy ? 'Seçiliyor…' : tagSelectAllLabel(tags, count)}</button>
}
