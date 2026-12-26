// What a save checks before it writes (the rows it sends, the catalog and publication rules) and how a stopped save
// shows it: the required fields framed red, the first refused field brought into view.
import { type FormEvent } from 'react'
import { editorFormId } from './editor-gap-target'
import { revealFieldError } from './field-error-reveal'
import { stepOfElement } from './editor-steps'
import { buildVariantGenerationDefaults } from '../variant-generation'
import { requiredFieldMessage, requiredFieldsMessage, type RequiredEditorField } from './required-fields'
import { customChannelIssues, emptyRequiredAttributesHint, validateEditor, type EditorSaveValidationInput } from './validate-editor'
import { everyVariantStaged } from './marketplace-channel-pricing'
import { VariantDraft } from './editor-types'
import type { EditorProps, ProductUpdateRequest } from './editor-types'
import { platformUpdatePlan } from './platform-update-fields'
import type { EditorStateResult } from './use-editor-state'
import type { EditorMediaPointerResult } from './use-editor-media-pointer'
import type { EditorDirtyStateResult } from './use-editor-dirty-state'
import type { VariantCodeMenusResult } from './use-variant-code-menus'
import type { EditorDataResult } from './use-editor-data'
import type { EditorSeedResult } from './use-editor-seed'
import type { VariantRowDragResult } from './use-variant-row-drag'
import type { VariantMediaAutoSaveResult } from './use-variant-media-autosave'
import type { EditorViewResult } from './use-editor-view'
import type { AttributeActionsResult } from './use-attribute-actions'
import type { VariantActionsResult } from './use-variant-actions'
import type { VariantCodeActionsResult } from './use-variant-code-actions'
import type { EditorMediaActionsResult } from './use-editor-media-actions'
import type { PlatformUpdateResult } from './use-platform-update'
import type { ChannelPricingResult } from './use-channel-pricing'

