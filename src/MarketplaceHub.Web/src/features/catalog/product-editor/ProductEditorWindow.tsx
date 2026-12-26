import { useCallback, useRef, useState } from 'react'
import { writesEnded } from '../../../shared/api/writes'
import { DraftLeaveDialog } from '../../../shared/draft-edits'
import { EditorPopup, NewProductPage, type EditorWindowHost } from './ProductEditorPages'

// The product's own form over a publish window (a product's popup, the bulk window), on the field a gap waits for (owner, 21 Dec 2026: a
// gap fixed from the bulk window must not send him to another tab). The window under it keeps its selection and choices; `onClose` says
// whether anything was saved here, so it can check the product again. Closing with unsaved changes asks first.
export default function ProductEditorWindow({ productId, field, onClose }: { productId: string; field: string; onClose: (saved: boolean) => void }) {
  const [state, setState] = useState<Parameters<EditorWindowHost['onState']>[0]>({ dirty: false, saving: false, title: '', modelCode: '' })
  const [leaving, setLeaving] = useState(false)
  const opened = useRef(writesEnded())
  const onState = useCallback((next: typeof state) => setState(next), [])
  const leave = () => onClose(writesEnded() !== opened.current)
  const close = () => { if (state.saving) return; if (state.dirty) setLeaving(true); else leave() }
  return <>
    <EditorPopup className="product-editor-window" titleId="product-editor-window-title" closeLabel="Ürün penceresini kapat" locked={state.saving} onClose={close}
      title={<><h2 id="product-editor-window-title">{state.title || 'Ürün Düzenle'}</h2>{state.modelCode && <small>Model Kodu: {state.modelCode}</small>}</>}>
      <NewProductPage editProductId={productId} editorWindow={{ field, onState }} />
    </EditorPopup>
    {leaving && <DraftLeaveDialog onStay={() => setLeaving(false)} onLeave={leave} />}
  </>
}
