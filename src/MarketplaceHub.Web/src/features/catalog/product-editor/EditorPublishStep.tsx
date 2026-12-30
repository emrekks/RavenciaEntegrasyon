// The publish step: a card per marketplace connection and Yayınla.
import { Link } from 'react-router'
import { UiIcon, StickyActionBar, useDockHost } from '../../../shared/components'
import { publishCardVariantLinks } from './publish-card-variants'
import { PublishPlatformCardSkeletons, PublishPlatformCard } from './PublishPlatformCard'
import type { EditorContext } from './editor-context'
import { editorStep, PUBLISH_STEP, VARIANTS_STEP } from './editor-steps'
import { editorFormId } from './editor-gap-target'
import { usePublishGapFixes } from './use-publish-gap-fixes'
import { checkingReason, type CheckingState } from './readiness-checking'

export function EditorPublishStep({ editor }: { editor: EditorContext }) {
  // On a phone the publish bar also offers the way back to the previous step (Ürün Varyantları), by the step's name.
  const dockPhone = Boolean(useDockHost()?.phone)
  const {
    wizardStep,
    publishOnly,
    editProductId,
    setFeedback,
    submitting,
    form,
    variantRows,
    selectedChannelIds,
    setSelectedChannelIds,
    setBlockedPublishCards,
    checkingPublishCards,
    setCheckingPublishCards,
    setWizardStep,
    productToEdit,
    connections,
    editorHydrating,
    requirements,
    leafCategories,
    publishLinkRows,
    platformCards,
    modelCodeCreateBlock,
    productChecks,
    publicationAttributeSelections,
    updateChannel,
    editorDirty,
    editorOpened
  } = editor
  const gapFixes = usePublishGapFixes(editor)
  // Yayınla waits for the chosen stores whose readiness is awaited (the rule is stated in use-send-check.tsx) and says why beside itself,
  // on a phone in the bar's strip.
  const noteChecking = (connectionId: string, state: CheckingState | null) =>
    setCheckingPublishCards(current => (current[connectionId] ?? null) === state ? current : { ...current, [connectionId]: state ?? undefined })
  const waiting = checkingReason(platformCards.filter(card => selectedChannelIds.includes(card.connection.id)).map(card => checkingPublishCards[card.connection.id]))
  const locked = modelCodeCreateBlock ? { text: modelCodeCreateBlock, short: modelCodeCreateBlock } : waiting
  if (editor.windowField !== undefined) return null
  return <>
    {gapFixes.dialog}
    <section className="product-publish-step" aria-label={editProductId ? 'Ürün yayınlama ve güncelleme' : 'Ürün yayınlama'}>
      <div className="product-publish-layout">
        <div className="product-publish-main">
          <div className="publish-platform-grid">
            {connections.isPending ? <PublishPlatformCardSkeletons /> : platformCards.length ? platformCards.map(card => <PublishPlatformCard
              card={card}
              key={card.connection.id}
              productId={editProductId}
              unsaved={editorDirty}
              brandId={form.brandId}
              familyProductIds={productToEdit.data?.familyProductIds}
              lookupKeys={{ modelCode: form.modelCode, barcode: variantRows[0]?.barcode || form.barcode, sku: variantRows[0]?.sku || form.baseSku }}
              variantLinks={publishCardVariantLinks(publishLinkRows, card.connection.id)}
              categoryId={form.categoryId}
              categoryName={leafCategories.find(item => item.id === form.categoryId)?.name ?? ''}
              selected={selectedChannelIds.includes(card.connection.id)}
              settling={editorHydrating || (Boolean(form.categoryId) && requirements.isLoading) || (Boolean(editProductId && productToEdit.data) && !editorOpened)}
              productChecks={productChecks}
              selectedAttributes={publicationAttributeSelections}
              onSelect={() => updateChannel(card.connection.id)}
              onDeselect={() => setSelectedChannelIds(current => current.filter(id => id !== card.connection.id))}
              onBlockedChange={gaps => setBlockedPublishCards(current => (current[card.connection.id] ?? 0) === gaps ? current : { ...current, [card.connection.id]: gaps })}
              onCheckingChange={checking => noteChecking(card.connection.id, checking)}
              onFeedback={setFeedback}
              fixGap={gapFixes.fixOf}
            />) : <div className="publish-connections-empty">
              <strong>Aktif Bağlantı Bulunamadı</strong>
              <p>Yayınlama için önce Entegrasyonlar sayfasından aktif bir bağlantı oluşturun.</p>
              <Link to="/integrations">Entegrasyonları yönet <UiIcon name="arrowRight" /></Link>
            </div>
            }
          </div>
          {/* In the product list's window the bar is the window's own: the phone's dock is off the screen while a window is open. */}
          <StickyActionBar label="Yayınlama"
            className="publish-selection-footer"
            dock={!publishOnly}
            dockOpen={
            wizardStep === PUBLISH_STEP
          }
            info={
            {
              start: !selectedChannelIds.length ? <span className="rv-dock-chip is-warn"><UiIcon name="alert" size={14} />En Az Bir Platform Seçin</span>
                : locked && !submitting ? <span className="rv-dock-chip is-warn" role="status"><UiIcon name="alert" size={14} />{locked.short}</span> : undefined,
              end: selectedChannelIds.length ? `${selectedChannelIds.length} Platform Seçildi` : undefined
            }
          }
            lead={
            <>
              <div>
                <strong>{selectedChannelIds.length ? `${selectedChannelIds.length} platform seçildi` : 'Yayın platformu seçilmedi'}</strong>
                {!selectedChannelIds.length && <small>Yayınlanacak mağazaları kartların üstünden seçin.</small>}
              </div>
              {!selectedChannelIds.length && <span className="publish-selection-warning"><UiIcon name="alert" /> En az bir platform seçin</span>}
              {selectedChannelIds.length > 0 && locked && !submitting && <span className="publish-selection-warning" role="status"><UiIcon name="alert" /> {locked.text}</span>}
            </>
          }>
            <button data-write type="submit"
              form={editorFormId(publishOnly)}
              data-dock-primary
              disabled={
              submitting || Boolean(locked)
            }
              title={
              locked?.text
            }>
              {submitting ? (editProductId ? 'Yayınlanıyor…' : 'Ürün Oluşturuluyor…') : (editProductId ? 'Yayınla' : <><UiIcon name="sparkle" /> Ürünü Oluştur</>)}
            </button>
            {
              dockPhone && !publishOnly ? <button type="button"
                data-dock-step={
                editorStep(VARIANTS_STEP).label
              }
                data-dock-step-short={
                editorStep(VARIANTS_STEP).short
              }
                data-dock-step-back
                aria-label={
                editorStep(VARIANTS_STEP).back
              }
                onClick={
                () => setWizardStep(VARIANTS_STEP)
              }>
                <UiIcon name="arrowLeft" />
              </button> : null
            }
          </StickyActionBar>
        </div>
      </div>
    </section>
  </>
}
