// Kaydet, Ürünü Oluştur, Taslak, Yayınla and Platformlarda Güncelle: the product write and the steps after it.
// Owns: Kaydet awaits a running picture assignment save, names the seeded version in If-Match, marks the save in
// flight so a refetch meanwhile is no refill, and asks for the reseed after its own refetch. The steps themselves are
// separate (WEB-SAYFALAR-10): the product write (submit-product-payload.ts), the pictures (submit-media-step.ts), the
// stock (submit-stock-step.ts), the marketplace prices (submit-offer-writes.ts) and the sends (editor-marketplace-sends.ts).
import { useRef, useState, type FormEvent } from 'react'
import { editorFormId } from './editor-gap-target'
import { priceJumps } from '../price-jump'
import { editorPriceChanges } from './editor-price-jumps'
import { ApiRequestError } from '../../../shared/api'
import { appendNotification, productNotificationSubject, settledSendJobs, type NotificationContext } from '../../../shared/notifications'
import { followJobOutcomes, outcomeTarget, type FollowedJob } from '../../../shared/job-outcome'
import { isRunningNote, listInCalisanlar, recordsJobOutcome } from '../../../shared/job-outcome-notice'
import type { useOperationFeedbackToasts } from '../operation-feedback-toast'
import { isVariantDeleteRefusal, restoreRemovedVariantRows, VARIANT_DELETE_REFUSED_HINT } from '../variant-row-removal'
import { mediaFilesLeftAfterFailedSave, newColourPictureHint } from './product-media-save'
import { outgoingPictureCount } from './variant-media-options'
import { keepPendingCreateMedia, pendingVariantMediaRefs } from './pending-create-media'
import { withLatestVariantLinks } from './publish-card-variants'
import { requiredEditorFieldLabels } from './required-fields'
import { canSaveAsDraft, draftMissingSummary, isDraftStatus, variantCodeRulesStopSave } from '../product-draft'
import { editorFieldErrors, editorOpeningStock, rekeySavedVariantRows, variantCodeConflictsFrom } from '../product-editor-state'
import { chosenGapSkipped, productPublicationTargets, productSaveFeedback, type MarketplacePublishOutcome, type MarketplaceUpdateOutcome, type ProductSaveFeedback } from '../product-publication-submit'
import { Product, isColorOptionName } from '../shared'
import { queryKeys } from '../../../shared/api/query-keys'
import { VariantDraft } from './editor-types'
import { productSaveToastKey, PLACEHOLDER_KEPT_MESSAGE, publishPlatformName } from './editor-helpers'
import { readSubmitIntent } from './submit-intent'
import { EMPTY_VAT_HINT, deliveryDaysIssue, requiredFieldsOutcome } from './validate-editor'
import { buildCreatePayload, buildGlobalAttributes, buildUpdatePayload, optionRequirementsForSubmit, placeholderIdsToDelete, saveProductCreate, saveProductUpdate, savedProductFields, type ProductPayloadInput } from './submit-product-payload'
import { mediaStepParts, newMediaStepProgress, rowsBySku, runMediaStep, skuKey } from './submit-media-step'
import { runStockStep } from './submit-stock-step'
import { connectionsKeepingTypedPrice, connectionsWithWrittenOffers, DRAFT_KEEPS_NO_OWN_PRICE, offerConnectionIdsFor, offerWriteFailureWarnings, runOfferWrites, runPanelFollowChoiceWrites } from './submit-offer-writes'
import { typedOwnPriceConnectionIds, updateKeepsOwnPriceText } from './submit-offer-writes'
import { keptChannelPricingDrafts } from './marketplace-channel-pricing'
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
import type { VariantActionsResult } from './use-variant-actions'
import type { VariantCodeActionsResult } from './use-variant-code-actions'
import type { EditorMediaActionsResult } from './use-editor-media-actions'
import type { PlatformUpdateResult } from './use-platform-update'
import type { ChannelPricingResult } from './use-channel-pricing'
import type { EditorChecksResult } from './use-editor-checks'
import { sendToMarketplaces } from './editor-marketplace-sends'
import { refusalFixAction } from '../category-fields-fix'
import { PUBLISH_STEP } from './editor-steps'
import { submitHeld } from './readiness-checking'
import { messageOf } from '../../../shared/message-of'

