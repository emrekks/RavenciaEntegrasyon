import { useCallback, useRef, useState } from 'react'
import { createPortal } from 'react-dom'
import { writesEnded } from '../../../shared/api/writes'
import { DialogSurface, UiIcon } from '../../../shared/components'
import { DraftLeaveDialog } from '../../../shared/draft-edits'
import { NewProductPage, type EditorWindowHost } from './ProductEditorPages'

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
  return createPortal(
    <div className="workspace-modal-backdrop product-publish-popup-backdrop" role="presentation" onMouseDown={event => { if (event.target === event.currentTarget) close() }}>
      <DialogSurface as="section" onClose={close} className="workspace-modal product-editor-window" aria-labelledby="product-editor-window-title" onMouseDown={event => event.stopPropagation()}>
        <header>
          <div><h2 id="product-editor-window-title">{state.title || 'Ürün Düzenle'}</h2>{state.modelCode && <small>Model Kodu: {state.modelCode}</small>}</div>
          <button type="button" className="modal-close" onClick={close} disabled={state.saving} aria-label="Ürün penceresini kapat"><UiIcon name="close" /></button>
        </header>
        <div className="product-publish-popup-body"><NewProductPage editProductId={productId} editorWindow={{ field, onState }} /></div>
      </DialogSurface>
      {leaving && <DraftLeaveDialog onStay={() => setLeaving(false)} onLeave={leave} />}
    </div>,
    document.querySelector('main') ?? document.body)
}
