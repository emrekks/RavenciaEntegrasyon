// The editor's windows: Platformlarda Güncelle, the picture lightbox, variant pictures and the variant bulk edit.
import { PlatformUpdateDialog } from './PlatformUpdateDialog'
import { readVariantMediaAssignmentDraft, updateVariantMediaAssignmentDraft, variantMediaAssignmentKey } from '../variant-media-assignments'
import { ImageLightboxModal } from '../shared'
import { VariantMediaPickerModal } from './VariantMediaPickerModal'
import { VariantBulkEditWindow } from './VariantBulkEditWindow'
import type { EditorContext } from './editor-context'

export function EditorWindows({ editor }: { editor: EditorContext }) {
  const {
    submitting,
    variantRows,
    platformUpdateDialogOpen,
    setPlatformUpdateDialogOpen,
    platformUpdateConnectionIds,
    setPlatformUpdateConnectionIds,
    platformUpdatePreferences,
    savingPlatformUpdateChoice,
    lightboxImage,
    setLightboxImage,
    variantMediaModal,
    setVariantMediaModal,
    variantBulkEdit,
    setVariantBulkEdit,
    chartKey,
    productUpdateTargets,
    platformUpdateFamilyReach,
    platformUpdatePreviewCards,
    editorDirty,
    mediaChoices,
    bulkMediaGroups,
    variantBulkEditFilterGroups,
    selectedBulkMediaMatchCount,
    selectedBulkMediaGroupMatchCount,
    selectedVariantMediaRefs,
    applyVariantBulkEdit,
    applyVariantMediaSelection,
    changePlatformUpdatePreferences,
    savePlatformUpdateChoice,
    sendPlatformUpdateChoice
  } = editor
  return <>
    {platformUpdateDialogOpen && <PlatformUpdateDialog
      targets={productUpdateTargets}
      selectedIds={platformUpdateConnectionIds}
      onSelectedIdsChange={setPlatformUpdateConnectionIds}
      fields={platformUpdatePreferences.fields}
      onFieldsChange={fields => changePlatformUpdatePreferences({ ...platformUpdatePreferences, fields })}
      openGroups={platformUpdatePreferences.openGroups}
      onOpenGroupsChange={openGroups => changePlatformUpdatePreferences({ ...platformUpdatePreferences, openGroups })}
      submitting={submitting || savingPlatformUpdateChoice}
      familyReach={platformUpdateFamilyReach}
      previewCards={platformUpdatePreviewCards}
      previewUnsaved={editorDirty}
      onClose={() => setPlatformUpdateDialogOpen(false)}
      onSave={savePlatformUpdateChoice}
      onSend={sendPlatformUpdateChoice} />}
    {lightboxImage && <ImageLightboxModal image={lightboxImage} onClose={() => setLightboxImage(null)} />}
    {variantMediaModal && <VariantMediaPickerModal
      mode={variantMediaModal.mode}
      options={mediaChoices}
      chartKey={chartKey}
      selectedRefs={selectedVariantMediaRefs}
      groups={variantMediaModal.mode === 'bulk' ? bulkMediaGroups : undefined}
      selectedGroupId={variantMediaModal.mode === 'bulk' ? variantMediaModal.groupId : undefined}
      selectedValueId={variantMediaModal.mode === 'bulk' ? variantMediaModal.valueId : undefined}
      matchedVariantCount={variantMediaModal.mode === 'bulk' ? selectedBulkMediaMatchCount : undefined}
      matchedGroupVariantCount={variantMediaModal.mode === 'bulk' ? selectedBulkMediaGroupMatchCount : undefined}
      assignedValueIds={
        variantMediaModal.mode === 'bulk' ? new Map((
          bulkMediaGroups.find(group => group.id === variantMediaModal.groupId)?.values ?? []
        ).map(value => [
          value.id,
          (readVariantMediaAssignmentDraft(variantMediaModal.draftsBySelection, variantMediaAssignmentKey(variantMediaModal.groupId, value.id)) ?? []).length
        ] as const).filter(([
          ,
          count
        ]) => count > 0)) : undefined
      }
      onRefsChange={values => setVariantMediaModal(current => {
        if (!current) return current
        if (current.mode === 'variant') return { ...current, draftRefs: values }
        const key = variantMediaAssignmentKey(current.groupId, current.valueId)
        return { ...current, draftsBySelection: updateVariantMediaAssignmentDraft(current.draftsBySelection, key, values) }
      })}
      onGroupChange={groupId => setVariantMediaModal(current => {
        if (!current || current.mode !== 'bulk') return current
        const group = bulkMediaGroups.find(item => item.id === groupId)
        return { ...current, groupId, valueId: group?.values[0]?.id ?? '' }
      })}
      onValueChange={valueId => setVariantMediaModal(current => current?.mode === 'bulk' ? { ...current, valueId } : current)}
      onApply={applyVariantMediaSelection}
      onClose={() => setVariantMediaModal(null)}
    />}
    {variantBulkEdit && <div className="workspace-modal-backdrop variant-bulk-edit-backdrop" role="presentation" onMouseDown={event => { if (event.target === event.currentTarget) setVariantBulkEdit(null) }}>
      <VariantBulkEditWindow field={variantBulkEdit.field} variantRows={variantRows} filterGroups={variantBulkEditFilterGroups} onApply={applyVariantBulkEdit} onClose={() => setVariantBulkEdit(null)} />
    </div>}
  </>
}
