import { leftOutCountText } from '../../publication-left-out-variants'
import type { FieldMappingGap } from './gap-types'
import type { LeftOutRow } from './left-out-gaps'
import type { ModelPictures } from './GapParts'
import { ModelName, OpenProduct, type EditProduct } from './ProductSteps'

// "2 varyant gönderilmeyecek", under the store's steps and with no number: nothing here holds the publication back. Each row says the
// variant, the send's own sentence, and opens where it is put right.
export function LeftOutVariants({ rows, variants, canSave, busy, pictures, onEdit, onMapField }: {
  rows: readonly LeftOutRow[]
  variants: number
  canSave: boolean
  busy: boolean
  pictures: ModelPictures
  onEdit: EditProduct
  onMapField: (gap: FieldMappingGap) => void
}) {
  return <section className="pg-left-out" aria-label={leftOutCountText(variants)}>
    <p className="pg-ptitle"><b>{leftOutCountText(variants)}</b><small>Ürünün diğer varyantları gönderilir; bunlar giderilince yeniden Yayınla ile gider.</small></p>
    {rows.map(({ key, model, title, text, field, mapping }) => <div key={key} className="pg-prow" role="group" aria-label={`${model.code}: ${title}`}>
      <ModelName model={model} pictures={pictures} />
      <span className="pg-left-out-reason"><b>{title}</b><small>{text}</small></span>
      <span className="pg-actions">
        {field && <OpenProduct model={model} field={field} busy={busy} onEdit={onEdit} />}
        {mapping && canSave && <button type="button" className="pg-button" aria-label={`${model.code}: ${title} alanını eşle`} aria-haspopup="dialog" disabled={busy} onClick={() => onMapField(mapping)}>Alanı Eşle</button>}
      </span>
    </div>)}
  </section>
}
