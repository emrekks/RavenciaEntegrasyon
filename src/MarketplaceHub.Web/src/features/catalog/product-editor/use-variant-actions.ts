// The variant table's rows: generating, clearing, removing, editing, bulk values and picture assignment.
import { useEffect, useRef } from 'react'
import { readMoneyField } from './seeded-fields'
import { priceFieldText } from '../quick-price-edit'
import { restoreRemovedVariantRows } from '../variant-row-removal'
import { applyVariantBulkModes, variantBulkEditIssue, type VariantBulkEditField, type VariantBulkInputs, type VariantBulkMode } from '../variant-bulk-edit'
import { generatedRowsReplacePlaceholder, mergeGeneratedVariantRows } from '../variant-generation'
import { filterVariantsByOptions } from '../variant-filtering'
import { inheritAssignments } from './family-gallery-save'
import { bulkVariantMediaAssignments, bulkVariantMediaDrafts, defaultVariantMediaGroup } from './variant-media-choices'
import { gapElementStep, showGapField } from './editor-gap-target'
import { VariantDraft, VariantFilterSelections } from './editor-types'
import { withAddedVariantRows, displayVariantOptionSignature, variantSignatureKey, variantBulkEditLabels, buildVariantMatrix, rowMatchesVariantMediaValue } from './editor-helpers'
import type { EditorProps } from './editor-types'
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
import { editorCount } from './editor-number'
import { priceInputNumber } from './card-prices'
import { messageOf } from '../../../shared/message-of'

const VARIANT_PICTURES_TOAST_KEY = 'editor-variant-pictures'

