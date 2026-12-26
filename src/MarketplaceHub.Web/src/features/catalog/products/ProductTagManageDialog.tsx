// Etiketleri Yönet: every tag with the number of product cards (rows) that carry it; a tag is added, renamed, merged or deleted
// here (opened by the settings icon of the Etiket filter and of the Etiketler panel). A rename to the name another tag has (by
// the server's key) asks first and then merges the two: the rows of the renamed tag get the other one, which keeps its name.
// A delete of a tag no row carries goes at once; one rows carry asks first and says how many lose it. Nothing here reaches a
// marketplace.
import { useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { ApiRequestError } from '../../../shared/api'
import { queryKeys } from '../../../shared/api/query-keys'
import { useConfirmDialog } from '../../../shared/components'
import { notificationError } from '../../../shared/notifications'
import { RrIcon, RrModal } from '../../../shared/ui/rr-components'
import { TAG_NAME_MAX, createProductTag, deleteProductTag, mergeProductTag, renameProductTag, tagNameProblem, tagNamedLike } from './product-tag-edits'
import { compareTagNames, loadProductTagList, tagItems, tagListKey, type ProductTag } from './product-tags'
import './product-tags-pop.css'
import { notPersonalField } from '../../../shared/not-personal-field'

export function ProductTagManageDialog({ onClose }: { onClose: () => void }) {
  const client = useQueryClient()
  const [confirm, confirmDialog] = useConfirmDialog()
  const tags = useQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTagList(signal), select: tagItems, staleTime: 0 })
  const [editing, setEditing] = useState<{ id: string; name: string } | null>(null)
  const [newName, setNewName] = useState('')
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const list = [...(tags.data ?? [])].sort((left, right) => compareTagNames(left.name, right.name))
  // A list that was never read is not an empty one.
  const unread = tags.isError && !tags.data

  async function run(action: () => Promise<unknown>, fallback: string) {
    setBusy(true)
    setProblem(null)
    try {
      await action()
      await client.invalidateQueries({ queryKey: queryKeys.products() })
      return true
    } catch (err) {
      setProblem(notificationError(err, fallback).message)
      return false
    } finally {
      setBusy(false)
    }
  }

  async function create() {
    const reason = tagNameProblem(newName)
    if (reason) { setProblem(reason); return }
    if (await run(() => createProductTag(newName), 'Etiket oluşturulamadı.')) setNewName('')
  }

  // Onto the name of another tag (the server's key, read from the list, or from the list read again when the server still finds
  // one: another window gave the name meanwhile): asks, then merges into that tag.
  async function rename() {
    if (!editing) return
    const { id, name } = editing
    const reason = tagNameProblem(name)
    if (reason) { setProblem(reason); return }
    let into = tagNamedLike(list, name, id)
    if (!into) {
      const clash: { error?: unknown } = {}
      const done = await run(() => renameProductTag(id, name).catch((err: unknown) => {
        if (!(err instanceof ApiRequestError && err.code === 'PRODUCT_TAG_EXISTS')) throw err
        clash.error = err
      }), 'Etiket yeniden adlandırılamadı.')
      if (!done) return
      if (!clash.error) { setEditing(null); return }
      try {
        into = tagNamedLike(tagItems(await client.fetchQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTagList(signal), staleTime: 0 })), name, id)
      } catch (err) {
        setProblem(notificationError(err, 'Etiketler okunamadı.').message)
        return
      }
      if (!into) { setProblem(notificationError(clash.error, 'Etiket yeniden adlandırılamadı.').message); return }
    }
    const target = into
    const source = list.find(tag => tag.id === id)?.name ?? name
    if (!await confirm({ title: 'Etiketleri Birleştir', message: `“${source}” etiketi “${target.name}” etiketiyle birleştirilecek.`, confirmLabel: 'Birleştir' })) return
    if (await run(() => mergeProductTag(id, target.id), 'Etiketler birleştirilemedi.')) setEditing(null)
  }

  async function remove(tag: ProductTag) {
    if (tag.modelCount > 0) {
      const message = `“${tag.name}” etiketi ${tag.modelCount.toLocaleString('tr-TR')} modelden kaldırılacak.`
      if (!await confirm({ title: 'Etiketi Sil', message, confirmLabel: 'Etiketi Sil', destructive: true })) return
    }
    await run(() => deleteProductTag(tag.id), 'Etiket silinemedi.')
  }

  return <RrModal crumb="Ürünler" title="Etiketleri Yönet" desc="Etiketler yalnız panelde ürünleri gruplamak içindir; pazaryerlerine gönderilmez." size="md" locked={busy} onClose={onClose} modalClass="ptag-manage" testId="ptag-manage"
    foot={<><span className="rr-note">{unread ? '' : `${list.length.toLocaleString('tr-TR')} etiket`}</span><button type="button" className="rr-btn" onClick={onClose} disabled={busy}>Kapat</button></>}>
    {confirmDialog}
    <form className="ptag-new" onSubmit={event => { event.preventDefault(); void create() }}>
      <input {...notPersonalField} className="rr-in" aria-label="Yeni etiket adı" placeholder="Yeni etiket adı (ör. Penye Bluz)" maxLength={TAG_NAME_MAX + 20} value={newName} disabled={busy}
        onChange={event => { setNewName(event.target.value); setProblem(null) }} />
      <button type="submit" className="rr-btn rr-primary" disabled={busy || !newName.trim()}><RrIcon name="plus" />Etiket Ekle</button>
    </form>
    {problem && <div className="ptag-note ptag-bad" role="alert">{problem}</div>}
    {tags.isLoading ? <div className="ptag-note">Etiketler yükleniyor…</div> : unread ? <div className="ptag-note ptag-bad" role="alert">Etiketler okunamadı; pencereyi kapatıp yeniden açın.</div>
      : !list.length ? <div className="ptag-note">Henüz etiket yok.</div> : <ul className="ptag-mlist" aria-label="Etiketler">
      {list.map(tag => <li key={tag.id}>
        {editing?.id === tag.id
          ? <form className="ptag-medit" onSubmit={event => { event.preventDefault(); void rename() }}>
            <input {...notPersonalField} className="rr-in" aria-label={`${tag.name} için yeni ad`} maxLength={TAG_NAME_MAX + 20} value={editing.name} disabled={busy}
              onChange={event => { setEditing({ id: tag.id, name: event.target.value }); setProblem(null) }} />
            <button type="submit" className="rr-btn rr-primary" disabled={busy}>Kaydet</button>
            <button type="button" className="rr-btn" disabled={busy} onClick={() => { setEditing(null); setProblem(null) }}>Vazgeç</button>
          </form>
          : <>
            <span className="ptag-chip" title={tag.name}>{tag.name}</span>
            <span className="ptag-mcount">{tag.modelCount.toLocaleString('tr-TR')} model</span>
            <button type="button" className="rr-btn rr-quiet" disabled={busy} onClick={() => { setEditing({ id: tag.id, name: tag.name }); setProblem(null) }}><RrIcon name="edit" />Yeniden Adlandır</button>
            <button type="button" className="rr-btn rr-quiet rr-danger" disabled={busy} onClick={() => void remove(tag)}><RrIcon name="trash" />Sil</button>
          </>}
      </li>)}
    </ul>}
  </RrModal>
}