export function useEditorChecks(c: EditorProps & EditorStateResult & EditorMediaPointerResult & EditorDirtyStateResult & VariantCodeMenusResult & EditorDataResult & EditorSeedResult & VariantRowDragResult & VariantMediaAutoSaveResult & EditorViewResult & AttributeActionsResult & VariantActionsResult & VariantCodeActionsResult & EditorMediaActionsResult & PlatformUpdateResult & ChannelPricingResult) {
  const {
    channelPricing,
    editProductId,
    publishOnly,
    duplicateProductId,
    setError,
    setNotice,
    operationToasts,
    form,
    attributeSelections,
    attributeTextValues,
    variantAttributeIds,
    variantRows,
    selectedChannelIds,
    automaticBarcodeGeneration,
    setWizardStep,
    mediaFiles,
    removedVariantIds,
    webColorAutoEnabled,
    manualWebColorValueId,
    setRequiredErrors,
    lastFieldReveal,
    initialEditDesi,
    showFeedback,
    productToCopy,
    connections,
    cardPriceDefaults,
    fallbackListPrice,
    fallbackSalePrice,
    fallbackCostPrice,
    initialStock,
    missingRequiredFields,
    mediaUrls,
    mappedRequirements,
    colorOptionRequirement,
    webColorRequirement,
    channelPriceDraft,
    calculateDesi
  } = c
  function rowsForSubmit(requireCompleteCatalog = true) {
    if (requireCompleteCatalog && variantAttributeIds.length && !variantRows.length) throw new Error('Varyant özellikleri seçili. Önce “Ürünleri Ekle” ile varyantları oluşturun.')
    if (editProductId && !variantRows.length) {
      if (removedVariantIds.length) throw new Error('Tüm kayıtlı varyantlar temizlendi. Eski varyantları stok ve bağlantılarıyla geri almak için Ürün Varyantları adımında “Geri Getir”e basın; ürünün en az bir varyantı kalmalıdır.')
      return []
    }
    if (variantRows.length) return variantRows
    const generatedDefaults = automaticBarcodeGeneration ? buildVariantGenerationDefaults({ modelCode: form.modelCode, sequence: 1, automaticBarcodes: true, fallbackSalePrice, fallbackListPrice }) : null
    return [
      {
        key: crypto.randomUUID(),
        optionSignature: 'Tek Ürün',
        options: {},
        attributeValueIds: {},
        sku: generatedDefaults?.sku ?? form.baseSku.trim(),
        barcode: generatedDefaults?.barcode ?? form.barcode,
        stock: initialStock,
        salePrice: generatedDefaults?.salePrice ?? fallbackSalePrice,
        listPrice: generatedDefaults?.listPrice ?? fallbackListPrice,
        costPrice: fallbackCostPrice,
        mediaRefs: []
      }
    ]
  }
  // The marketplaces with Özel Fiyat on, as the window shows them: one it does not show (no card) could not be fixed there.
  const customChannels = c.platformCards.filter(card => card.connection.id in channelPricing).map(card => (
    { id: card.connection.id, name: card.connection.displayName, draft: channelPricing[card.connection.id], variantsPriced: everyVariantStaged(variantRows, c.variantChannelPricing, card.connection.id) }
  ))
  // Stops the save at an Özel Fiyat without its amount, with the window open on the marked boxes.
  function blockedByOwnPriceAmount() {
    const message = customChannelIssues(customChannels).join(' ')
    if (!message) return false
    if (!publishOnly) { setWizardStep(1); c.setMarketplacePricingOpen(true) }
    c.setFieldErrors(current => ({ ...current, ownPrice: message }))
    setError(new Error(message)); setNotice(message)
    showFeedback('Özel Fiyat Tutarı Eksik', message, 'error')
    return true
  }
  // The save's checks (validate-editor.ts) on the rows it sends, with what the page knows besides the form.
  function saveValidationInput(rows: VariantDraft[]): EditorSaveValidationInput {
    return {
      form, automaticBarcodes: automaticBarcodeGeneration, hasVariants: variantRows.length > 1, rows, editing: Boolean(editProductId), initialDesi: initialEditDesi.current, cardPriceIssue: cardPriceDefaults.issue,
      variantAttributeIds, requirements: mappedRequirements, colorOptionRequirement, webColorRequirement, webColor: { autoEnabled: webColorAutoEnabled, manualValueId: manualWebColorValueId }, attributeSelections, attributeTextValues,
      mediaUrls, mediaFileCount: mediaFiles.length, copySourceVariants: duplicateProductId && productToCopy.data ? productToCopy.data.variants : null,
      selectedChannels: selectedChannelIds.map(connectionId => {
        const connection = (connections.data?.items ?? []).find(item => item.id === connectionId)
        return { id: connectionId, name: connection?.displayName ?? 'Seçili kanal', platformCode: connection?.platformCode ?? '', draft: channelPriceDraft(connectionId) }
      }),
      customChannels,
      calculateDesi
    }
  }
  // Answers the category's empty required attributes a save goes on with (requireAttributes false), as the line it says.
  function validate(rows: VariantDraft[], requireCompleteCatalog = true, requirePublicationReadiness = true, requireAttributes = requireCompleteCatalog, update?: ProductUpdateRequest | null) {
    const updatePlatformCodes = update ? (connections.data?.items ?? [])
      .filter(item => update.connectionIds.includes(item.id) && platformUpdatePlan(item.platformCode, update.fields).productFields.length).map(item => item.platformCode) : undefined
    const input = { ...saveValidationInput(rows), updatePlatformCodes }
    const { issues } = validateEditor(input, { kind: 'save', requireCompleteCatalog, requirePublicationReadiness, requireAttributes })
    if (issues.length) throw new Error(issues.join(' '))
    return requireAttributes ? undefined : emptyRequiredAttributesHint(input)
  }
  // What Taslak Olarak Kaydet refuses: only values the server refuses (clashing codes, malformed prices or image links).
  function draftBlockingIssues(rows: VariantDraft[]) {
    return validateEditor(saveValidationInput(rows), { kind: 'draft' }).issues
  }

  function handleInvalid(event: FormEvent<HTMLFormElement>) {
    const target = event.target as HTMLInputElement | HTMLSelectElement | HTMLTextAreaElement
    const message = target.validationMessage || 'Lütfen zorunlu alanları doldurun.'
    // Only the first refused field of one save is brought into view, on the step that holds it.
    if (Date.now() - lastFieldReveal.current > 600) {
      lastFieldReveal.current = Date.now()
      const step = publishOnly ? null : stepOfElement(target)
      if (step) { setWizardStep(step); requestAnimationFrame(() => revealFieldError(null, target)) } else revealFieldError(null, target)
    }
    setError(new Error(message))
    setNotice(message)
    showFeedback('Zorunlu Alan Eksik', message, 'error')
  }

  // Editing the form takes back the error it was showing.
  function dismissProductError() {
    setError(undefined)
    setNotice('')
    operationToasts.dismissErrors()
  }

  // Empty required fields stop this action: each is framed red with its message, the first step opens on the first one.
  function stopOnRequiredFields(missing: readonly RequiredEditorField[], liveCard = false) {
    const message = `${requiredFieldsMessage(missing)} ${liveCard ? 'Satıştaki ürün taslağa alınmaz; alanları doldurup kaydedin.' : 'Yayınlamak ve pazaryerlerinde güncellemek için önce bu alanları doldurun.'}`
    setRequiredErrors(Object.fromEntries(missing.map(field => [field, requiredFieldMessage(field, form)])))
    if (!publishOnly) setWizardStep(1)
    requestAnimationFrame(() => { lastFieldReveal.current = Date.now(); revealFieldError(document.getElementById(editorFormId(c.publishOnly))) })
    setError(new Error(message)); setNotice(message)
    showFeedback('Zorunlu Alan Eksik', message, 'error')
  }
  function blockedByRequiredFields() {
    if (!missingRequiredFields.length) return false
    stopOnRequiredFields(missingRequiredFields)
    return true
  }
  // The line under the Özel Fiyat row after such a stop, gone as soon as the amounts are written or the switch is off.
  const ownPriceIssue = c.fieldErrors.ownPrice ? customChannelIssues(customChannels).join(' ') : ''
  return { rowsForSubmit, validate, blockedByOwnPriceAmount, ownPriceIssue, draftBlockingIssues, handleInvalid, dismissProductError, stopOnRequiredFields, blockedByRequiredFields }
}
export type EditorChecksResult = ReturnType<typeof useEditorChecks>
