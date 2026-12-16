import { useState } from 'react'
import { UiIcon } from '../../../../shared/components'
import { GapSection, type GapStore } from './GapParts'
import { count, imageGapText } from './gap-texts'
import type { GapModel, ProductFieldGap, PublishGaps } from './gap-types'

const shownModels = 12

// What the products themselves lack, each once whatever the number of stores: a field with its empty models, a model with its
// variants without a picture. The product opens in a tab of its own, so this window and its choices stay.
export function ProductGaps({ gaps, stores, onOpened }: { gaps: Pick<PublishGaps, 'products' | 'images'>; stores: readonly GapStore[]; onOpened: (ids: readonly string[]) => void }) {
  return <>
    {gaps.products.length > 0 && <GapSection title="Boş Ürün Bilgileri" total={gaps.products.length} hint="Ürün yeni sekmede açılır, bu pencere açık kalır">
      {gaps.products.map(gap => <ProductFieldRow key={gap.key} gap={gap} stores={stores} onOpened={onOpened} />)}
    </GapSection>}
    {gaps.images.length > 0 && <GapSection title="Varyant Görselleri" total={gaps.images.length} hint="Ürün yeni sekmede açılır, bu pencere açık kalır">
      {gaps.images.map(gap => <div key={gap.key} className="pg-row pg-product" role="group" aria-label={gap.model.code}>
        <div className="pg-name"><strong>{gap.model.code}</strong><small>{imageGapText(gap)}</small></div>
        <OpenProduct model={gap.model} onOpened={onOpened} button />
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

function ProductFieldRow({ gap, stores, onOpened }: { gap: ProductFieldGap; stores: readonly GapStore[]; onOpened: (ids: readonly string[]) => void }) {
  const [all, setAll] = useState(false)
  const single = gap.models.length === 1
  const models = all ? gap.models : gap.models.slice(0, shownModels)
  return <div className="pg-row pg-product" role="group" aria-label={gap.label}>
    <div className="pg-name"><strong>{gap.label}</strong><small>{problemText(gap, stores)}{single && `: ${gap.models[0].code}`}</small></div>
    {single ? <OpenProduct model={gap.models[0]} onOpened={onOpened} button />
      : <div className="pg-models">
        {models.map(model => <OpenProduct key={model.key} model={model} onOpened={onOpened} />)}
        {models.length < gap.models.length && <button type="button" className="pg-more" onClick={() => setAll(true)}>{count(gap.models.length - models.length)} Model Daha</button>}
      </div>}
  </div>
}

function OpenProduct({ model, button = false, onOpened }: { model: GapModel; button?: boolean; onOpened: (ids: readonly string[]) => void }) {
  return <a className={button ? 'pg-button' : 'pg-model'} href={`/products/${model.productIds[0]}`} target="_blank" rel="noreferrer" aria-label={`${model.code}: ürünü yeni sekmede aç`} onClick={() => onOpened(model.productIds)}>
    {button ? 'Ürünü Aç' : model.code}<UiIcon name="externalLink" size={14} />
  </a>
}
