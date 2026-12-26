import { useState } from 'react'
import { UiIcon } from '../../../../shared/components'
import { useLacksElevatedRole } from '../../../elevated-role'
import { fieldNeedText } from '../../product-editor/publish-gap-issues'
import { GapNote, ModelThumb, type GapStore, type ModelPictures } from './GapParts'
import { count, imageGapText } from './gap-texts'
import type { FieldGapModel, GapModel, ProductFieldGap, VariantImageGap } from './gap-types'
import { fieldModelKey, type GapWork } from './use-gap-choices'

const shownModels = 12

// The send's own sentence, where it is the whole step: of several models each says its own beside it.
const onlySentence = (gap: ProductFieldGap) => gap.models.length === 1 ? gap.models[0].sent ?? '' : ''

// Who asks for a product field: the panel's own check, and the stores whose mapped field asks for it ("N11 istiyor; panelde zorunlu değil.").
export function fieldNeed(gap: ProductFieldGap, stores: readonly GapStore[]) {
  const asking = gap.asking.flatMap(({ connectionId, fieldName }) => {
    const store = stores.find(item => item.id === connectionId)
    return store ? [{ name: store.name, fieldName: fieldName === gap.label ? undefined : fieldName }] : []
  })
  return fieldNeedText(gap.panel, asking) || onlySentence(gap)
}

// "2 ürünün Materyal bilgisi boş", or the fields when a store's step holds several.
export function productStepText(gaps: readonly ProductFieldGap[]) {
  if (gaps.length === 1) {
    const [{ models, label }] = gaps
    if (onlySentence(gaps[0])) return onlySentence(gaps[0])
    return `${count(models.length)} ürünün ${label} bilgisi ${models.every(model => model.problem === 'empty') ? 'boş' : models.some(model => model.sent) ? 'düzeltilmeli' : 'eksik'}`
  }
  return `${gaps.map(gap => gap.label).join(', ')} eksik`
}

// What the products lack, a row per model with its picture: "Doldur" asks for the value in a small window over this one (the writes
// behind it are the owner's and administrators'), for one model or for all of them at once; a field only the product's own form holds
// opens the form over this window (ProductEditorWindow), so this window and its choices stay.
export function ProductFieldBody({ gaps, stores, titled, work, busy, pictures, onFill, onEdit }: {
  gaps: readonly ProductFieldGap[]
  stores: readonly GapStore[]
  // A store's step holds several fields: each under its name.
  titled: boolean
  work: Pick<GapWork, 'fieldRefusals' | 'productOpened'>
  busy: boolean
  pictures: ModelPictures
  onFill: (gap: ProductFieldGap) => void
  onEdit: EditProduct
}) {
  const formOnly = useLacksElevatedRole()
  return <>{gaps.map(gap => <ProductFieldTable key={gap.key} gap={gap} need={titled ? fieldNeed(gap, stores) : null} here={formOnly ? [] : gap.models.filter(model => model.here)} refusals={work.fieldRefusals}
    busy={busy} pictures={pictures} onFill={onFill} onEdit={onEdit} onOpened={work.productOpened} />)}</>
}

function ProductFieldTable({ gap, need, here, refusals, busy, pictures, onFill, onEdit, onOpened }: {
  gap: ProductFieldGap
  // Who asks for it, when the step holds several fields and each goes under its name.
  need: string | null
  // The models "Doldur" writes; the row's others are filled in their own form.
  here: FieldGapModel[]
  refusals: GapWork['fieldRefusals']
  busy: boolean
  pictures: ModelPictures
  onFill: (gap: ProductFieldGap) => void
  onEdit: EditProduct
  onOpened: (ids: readonly string[]) => void
}) {
  const [all, setAll] = useState(false)
  const models = all ? gap.models : gap.models.slice(0, shownModels)
  const writable = new Set(here.map(model => model.key))
  const inForm = gap.models.length - here.length
  const hint = gap.problem === 'setup' ? 'Bu bilgi Eşleştirmeler sayfasında tamamlanır.'
    : here.length ? `Doldur, ürünün ${gap.label} alanına yazar ve hemen yeniden kontrol eder.${inForm > 0 ? ` ${count(inForm)} model kendi formunda doldurulur.` : ''}`
      : 'Ürünün formu bu pencerenin üstünde açılır; kaydedip kapatınca yeniden kontrol edilir.'
  return <div className="pg-ptable" role="group" aria-label={gap.label}>
    {need !== null && <p className="pg-ptitle"><b>{gap.label}</b>{need && <small>{need}</small>}</p>}
    <div className="pg-prow is-head" aria-hidden="true"><span>Ürün</span><span>Durum</span><span /></div>
    {models.map(model => {
      const reason = refusals.get(fieldModelKey(gap, model))
      return <div key={model.key} className="pg-prow" role="group" aria-label={model.code}>
        <ModelName model={model} pictures={pictures} />
        <span className="pg-state"><span className="pg-dot" aria-hidden="true" />{model.problem === 'empty' ? `${gap.label} boş` : model.detail}</span>
        <span className="pg-actions">{model.problem === 'setup'
          ? <a className="pg-button" href="/mappings/categories" target="_blank" rel="noreferrer" onClick={() => onOpened(model.productIds)}>Eşleştirmeleri Aç<UiIcon name="externalLink" size={14} /></a>
          : writable.has(model.key)
            ? <button type="button" className="pg-button" aria-label={`${model.code}: ${gap.label} doldur`} aria-haspopup="dialog" disabled={busy} onClick={() => onFill({ ...gap, models: [model] })}>Doldur</button>
            : <OpenProduct model={model} field={gap.opens} busy={busy} onEdit={onEdit} />}</span>
        {reason && <GapNote store={model.code} tone="error">{reason}</GapNote>}
      </div>
    })}
    {models.length < gap.models.length && <button type="button" className="pg-more" onClick={() => setAll(true)}>{count(gap.models.length - models.length)} Model Daha</button>}
    <div className="pg-step-save">
      <small>{hint}</small>
      {here.length > 1 && <button type="button" className="pg-button is-primary" aria-label={`${gap.label}: ${count(here.length)} modelde doldur`} aria-haspopup="dialog" disabled={busy}
        onClick={() => onFill({ ...gap, models: here })}>{here.length === 2 ? 'İkisini Birden Doldur' : `${count(here.length)} Modeli Birden Doldur`}</button>}
    </div>
  </div>
}

