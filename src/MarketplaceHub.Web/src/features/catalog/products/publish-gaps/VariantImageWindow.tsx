import { useMemo, useState } from 'react'
import { createPortal } from 'react-dom'
import { VariantMediaPickerModal } from '../../product-editor/VariantMediaPickerModal'
import { rowMatchesVariantMediaValue } from '../../product-editor/editor-helpers'
import { bulkVariantMediaDrafts, defaultVariantMediaGroup, savedVariantMediaPicker } from '../../product-editor/variant-media-choices'
import type { Product } from '../../shared'
import { savedVariantsWithoutPicture } from '../../variant-pictures'
import { saveVariantMedia, updateVariantMediaAssignmentDraft, variantMediaAssignmentKey } from '../../variant-media-assignments'
import { count, ofThem } from './gap-texts'
import { firstValueToFill, gapImageWrites, valueRows, variantLabel, type GapImageOutcome } from './gap-images'
import type { VariantImageGap } from './gap-types'
import { messageOf } from '../../../../shared/message-of'

const hint = 'Görselini değiştirdiğiniz değerin bütün varyantları seçtiğiniz görselleri alır; dokunmadığınız değerler değişmez. Hepsi tek seferde kaydedilir.'

// "Görsel Ata" of "Eksikleri Gider": the edit page's "Seçeneklere Görsel Ata" over the model as it was just read (the whole family:
// every colour card's variants and pictures), so the pictures are assigned here without opening the product. What a save writes is
// gapImageWrites; each variant goes to its own card, one at a time as on the edit page, and a refused one keeps its reason.
export default function VariantImageWindow({ gap, product, onSaved, onClose }: { gap: VariantImageGap; product: Product; onSaved: (outcome: GapImageOutcome) => void; onClose: () => void }) {
  const picker = useMemo(() => savedVariantMediaPicker(product), [product])
  const missing = useMemo(() => new Set(savedVariantsWithoutPicture(product).map(variant => variant.id)), [product])
  const [opened] = useState(() => bulkVariantMediaDrafts(picker.groups, picker.rows, picker.choices))
  const [selection, setSelection] = useState(() => {
    const group = defaultVariantMediaGroup(picker.groups)
    return { groupId: group?.id ?? '', valueId: firstValueToFill(group, picker.rows, missing)?.id ?? '', drafts: opened }
  })
  const [saving, setSaving] = useState(false)
  const group = picker.groups.find(item => item.id === selection.groupId)
  const key = variantMediaAssignmentKey(selection.groupId, selection.valueId)
  const writes = gapImageWrites(picker, selection.groupId, selection.drafts, opened)
  const shown = valueRows(group, selection.valueId, picker.rows, missing)
  const groupRows = group ? picker.rows.filter(row => group.values.some(value => rowMatchesVariantMediaValue(row, group, value))).length : 0

  async function save() {
    setSaving(true)
    const failures: GapImageOutcome['failures'] = []
    for (const { request, row } of writes) {
      try { await saveVariantMedia(product, request) } catch (reason) { failures.push({ label: variantLabel(row), message: messageOf(reason, 'Görsel ataması kaydedilemedi.') }) }
    }
    onSaved({ written: writes.length - failures.length, failures })
    onClose()
  }

  return createPortal(<VariantMediaPickerModal
    mode="bulk"
    eyebrow={gap.model.code}
    hint={hint}
    options={picker.choices}
    chartKey={picker.chartKey}
    selectedRefs={selection.drafts[key] ?? []}
    groups={picker.groups}
    selectedGroupId={selection.groupId}
    selectedValueId={selection.valueId}
    matchedVariantCount={shown.matching}
    matchedGroupVariantCount={groupRows}
    matchNote={shown.empty ? `${ofThem(shown.empty)} görsel yok` : undefined}
    assignedValueIds={new Map((group?.values ?? []).map(value => [value.id, (selection.drafts[variantMediaAssignmentKey(group!.id, value.id)] ?? []).length] as const).filter(([, total]) => total > 0))}
    applyLabel={saving ? 'Kaydediliyor…' : writes.length ? `${count(writes.length)} Varyantı Kaydet` : 'Kaydedilecek Değişiklik Yok'}
    applyDisabled={!writes.length}
    saving={saving}
    onRefsChange={refs => setSelection(current => ({ ...current, drafts: updateVariantMediaAssignmentDraft(current.drafts, variantMediaAssignmentKey(current.groupId, current.valueId), refs) }))}
    onGroupChange={groupId => setSelection(current => ({ ...current, groupId, valueId: firstValueToFill(picker.groups.find(item => item.id === groupId), picker.rows, missing)?.id ?? '' }))}
    onValueChange={valueId => setSelection(current => ({ ...current, valueId }))}
    onApply={() => void save()}
    onClose={() => { if (!saving) onClose() }}
  />, document.querySelector('main') ?? document.body)
}
