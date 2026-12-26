// What pressing a product gap's chip does on the publish step (owner, 17 Dec 2026: "yanlış yere yönlendiriyor … burada da
// direkt popup şeklinde seçebilmem lazım"). A category attribute, KDV Oranı, desi, garanti, teslimat süresi and marka are
// asked for in a small window right here: inside the product editor the answer goes into the open form (its other unsaved
// edits stay, the normal Kaydet saves it), in the publish popup it is written to the whole model and the cards check again.
// A gap that needs the form goes to its field: on its step in the editor, in the editor's own window over the popup.
import { Suspense, useEffect, useEffectEvent, useRef, useState } from 'react'
import { lazyPage } from '../../../shared/lazy-page'
import { queryKeys } from '../../../shared/api/query-keys'
import { useLacksElevatedRole } from '../../elevated-role'
import { MissingFieldDialog } from '../missing-field/MissingFieldDialog'
import type { MissingFieldOutcome } from '../missing-field/missing-field-save'
import { isFilledOnProduct, isMissingProductField } from '../missing-field/missing-fields'
import type { EditorContext } from './editor-context'
import { GAP_FIELD_PARAM, gapElementStep, showGapField } from './editor-gap-target'
import { attributeIdOfField } from './publication-product-gaps'
import { gapNeedText, type PublishGapIssue } from './publish-gap-issues'

const ProductEditorWindow = lazyPage(() => import('./ProductEditorWindow'))

export type PublishGapFix = { href?: string; onRun?: () => void; leaves?: boolean }

export function usePublishGapFixes(editor: EditorContext) {
  const { editProductId, publishOnly, client, form, allRequirements, webColorRequirement, variantAttributeIds, requirements, showFeedback } = editor
  const [open, setOpen] = useState<{ field: string; label: string; need: string } | null>(null)
  // The field the product's form is open on, over the popup.
  const [editing, setEditing] = useState<string | null>(null)
  // Toplu Değer Ata's write, and the attribute's beside it, are the owner's and administrators': another role fills the
  // field in the product's own form.
  const formOnly = useLacksElevatedRole()

  const requirementOf = (field: string) => {
    const attributeId = attributeIdOfField(field)
    const requirement = attributeId ? allRequirements.find(item => item.attributeId === attributeId) : undefined
    return isFilledOnProduct(requirement, webColorRequirement?.attributeId, variantAttributeIds) ? requirement : undefined
  }

  function goToField(field: string) {
    const attributeId = attributeIdOfField(field)
    editor.setWizardStep(gapElementStep(field))
    if (attributeId) editor.setExpandedOptionGroupIds(current => ({ ...current, [attributeId]: true }))
    if (field === 'barcode') editor.setVariantMobileGroup('codes')
    if (field === 'variantImages') editor.setVariantMobileGroup('actions')
    // The step's pane is shown by the next render.
    requestAnimationFrame(() => requestAnimationFrame(() => showGapField(field)))
  }

  // The editor's window over a publish window, and a link (/products/{id}?alan=desi), open the product on its field, once the form is filled.
  const asked = publishOnly ? null : editor.windowField ?? new URLSearchParams(editor.location.search).get(GAP_FIELD_PARAM)
  const ready = editor.editorSeeded && !(form.categoryId && requirements.isLoading)
  const shown = useRef(false)
  const showAsked = useEffectEvent(() => { if (asked) goToField(asked) })
  useEffect(() => {
    if (!asked || !ready || shown.current) return
    shown.current = true
    showAsked()
  }, [asked, ready])

  function fixOf(issue: PublishGapIssue, platformName: string): PublishGapFix {
    const { gap } = issue
    const field = gap?.opens ?? issue.field ?? ''
    if (gap?.problem === 'unread') return { onRun: () => { void requirements.refetch() } }
    // The panel's own attribute has no values yet: Eşleştirmeler defines it.
    if (gap?.problem === 'setup') return { href: '/mappings/categories' }
    // Variants without a picture of their colour: Seçeneklere Görsel Ata right here, as the sends' own stop offers it (a model with
    // no picture to assign goes to Görseller).
    if (field === 'variantImages' && !publishOnly && editor.mediaChoices.length) return { onRun: editor.openBulkVariantMediaPicker, leaves: true }
    const here = gap?.problem !== 'variants' && (isMissingProductField(field) || requirementOf(field))
    if (here && !(publishOnly && formOnly)) {
      return { onRun: () => setOpen({ field, label: issue.attribute, need: gapNeedText(issue, platformName) }) }
    }
    if (publishOnly) return editProductId ? { onRun: () => setEditing(field) } : {}
    return { onRun: () => goToField(field), leaves: true }
  }

  function applyToForm(field: string, value: string) {
    const requirement = requirementOf(field)
    if (requirement?.attribute.values.length) editor.setAttributeSelections(current => ({ ...current, [requirement.attributeId]: [value] }))
    else if (requirement) editor.setAttributeTextValues(current => ({ ...current, [requirement.attributeId]: value }))
    else if (isMissingProductField(field)) {
      if (field === 'desi') editor.setCalculateDesi(false)
      editor.updateField(field, value.trim())
      if (field === 'vatRate') editor.setFieldErrors(current => ({ ...current, vatRate: undefined }))
    }
    showFeedback(`${open?.label ?? 'Alan'} Forma Yazıldı`, 'Kalıcı olması için ürünü kaydedin; Yayınla da önce ürünü kaydeder.', 'success')
  }

  // The popup's hidden form fills again from the product the write left, and its cards check again.
  async function savedToModel(outcome: MissingFieldOutcome) {
    if (!outcome.saved.length) return
    if (outcome.leftFilled) showFeedback(`${open?.label ?? 'Alan'} Değişmedi`, 'Model bu arada doldurulmuş, olduğu gibi bırakıldı.', 'success')
    else showFeedback(`${open?.label ?? 'Alan'} Kaydedildi`, 'Modelin tüm renklerine yazıldı; pazaryerine bir şey gönderilmedi.', 'success')
    await Promise.all([
      client.invalidateQueries({ queryKey: queryKeys.product(editProductId) }),
      client.invalidateQueries({ queryKey: queryKeys.products() })
    ])
  }

  const code = form.modelCode.trim()
  const fieldDialog = open && <MissingFieldDialog key={open.field} field={open.field} label={open.label} need={open.need}
    models={[{ key: editProductId ?? 'new', code: code || 'Yeni Ürün', title: form.title.trim() || undefined, productIds: editProductId ? [editProductId] : [] }]}
    requirement={requirementOf(open.field)}
    onApply={publishOnly ? undefined : value => applyToForm(open.field, value)}
    onSaved={outcome => void savedToModel(outcome)}
    onClose={() => setOpen(null)} />
  // A save there reaches this popup as any save does: its product is read again and its cards ask the send again.
  const dialog = <>{fieldDialog}{editing !== null && editProductId && <Suspense fallback={null}><ProductEditorWindow productId={editProductId} field={editing} onClose={() => setEditing(null)} /></Suspense>}</>
  return { fixOf, dialog }
}