// A model with variants that have no picture of their own: "Görsel Ata" assigns them in the edit page's picture window over this one, for
// the roles that may write the catalog (`canAssign`); a model with no picture at all has nothing to assign from: its form takes one.
export function ImageBody({ gaps, work, busy, canAssign, read, pictures, onAssign, onEdit }: {
  gaps: readonly VariantImageGap[]
  work: Pick<GapWork, 'imageRefusals'>
  busy: boolean
  canAssign: boolean
  // The model whose pictures are being read for "Görsel Ata", and why the read failed.
  read: { key: string; error?: string } | null
  pictures: ModelPictures
  onAssign: (gap: VariantImageGap) => void
  onEdit: EditProduct
}) {
  const assignable = canAssign ? gaps.filter(gap => !gap.noPicture) : []
  const hint = !assignable.length ? 'Ürünün formu bu pencerenin üstünde açılır; kaydedip kapatınca yeniden kontrol edilir.'
    : assignable.length === gaps.length ? 'Görsel Ata ile burada atanır.' : 'Görsel Ata ile burada atanır; görseli olmayan ürünün formu bu pencerenin üstünde açılır.'
  const reading = Boolean(read && !read.error)
  return <div className="pg-ptable">
    {gaps.map(gap => {
      const assign = assignable.includes(gap)
      const own = read?.key === gap.key ? read : null
      return <div key={gap.key} className="pg-prow pg-image" role="group" aria-label={gap.model.code}>
        <ModelName model={gap.model} pictures={pictures} />
        <span className="pg-state"><span className="pg-dot" aria-hidden="true" />{imageGapText(gap)}</span>
        <span className="pg-actions">
          <OpenProduct model={gap.model} field={gap.noPicture ? 'images' : 'variantImages'} busy={busy} onEdit={onEdit} />
          {assign && <button type="button" className="pg-button" aria-label={`${gap.model.code}: varyant görsellerini ata`} aria-haspopup="dialog" aria-busy={own && !own.error ? true : undefined}
            disabled={busy || reading} onClick={() => onAssign(gap)}>Görsel Ata</button>}
        </span>
        {own?.error && <GapNote tone="error">{own.error}</GapNote>}
        {(work.imageRefusals.get(gap.key) ?? []).map(({ labels, message }) => <GapNote key={message} store={labels} tone="error">{message}</GapNote>)}
      </div>
    })}
    <div className="pg-step-save"><small>{hint}</small></div>
  </div>
}

// The model's picture (a press enlarges it), its code and its title.
export function ModelName({ model, pictures }: { model: GapModel; pictures: ModelPictures }) {
  const title = pictures.title(model)
  return <span className="pg-model-name"><ModelThumb model={model} pictures={pictures} /><span><b>{model.code}</b>{title && <small title={title}>{title}</small>}</span></span>
}

export type EditProduct = (model: GapModel, field: string) => void

export function OpenProduct({ model, field, busy, onEdit }: { model: GapModel; field: string; busy: boolean; onEdit: EditProduct }) {
  return <button type="button" className="pg-button" aria-label={`${model.code}: ürünü aç`} aria-haspopup="dialog" disabled={busy} onClick={() => onEdit(model, field)}>Ürünü Aç</button>
}
