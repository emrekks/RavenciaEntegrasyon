// The sticky save bar of the first three steps: what is missing, Geri, Taslak, Kaydet / Ürünü Oluştur, Hızlı Güncelle and
// the next step (Kategori Özelliklerine / Varyantlara / Yayınlamaya Devam Et).
import { UiIcon, StickyActionBar } from '../../../shared/components'
import { manualPriceStockNote } from './PlatformUpdateDialog'
import type { EditorContext } from './editor-context'
import { editorFormId } from './editor-gap-target'
import { editorStep, INFO_STEP, PUBLISH_STEP, VARIANTS_STEP, type EditorWizardStep } from './editor-steps'

export function EditorSubmitBar({ editor }: { editor: EditorContext }) {
  const {
    wizardStep,
    editProductId,
    submitting,
    variantRows,
    selectedChannelIds,
    setWizardStep,
    pendingFamilyMediaRemovals,
    connections,
    missingRequiredFields,
    draftSaveAvailable,
    editingDraftProduct,
    codeRuleSaveBlock,
    modelCodeCreateBlock,
    goToFirstVariantCodeIssue,
    blockedByVariantCodeRules,
    undoPendingFamilyMediaRemovals,
    openPlatformUpdateDialog,
    startQuickPlatformUpdate,
    blockedByRequiredFields,
    blockedByVariantPictures,
    publishTakesVariantPictures
  } = editor
  // The variant codes are filled in on Ürün Varyantları, where the table's own notice lists what is missing: the other steps
  // say in one sentence that the codes wait and lead there, instead of listing red counts nobody can fix from here (owner, 17 Dec 2026).
  const codeGapsAway = Boolean(codeRuleSaveBlock) && wizardStep !== VARIANTS_STEP
  // A new card, or a draft, whose required fields are empty is kept as a draft by Kaydet / Ürünü Oluştur (requiredFieldsOutcome):
  // a draft may keep red codes, so only a save that cannot become a draft waits for them.
  const savesAsDraft = missingRequiredFields.length > 0 && (!editProductId || editingDraftProduct)
  const codeBlocksSave = Boolean(codeRuleSaveBlock) && !savesAsDraft
  // Phones: a warning goes to the strip above the dock's task bar (a chip that does what Kaydet's check does); the neutral summary is the first line of the Diğer list.
  const start = <>
    {
      !editingDraftProduct && missingRequiredFields.length > 0 ? <button type="button"
        className="rv-dock-chip is-warn"
        onClick={
        () => blockedByRequiredFields()
      }>
        <UiIcon name="alert" size={14} />
        {missingRequiredFields.length} Zorunlu Alan Eksik</button> : null
    }
    {codeGapsAway && <button type="button" className="rv-dock-chip is-warn" onClick={goToFirstVariantCodeIssue}><UiIcon name="alert" size={14} /><span>Varyant Kodlarını Tamamla</span></button>}
    {
      pendingFamilyMediaRemovals.length > 0 && <span className="rv-dock-chip">
        {pendingFamilyMediaRemovals.length} Görsel Kaydet’te Kaldırılacak<button type="button" className="rv-dock-chip-action" onClick={undoPendingFamilyMediaRemovals} disabled={submitting}>Geri Al</button>
      </span>
    }
  </>
  // The next step: only Yayınlama waits for red codes, empty required fields and, when a store there takes them, variants without a
  // picture of their colour (blockedByVariantPictures); the steps before it are open to look at with gaps. The way back is the
  // previous step, from Kategori Özellikleri on.
  const next = editorStep(Math.min(wizardStep + 1, PUBLISH_STEP) as EditorWizardStep)
  const toPublish = next.step === PUBLISH_STEP
  // In the window over a publish window the product is only completed and saved: publishing goes on underneath.
  const inWindow = editor.windowField !== undefined
  const previous = wizardStep > INFO_STEP && wizardStep < PUBLISH_STEP ? editorStep((wizardStep - 1) as EditorWizardStep) : null
  const headline = editingDraftProduct ? 'Taslak ürün, Kaydet ile satışa açılır'
    : missingRequiredFields.length > 0 ? `${missingRequiredFields.length} zorunlu alan eksik`
    : codeRuleSaveBlock ? `Varyant kodları tamamlanınca ${editProductId ? 'kaydedilebilir' : 'hazır'}`
    : editProductId ? 'Ürün düzenlemeye hazır' : 'Ürün bilgileri hazır'
  const summaryLine = [
    !editingDraftProduct && missingRequiredFields.length > 0 ? (editProductId ? 'Kaydetmek için tamamlayın' : 'Taslak olarak kaydedilir') : '',
    `${variantRows.length || 1} satış satırı`,
    selectedChannelIds.length ? `${selectedChannelIds.length} seçili kanal` : ''
  ].filter(Boolean).join(', ')
  const hasStart = Boolean((!editingDraftProduct && missingRequiredFields.length > 0) || codeGapsAway || pendingFamilyMediaRemovals.length > 0)
  return <>
    <StickyActionBar label="Ürün kaydetme"
      className="product-submit-sticky"
      dockOpen={
      wizardStep !== PUBLISH_STEP
    }
      // The phone's dock is under the window: its bar stays in it.
      dock={!inWindow}
      info={
      { start: hasStart ? start : null, end: [editingDraftProduct ? 'Taslak Ürün, Kaydet İle Satışa Açılır' : '', `${variantRows.length || 1} Satış Satırı`, `${selectedChannelIds.length} Kanal`].filter(Boolean).join(', ') }
    }
      lead={
      <div>
        <strong>{headline}</strong>
        <p>{codeGapsAway && <button type="button" className="product-submit-code-block" onClick={goToFirstVariantCodeIssue}>Varyant Kodlarına Git</button>}<span className="product-submit-summary">{summaryLine}</span></p>
        {
          pendingFamilyMediaRemovals.length > 0 && <p className="product-submit-family-media-note"
            role="status">
            <span>{pendingFamilyMediaRemovals.length} renk ailesi görseli Kaydet’te diğer renklerden de kaldırılacak</span>
            <button type="button" className="product-submit-undo-button" onClick={undoPendingFamilyMediaRemovals} disabled={submitting}>Geri Al</button>
          </p>
        }
      </div>
    }>
      <div className={
        `product-submit-actions${codeBlocksSave ? ' is-code-blocked' : ''}`
      }>
        {
          previous && <button type="button"
            className="secondary product-submit-back"
            data-dock-step={
            previous.label
          }
            data-dock-step-short={
            previous.short
          }
            data-dock-step-back
            aria-label={
            previous.back
          }
            title={
            previous.back
          }
            onClick={
            () => setWizardStep(previous.step)
          }>
            <UiIcon name="arrowLeft" />
            <span className="submit-label-long">Geri</span>
          </button>
        }
        {
          draftSaveAvailable && <button type="submit"
            name="intent"
            value="draft"
            className="secondary product-submit-draft"
            data-submit-intent="draft"
            formNoValidate
            form={editorFormId(editor.publishOnly)}
            disabled={
            submitting || Boolean(modelCodeCreateBlock)
          }
            title={
            modelCodeCreateBlock || "Zorunlu alanlar eksik olsa da kaydeder; taslak pazaryerlerine gönderilmez ve stok sayımlarına girmez"
          }>
            <span className="submit-label-long">Taslak Olarak Kaydet</span>
            <span className="submit-label-short">Taslak</span>
          </button>
        }
        {
          editProductId ? <button data-write type="submit"
            name="intent"
            value="save"
            className="secondary"
            data-submit-intent="save"
            data-dock-primary
            form={editorFormId(editor.publishOnly)}
            disabled={
            submitting
          }
            aria-disabled={
            codeBlocksSave ? true : undefined
          }
            title={
            codeBlocksSave ? codeRuleSaveBlock : undefined
          }
            onClick={
            event => { if (codeBlocksSave) { event.preventDefault(); blockedByVariantCodeRules() } }
          }>
            {submitting ? 'Kaydediliyor…' : 'Kaydet'}
          </button> : <button data-write type="submit"
            name="intent"
            value="create"
            className="secondary"
            data-submit-intent="create"
            data-dock-primary
            form={editorFormId(editor.publishOnly)}
            disabled={
            submitting || Boolean(modelCodeCreateBlock)
          }
            aria-disabled={
            codeBlocksSave ? true : undefined
          }
            title={
            modelCodeCreateBlock || (codeBlocksSave ? codeRuleSaveBlock : undefined) || undefined
          }
            onClick={
            event => { if (codeBlocksSave) { event.preventDefault(); blockedByVariantCodeRules() } }
          }>
            {submitting ? 'Oluşturuluyor…' : 'Ürünü Oluştur'}
          </button>
        }
        {
          editProductId && !editingDraftProduct && !inWindow && <div className="platform-update-split"
            role="group"
            aria-label="Platform güncelleme">
            <button type="button"
              className="platform-update-quick"
              aria-label="Hızlı Güncelle"
              onClick={
              () => { if (!blockedByVariantCodeRules() && !blockedByRequiredFields()) startQuickPlatformUpdate() }
            }
              disabled={
              submitting || connections.isLoading
            }
              aria-disabled={
              codeRuleSaveBlock ? true : undefined
            }
              title={
              codeRuleSaveBlock || `Sağdaki ayarda kaydedilen bilgileri seçili platformlara pencere açmadan gönderir (ayar yoksa fiyat ve stok). ${manualPriceStockNote}`
            }>
              <span>Hızlı Güncelle</span>
              <UiIcon name="refresh" />
            </button>
            <button type="button"
              className="platform-update-settings"
              onClick={
              () => { if (!blockedByVariantCodeRules() && !blockedByRequiredFields()) openPlatformUpdateDialog() }
            }
              disabled={
              submitting || connections.isLoading
            }
              aria-disabled={
              codeRuleSaveBlock ? true : undefined
            }
              aria-label="Platform güncelleme ayarları"
              title={
              codeRuleSaveBlock || 'Platform güncelleme ayarları'
            }
              aria-haspopup="dialog">
              <UiIcon name="arrowUp" />
            </button>
          </div>
        }
        {!(inWindow && toPublish) && <button type="button"
          onClick={
          () => { if (!toPublish) setWizardStep(next.step); else if (!blockedByVariantCodeRules() && !blockedByRequiredFields() && !(publishTakesVariantPictures && blockedByVariantPictures())) setWizardStep(PUBLISH_STEP) }
        }
          aria-disabled={
          toPublish && codeRuleSaveBlock ? true : undefined
        }
          className="product-submit-publish"
          data-dock-step={
          next.label
        }
          data-dock-step-short={
          toPublish ? undefined : next.short
        }
          aria-label={
          next.next
        }
          title={
          (toPublish && codeRuleSaveBlock) || next.next
        }>
          <span className="submit-label-long">{next.next}</span>
          <span className="submit-label-short">{next.short}</span> <UiIcon name="arrowRight" />
        </button>}
      </div>
    </StickyActionBar>
  </>
}