export function useVariantActions(c: EditorProps & EditorStateResult & EditorMediaPointerResult & EditorDirtyStateResult & VariantCodeMenusResult & EditorDataResult & EditorSeedResult & VariantRowDragResult & VariantMediaAutoSaveResult & EditorViewResult & AttributeActionsResult) {
  const {
    editProductId,
    setNotice,
    form,
    attributeSelections,
    variantAttributeIds,
    variantRows,
    setVariantRows,
    automaticBarcodeGeneration,
    variantMediaModal,
    setVariantMediaModal,
    variantBulkEdit,
    setVariantBulkEdit,
    setRemovedVariantIds,
    removedVariantRows,
    setRemovedVariantRows,
    variantDeleteConfirmation,
    setVariantDeleteConfirmation,
    setReplacedPlaceholderIds,
    showFeedback,
    productToEdit,
    fallbackListPrice,
    fallbackSalePrice,
    fallbackCostPrice,
    mappedRequirements,
    requestVariantMediaSave,
    mediaStrip,
    rowSize,
    rowColour,
    mediaChoices,
    bulkMediaGroups,
    variantBulkEditFilterGroups,
    variantsWithoutMediaCount,
    platformCards,
    setFeedback,
    setWizardStep,
    updateField
  } = c
  // One variant: a price changed in its row (typed, Toplu Düzenle, Toplu Değiştir) shows in section 2 too, so the page never
  // shows two prices for the one thing sold (L40-1). What is typed in section 2 reaches the row there (EditorPricingSection).
  const only = variantRows.length === 1 ? variantRows[0] : null
  // Section 2's own prices while a removed variant can still come back: Geri Getir makes them the first price of new rows again,
  // unless section 2 was typed in meanwhile.
  const sectionPrices = useRef<{ before: { listPrice: string; salePrice: string }; carried: { listPrice: string; salePrice: string } } | null>(null)
  const removedCount = removedVariantRows.length
  useEffect(() => {
    if (!only) {
      const kept = sectionPrices.current
      if (!variantRows.length || !kept) return
      sectionPrices.current = null
      if (removedCount === 0) for (const field of ['listPrice', 'salePrice'] as const) if (form[field] === kept.carried[field]) updateField(field, kept.before[field])
      return
    }
    // What was carried here last: a price typed in section 2 since is not it, and stays.
    const carried = { ...(sectionPrices.current?.carried ?? { listPrice: form.listPrice, salePrice: form.salePrice }) }
    for (const field of ['listPrice', 'salePrice'] as const) if (!Object.is(readMoneyField(field, form[field]), only[field])) {
      carried[field] = Number.isFinite(only[field]) ? priceFieldText(only[field]) : ''
      updateField(field, carried[field])
    }
    sectionPrices.current = removedCount ? { before: sectionPrices.current?.before ?? { listPrice: form.listPrice, salePrice: form.salePrice }, carried } : null
  // Only a price that changed is carried over; the text being typed in section 2 already reads as the row's price.
  // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [only?.key, only?.listPrice, only?.salePrice, variantRows.length, removedCount])
  function generateVariants(attributeIds = variantAttributeIds, preserveExistingDetails = false) {
    try {
      if (automaticBarcodeGeneration && !form.modelCode.trim()) {
        const message = 'Otomatik barkod oluşturmak için önce model kodunu girin.'; setNotice(message); showFeedback('Model Kodu Gerekli', message, 'error')
        return false
      }
      const generated = buildVariantMatrix(mappedRequirements, attributeIds, attributeSelections, fallbackListPrice, fallbackSalePrice, fallbackCostPrice, automaticBarcodeGeneration, form.modelCode)
      if (!generated.length) {
        const message = 'Önce varyant olacak özellikleri ve bu özelliklerin değerlerini seçin.'; setNotice(message); showFeedback('Varyant Özelliği Seçilmedi', message, 'error')
        return false
      }
      // A saved variant taken off the table comes back as itself (id, stock, codes, marketplace links) when its options are
      // generated again: a new row in its place would delete it on Kaydet and open at stock 0 (L40-2).
      const tableKeys = new Set(variantRows.map(row => variantSignatureKey(row.optionSignature)))
      const generatedKeys = new Set(generated.map(row => variantSignatureKey(row.optionSignature)))
      const returning = removedVariantRows.filter(({ row }) => generatedKeys.has(variantSignatureKey(row.optionSignature)) && !tableKeys.has(variantSignatureKey(row.optionSignature)))
      const returningIds = new Set(returning.map(item => item.row.key))
      if (returning.length) {
        setRemovedVariantIds(ids => ids.filter(id => !returningIds.has(id)))
        setRemovedVariantRows(items => items.filter(item => !returningIds.has(item.row.key)))
      }
      const replacesPlaceholder = generatedRowsReplacePlaceholder(variantRows, generated)
      const persistedIds = new Set(productToEdit.data?.variants.map(variant => variant.id) ?? [])
      const replacedSavedPlaceholderIds = replacesPlaceholder ? variantRows.filter(row => persistedIds.has(row.key)).map(row => row.key) : []
      if (replacedSavedPlaceholderIds.length) setReplacedPlaceholderIds(current => [...new Set([...current, ...replacedSavedPlaceholderIds])])
      setVariantRows(tableRows => {
        const current = restoreRemovedVariantRows(tableRows, returning)
        // The option-less "Tek Ürün" row gives way to the generated rows instead of staying beside them.
        if (
          generatedRowsReplacePlaceholder(tableRows, generated)
        ) return mergeGeneratedVariantRows(
          restoreRemovedVariantRows([], returning),
          generated,
          { key: variantSignatureKey, sort: withAddedVariantRows, keepExisting: returning.length > 0, automaticBarcodes: automaticBarcodeGeneration, modelCode: form.modelCode, fallbackSalePrice, fallbackListPrice }
        )
        if (current.length === 1 && current[0].optionSignature.trim().toLocaleLowerCase('tr-TR') === 'tek ürün' && generated.length === 1) {
          const existing = current[0]
          const [next] = generated
          return [
            {
              ...next,
              key: existing.key,
              ...(automaticBarcodeGeneration && !preserveExistingDetails ? {} : { barcode: existing.barcode || next.barcode, sku: existing.sku || next.sku, salePrice: existing.salePrice, listPrice: existing.listPrice }),
              stock: existing.stock,
              loadedStock: existing.loadedStock,
              loadedVersion: existing.loadedVersion,
              costPrice: existing.costPrice,
              loadedCostPrice: existing.loadedCostPrice,
              mediaRefs: existing.mediaRefs
            }
          ]
        }
        // A saved product keeps its rows as they are: only the combinations it lacks are added (mergeGeneratedVariantRows).
        // A row added now starts with its colour's and its size's common pictures pre-selected, saved as its own list (family-gallery-save.ts inheritAssignments).
        return inheritAssignments(
          current,
          mergeGeneratedVariantRows(
            current,
            generated,
            {
              key: variantSignatureKey,
              sort: withAddedVariantRows,
              keepExisting: preserveExistingDetails || Boolean(editProductId),
              automaticBarcodes: automaticBarcodeGeneration,
              modelCode: form.modelCode,
              fallbackSalePrice,
              fallbackListPrice
            }
          ),
          rowColour,
          rowSize,
          mediaStrip
        )
      })
      const heldKeys = new Set([...variantRows, ...returning.map(item => item.row)].map(row => variantSignatureKey(row.optionSignature)))
      const returnedText = returning.length ? ` ${returning.length} kayıtlı varyant stoğu ve bağlantılarıyla geri geldi.` : ''
      const addedCount = editProductId ? new Set(generated.map(row => variantSignatureKey(row.optionSignature)).filter(key => !heldKeys.has(key))).size : generated.length
      const message = replacesPlaceholder
        ? `${generated.length} varyant satırı hazırlandı; “Tek Ürün” satırı bu varyantlarla değiştirildi.${replacedSavedPlaceholderIds.length ? ' Kayıtlı “Tek Ürün” varyantı Kaydet ile kaldırılır.' : ''}`
        : editProductId ? `${addedCount} yeni varyant satırı eklendi; kayıtlı satırlar değişmedi.` : `${generated.length} varyant satırı hazırlandı.`
      setNotice(`${message}${returnedText}`); showFeedback('Varyantlar Hazırlandı', `${message}${returnedText}`, 'success')
      return true
    } catch (reason) { const message = messageOf(reason, 'Varyantlar oluşturulamadı.'); setNotice(message); showFeedback('Varyantlar Oluşturulamadı', message, 'error'); return false }
  }
  function clearVariants() {
    const persistedIds = new Set(productToEdit.data?.variants.map(variant => variant.id) ?? [])
    const clearedSavedIds = variantRows.filter(row => persistedIds.has(row.key)).map(row => row.key)
    setRemovedVariantIds(current => [...new Set([...current, ...clearedSavedIds])])
    setRemovedVariantRows(current => [...current, ...variantRows.flatMap((row, index) => persistedIds.has(row.key) ? [{ row, index }] : [])])
    setVariantRows([])
    const message = clearedSavedIds.length
      ? `Varyant satırları temizlendi. Kaydedince ${clearedSavedIds.length} kayıtlı varyant panelden silinir; pazaryerlerindeki ilanlara dokunulmaz.`
      : 'Oluşan varyant satırları temizlendi.'
    setNotice(message); showFeedback('Varyantlar Temizlendi', message, 'success')
  }
  // Every saved variant taken off the table goes back where it stood; a row the form made meanwhile for the same options gives way.
  function restoreRemovedVariants() {
    const removedKeys = new Set(removedVariantRows.map(item => variantSignatureKey(item.row.optionSignature)))
    const persistedIds = new Set(productToEdit.data?.variants.map(variant => variant.id) ?? [])
    setVariantRows(rows => restoreRemovedVariantRows(rows.filter(row => persistedIds.has(row.key) || !removedKeys.has(variantSignatureKey(row.optionSignature))), removedVariantRows))
    setRemovedVariantIds([]); setRemovedVariantRows([])
    const message = `${removedVariantRows.length} kayıtlı varyant stoğu ve bağlantılarıyla geri geldi; Kaydet’te silinmeyecek.`
    setNotice(message); showFeedback('Varyantlar Geri Getirildi', message, 'success')
  }
  // The row's trash button: a row the form made itself just leaves the table; a saved variant asks first and is deleted
  // on the server by the next Kaydet (variantIdsToDelete).
  function requestVariantRowRemoval(row: VariantDraft) {
    const persistedIds = new Set(productToEdit.data?.variants.map(variant => variant.id) ?? [])
    if (!persistedIds.has(row.key)) { setVariantRows(rows => rows.filter(item => item.key !== row.key)); return }
    setVariantDeleteConfirmation(row)
  }
  function confirmVariantRowRemoval() {
    const row = variantDeleteConfirmation
    setVariantDeleteConfirmation(null)
    if (!row) return
    const index = variantRows.findIndex(item => item.key === row.key)
    if (index < 0) return
    setRemovedVariantRows(current => [...current.filter(item => item.row.key !== row.key), { row: variantRows[index], index }])
    setRemovedVariantIds(current => [...new Set([...current, row.key])])
    setVariantRows(rows => rows.filter(item => item.key !== row.key))
    const label = displayVariantOptionSignature(row.optionSignature, row.options)
    const message = `${label} varyantı Kaydet’te silinecek.`
    setNotice(message); showFeedback('Varyant Silinecek', message, 'info')
  }
  function updateVariantRow(
    keyValue: string,
    field: keyof VariantDraft,
    value: string
  ) {
    setVariantRows(rows => rows.map(row => row.key !== keyValue ? row : {
      ...row,
      [field]: field === 'costPrice' ? (value.trim() === '' ? null : priceInputNumber(value)) : field === 'stock' ? editorCount(value) : field === 'salePrice' || field === 'listPrice' ? priceInputNumber(value) : value
    }))
  }
  function updateVariantMedia(keyValue: string, values: string[]) { setVariantRows(rows => rows.map(row => row.key !== keyValue ? row : { ...row, mediaRefs: values })) }
  function openVariantBulkEdit(field: VariantBulkEditField) {
    setVariantBulkEdit({ field })
  }

  // The window (VariantBulkEditWindow) holds what was typed and picked and hands it over here; the answer is the
  // message to show in the window, or null once the value is applied and the window closed.
  function applyVariantBulkEdit(mode: VariantBulkMode, rawValue: string, filterSelections: VariantFilterSelections): string | null {
    if (!variantBulkEdit) return null
    if (!rawValue.trim()) return 'Uygulanacak değeri girin.'
    const targetRows = filterVariantsByOptions(variantRows, variantBulkEditFilterGroups, filterSelections, rowMatchesVariantMediaValue)
    if (!targetRows.length) return 'Seçili filtreyle eşleşen varyant bulunamadı.'
    const value = variantBulkEdit.field === 'stock' ? editorCount(rawValue) : priceInputNumber(rawValue)
    const issue = variantBulkEditIssue(variantBulkEdit.field, value)
    if (issue) return issue
    const rowKeys = new Set(targetRows.map(row => row.key))
    const modeInputs = Object.fromEntries((['stock', 'salePrice', 'costPrice', 'listPrice'] as const).map(field => [field, { mode, value: field === variantBulkEdit.field ? value : null }])) as VariantBulkInputs
    const applied = applyVariantBulkModes(variantRows, rowKeys, modeInputs)
    const hasFilters = Object.values(filterSelections).some(valueIds => valueIds.length > 0)
    setVariantRows(rows => applyVariantBulkModes(rows, rowKeys, modeInputs).rows)
    showFeedback(
      'Toplu Değer Uygulandı',
      `${variantBulkEditLabels[variantBulkEdit.field]} ${mode === 'set' ? 'değeri' : mode === 'increase' ? 'artışı' : 'azaltması'}${applied.clamped ? ` (${applied.clamped} varyant 0'da sınırlandı)` : ''} ${hasFilters ? `${targetRows.length} filtre eşleşen varyanta` : `tüm ${targetRows.length} varyanta`} uygulandı.`,
      'success'
    )
    setVariantBulkEdit(null)
    return null
  }

  function openVariantMediaPicker(rowKey: string) {
    const row = variantRows.find(item => item.key === rowKey)
    setVariantMediaModal({ mode: 'variant', rowKey, draftRefs: row?.mediaRefs ?? [] })
  }
  function openBulkVariantMediaPicker() {
    const groups = bulkMediaGroups
    if (!groups.length) {
      const message = 'Önce seçenek grubu ve en az bir seçenek değeri seçin.'
      setNotice(message); showFeedback('Seçenek Değeri Gerekli', message, 'error')
      return
    }
    const group = defaultVariantMediaGroup(groups)
    setVariantMediaModal({ mode: 'bulk', draftsBySelection: bulkVariantMediaDrafts(groups, variantRows, mediaChoices), groupId: group.id, valueId: group.values[0]?.id ?? '' })
  }
  // A send waits while a variant has no picture of its colour (variant-pictures.ts, the rule of the publish cards, the bulk check and
  // Eksikleri Gider): the toast says how many and opens Seçeneklere Görsel Ata, or the pictures when there is none to assign (owner,
  // 19 Dec 2026: "Gönderim yapılmadan ürün görsellerini eşlemesini istesin"). Kaydet and Taslak never wait; once the pictures are
  // assigned the same button sends.
  function blockedByVariantPictures() {
    if (!variantsWithoutMediaCount) return false
    const assignable = mediaChoices.length > 0
    const message = `${variantsWithoutMediaCount} seçeneğin görseli yok. ${assignable ? 'Göndermeden önce görselleri eşleyin.' : 'Göndermeden önce görsel yükleyin.'}`
    const open = assignable ? openBulkVariantMediaPicker : () => {
      setWizardStep(gapElementStep('images'))
      requestAnimationFrame(() => requestAnimationFrame(() => showGapField('images')))
    }
    setNotice(message)
    setFeedback({ title: 'Görseller Eşlenmedi', message, kind: 'error', persistent: true, record: false, key: VARIANT_PICTURES_TOAST_KEY, action: { label: assignable ? 'Seçeneklere Görsel Ata' : 'Görsellere Git', run: open } })
    return true
  }
  // Yayınlamaya Devam Et leads to the publish cards: it waits when a store there takes the pictures (Shopify never asks for them).
  const publishTakesVariantPictures = platformCards.some(card => card.mode === 'PUBLISH' && card.code !== 'shopify')
  function applyVariantMediaSelection() {
    if (!variantMediaModal) return
    if (variantMediaModal.mode === 'variant') {
      updateVariantMedia(variantMediaModal.rowKey, variantMediaModal.draftRefs)
      setVariantMediaModal(null)
      requestVariantMediaSave()
      showFeedback('Varyant Görselleri Güncellendi', variantMediaModal.draftRefs.length ? `${variantMediaModal.draftRefs.length} varyant görseli seçildi.` : 'Varyant görselleri kaldırıldı.', 'success')
      return
    }
    const group = bulkMediaGroups.find(item => item.id === variantMediaModal.groupId)
    if (!group) return
    const assignments = bulkVariantMediaAssignments(group, variantRows, variantMediaModal.draftsBySelection)
    const matchingRowCount = new Set(assignments.flatMap(assignment => assignment.matchingRows.map(row => row.key))).size
    if (!matchingRowCount) {
      const message = `${group.name} değerleriyle eşleşen varyant satırı bulunamadı.`
      setNotice(message); showFeedback('Eşleşen Varyant Yok', message, 'error')
      return
    }
    setVariantRows(rows => rows.map(row => {
      const assignment = assignments.find(item => item.matchingRows.some(matchingRow => matchingRow.key === row.key))
      return assignment ? { ...row, mediaRefs: assignment.refs } : row
    }))
    setVariantMediaModal(null); requestVariantMediaSave()
    const message = `${group.name} görsel eşlemesi uygulandı: ${assignments.length} değer, ${matchingRowCount} varyant satırı.`
    setNotice(message); showFeedback('Görsel Eşlemesi Uygulandı', message, 'success')
  }

  return {
    generateVariants,
    clearVariants,
    restoreRemovedVariants,
    requestVariantRowRemoval,
    confirmVariantRowRemoval,
    updateVariantRow,
    updateVariantMedia,
    openVariantBulkEdit,
    applyVariantBulkEdit,
    openVariantMediaPicker,
    openBulkVariantMediaPicker,
    applyVariantMediaSelection,
    blockedByVariantPictures,
    publishTakesVariantPictures
  }
}
export type VariantActionsResult = ReturnType<typeof useVariantActions>