export function useEditorSubmit(c: EditorProps & EditorStateResult & EditorMediaPointerResult & EditorDirtyStateResult & VariantCodeMenusResult & EditorDataResult & EditorSeedResult & VariantRowDragResult & VariantMediaAutoSaveResult & EditorViewResult & AttributeActionsResult & VariantActionsResult & VariantCodeActionsResult & EditorMediaActionsResult & PlatformUpdateResult & ChannelPricingResult & EditorChecksResult) {
  const { editProductId, publishOnly, client, navigate, setError, setNotice, operationToasts, setFeedback, setSubmitting, calculateDesi, form, attributeSelections, attributeTextValues, variantAttributeIds, setVariantRows, selectedChannelIds, blockedPublishCards, checkingPublishCards, channelPricing, variantChannelPricing, setVariantChannelPricing, wizardStep, setWizardStep, pendingPlatformUpdate, mediaFiles, setMediaFiles, pendingFamilyMediaRemovals, setPendingFamilyMediaRemovals, familyMediaOrderDirty, setFamilyMediaOrderDirty, sizeChartUrl, initialSizeChartUrl, sizeChartBeforeFamilyRemoval, chartKey, outgoingByRow, sharedGalleryRows, removedVariantIds, setRemovedVariantIds, removedVariantRows, setRemovedVariantRows, replacedPlaceholderIds, setReplacedPlaceholderIds, requestBaseline, webColorAutoEnabled, manualWebColorValueId, setStaleProductVersion, allowReseedUntil, editorSaveInFlight, seededProduct, setProductAtSave, setVariantCodeConflicts, mediaFilesKeptOnReseed, channelPricingKeptOnReseed, initialCustomChannelIds, setFieldErrors, productCreateKey, leavingAfterSave, initialEditModelCode, initialEditVariantMediaRefs, showFeedback, mediaAutoSave, editorDirty, productToEdit, connections, requirements, fallbackListPrice, fallbackSalePrice, missingRequiredFields, desi, mediaUrls, mappedRequirements, webColorRequirement, setReseedRequest, draftCodeSaveBlock, codeRuleSaveBlock, modelCodeHolder, blockedByVariantCodeRules, draftMediaKeys, pendingRemovalMediaKeys, mediaStrip, trendyolMixedColours, channelPriceDraft, channelPriceEdited, rowsForSubmit, validate, draftBlockingIssues, stopOnRequiredFields, vatRateIssue, blockedByVariantPictures, publishTakesVariantPictures } = c
  // The price-jump confirmation (price-jump.ts; owner's safeguard of 23 Nov 2026): a save that would put a price below half
  // or above three times what the variant had waits for Onayla ve Kaydet, then runs as it was pressed.
  const [priceJumpConfirm, setPriceJumpConfirm] = useState<{ lines: string[]; submitter: HTMLElement | null; platformUpdate: typeof pendingPlatformUpdate.current } | null>(null)
  const priceJumpConfirmed = useRef(false)
  function confirmPriceJump() {
    const pending = priceJumpConfirm
    setPriceJumpConfirm(null)
    const formElement = document.getElementById(editorFormId(c.publishOnly))
    if (!pending || !(formElement instanceof HTMLFormElement)) return
    priceJumpConfirmed.current = true
    pendingPlatformUpdate.current = pending.platformUpdate
    const button = pending.submitter instanceof HTMLButtonElement && pending.submitter.type === 'submit' && pending.submitter.form === formElement ? pending.submitter : undefined
    formElement.requestSubmit(button)
  }
  const cancelPriceJump = () => setPriceJumpConfirm(null)
  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    // One save at a time: a second submit before the first one's state is drawn (a double click, Enter twice) sent the card
    // again; an edit went as a second PATCH (its 412 was retried on the latest version), a new card as a second POST
    // (write-flow review, 20 Dec 2026). The first save marks itself below before its first await.
    if (editorSaveInFlight.current) return
    const platformUpdate = pendingPlatformUpdate.current
    pendingPlatformUpdate.current = null
    const submitter = (event.nativeEvent as SubmitEvent).submitter
    const intent = readSubmitIntent(submitter, new FormData(event.currentTarget).get('intent'))
    // Taslak Olarak Kaydet (product-draft.ts): saves the card as it is, on a new card or a draft only, and sends nothing.
    const explicitDraft = !platformUpdate && intent.draft && canSaveAsDraft(Boolean(editProductId), productToEdit.data?.status)
    const editingDraft = Boolean(editProductId) && isDraftStatus(productToEdit.data?.status)
    // Required fields (required-fields.ts; owner, 10 Nov 2026). With one empty, Kaydet / Ürünü Oluştur on a new card or a
    // draft keeps the card as a draft (never sent; the toast names what is missing); publishing, Yayınlamaya Devam Et and
    // a platform update stop with each field framed red. A card on sale or closed is not turned into a draft (the server
    // moves the whole colour family with a status change): its save stops the same way until the fields are filled.
    const plainSave = !platformUpdate && !explicitDraft && (intent.save || (!editProductId && intent.create))
    const { missing: missingRequired, autoDraft, stop } = requiredFieldsOutcome(missingRequiredFields, { explicitDraft, plainSave, draftAllowed: canSaveAsDraft(Boolean(editProductId), productToEdit.data?.status) })
    if (stop) { stopOnRequiredFields(missingRequired, Boolean(editProductId) && !editingDraft && plainSave); return }
    const saveDraft = explicitDraft || autoDraft
    const saveAndStay = saveDraft || intent.save
    const createOnly = !editProductId && !saveDraft && intent.create
    // A draft's normal Kaydet puts it on sale, so it is checked as a new card is.
    const requireCompleteCatalog = !saveDraft && (!editProductId || !saveAndStay || editingDraft)
    // An empty required category attribute stops a new card, a draft going on sale and Yayınla; a card already out of draft saves
    // and updates its marketplaces without it, and is told (owner, 23 Dec 2026; the server holds back what needs it).
    const requireAttributes = requireCompleteCatalog && (!platformUpdate || !editProductId || editingDraft)
    // A draft may keep red codes; every other save waits until they are fixed.
    if ((variantCodeRulesStopSave(saveDraft, codeRuleSaveBlock) || draftCodeSaveBlock) && blockedByVariantCodeRules()) return
    // Özel Fiyat on without its amount is a half-made choice: a save waits for it (owner, 23 Dec 2026). A draft keeps neither.
    if (!saveDraft && c.blockedByOwnPriceAmount()) return
    // A model code belongs to one product: a new card (a draft too) may not take one the catalog already holds.
    if (!editProductId && modelCodeHolder) {
      setFieldErrors(current => ({ ...current, modelCode: modelCodeHolder.message }))
      if (!publishOnly) setWizardStep(1)
      showFeedback('Model Kodu Kullanılıyor', modelCodeHolder.message, 'error')
      return
    }
    // KDV Oranı is required on every card: a new one, a draft going on sale and Yayınla stop here, on the step where the
    // field is, with its message under it. A draft, and a card already out of draft that only saves or updates its stores,
    // go on without it and say so (owner, 24 Dec 2026).
    const savesWithoutVat = saveDraft || (Boolean(editProductId) && !editingDraft && !form.vatRate.trim() && (saveAndStay || Boolean(platformUpdate)))
    if (vatRateIssue && !savesWithoutVat) {
      setFieldErrors(current => ({ ...current, vatRate: vatRateIssue }))
      if (!publishOnly) setWizardStep(1)
      setError(new Error(vatRateIssue)); setNotice(vatRateIssue)
      showFeedback('Zorunlu Alan Eksik', vatRateIssue, 'error')
      return
    }
    if (wizardStep !== PUBLISH_STEP && !saveAndStay && !createOnly && !platformUpdate) {
      if (!(publishTakesVariantPictures && blockedByVariantPictures())) setWizardStep(PUBLISH_STEP)
      return
    }
    const publishing = !saveAndStay && !createOnly && !platformUpdate && selectedChannelIds.length > 0
    // A chosen store's check still awaited holds the send, however the submit came: Yayınla is closed then, but Onayla ve Kaydet of the
    // price confirmation submits too, and a check may have started while that window was open.
    const waiting = publishing ? submitHeld(selectedChannelIds.map(id => checkingPublishCards[id])) : null
    if (waiting) { priceJumpConfirmed.current = false; showFeedback('Yayın Kontrolü Bitmedi', waiting, 'error'); return }
    if (editProductId && !saveDraft && !priceJumpConfirmed.current) {
      const jumps = priceJumps(editorPriceChanges({ rows: c.variantRows, saved: productToEdit.data, channelPricing, variantChannelPricing, channelPriceDraft, channelPriceEdited }))
      if (jumps.lines.length) { setPriceJumpConfirm({ lines: jumps.lines, submitter: submitter instanceof HTMLElement ? submitter : null, platformUpdate }); return }
    }
    priceJumpConfirmed.current = false
    // Whether the product itself had edits to write: the result says "Ürün bilgileri kaydedildi" only then.
    const productChangedAtSubmit = editorDirty
    // The pending toast names what this press does: publishing (Yayınla), updating the stores, or only saving.
    const storeCount = `${selectedChannelIds.length} platforma`
    const [pendingTitle, pendingMessage] = saveDraft
      ? ['Taslak Kaydediliyor', 'Ürün taslak olarak kaydediliyor…']
      : platformUpdate
      ? ['Platformlar Güncelleniyor', 'Ürün kaydediliyor ve seçili mağazalarda güncelleniyor…']
      : publishing
        ? editProductId
          ? ['Ürün Yayınlanıyor', productChangedAtSubmit ? `Ürün kaydediliyor ve ${storeCount} gönderiliyor…` : `Ürün ${storeCount} gönderiliyor…`]
          : ['Ürün Oluşturuluyor', `Ürün oluşturuluyor ve ${storeCount} gönderiliyor…`]
        : editProductId ? ['Ürün Kaydediliyor', 'Ürün değişiklikleri kaydediliyor…'] : ['Ürün Oluşturuluyor', 'Ürün oluşturuluyor…']
    setError(undefined); setFieldErrors({}); setNotice(''); showFeedback(pendingTitle, pendingMessage, 'info', { persistent: true, key: productSaveToastKey }); setSubmitting(true); editorSaveInFlight.current = true; setProductAtSave(seededProduct.current ?? productToEdit.data ?? null); let productCreated: Product | undefined; let mediaStep = false
    // What the media step got done (pending-create-media.ts): a create that stops after the product exists hands the
    // rest to the product's page.
    const mediaProgress = newMediaStepProgress()
    const { uploadedMediaFileIds, storedUrlByFileId, writtenVariantMediaIds } = mediaProgress
    let submittedRows: VariantDraft[] = []
    // The marketplaces whose Özel Fiyat switch is as the editor opened it: their variants keep their own stored choice (O1). Read with the
    // switches this press sends, before anything is awaited: a later reading could belong to newer switches.
    const customBefore = new Set(initialCustomChannelIds.current)
    try {
      // A picture assignment still being saved on its own goes first (WEB-SAYFALAR-9): the save then starts from the
      // product it left, instead of racing it.
      if (mediaAutoSave.current) await mediaAutoSave.current
      let submitRequirements = requirements.data ?? []
      if (form.categoryId && !requirements.data) {
        const loadedRequirements = await requirements.refetch()
        if (loadedRequirements.isError || !loadedRequirements.data) throw new Error('Kategori özellikleri alınamadı. Güvenli kayıt için kategori eşleştirmesini kontrol edip tekrar deneyin.')
        submitRequirements = loadedRequirements.data
      }
      const optionRequirements = optionRequirementsForSubmit(submitRequirements)
      if (requireCompleteCatalog && form.categoryId && requirements.isError && !requirements.data) throw new Error('Kategori özellikleri alınamadı. Önce kategori eşleştirmesini kontrol edin.')
      // A draft is stopped only by values the server refuses (clashing codes, malformed prices or image links); what
      // the normal save would ask for comes back as the list of what to complete before the card goes on sale.
      let draftMissing = '', emptyAttributesHint: string | undefined
      let rows: VariantDraft[]
      if (saveDraft) {
        try { validate(rowsForSubmit(true), true, true) } catch (reason) { draftMissing = messageOf(reason, '') }
        // Empty delivery days are saved as 1, so they are not among what is still missing.
        if (!form.deliveryDays.trim()) draftMissing = draftMissing.replace(deliveryDaysIssue, '').trim()
        if (vatRateIssue) draftMissing = `${vatRateIssue} ${draftMissing}`.trim()
        rows = rowsForSubmit(false)
        const blocking = draftBlockingIssues(rows)
        if (blocking.length) throw new Error(blocking.join(' '))
      } else {
        rows = rowsForSubmit(requireCompleteCatalog)
        emptyAttributesHint = validate(rows, requireCompleteCatalog, !createOnly, requireAttributes, platformUpdate)
      }
      submittedRows = rows
      // Do not overwrite existing assignments while a newly selected category's requirements are still loading (or
      // failed). The edit form may be saved without optional mapping data.
      const payloadInput: ProductPayloadInput = {
        form,
        saved: savedProductFields(form, saveDraft, vatRateIssue, new Date()),
        fallbackListPrice,
        fallbackSalePrice,
        webColor: { autoEnabled: webColorAutoEnabled, manualValueId: manualWebColorValueId },
        globalAttributes: buildGlobalAttributes({ requirements: mappedRequirements, webColorRequirement, variantAttributeIds, attributeSelections, attributeTextValues }),
        rows,
        variant: { form, calculateDesi, calculatedDesi: desi, optionRequirements }
      }
      // The product the form was filled from (WEB-SAYFALAR-1): its version, variants, model codes and desi are what this
      // save is made against; a newer refetch held back by the stale banner is not.
      const loadedProduct = editProductId ? seededProduct.current ?? productToEdit.data : undefined
      const existingVariantIds = new Set(loadedProduct?.variants.map(variant => variant.id) ?? [])
      const placeholderIds = placeholderIdsToDelete(replacedPlaceholderIds, loadedProduct, rows, removedVariantIds)
      let product: Product
      let productVersionRetryUsed = false
      if (loadedProduct) {
        const payload = buildUpdatePayload({ ...payloadInput, persistAttributes: Boolean(form.categoryId && requirements.isSuccess), removedVariantIds, placeholderIdsToDelete: placeholderIds, initialModelCode: initialEditModelCode.current }, loadedProduct)
        const written = await saveProductUpdate(loadedProduct, payload)
        product = written.product
        productVersionRetryUsed = written.versionRetried
      } else {
        product = await saveProductCreate(productCreateKey, buildCreatePayload(payloadInput))
      }
      productCreated = product; const completed: string[] = []; const warnings: string[] = []; const hints: string[] = [] // hints: a save that did what was asked, the toast is a warning
      if (emptyAttributesHint) hints.push(emptyAttributesHint)
      if (vatRateIssue && !saveDraft) hints.push(EMPTY_VAT_HINT)
      if (placeholderIds.some(id => product.variants.some(variant => variant.id === id))) warnings.push(PLACEHOLDER_KEPT_MESSAGE)
      const publications: MarketplacePublishOutcome[] = []
      const publicationErrors: Array<{ platformName: string; message: string }> = []
      const updates: MarketplaceUpdateOutcome[] = []
      // The jobs this press started, followed until they say how they ended (aktarıldı / aktarılamadı, with the reason).
      const followedJobs: FollowedJob[] = []
      // The steps after the product (media, stock, channel prices, publication) can take a while; the progress toast names them.
      if (!editProductId) showFeedback('Ürün Oluşturuldu', 'Ürün oluşturuldu; görseller, stok ve fiyatlar kaydediliyor…', 'info', { persistent: true, key: productSaveToastKey })
      const progressTitle = editProductId ? pendingTitle : 'Ürün Oluşturuldu'
      const showProgress = (message: string) => showFeedback(progressTitle, message, 'info', { persistent: true, key: productSaveToastKey })
      // O8: from here the card is saved; a picture step that fails says so, the card's data stays saved.
      mediaStep = true
      const mediaResult = await runMediaStep({
        editing: Boolean(editProductId),
        product,
        rows,
        title: form.title,
        mediaUrls,
        mediaFiles,
        mediaStrip,
        draftMediaKeys,
        pendingRemovalMediaKeys,
        pendingFamilyMediaRemovals,
        familyMediaOrderDirty,
        chartKey,
        sizeChartUrl,
        initialSizeChartUrl: initialSizeChartUrl.current,
        initialVariantMediaRefs: initialEditVariantMediaRefs.current,
        showProgress,
        onFamilyRemovalsWritten: () => { setPendingFamilyMediaRemovals([]); sizeChartBeforeFamilyRemoval.current = null },
        onFamilyOrderWritten: () => setFamilyMediaOrderDirty(false)
      }, mediaProgress)
      const sizeChartChanged = sizeChartUrl !== initialSizeChartUrl.current
      const mediaParts = mediaStepParts({ editing: Boolean(editProductId), sizeChartChanged, sizeChartUrl, mediaUrlCount: mediaUrls.length, mediaFileCount: mediaFiles.length }, mediaResult)
      if (editProductId && sizeChartChanged) initialSizeChartUrl.current = sizeChartUrl
      completed.push(...mediaParts.chart)
      mediaStep = false
      if (editProductId) {
        const unpicturedHint = newColourPictureHint(rows, new Set((productToEdit.data?.variants ?? []).map(variant => variant.id)), isColorOptionName, key => ({ pictures: outgoingPictureCount(outgoingByRow.get(key), chartKey), shared: sharedGalleryRows.get(key) }))
        if (unpicturedHint) hints.push(unpicturedHint)
      }
      completed.push(...mediaParts.rest)
      // A draft is never sent: no channel price is written for it and nothing is published. A marketplace whose card
      // shows a required gap is never sent either (its toggle goes off with the gap; this holds if one slipped through).
      const gapCards = platformUpdate ? {} : blockedPublishCards
      const targetConnectionIds = createOnly || saveDraft ? [] : platformUpdate?.connectionIds ?? selectedChannelIds.filter(id => !gapCards[id])
      const connectionItems = connections.data?.items ?? []
      // Said again by name when the send reaches Trendyol (one picture list per colour content); nothing is changed silently.
      if (trendyolMixedColours.length && targetConnectionIds.some(id => connections.data?.items.find(connection => connection.id === id)?.platformCode === 'TRENDYOL'))
        hints.push(`Trendyol: ${trendyolMixedColours.join(', ')} bedenleri farklı görsellerle atanmış; Trendyol bir rengin bedenlerini tek görsel listesiyle tutar, bu renklerin güncellemesi reddedilebilir.`)
      const stockResult = await runStockStep(rows, product.variants)
      if (stockResult.warning) warnings.push(stockResult.warning)
      const connectionPlatformName = (connectionId: string) => publishPlatformName(connections.data?.items.find(item => item.id === connectionId)?.platformCode ?? 'Pazaryeri')
      const sentOfferIds = offerConnectionIdsFor(platformUpdate, targetConnectionIds, connectionItems)
      const typedPriceIds = typedOwnPriceConnectionIds({ connections: connectionItems, channelPricing, variantChannelPricing, channelPriceEdited })
      const unsentTypedIds = saveDraft ? typedPriceIds : typedPriceIds.filter(id => !sentOfferIds.includes(id))
      const typedOnly = new Set(saveDraft || platformUpdate ? [] : unsentTypedIds)
      if (saveDraft && (unsentTypedIds.length || Object.keys(channelPricing).some(id => !customBefore.has(id)))) hints.push(DRAFT_KEEPS_NO_OWN_PRICE)
      else if (unsentTypedIds.length && !typedOnly.size) hints.push(updateKeepsOwnPriceText(unsentTypedIds.map(connectionPlatformName)))
      // The Özel Fiyat choice goes with its price: a save that writes no price to a marketplace does not switch it on there.
      const unwritten = new Set(saveDraft || platformUpdate ? connectionItems.map(item => item.id).filter(id => saveDraft || !sentOfferIds.includes(id)) : [])
      if (editProductId) {

        initialCustomChannelIds.current = await runPanelFollowChoiceWrites({ connections: connectionItems, channelPricing, initialCustomChannelIds: customBefore, rows, unwritten })
      }
      const choiceUntouched = (connectionId: string) => customBefore.has(connectionId) === (connectionId in channelPricing)
      const { unpricedWarning, failures: offerFailures } = await runOfferWrites({ product, rows, connectionIds: [...sentOfferIds, ...typedOnly], typedOnly, connections: connectionItems, form, platformUpdate, channelPricing, variantChannelPricing, channelPriceDraft, channelPriceEdited, choiceUntouched, connectionPlatformName, showProgress })
      if (unpricedWarning) warnings.push(unpricedWarning)
      // A marketplace whose price was refused is not sent and is named; its Özel Fiyat card keeps what was typed (A-6).
      const priceWarnings = offerWriteFailureWarnings(offerFailures, connectionPlatformName, typedOnly)
      const unwrittenPriceIds = [...connectionsKeepingTypedPrice(offerFailures), ...(typedOnly.size ? [] : unsentTypedIds)]
      channelPricingKeptOnReseed.current = editProductId ? keptChannelPricingDrafts(channelPricing, unwrittenPriceIds) : null
      // A variant price written is the offer's now; kept, a later Kaydet would write it over a price saved meanwhile.
      setVariantChannelPricing(current => Object.fromEntries(Object.entries(current).filter(([key]) => unwrittenPriceIds.some(id => key.endsWith(`:${id}`)))))
      if (typedOnly.size && !offerFailures.some(failure => typedOnly.has(failure.connectionId))) completed.push('pazaryeri özel fiyatları')
      // An edit names the stock only when a changed stock was written; a new product names the stock it opened with.
      if (stockResult.saved.length > 0 || rows.some(row => !existingVariantIds.has(row.key) && editorOpeningStock(row.stock) > 0)) completed.push('stok')
      // A new product's channel prices are named as saved only when every one was written (A-6).
      if (!editProductId && targetConnectionIds.length && !offerFailures.length) completed.push('kanal fiyatları')
      const publicationConnectionIds = connectionsWithWrittenOffers(productPublicationTargets(saveAndStay, targetConnectionIds), offerFailures)
      // A card already matched there is not sent again: its links are read from the latest product (a status check or a
      // store lookup since the form was filled), then from the saved product when it carries them.
      const linkRowsBySku = new Map(withLatestVariantLinks(withLatestVariantLinks(rows, productToEdit.data?.variants), product.variants).map(row => [skuKey(row.sku), row]))
      await sendToMarketplaces({ publicationConnectionIds, connectionPlatformName, platformUpdate, showFeedback, updates, connections, product, productToEdit, linkRowsBySku, followedJobs, form, client, publications, publicationErrors })
      const draftMissingItems = draftMissingSummary(draftMissing)
      const keptDraftBy = missingRequired.filter(field => field !== 'deliveryDays').map(field => requiredEditorFieldLabels[field])
      const result: ProductSaveFeedback = saveDraft
        ? {
            title: warnings.length ? 'Taslak Kısmen Kaydedildi' : 'Taslak Kaydedildi',
            kind: warnings.length ? 'error' : hints.length ? 'warning' : 'success',
            persistent: autoDraft || draftMissingItems.count > 0 || warnings.length > 0 || hints.length > 0,
            lines: [
              'Ürün taslak olarak kaydedildi; pazaryerlerine gönderilmez ve stok sayımlarına girmez.',
              ...(autoDraft && keptDraftBy.length ? [`Zorunlu alanlar boş olduğu için taslak kaldı: ${keptDraftBy.join(', ')}.`] : []),
              ...warnings, ...hints, ...(form.deliveryDays.trim() ? [] : [`Teslimat Süresi boştu; 1 gün olarak kaydedildi.${autoDraft && !keptDraftBy.length ? ' Ürün bu yüzden taslak kaldı; süre doğruysa satışa açabilirsiniz.' : ''}`]),
              ...(draftMissingItems.count ? [`Satışa açmadan önce tamamlanacak ${draftMissingItems.count} eksik: ${draftMissingItems.lines.join(' ')}`] : [])
            ]
          }
        : productSaveFeedback({
            created: !editProductId,
            productChanged: productChangedAtSubmit,
            savedParts: completed,
            versionRetried: productVersionRetryUsed,
            saveWarnings: warnings, priceWarnings, saveHints: hints,
            publishRequested: !saveAndStay && !createOnly,
            publications,
            publicationErrors,
            gapSkipped: chosenGapSkipped(connections.data?.items ?? [], selectedChannelIds, gapCards, connection => connectionPlatformName(connection.id)),
            updates: platformUpdate ? updates : undefined,
            priceRefused: [...new Set(offerFailures.map(failure => connectionPlatformName(failure.connectionId)))]
          })
      const message = result.lines.join(' ')
      setRemovedVariantIds([]); setRemovedVariantRows([]); setReplacedPlaceholderIds([])
      if (editProductId) setVariantRows(current => rekeySavedVariantRows(current, product.variants))
      setVariantCodeConflicts({})
      mediaFilesKeptOnReseed.current = null
      setNotice(createOnly ? 'Ürün oluşturuldu. Ürün sayfası açılıyor.' : message)
      // The saved form is the new clean state; the refetch below may refill it from the server.
      allowReseedUntil.current = Date.now() + 10_000
      c.savedPricesAtFill.current = null
      requestBaseline()
      await client.invalidateQueries({ queryKey: queryKeys.products() })
      if (editProductId) {
        await client.invalidateQueries({ queryKey: queryKeys.product(editProductId) })
        await productToEdit.refetch()
        editorSaveInFlight.current = false
        // The uploaded files leave the queue in the same render as the refill that shows their stored copies (and the
        // strip goes back to the latest product then): dropped before the refetch, the strip stood half empty
        // meanwhile. Gone from the queue, the next Kaydet does not send them again even if the refill is held back.
        setMediaFiles(current => mediaFilesLeftAfterFailedSave(current, uploadedMediaFileIds))
        setProductAtSave(null)
        setReseedRequest(value => value + 1)
      }
      // A new product's files stay on "Yeni Ürün Ekle" until it moves to the product's own page (a new editor that
      // shows the stored copies), so its strip never stands empty meanwhile.
      // One line per marketplace; a refused marketplace stays on screen until it is closed, so it is not lost among
      // later toasts.

      if (createOnly) operationToasts.dismiss(productSaveToastKey)
      // A "sending" toast with no job to follow (the server named none) does not spin forever.
      else setFeedback({ message, kind: result.kind, ...refusalFixAction(publications, navigate), persistent: result.persistent && (result.title !== 'Aktarım Başladı' || followedJobs.length > 0), title: result.title, lines: result.lines, report: result.report, durationMs: result.durationMs, key: productSaveToastKey, record: result.record, context: productCreated ? { subject: productNotificationSubject({ id: productCreated.id, name: form.title, modelCode: form.modelCode }) } : undefined })
      // "Aktarım Başladı" turns into how the jobs ended; a toast that names what did not go (or a hint) keeps its place and the
      // result comes below it. The result also goes to the notification center, so it is not lost if the page is left.
      if (followedJobs.length && !createOnly) {
        const resultKey = result.kind === 'error' || result.kind === 'warning' || hints.length > 0 ? `${productSaveToastKey}-result` : productSaveToastKey
        const subject = productNotificationSubject({ id: product.id, name: form.title, modelCode: form.modelCode })
        const operation = platformUpdate ? 'Platformlarda Güncelle' : 'Yayınla'
        followSaveSends(followedJobs, operationToasts, resultKey, { subject, operation, jobId: followedJobs.length === 1 ? followedJobs[0].jobId : undefined })
      }
      // A new product or a copy opens on its own page once created, whichever button saved it: there it saves as an
      // edit and its publication progress shows. A publish opens the publication step; the copy source is dropped.
      if (productCreated && !editProductId) {
        // The save toast of a publish already went to the history; a bare create (its toast closed) is recorded here.
        if (createOnly) appendNotification({ title: 'Ürün Oluşturuldu', message: 'Ürün kataloğa eklendi.', kind: 'success', subject: productNotificationSubject({ id: productCreated.id, name: form.title, modelCode: form.modelCode }) })
        leavingAfterSave.current = true
        navigate(`/products/${productCreated.id}`, { replace: true, state: createOnly || saveDraft ? null : { wizardStep: 'publish' } })
      }
    } catch (reason) {
      // The server refused a variant delete (order or stock history, a pending job): the whole save was refused, so the
      // removed rows go back into the table and nothing waits to be deleted.
      const variantDeleteRefused = !productCreated && isVariantDeleteRefusal(reason)
      if (variantDeleteRefused) {
        const refusedRows = removedVariantRows
        setVariantRows(current => restoreRemovedVariantRows(current, refusedRows))
        setRemovedVariantIds([]); setRemovedVariantRows([])
      }
      const reasonMessage = messageOf(reason, 'Kayıt tamamlanamadı.')
      const message = variantDeleteRefused ? `${reasonMessage} ${VARIANT_DELETE_REFUSED_HINT}` : reasonMessage
      const feedbackMessage = productCreated ? mediaStep ? `Ürün bilgileri kaydedildi ancak görseller kaydedilemedi: ${message} Görselleri kontrol edip Kaydet'e yeniden basın.` : `Ürün kaydedildi ancak sonraki işlem tamamlanamadı: ${message}` : message
      setError(reason); setNotice(feedbackMessage)
      setFeedback({ message: feedbackMessage, kind: 'error', persistent: true, title: productCreated ? 'İşlem Yarım Kaldı' : editProductId ? 'Ürün Kaydedilemedi' : 'Ürün Oluşturulamadı', key: productSaveToastKey, context: productCreated ? { subject: productNotificationSubject({ id: productCreated.id, name: form.title, modelCode: form.modelCode }) } : undefined })
      if (!productCreated) { setFieldErrors(editorFieldErrors(reason)); setVariantCodeConflicts(variantCodeConflictsFrom(reason)) }
      // WEB-SAYFALAR-2: another colour card of the model changed while this form was open and nothing was saved; the
      // stale banner offers to reload the model, the unsaved edits stay until then.
      if (!productCreated && reason instanceof ApiRequestError && reason.code === 'FAMILY_CHANGED')
        setStaleProductVersion(seededProduct.current?.version ?? productToEdit.data?.version ?? 0)
      // The product itself was saved before a later step (media, a channel offer, the panel price choice) failed: its
      // new version is read again and the form may refill from it, so the next try does not take its own save for
      // another operation's change. Only the files this try uploaded leave the queue.
      if (productCreated && editProductId) {
        const keptFiles = mediaFilesLeftAfterFailedSave(mediaFiles, uploadedMediaFileIds)
        mediaFilesKeptOnReseed.current = keptFiles
        allowReseedUntil.current = Date.now() + 10_000
        await Promise.all([client.invalidateQueries({ queryKey: queryKeys.products() }), client.invalidateQueries({ queryKey: queryKeys.product(editProductId) })]).catch(() => undefined)
        await productToEdit.refetch().catch(() => undefined)
        editorSaveInFlight.current = false
        setMediaFiles(keptFiles)
        setProductAtSave(null)
        setReseedRequest(value => value + 1)
      }
      if (productCreated && !editProductId) {
        // The product's page is a new editor: the files not stored yet and each variant's images not written wait for
        // it, so it shows them as unsaved changes instead of losing them.
        const queuedFiles = mediaFilesLeftAfterFailedSave(mediaFiles, uploadedMediaFileIds)
        const queuedFileIds = new Set(queuedFiles.map(item => item.id))
        const submittedBySku = rowsBySku(submittedRows)
        keepPendingCreateMedia(productCreated.id, {
          files: queuedFiles,
          variantMediaRefs: Object.fromEntries(productCreated.variants.flatMap(variant => {
            const row = submittedBySku.get(skuKey(variant.sku))
            const refs = row && !writtenVariantMediaIds.has(variant.id) ? pendingVariantMediaRefs(row.mediaRefs, storedUrlByFileId, queuedFileIds) : []
            return refs.length ? [[variant.id, refs]] : []
          }))
        })
        leavingAfterSave.current = true
        navigate(`/products/${productCreated.id}`)
      }
    } finally { editorSaveInFlight.current = false; setProductAtSave(null); setSubmitting(false) }
  }

  return { submit, priceJumpConfirm, confirmPriceJump, cancelPriceJump }
}
export type EditorSubmitResult = ReturnType<typeof useEditorSubmit>

