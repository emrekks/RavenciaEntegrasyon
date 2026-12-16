// Etiketleri Yönet: every tag with the number of product cards (rows) that carry it; a tag is opened, renamed or deleted
// here. A rename to a name another tag has is refused by the server (no silent merge); a delete says how many product
// cards lose the tag and changes nothing else on them.
import { useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { queryKeys } from '../../../shared/api/query-keys'
import { useConfirmDialog } from '../../../shared/components'
import { notificationError } from '../../../shared/notifications'
import { RrIcon, RrModal } from '../../../shared/ui/rr-components'
import { TAG_NAME_MAX, createProductTag, deleteProductTag, renameProductTag, tagNameProblem } from './product-tag-edits'
import { compareTagNames, loadProductTags, tagListKey, type ProductTag } from './product-tags'
import './product-tags-pop.css'
import { notPersonalField } from '../../../shared/not-personal-field'

export function ProductTagManageDialog({ onClose }: { onClose: () => void }) {
  const client = useQueryClient()
  const [confirm, confirmDialog] = useConfirmDialog()
  const tags = useQuery({ queryKey: tagListKey, queryFn: ({ signal }) => loadProductTags(signal), staleTime: 0 })
  const [editing, setEditing] = useState<{ id: string; name: string } | null>(null)
  const [newName, setNewName] = useState('')
  const [busy, setBusy] = useState(false)
  const [problem, setProblem] = useState<string | null>(null)
  const list = [...(tags.data ?? [])].sort((left, right) => compareTagNames(left.name, right.name))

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

  async function rename() {
    if (!editing) return
    const reason = tagNameProblem(editing.name)
    if (reason) { setProblem(reason); return }
    if (await run(() => renameProductTag(editing.id, editing.name), 'Etiket yeniden adlandırılamadı.')) setEditing(null)
  }

  async function remove(tag: ProductTag) {
    const count = tag.modelCount.toLocaleString('tr-TR')
    const message = tag.modelCount ? `“${tag.name}” etiketi ${count} ürün kartından kaldırılacak. Ürünlerin kendisi değişmez.` : `“${tag.name}” etiketi silinecek; hiçbir üründe kullanılmıyor.`
    const accepted = await confirm({ title: 'Etiketi Sil', message, confirmLabel: 'Etiketi Sil', destructive: true })
    if (accepted) await run(() => deleteProductTag(tag.id), 'Etiket silinemedi.')
  }

  return <RrModal crumb="Ürünler" title="Etiketleri Yönet" desc="Etiketler yalnız panelde ürünleri gruplamak içindir; pazaryerlerine gönderilmez." size="md" locked={busy} onClose={onClose} modalClass="ptag-manage" testId="ptag-manage"
    foot={<><span className="rr-note">{list.length.toLocaleString('tr-TR')} etiket</span><button type="button" className="rr-btn" onClick={onClose} disabled={busy}>Kapat</button></>}>
    {confirmDialog}
    <form className="ptag-new" onSubmit={event => { event.preventDefault(); void create() }}>
      <input {...notPersonalField} className="rr-in" aria-label="Yeni etiket adı" placeholder="Yeni etiket adı (ör. Penye Bluz)" maxLength={TAG_NAME_MAX + 20} value={newName} disabled={busy}
        onChange={event => { setNewName(event.target.value); setProblem(null) }} />
      <button type="submit" className="rr-btn rr-primary" disabled={busy || !newName.trim()}><RrIcon name="plus" />Etiket Ekle</button>
    </form>
    {problem && <div className="ptag-note ptag-bad" role="alert">{problem}</div>}
    {tags.isLoading ? <div className="ptag-note">Etiketler yükleniyor…</div> : !list.length ? <div className="ptag-note">Henüz etiket yok.</div> : <ul className="ptag-mlist" aria-label="Etiketler">
      {list.map(tag => <li key={tag.id}>
        {editing?.id === tag.id
          ? <form className="ptag-medit" onSubmit={event => { event.preventDefault(); void rename() }}>
            <input {...notPersonalField} className="rr-in" aria-label={`${tag.name} için yeni ad`} maxLength={TAG_NAME_MAX + 20} value={editing.name} disabled={busy} onChange={event => setEditing({ id: tag.id, name: event.target.value })} />
            <button type="submit" className="rr-btn rr-primary" disabled={busy}>Kaydet</button>
            <button type="button" className="rr-btn" disabled={busy} onClick={() => { setEditing(null); setProblem(null) }}>Vazgeç</button>
          </form>
          : <>
            <span className="ptag-chip" title={tag.name}>{tag.name}</span>
            <span className="ptag-mcount">{tag.modelCount.toLocaleString('tr-TR')} ürün kartı</span>
            <button type="button" className="rr-btn rr-quiet" disabled={busy} onClick={() => { setEditing({ id: tag.id, name: tag.name }); setProblem(null) }}><RrIcon name="edit" />Yeniden Adlandır</button>
            <button type="button" className="rr-btn rr-quiet rr-danger" disabled={busy} onClick={() => void remove(tag)}><RrIcon name="trash" />Sil</button>
          </>}
      </li>)}
    </ul>}
  </RrModal>
}
