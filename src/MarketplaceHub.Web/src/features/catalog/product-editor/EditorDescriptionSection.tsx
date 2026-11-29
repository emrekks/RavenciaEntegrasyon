// 3 Açıklama: the description on the step's whole width, under Temel Ürün Bilgileri and Fiyat, Stok ve Vergi (owner,
// 29 Nov 2026), so the editor's toolbar fits on one line and the text has room. A fixed place in the page: the editor
// never re-mounts on a resize, so its undo history stays.
import { RichTextEditor } from '../../../shared/components/RichTextEditor'
import { EditorFieldError } from './EditorBits'
import type { EditorContext } from './editor-context'

export function EditorDescriptionSection({ editor }: { editor: EditorContext }) {
  const { form, fieldErrors, updateField } = editor
  return <section className="panel product-step-card product-description-card">
    <div className="editor-section-title"><span>3</span><div><h2>Açıklama</h2></div></div>
    <div className="product-description-field"><RichTextEditor value={form.description} onChange={value => updateField('description', value)} /><EditorFieldError message={fieldErrors.description} /></div>
  </section>
}
