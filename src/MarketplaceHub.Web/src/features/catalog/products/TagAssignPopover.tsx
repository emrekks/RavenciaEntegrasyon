// Etiket Ata: the tags of the picked products (a row, or a selection) with a tick each; a tag only some of them carry shows
// a dash (mixed) until it is clicked. Typing filters the list; a name that no tag has shows one row above the list that
// creates it as a new tag and ticks it: a click on it, Enter and a phone's search key do the same. Uygula sends every change in one request (the server works on whole models, set-based). Self-contained: it
// reads the tag list itself and refreshes the products list after a change, so a row, the selection bar or any other
// place can open it. The settings icon in its head closes it and opens Etiketleri Yönet (renaming, merging, deleting).
import { useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { queryKeys } from '../../../shared/api/query-keys'
import { useToastStack } from '../../../shared/components/toast-stack-context'
import { notificationError } from '../../../shared/notifications'
import { RrIcon } from '../../../shared/ui/rr-components'
import { TagAssignPartialError, assignProductTags, createProductTag, nextTagState, tagChanges, tagDisplayName, tagNameKey, tagNameProblem, tagSearchKey, tagPartialMessage, tagStates, type TagState } from './product-tag-edits'
import { compareTagNames, loadProductTagList, openTagManager, tagItems, tagListKey, type ProductTagList, type TagCard } from './product-tags'
import './product-tags-pop.css'
import { SearchInput } from '../../../shared/components/SearchInput'
import { closeTouchKeyboard } from '../../../shared/focus'
import { useSubmitLock } from '../../../shared/hooks/useSubmitLock'

export type TagAssignPopoverProps = {
  /** The catalog records the change reaches (each stands for its whole model). */
  productIds: readonly string[]
  /** The loaded cards of those records, for the ticks they start with (a record not loaded counts as untagged). */
  cards: readonly TagCard[]
  /** How many rows (models) the change reaches, for the footer. */
  rowCount: number
  close: () => void
  onDone?: (result: { added: number; removed: number; modelCount: number }) => void
  /** Drawn inside another surface (the selection bar's panel, which is the dialog and has the popover's frame). */
  embedded?: boolean
}

export function TagAssignPopover({ productIds, cards, rowCount, close, onDone, embedded = false }: TagAssignPopoverProps) {
  const client = useQueryClient()
  const toast = useToastStack()
  const tags = useQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTagList(signal), select: tagItems, staleTime: 30_000 })
  const [initial] = useState(() => tagStates(cards, productIds))
  const [states, setStates] = useState<Map<string, TagState>>(() => new Map(initial))
  const [search, setSearch] = useState('')
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const input = useRef<HTMLInputElement>(null)
  // One write at a time, a new tag or the assignment: a second click or Enter before `busy` is drawn sent it again
  // (write-flow review, 20 Dec 2026).
  const working = useSubmitLock()
  const typed = tagDisplayName(search)
  const typedKey = tagNameKey(typed)
  const searchKey = tagSearchKey(typed)
  const all = useMemo(() => [...(tags.data ?? [])].sort((left, right) => compareTagNames(left.name, right.name)), [tags.data])
  const shown = searchKey ? all.filter(tag => tagSearchKey(tag.name).includes(searchKey)) : all
  const exact = typedKey ? all.find(tag => tagNameKey(tag.name) === typedKey) : undefined
  const { add, remove } = tagChanges(initial, states)
  const changes = add.length + remove.length

  const toggle = (id: string) => setStates(current => {
    const next = new Map(current)
    next.set(id, nextTagState(current.get(id) ?? 'off', initial.get(id) ?? 'off'))
    return next
  })

  async function createTyped() {
    const reason = tagNameProblem(typed)
    if (reason) { setProblem(reason); return }
    if (!working.take()) return
    setBusy(true)
    try {
      const created = await createProductTag(typed)
      client.setQueryData<ProductTagList>(tagListKey, current => current && { ...current, items: [...current.items, created] })
      setStates(current => new Map(current).set(created.id, 'on'))
      setSearch('')
      setProblem(null)
      input.current?.focus()
    } catch (err) {
      setProblem(notificationError(err, 'Etiket oluşturulamadı.').message)
    } finally {
      working.release()
      setBusy(false)
    }
  }

  function onKey(event: KeyboardEvent<HTMLInputElement>) {
    if (event.key !== 'Enter') return
    event.preventDefault()
    if (exact) { setStates(current => new Map(current).set(exact.id, 'on')); setSearch('') }
    else if (typed && !busy) void createTyped()
    else closeTouchKeyboard(event.currentTarget)
  }

  async function apply() {
    if (!changes || busy || !working.take()) return
    setBusy(true)
    try {
      const modelCount = await assignProductTags(productIds, add, remove, cards)
      await client.invalidateQueries({ queryKey: queryKeys.products() })
      const names = (ids: string[]) => ids.map(id => all.find(tag => tag.id === id)?.name).filter(Boolean).join(', ')
      const parts = [add.length ? `Eklendi: ${names(add)}` : '', remove.length ? `Kaldırıldı: ${names(remove)}` : ''].filter(Boolean)
      toast.show({ kind: 'success', title: 'Etiketler Güncellendi', message: `${modelCount.toLocaleString('tr-TR')} model. ${parts.join(', ')}`, durationMs: 4000 })
      onDone?.({ added: add.length, removed: remove.length, modelCount })
      close()
    } catch (err) {
      // A large selection goes in several requests: the earlier ones are saved, so the list is read again and the note says how far it got.
      if (err instanceof TagAssignPartialError) {
        await client.invalidateQueries({ queryKey: queryKeys.products() })
        setProblem(tagPartialMessage(err, notificationError(err.reason, 'Etiketler kaydedilemedi.').message))
      } else setProblem(notificationError(err, 'Etiketler kaydedilemedi.').message)
    } finally {
      working.release()
      setBusy(false)
    }
  }

  return <div className={embedded ? 'ptag-pop ptag-in' : 'rr-pop ptag-pop'} role={embedded ? undefined : 'dialog'} aria-label={embedded ? undefined : 'Etiketler'} data-testid="ptag-pop">
    <div className="ptag-head"><span>Etiketler</span>
      <button type="button" className="rr-icon-btn ptag-gear" aria-label="Etiketleri Yönet" title="Etiketleri Yönet" disabled={busy} onClick={() => { close(); openTagManager() }}><RrIcon name="settings" /></button></div>
    <div className="ptag-search">
      <RrIcon name="search" />
      <SearchInput ref={input} className="rr-in" style={{ paddingLeft: 32 }} aria-label="Etiket ara veya yeni etiket yaz" placeholder="Etiket ara veya yeni etiket yaz" maxLength={60} value={search} readOnly={busy}
        onChange={event => { setSearch(event.target.value); setProblem(null) }} onKeyDown={onKey} />
    </div>
    {typed && !exact && <button type="button" className="ptag-create" disabled={busy} onClick={() => void createTyped()}
      style={{ justifyContent: 'flex-start', borderRadius: 7, padding: '0 8px' }}><RrIcon name="plus" /><b>“{typed}”</b>{' '}<span>Etiketini Oluştur</span></button>}
    <div className="ptag-list" role="group" aria-label="Etiketler">
      {/* Not paragraphs: the page's own p rule gives them the window's white text and no margin. */}
      {tags.isLoading && <div className="ptag-note">Etiketler yükleniyor…</div>}
      {tags.isError && <div className="ptag-note ptag-bad">Etiketler okunamadı.</div>}
      {!tags.isLoading && !tags.isError && !all.length && !typed && <div className="ptag-hint"><RrIcon name="price" /><div>Henüz etiket yok.<span> İlk etiketi eklemek için adını yazın.</span></div></div>}
      {shown.map(tag => {
        const state = states.get(tag.id) ?? 'off'
        return <label key={tag.id} className={`ptag-opt${state !== 'off' ? ' ptag-on' : ''}`}>
          <input type="checkbox" className="rr-cb" checked={state === 'on'} aria-checked={state === 'mixed' ? 'mixed' : state === 'on'} disabled={busy}
            ref={element => { if (element) element.indeterminate = state === 'mixed' }} onChange={() => toggle(tag.id)} />
          <span className="ptag-name" title={tag.name}>{tag.name}</span>
          <span className="ptag-count">{tag.modelCount.toLocaleString('tr-TR')}</span>
        </label>
      })}
    </div>
    {problem && <div className="ptag-note ptag-bad" role="alert">{problem}</div>}
    <div className="ptag-foot">
      <span className="ptag-scope">{rowCount.toLocaleString('tr-TR')} model</span>
      <button type="button" className="rr-btn" onClick={close} disabled={busy}>Vazgeç</button>
      <button data-write type="button" className="rr-btn rr-primary" onClick={() => void apply()} disabled={!changes || busy}>{busy ? 'Kaydediliyor…' : changes ? `Uygula (${changes})` : 'Uygula'}</button>
    </div>
  </div>
}
