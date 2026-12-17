import { MissingFieldDialog } from '../../missing-field/MissingFieldDialog'
import type { MissingFieldOutcome } from '../../missing-field/missing-field-save'
import { fieldNeedText } from '../../product-editor/publish-gap-issues'
import type { GapStore } from './GapParts'
import type { ProductFieldGap } from './gap-types'

// "Doldur" of a product field: the missing field window over "Eksikleri Gider", with every model of the row it can write.
export default function FieldFillWindow({ gap, stores, onSaved, onClose }: { gap: ProductFieldGap; stores: readonly GapStore[]; onSaved: (outcome: MissingFieldOutcome) => void; onClose: () => void }) {
  const asking = gap.asking.flatMap(({ connectionId, fieldName }) => {
    const store = stores.find(item => item.id === connectionId)
    return store ? [{ name: store.name, fieldName: fieldName === gap.label ? undefined : fieldName }] : []
  })
  return <MissingFieldDialog field={gap.field} label={gap.label} categoryId={gap.models[0].categoryId} models={gap.models} need={fieldNeedText(gap.panel, asking)} onSaved={onSaved} onClose={onClose} />
}
