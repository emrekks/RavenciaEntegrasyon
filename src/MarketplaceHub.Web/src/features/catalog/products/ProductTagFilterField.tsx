// Ürünler filter bar: Etiket. A list of the tags with a tick each (several may be picked), Etiketsiz (the rows without a tag)
// on top; with two or more picked, "Herhangi Biri" keeps the rows carrying any of them and "Hepsi" those carrying all. A pick
// applies at once, like the other fields. The settings icon in the list's head opens Etiketleri Yönet (renaming, merging,
// deleting), which this field draws for the whole page.
import { Suspense, useEffect, useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { lazyPage } from '../../../shared/lazy-page'
import { RrAnchor, RrIcon } from '../../../shared/ui/rr-components'
import { UNTAGGED, UNTAGGED_LABEL, closeTagManager, compareTagNames, loadProductTagList, openTagManager, parseTagFilter, tagFilterValue, tagListKey, tagSelectAllLabel, useTagManagerOpen } from './product-tags'
import { loadedFilter, tagLoadFailedToast, whenOpen } from './product-tags-lazy'
import './product-tags.css'

// lazyPage: a dropped connection is tried again and a build a deploy replaced reloads once, as for a screen's code.
const ProductTagManageDialog = lazyPage(() => import('./ProductTagManageDialog').then(module => ({ default: module.ProductTagManageDialog })))

// manage false: the list head's Toplu İşlemler panel (FilterBulkFilters.tsx) shows the same field without the settings icon and its
// window (the page's field draws that once).
export function ProductTagFilterField({ value, onChange, manage = true }: { value: string; onChange: (value: string) => void; manage?: boolean }) {
  const tags = useQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTagList(signal), staleTime: 30_000 })
  const managing = useTagManagerOpen()
  // The page's window goes with the page.
  useEffect(() => manage ? closeTagManager : undefined, [manage])
  const toast = useToastStack()
  const { ids, all } = parseTagFilter(value)
  const items = tags.data?.items
  // Read here, not only in the open list: TanStack redraws the field on a change of what its render read.
  const { isLoading: loading, isError: failed } = tags
  const list = useMemo(() => [...(items ?? [])].sort((left, right) => compareTagNames(left.name, right.name)), [items])
  // A deleted tag leaves the filter (Etiketsiz stays).
  useEffect(() => {
    if (!items || !ids.length) return
    const known = ids.filter(id => id === UNTAGGED || items.some(tag => tag.id === id))
    if (known.length !== ids.length) onChange(tagFilterValue(known, all))
  }, [all, ids, items, onChange])
  const picked = ids.map(id => id === UNTAGGED ? UNTAGGED_LABEL : list.find(tag => tag.id === id)?.name).filter((name): name is string => Boolean(name))
  const label = !picked.length ? 'Tümü' : picked.length === 1 ? picked[0] : `${picked.length} Etiket (${all ? 'Hepsi' : 'Herhangi Biri'})`

  return <div className="rr-fld ptag-fld"><small>Etiket</small>
    <RrAnchor trigger={(open, toggleOpen) => <button type="button" className={`rr-trigger${open ? ' rr-on' : ''}`}
      aria-haspopup="dialog" aria-expanded={open} onClick={() => open ? toggleOpen() : whenOpen('filter', toggleOpen, () => toast.show(tagLoadFailedToast))} title={picked.join(', ') || undefined}><span>{label}</span><RrIcon name="chev" /></button>}>
      {close => { const Pop = loadedFilter()?.ProductTagFilterPop
        return Pop ? <Pop list={list} untaggedCount={tags.data?.untaggedModelCount} ids={ids} all={all} loading={loading} failed={failed} onChange={onChange} onManage={manage ? () => { close(); openTagManager() } : undefined} /> : null }}
    </RrAnchor>
    {manage && managing && <Suspense fallback={null}><ProductTagManageDialog onClose={closeTagManager} /></Suspense>}
  </div>
}

// "Bu Etikete Sahip Tüm Modelleri Seç (N)" beside the list's count while a tag filter is on: the list's own Tümünü Seç over
// the filtered list (every page), so the bulk actions run on exactly the rows that carry the tag.
export function TagSelectAllLink({ tags, count, done, busy, onSelect }: { tags: string; count: number; done: boolean; busy: boolean; onSelect: () => void }) {
  if (!tags || !count || done) return null
  return <button type="button" className="rr-btn rr-link ptag-selall" disabled={busy} onClick={onSelect}>{busy ? 'Seçiliyor…' : tagSelectAllLabel(tags, count)}</button>
}
