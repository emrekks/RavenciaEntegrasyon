import { useState } from 'react'
import { UiIcon } from '../../../../shared/components'
import { useLacksElevatedRole } from '../../../elevated-role'
import { productGapHref } from '../../product-editor/editor-gap-target'
import { GapNote, GapSection, type GapStore } from './GapParts'
import { count, imageGapText } from './gap-texts'
import type { FieldGapModel, GapModel, ProductFieldGap, PublishGaps } from './gap-types'
import { fieldModelKey, type GapWork } from './use-gap-choices'

const shownModels = 12
const opensInTab = 'Ürün yeni sekmede açılır, bu pencere açık kalır'

// What the products themselves lack, each once whatever the number of stores: a field with its empty models, a model with its
// variants without a picture. "Doldur" asks for the value in a small window over this one (the writes behind it are the owner's and
// administrators'); a field only the product's own form holds opens there, in a tab of its own, so this window and its choices stay.
export function ProductGaps({ gaps, stores, work, busy, onFill }: {
  gaps: Pick<PublishGaps, 'products' | 'images'>
  stores: readonly GapStore[]
  work: Pick<GapWork, 'fieldRefusals' | 'productOpened'>
  busy: boolean
  onFill: (gap: ProductFieldGap) => void
}) {
  const formOnly = useLacksElevatedRole()
  const filled = (gap: ProductFieldGap) => formOnly ? [] : gap.models.filter(model => model.here)
  const here = gaps.products.filter(gap => filled(gap).length > 0)
  const all = here.length > 0 && here.every(gap => filled(gap).length === gap.models.length) && here.length === gaps.products.length
  return <>
    {gaps.products.length > 0 && <GapSection title="Boş Ürün Bilgileri" total={gaps.products.length} hint={all ? 'Burada doldurulur' : here.length ? 'Doldur ile burada doldurulur; ötekiler için ürün yeni sekmede açılır' : opensInTab}>
      {gaps.products.map(gap => <ProductFieldRow key={gap.key} gap={gap} here={filled(gap)} stores={stores} refusals={work.fieldRefusals} busy={busy} onFill={onFill} onOpened={work.productOpened} />)}
    </GapSection>}
    {gaps.images.length > 0 && <GapSection title="Varyant Görselleri" total={gaps.images.length} hint={opensInTab}>
      {gaps.images.map(gap => <div key={gap.key} className="pg-row pg-product" role="group" aria-label={gap.model.code}>
        <div className="pg-name"><strong>{gap.model.code}</strong><small>{imageGapText(gap)}</small></div>
        <OpenProduct model={gap.model} field={gap.noPicture ? 'images' : 'variantImages'} onOpened={work.productOpened} button />
      </div>)}
    </GapSection>}
  </>
}

// The models' shared reason where they have one ("1 modelde boş"), and the stores it is about when not every store asks for it.
function problemText(gap: ProductFieldGap, stores: readonly GapStore[]) {
  const reasons = new Set(gap.models.map(model => model.detail))
  const text = gap.problem === 'empty' ? `${count(gap.models.length)} modelde boş` : reasons.size === 1 ? [...reasons][0] : `${count(gap.models.length)} modelde eksik`
  const asking = stores.filter(store => gap.connectionIds.includes(store.id))
  return asking.length === 1 && stores.length > 1 ? `${text} · ${asking[0].name}` : text
}

function ProductFieldRow({ gap, here, stores, refusals, busy, onFill, onOpened }: {
  gap: ProductFieldGap
  // The models "Doldur" asks for; the row's others are filled in their own form.
  here: FieldGapModel[]
  stores: readonly GapStore[]
  refusals: GapWork['fieldRefusals']
  busy: boolean
  onFill: (gap: ProductFieldGap) => void
  onOpened: (ids: readonly string[]) => void
}) {
  const [all, setAll] = useState(false)
  // One model the product's own form fills: its code beside the field, and the one button.
  const single = !here.length && gap.models.length === 1
  const models = all ? gap.models : gap.models.slice(0, shownModels)
  const inForm = here.length ? gap.models.length - here.length : 0
  const refused = gap.models.flatMap(model => { const reason = refusals.get(fieldModelKey(gap, model)); return reason ? [{ model, reason }] : [] })
  return <div className={`pg-row pg-product${here.length ? ' is-here' : ''}`} role="group" aria-label={gap.label}>
    <div className="pg-name"><strong>{gap.label}</strong>
      <small>{problemText(gap, stores)}{single && `: ${gap.models[0].code}`}{inForm > 0 && `; ${count(inForm)} model kendi sayfasında doldurulur`}</small></div>
    {gap.problem === 'setup' ? <a className="pg-button" href="/mappings/categories" target="_blank" rel="noreferrer" onClick={() => onOpened(gap.models.flatMap(model => model.productIds))}>Eşleştirmeleri Aç<UiIcon name="externalLink" size={14} /></a>
      : single ? <OpenProduct model={gap.models[0]} field={gap.opens} onOpened={onOpened} button />
        : <div className="pg-models">
          {models.map(model => <OpenProduct key={model.key} model={model} field={gap.opens} onOpened={onOpened} />)}
          {models.length < gap.models.length && <button type="button" className="pg-more" onClick={() => setAll(true)}>{count(gap.models.length - models.length)} Model Daha</button>}
        </div>}
    {here.length > 0 && <button type="button" className="pg-button" aria-label={`${gap.label}: ${count(here.length)} modelde doldur`} aria-haspopup="dialog" disabled={busy} onClick={() => onFill({ ...gap, models: here })}>Doldur</button>}
    {refused.map(({ model, reason }) => <GapNote key={model.key} store={model.code} tone="error">{reason}</GapNote>)}
  </div>
}

function OpenProduct({ model, field, button = false, onOpened }: { model: GapModel; field: string; button?: boolean; onOpened: (ids: readonly string[]) => void }) {
  return <a className={button ? 'pg-button' : 'pg-model'} href={productGapHref(model.productIds[0], field)} target="_blank" rel="noreferrer" aria-label={`${model.code}: ürünü yeni sekmede aç`} onClick={() => onOpened(model.productIds)}>
    {button ? 'Ürünü Aç' : model.code}<UiIcon name="externalLink" size={14} />
  </a>
}