// The sends of a save, followed to their result (shared/job-outcome), which replaces "Aktarım Başladı" or, when that toast
// names a refusal or a field that stayed behind, comes below it (resultKey) and reaches the notification center too. Çalışanlar lists the sends from now on
// (its count goes up), so their "still running" note is not shown: the "Aktarım Başladı" toast closes at that moment instead
// of turning into it (owner, 19 Dec 2026).
function followSaveSends(jobs: FollowedJob[], toasts: ReturnType<typeof useOperationFeedbackToasts>, resultKey: string, context: NotificationContext) {
  listInCalisanlar(jobs)
  void followJobOutcomes(jobs, outcomeTarget(jobs), (outcome, interim) => {
    if (isRunningNote(outcome, interim)) {
      if (resultKey === productSaveToastKey) toasts.dismiss(productSaveToastKey)
      return
    }
    toasts.showDetached({
      title: outcome.title, message: outcome.lines.join(' '), lines: outcome.lines, report: outcome.report, kind: outcome.kind,
      persistent: outcome.kind === 'error', durationMs: interim ? 8000 : 6000, key: resultKey, record: interim ? false : recordsJobOutcome(outcome.kind, false, outcome.unconfirmed),
      // The final result names the sends it tells, so the server does not tell them a second time.
      context: { ...context, settledJobIds: settledSendJobs(jobs, !interim && outcome.settled) }
    })
  }, { report: true })
}
