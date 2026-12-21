using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class ProductJobService
{
    // Every create job that ends leaves its per-variant answer: a path that stops before the batch result (blocked,
    // manual review, expired window) records each sent variant from the card's state, with the job's reason, so the job
    // screen never falls back to "ran before it saved results" for a job that ran after they existed.
    internal async Task<JobExecutionResult> CreateProduct(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var result = await CreateProductCore(tenantId, connectionId, payloadJson, correlationId, cancellationToken);
        if (result.Kind != JobCompletionKind.Retry) await EnsureCreateJobVariantResults(tenantId, connectionId, payloadJson, result, cancellationToken);
        return result;
    }

    private async Task EnsureCreateJobVariantResults(Guid tenantId, Guid connectionId, string payloadJson, JobExecutionResult result, CancellationToken cancellationToken)
    {
        ProductPublicationJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<ProductPublicationJobPayload>(payloadJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return; }
        if (payload is null || payload.JobId == Guid.Empty || payload.ProfileId == Guid.Empty || string.IsNullOrWhiteSpace(payload.PayloadHash)) return;
        if (await db.JobVariantResults.AnyAsync(x => x.TenantId == tenantId && x.JobId == payload.JobId, cancellationToken)) return;
        var listings = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == payload.ProfileId).ToListAsync(cancellationToken);
        if (listings.Count == 0) return;
        var variantIds = listings.Select(x => x.VariantId).ToArray();
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var reason = JobVariantResultPolicy.Reason([result.ErrorSummary]);
        await RecordJobVariantResults(tenantId, payload.JobId, MarketplaceJobTypes.ProductCreate, listings, listings.ToDictionary(x => x.VariantId, _ => reason), cancellationToken, payload.PayloadHash, states);
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task<JobExecutionResult> CreateProductCore(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        ProductPublicationJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<ProductPublicationJobPayload>(payloadJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return JobExecutionResult.Blocked("PRODUCT_PUBLICATION_PAYLOAD_INVALID", "Ürün yayınlama işi payload sözleşmesini sağlamıyor."); }
        if (payload is null || payload.JobId == Guid.Empty || payload.ProductId == Guid.Empty || payload.ProfileId == Guid.Empty
            || string.IsNullOrWhiteSpace(payload.PayloadHash)
            || string.IsNullOrWhiteSpace(payload.PayloadJson)) return JobExecutionResult.Blocked("PRODUCT_PUBLICATION_PAYLOAD_INVALID",
            "Ürün yayınlama işi zorunlu alanları eksik.");

        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.JobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate, cancellationToken);
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.ProfileId && x.ProductId == payload.ProductId && x.ConnectionId == connectionId, cancellationToken);
        if (job is null || profile is null) return JobExecutionResult.Blocked("PRODUCT_PUBLICATION_STATE_MISSING", "Yayın işi veya yayın kaydı bulunamadı.");
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);

        if (string.Equals(payload.Phase, "SUBMIT", StringComparison.OrdinalIgnoreCase))
            return await SubmitProductCreate(tenantId, connectionId, correlationId, payload, job, profile, platformCode, cancellationToken);

        if (!string.Equals(payload.Phase, "POLL", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(payload.ExternalOperationId)
            || payload.SubmittedAt is null) return JobExecutionResult.Blocked("PRODUCT_PUBLICATION_PHASE_INVALID", "Yayın işi bilinmeyen bir fazda.");
        if (timeProvider.GetUtcNow() - payload.SubmittedAt.Value > TimeSpan.FromHours(4)) return await ExpiredBatchResult(tenantId, connectionId, profile, payload, platformCode, correlationId, cancellationToken);

        TrackRequest();
        var operationResult = await products.GetOperationAsync(Context(tenantId, connectionId, correlationId, $"{job.EffectIdempotencyKey}:poll"), payload.ExternalOperationId, cancellationToken);
        if (!operationResult.IsSuccess)
        {
            TrackResultFailure(operationResult.Error);
            var adapterResult = JobExecutionResult.FromAdapterError(operationResult.Error!);
            if (adapterResult.Kind == JobCompletionKind.Retry) return adapterResult;
            var status = adapterResult.Kind == JobCompletionKind.ManualReview ? "MANUAL_REVIEW" : "BLOCKED";
            return await MarkPublicationResult(tenantId, connectionId, profile, status, operationResult.Error!.Code, adapterResult, cancellationToken, payload.PayloadHash);
        }

        var operationStatus = operationResult.Value!;
        if (string.Equals(operationStatus.Status, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
        {
            profile.ActualStatus = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
                ? "IMPORT_IN_PROGRESS"
                : string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) ? "SHOPIFY_IN_PROGRESS" : "BATCH_IN_PROGRESS";
            profile.BumpVersion();
            await SetListingStatus(tenantId, connectionId, profile.Id, profile.ActualStatus, null, cancellationToken, payload.PayloadHash);
            await db.SaveChangesAsync(cancellationToken);
            var runningMessage = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
                ? "Hepsiburada ürün import işlemi sürüyor."
                : string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) ? "Shopify ürün yayın işlemi sürüyor."
                : string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase) ? "N11 ürün açma görevi işleniyor."
                    : string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase) ? "Pazarama ürün açma işlemi sürüyor."
                    : string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase) ? "PttAVM ürün gönderimi işleniyor."
                    : "Trendyol create batch işlemi sürüyor.";
            return JobExecutionResult.Retry("PRODUCT_BATCH_PENDING", runningMessage, TimeSpan.FromSeconds(15), payload.ExternalOperationId);
        }
        if (WholeBatchRejection(platformCode, operationStatus.Status) is { } refusal)
            return await MarkPublicationResult(tenantId, connectionId, profile, "CREATE_REJECTED", refusal.Code, JobExecutionResult.Blocked(refusal.Code, refusal.Summary, payload.ExternalOperationId), cancellationToken, payload.PayloadHash);
        if (!string.Equals(operationStatus.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase)) return await MarkPublicationResult(tenantId,
            connectionId, profile, "MANUAL_REVIEW", "PRODUCT_BATCH_STATUS_UNKNOWN",
            JobExecutionResult.ManualReview("PRODUCT_BATCH_STATUS_UNKNOWN", "Batch servisi tanınmayan bir durum döndürdü.",
                payload.ExternalOperationId),
            cancellationToken, payload.PayloadHash);

        return await SettleProductCreateBatch(tenantId, connectionId, correlationId, payload, job, profile, platformCode, operationStatus, cancellationToken);
    }

    // The SUBMIT phase: the write switches and gates, the family checks, then the send under the effect guard.
    private async Task<JobExecutionResult> SubmitProductCreate(Guid tenantId, Guid connectionId, string correlationId, ProductPublicationJobPayload payload,
        IntegrationJob job, ChannelListingProfile profile, string? platformCode, CancellationToken cancellationToken)
    {
        if (!await PublicationSubmitGate(tenantId, connectionId, await ExternalWriteMasterAllowedAsync(tenantId, connectionId, cancellationToken), cancellationToken)) return await MarkPublicationResult(tenantId,
            connectionId, profile, "BLOCKED", "EXTERNAL_WRITES_DISABLED",
            JobExecutionResult.Blocked("EXTERNAL_WRITES_DISABLED", "Dış yazma anahtarı kapalı; pazar yeri isteği gönderilmedi."),
            cancellationToken, payload.PayloadHash);
        if (PttAvmManualWritePolicy.Applies(platformCode) && !await PublicationSubmitGate(tenantId, connectionId, await PttAvmManualWritesAllowedAsync(tenantId, connectionId, cancellationToken), cancellationToken))
            return await MarkPublicationResult(tenantId, connectionId, profile, "BLOCKED", PttAvmManualWritePolicy.DisabledCode,
                JobExecutionResult.Blocked(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage), cancellationToken,
                payload.PayloadHash);
        if (string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
        {
            if (!await PublicationSubmitGate(tenantId, connectionId, string.Equals(configuration["Hepsiburada:AuthenticationMode"], "BASIC",
                StringComparison.OrdinalIgnoreCase), cancellationToken)) return await MarkPublicationResult(tenantId,
                connectionId, profile, "BLOCKED", "HEPSIBURADA_AUTHENTICATION_UNVERIFIED",
                JobExecutionResult.Blocked("HEPSIBURADA_AUTHENTICATION_UNVERIFIED",
                    "Hepsiburada auth biçimi doğrulanmadı; ürün aktarımı gönderilmedi."),
                cancellationToken, payload.PayloadHash);
            if (!await PublicationSubmitGate(tenantId, connectionId, await HasHepsiburadaPublicationEvidenceAsync(tenantId, connectionId,
                cancellationToken), cancellationToken, last: true)) return await MarkPublicationResult(tenantId,
                connectionId, profile, "BLOCKED", "HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED",
                JobExecutionResult.Blocked("HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED",
                    "Bu mağaza/ortamda doğrulanmış fiyat ve stok yazma kanıtı bulunamadı; bağlantıyı test edin. Ürün aktarımı gönderilmedi."),
                cancellationToken, payload.PayloadHash);
        }
        else if (!await PublicationSubmitGate(tenantId, connectionId, true, cancellationToken, last: true)) return await PublicationWritesOff(tenantId, connectionId, profile, payload, cancellationToken);
        // Pazarama shows a family's colours in the order it created them: the cards of one round go out one by one
        // in the panel's colour order, each after the earlier cards have their answer.
        if (string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase)
            && await PazaramaFamilyOrder.WaitAsync(db, tenantId, connectionId, job, payload, timeProvider.GetUtcNow(), cancellationToken) is { } familyOrderWait)
            return familyOrderWait;
        // A Shopify product carries the whole model family and productSet deletes the variants it is not sent, so a
        // job composed before the family's variants changed must not write its older variant list.
        if (string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase))
        {
            var current = await new ShopifyProductPublicationComposer(db, configuration).BuildAsync(tenantId, payload.ProductId, connectionId, cancellationToken);
            if (!current.Succeeded || !ShopifyProductPublicationComposer.SameVariantSkus(payload.PayloadJson, current.Value!.PayloadJson))
                return await MarkPublicationResult(tenantId, connectionId, profile, "BLOCKED", "PRODUCT_PUBLICATION_SUPERSEDED",
                    JobExecutionResult.Blocked("PRODUCT_PUBLICATION_SUPERSEDED",
                        "Model ailesinin varyantları bu yayın hazırlandıktan sonra değişti; eski liste Shopify'a gönderilmedi. Kartı yeniden yayınlayın."),
                    cancellationToken, payload.PayloadHash);
            // Every colour card's job carries the whole family product: the family is written and published once,
            // and a card whose family a sibling's job of the same round already sent reads its own SKUs from that send.
            if (await ShopifyFamilySend.CoveringSendAsync(db, tenantId, connectionId, job.Id, job.CreatedAt, payload, timeProvider.GetUtcNow(), cancellationToken) is { } familySend)
            {
                job.PayloadJson = JsonSerializer.Serialize(payload with { Phase = "POLL", ExternalOperationId = familySend.ExternalOperationId, SubmittedAt = familySend.SubmittedAt });
                job.PayloadHash = Hash(job.PayloadJson);
                profile.ActualStatus = "SHOPIFY_SUBMITTED";
                profile.LastRejectionCode = null;
                profile.BumpVersion();
                await SetListingStatus(tenantId, connectionId, profile.Id, profile.ActualStatus, null, cancellationToken, payload.PayloadHash);
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Retry("PRODUCT_BATCH_PENDING", "Model ailesi Shopify'a tek ürün olarak gönderildi; bu kartın sonucu aynı gönderimden okunuyor.", TimeSpan.FromSeconds(2), familySend.ExternalOperationId);
            }
        }
        // A PTT AVM model product carries the whole family too, and UpdateProductsV3 deletes the variants it is not sent.
        var isPttAvmFamily = string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase) && PttAvmProductPayloadRules.IsVariantPayload(payload.PayloadJson);
        if (isPttAvmFamily)
        {
            var current = await new PttAvmProductPublicationComposer(db, configuration).BuildAsync(tenantId, payload.ProductId, connectionId, cancellationToken);
            if (!current.Succeeded || !PttAvmProductPayloadRules.SameVariantBarcodes(payload.PayloadJson, current.Value!.PayloadJson))
                return await MarkPublicationResult(tenantId, connectionId, profile, "BLOCKED", "PRODUCT_PUBLICATION_SUPERSEDED",
                    JobExecutionResult.Blocked("PRODUCT_PUBLICATION_SUPERSEDED",
                        "Model ailesinin varyantları bu yayın hazırlandıktan sonra değişti; eski liste PttAVM'ye gönderilmedi. Kartı yeniden yayınlayın."),
                    cancellationToken, payload.PayloadHash);
            // Every colour card's job carries the whole family: the family goes out once, and a card whose family a
            // sibling's job already sent follows that send's tracking result instead of sending it again.
            if (await PttAvmFamilySend.CoveringSendAsync(db, tenantId, connectionId, job.Id, job.CreatedAt, payload.PayloadJson, timeProvider.GetUtcNow(), cancellationToken) is { } familySend)
            {
                job.PayloadJson = JsonSerializer.Serialize(payload with { Phase = "POLL", ExternalOperationId = familySend.ExternalOperationId, SubmittedAt = familySend.SubmittedAt });
                job.PayloadHash = Hash(job.PayloadJson);
                profile.ActualStatus = "BATCH_SUBMITTED";
                profile.LastRejectionCode = null;
                profile.BumpVersion();
                await SetListingStatus(tenantId, connectionId, profile.Id, profile.ActualStatus, null, cancellationToken, payload.PayloadHash);
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Retry("PRODUCT_BATCH_PENDING", "Model ailesi PttAVM'ye tek istekle gönderildi; bu kartın sonucu aynı gönderimden okunuyor.", TimeSpan.FromSeconds(15), familySend.ExternalOperationId);
            }
        }
        // A Shopify job whose earlier attempt wrote the product and stopped at its Online Store publication only
        // publishes it now: the product is never written or created again (ShopifyPublishOnlyFailure).
        var shopifyPublishOnlyResend = string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)
            && await ShopifyPublishOnlyFailure.EarlierAttemptWroteProductAsync(db, tenantId, job.Id, cancellationToken);
        // Any record stops the send (open, unresolved or done), except an open one a Shopify publish-only resend continues.
        var existingEffect = await effectGuard.FindAsync(tenantId, MarketplaceJobTypes.ProductCreate, job.EffectIdempotencyKey, cancellationToken);
        if (existingEffect is not null
            && !(shopifyPublishOnlyResend && existingEffect.CompletedAt is null)) return await MarkPublicationResult(tenantId, connectionId,
            profile, "MANUAL_REVIEW", "EXTERNAL_EFFECT_AMBIGUOUS",
            JobExecutionResult.ManualReview("EXTERNAL_EFFECT_AMBIGUOUS",
                "Önceki dış yazmanın sonucu kesinleştirilemedi; tekrar gönderim engellendi."),
            cancellationToken, payload.PayloadHash);
        var effect = existingEffect ?? effectGuard.New(tenantId, MarketplaceJobTypes.ProductCreate, job.EffectIdempotencyKey);
        var submitPayloadJson = shopifyPublishOnlyResend ? MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.MarkPublishOnly(payload.PayloadJson)
            : await SaleStatusScope.KeptSaleStateAsync(db, tenantId, connectionId, payload.ProductId, platformCode, payload.PayloadJson, cancellationToken);
        var send = await effectGuard.SendAsync(effect, () =>
        {
            TrackRequest();
            return products.CreateAsync(Context(tenantId, connectionId, correlationId, job.EffectIdempotencyKey), new ProductPublication(payload.ProductId, payload.PayloadHash, submitPayloadJson), cancellationToken);
        }, cancellationToken, saveBeforeSend: existingEffect is null);
        var submit = send.Result;
        if (!send.Accepted)
        {
            TrackResultFailure(submit.Error);
            var error = send.Error;
            // Shopify wrote the product and only its Online Store publication failed: the outcome is known, and a
            // retry or resend repeats only the publication.
            var shopifyPublishOnly = string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) && ShopifyFamilySend.IsPublishOnlyFailure(error.Code);
            if (!shopifyPublishOnly && send.Outcome == ExternalEffectSendOutcome.Uncertain)
                return await MarkPublicationResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "EXTERNAL_EFFECT_AMBIGUOUS",
                    JobExecutionResult.ManualReview("EXTERNAL_EFFECT_AMBIGUOUS", AmbiguousCreateSummary(error), error.RemoteRequestId),
                    cancellationToken, payload.PayloadHash);
            await effectGuard.ReleaseAsync(effect, cancellationToken);
            // "Platformlarda Güncelle" found no product under the card's handle: it was deleted in Shopify. The card's links
            // are dropped and its publication reset, as a status check that finds none of its SKUs does, so the card can be
            // published again at once instead of reading live until the nightly verification.
            if (string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) && error.Code == MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.UpdateTargetMissingCode)
            {
                var missingListings = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).ToListAsync(cancellationToken);
                var missingVariantIds = missingListings.Select(x => x.VariantId).ToArray();
                var missingStates = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && missingVariantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
                var reset = await ResetMissingPublication(tenantId, connectionId, profile, missingListings, missingStates, payload.PayloadHash, job.Id, cancellationToken);
                if (reset.Kind == JobCompletionKind.Retry) return reset;
                return JobExecutionResult.Blocked(error.Code, "Shopify'da bu kartın ürünü yok (Shopify'dan silinmiş); paneldeki Shopify bağları kaldırıldı. Ürünü Platformlarda Yayınla ile yeniden gönderebilirsiniz.");
            }
            // The variant send's dry run: the request was built and checked, nothing was written.
            if (isPttAvmFamily && error.Code == PttAvmProductPayloadRules.DryRunCode)
                return await MarkPublicationResult(tenantId, connectionId, profile, "DRY_RUN", error.Code, JobExecutionResult.Blocked(error.Code, error.SafeMessage), cancellationToken, payload.PayloadHash);
            // PTT AVM already holds every variant of the family: nothing was sent and nothing went wrong.
            if (isPttAvmFamily && error.Code == PttAvmProductPayloadRules.VariantsAlreadyPresentCode)
                return await MarkPublicationResult(tenantId, connectionId, profile, "ALREADY_PRESENT", error.Code, JobExecutionResult.SuccessWithNote(error.Code, error.SafeMessage), cancellationToken, payload.PayloadHash);
            var adapterResult = JobExecutionResult.FromAdapterError(error);
            // PTT AVM's five-minute wait for a repeated request holds this request only, not the connection's other jobs.
            if (error.Code == PttAvmProductPayloadRules.RepeatRequestWaitCode) adapterResult = adapterResult with { BackOffConnection = false };
            var status = adapterResult.Kind == JobCompletionKind.Retry ? "RETRY_SCHEDULED" : adapterResult.Kind == JobCompletionKind.ManualReview ? "MANUAL_REVIEW" : "BLOCKED";
            return await MarkPublicationResult(tenantId, connectionId, profile, status, error.Code, adapterResult, cancellationToken, payload.PayloadHash);
        }

        var operation = send.Value;
        var next = payload with { Phase = "POLL", ExternalOperationId = operation.ExternalOperationId, SubmittedAt = operation.SubmittedAt };
        job.PayloadJson = JsonSerializer.Serialize(next);
        job.PayloadHash = Hash(job.PayloadJson);
        profile.ActualStatus = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
            ? "IMPORT_SUBMITTED"
            : string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) ? "SHOPIFY_SUBMITTED" : "BATCH_SUBMITTED";
        profile.LastRejectionCode = null;
        profile.BumpVersion();
        await SetListingStatus(tenantId, connectionId, profile.Id, profile.ActualStatus, null, cancellationToken, payload.PayloadHash);
        await db.SaveChangesAsync(cancellationToken);
        var waitingMessage = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
            ? "Hepsiburada ürün import sonucu bekleniyor."
            : string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase) ? "Shopify ürün ve Online Store yayın sonucu kaydediliyor."
            : string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase) ? "N11 ürün açma görevinin sonucu bekleniyor."
                : string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase) ? "Pazarama ürün açma sonucu bekleniyor."
                : string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase) ? "PttAVM ürün gönderimi sonucu bekleniyor."
                : "Trendyol create batch sonucu bekleniyor.";
        return JobExecutionResult.Retry("PRODUCT_BATCH_PENDING", waitingMessage, TimeSpan.FromSeconds(15), operation.ExternalOperationId);
    }

    // A COMPLETED batch (the POLL phase checked its SubmittedAt): its lines matched to the card's listings, waited for while
    // some are missing, then recorded.
    private async Task<JobExecutionResult> SettleProductCreateBatch(Guid tenantId, Guid connectionId, string correlationId, ProductPublicationJobPayload payload,
        IntegrationJob job, ChannelListingProfile profile, string? platformCode, RemoteOperationStatus operationStatus, CancellationToken cancellationToken)
    {
        var listings = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).ToListAsync(cancellationToken);
        var listingVariantIds = listings.Select(x => x.VariantId).ToArray();
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && listingVariantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        // Only this job's variants answer: a resend of a card's refused variants leaves its live ones out of the result.
        listings = listings.Where(listing => !states.TryGetValue(listing.VariantId, out var sent) || string.Equals(sent.PayloadHash, payload.PayloadHash, StringComparison.Ordinal)).ToList();
        var isHepsiburada = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase);
        var isShopify = string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase);
        // n11 task lines carry the stock code (the listing SKU) as their key.
        var isN11 = string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase);
        var keyedBySku = isHepsiburada || isShopify || isN11;
        var lines = operationStatus.Lines.Where(x => !string.IsNullOrWhiteSpace(x.ExternalKey)).ToList();
        var remoteKeyLabel = isN11 ? "stok kodu" : isShopify || isHepsiburada ? "merchantSku" : "barkod";
        var marketplaceName = MarketplaceDisplayNames.Of(platformCode?.ToUpperInvariant(), "Trendyol");
        // No lines at all is a result not written yet: it waits below like any unlisted item, then the approval check
        // settles it (Shopify included, which used to go to review at once).
        if (lines.GroupBy(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Count() > 1)) return await MarkPublicationResult(tenantId,
            connectionId, profile, "MANUAL_REVIEW", "PRODUCT_BATCH_CONTRACT_INVALID",
            JobExecutionResult.ManualReview("PRODUCT_BATCH_CONTRACT_INVALID",
                $"Tamamlanan {marketplaceName} sonucu eksik veya yinelenen {remoteKeyLabel} satırları içeriyor.", payload.ExternalOperationId),
            cancellationToken, payload.PayloadHash);
        var resultKeys = listings.Select(x => keyedBySku ? x.ExternalSku ?? "" : x.ExternalBarcode ?? "").ToList();
        if (resultKeys.Any(string.IsNullOrWhiteSpace)
            || resultKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != listings.Count) return await MarkPublicationResult(tenantId,
            connectionId, profile, "MANUAL_REVIEW", "PRODUCT_BATCH_CONTRACT_INVALID",
            JobExecutionResult.ManualReview("PRODUCT_BATCH_CONTRACT_INVALID",
                $"Uzak sonuç eşlemesi için listing {remoteKeyLabel} değerleri eksik veya yinelenmiş.", payload.ExternalOperationId),
            cancellationToken, payload.PayloadHash);
        var resultKeyByListing = listings.ToDictionary(x => keyedBySku ? x.ExternalSku! : x.ExternalBarcode!, x => x, StringComparer.OrdinalIgnoreCase);
        var resultByKey = lines.ToDictionary(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase);
        // A Shopify product, and a PTT AVM model product, carries the whole model family; this card's job records only
        // this card's SKUs/barcodes.
        var pttAvmParentBarcode = string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase) ? PttAvmProductPayloadRules.VariantParentBarcode(payload.PayloadJson) : null;
        if (pttAvmParentBarcode is not null) resultByKey = PttAvmProductPayloadRules.FamilyResultLines(pttAvmParentBarcode, resultByKey, resultKeyByListing.Keys);
        else if (isShopify) resultByKey = resultByKey.Where(x => resultKeyByListing.ContainsKey(x.Key)).ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        if (resultByKey.Keys.Any(key => !resultKeyByListing.ContainsKey(key))) return await MarkPublicationResult(tenantId, connectionId, profile,
            "MANUAL_REVIEW", "PRODUCT_BATCH_CONTRACT_INVALID",
            JobExecutionResult.ManualReview("PRODUCT_BATCH_CONTRACT_INVALID", "Batch sonucu bilinmeyen merchantSku/barkod içeriyor.",
                payload.ExternalOperationId),
            cancellationToken, payload.PayloadHash);
        // A sent item the result does not list yet, or lists without a final outcome (a refusal it marks retryable, as
        // Trendyol's not-yet SUCCESS/FAILED line), has no answer yet, on every marketplace.
        var missingKeys = resultKeyByListing.Keys
            .Where(key => !resultByKey.TryGetValue(key, out var listed) || (!listed.Succeeded && listed.Retryable))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A result the marketplace has finished (UnlistedLinesUnconfirmed: Pazarama's done batch names only some codes)
        // will not name the rest later, so those go straight to the approval check instead of waiting.
        var elapsed = timeProvider.GetUtcNow() - payload.SubmittedAt!.Value;
        if (!operationStatus.UnlistedLinesUnconfirmed && ProductBatchResultPolicy.KeepWaiting(missingKeys.Count, elapsed))
        {
            profile.ActualStatus = isHepsiburada ? "IMPORT_IN_PROGRESS" : isShopify ? "SHOPIFY_IN_PROGRESS" : "BATCH_IN_PROGRESS";
            profile.BumpVersion();
            await SetListingStatus(tenantId, connectionId, profile.Id, profile.ActualStatus, null, cancellationToken, payload.PayloadHash);
            await db.SaveChangesAsync(cancellationToken);
            // Shopify's answer is kept with the job and does not change while it waits: one wait to the end of the grace.
            var wait = isShopify ? ProductBatchResultPolicy.IncompleteGrace - elapsed : TimeSpan.FromSeconds(15);
            return JobExecutionResult.Retry("PRODUCT_BATCH_PENDING",
                ProductBatchResultPolicy.WaitingMessage(marketplaceName, listings.Count - missingKeys.Count, listings.Count),
                wait < TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : wait, payload.ExternalOperationId);
        }

        // A barcode the marketplace refuses as one the store already holds (each marketplace in its own words) is read
        // by barcode in the approval check, as an unlisted one is: the product may be there, only the panel does not know it.
        var existingKeys = resultByKey.Where(x => !missingKeys.Contains(x.Key) && !x.Value.Succeeded && ProductBatchResultPolicy.SaysBarcodeExists(LineReason(x.Value))).Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Hepsiburada's "Can not update product in matched or in catalog progress status" on a create line is no refusal:
        // the product waits in its catalog process from an earlier upload. It waits for the approval check like an
        // unlisted line, by the rule the check itself uses (review of 2 Dec 2026, item 7; marketplace-docs hepsiburada.md).
        var catalogKeys = isHepsiburada
            ? resultByKey.Where(x => !missingKeys.Contains(x.Key) && !x.Value.Succeeded && !x.Value.Retryable && !IsHepsiburadaUpdateLine(x.Value)
                && HepsiburadaListingPendingPolicy.SaysInCatalogProcess(x.Value))
                .Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        existingKeys.UnionWith(catalogKeys);
        var succeeded = 0;
        var unknown = 0;
        var missingReason = ProductBatchResultPolicy.MissingReason(marketplaceName);
        foreach (var listing in listings)
        {
            var key = keyedBySku ? listing.ExternalSku! : listing.ExternalBarcode!;
            if (missingKeys.Contains(key) || existingKeys.Contains(key))
            {
                // Unknown stays unknown: neither created nor refused; the approval check reads it by barcode.
                listing.ActualStatus = ProductBatchResultPolicy.ResultUnknownStatus;
                listing.RejectionCode = null;
                unknown++;
                if (states.TryGetValue(listing.VariantId, out var unknownState))
                {
                    unknownState.ActualStatus = listing.ActualStatus;
                    unknownState.LastRejectionCode = null;
                    unknownState.BumpVersion();
                }
                continue;
            }
            var line = resultByKey[key];
            var rejection = line.Succeeded ? null : SafeCode(line.ErrorCode ?? "REMOTE_VALIDATION_FAILED");
            // Shopify writes and publishes the product in the same call and has no approval step: an accepted SKU is
            // live, as the card (profile) is. Leaving it CREATE_ACCEPTED counted none of the card's variants as live.
            listing.ActualStatus = line.Succeeded ? (isShopify ? "LIVE" : "CREATE_ACCEPTED") : "CREATE_REJECTED";
            listing.RejectionCode = rejection;
            if (line.Succeeded) succeeded++;
            if (line.Succeeded && isShopify) await EnsureLiveListingLink(tenantId, connectionId, listing, ShopifyVariantIdOrNull(line.ExternalId), createIfMissing: true, cancellationToken);
            if (states.TryGetValue(listing.VariantId, out var state))
            {
                state.ActualStatus = listing.ActualStatus;
                state.LastRejectionCode = rejection;
                state.BumpVersion();
            }
        }
        var refused = listings.Count - succeeded - unknown;
        // A newer send of the card that carries its other variants keeps the card status (review of 2 Dec 2026, item 6).
        if (!await AnotherSendOwnsProfile(tenantId, connectionId, profile.Id, payload.PayloadHash, cancellationToken))
        {
            profile.ActualStatus = refused == 0 ? (isHepsiburada ? "IMPORT_ACCEPTED" : isShopify && unknown == 0 ? "LIVE" : "APPROVAL_PENDING") : succeeded + unknown == 0 ? "CREATE_REJECTED" : "PARTIAL_FAILURE";
            profile.LastRejectionCode = listings.Select(x => x.RejectionCode).FirstOrDefault(x => x is not null);
            profile.BumpVersion();
        }
        // Shopify has no approval step, but a SKU its answer left out is read by the same check (by SKU).
        // The card's variants this file did not carry (Yayınla of a matched card sends only its new sizes; the others keep
        // an earlier payload's hash) are named to the check as not sent: holding another hash, they made it cancel itself
        // as superseded at once and the new sizes' approval was never followed (live 1 Dec 2026, RYP003T: 5 checks).
        var notSentByThisFile = listingVariantIds.Where(variantId => !listings.Any(listing => listing.VariantId == variantId)).ToList();
        if (isShopify ? unknown > 0 : succeeded + unknown > 0)
            await EnsureApprovalReconciliationJob(tenantId, connectionId, payload.ProductId, profile.Id, payload.PayloadHash, correlationId, cancellationToken, payload.ExternalOperationId,
                isShopify ? ProductApprovalReconciliationPolicy.ShopifyFirstCheckDelay : null, notSentByThisFile.Count > 0 ? notSentByThisFile : null);
        string? ListingReason(ChannelListingVariant listing)
        {
            var key = keyedBySku ? listing.ExternalSku! : listing.ExternalBarcode!;
            return missingKeys.Contains(key) ? missingReason : LineReason(resultByKey[key]);
        }
        await RecordJobVariantResults(tenantId, job.Id, MarketplaceJobTypes.ProductCreate, listings,
            listings.ToDictionary(x => x.VariantId, ListingReason), cancellationToken);
        // Shopify has no approval step: an accepted SKU is live here, so the price it was created with counts as sent here.
        await CreatedOfferPrices.SaveAndRecordAsync(db, tenantId, connectionId, payload.ProductId, payload.PayloadHash,
            [.. listings.Where(x => isShopify && x.ActualStatus == "LIVE").Select(x => new CreatedOfferPrices.Approved(x.VariantId))], cancellationToken);
        // Every variant is live, but the marketplace reported something that did not go through (Shopify: pictures); the
        // job ends with it so it shows instead of passing as a plain success.
        if (succeeded == listings.Count && operationStatus.IssueCode is { } issueCode)
            return JobExecutionResult.Blocked(issueCode, operationStatus.IssueSummary ?? issueCode, payload.ExternalOperationId);
        if (succeeded == listings.Count) return JobExecutionResult.Success();
        var incomplete = unknown > 0 ? " " + ProductBatchResultPolicy.IncompleteSummary(marketplaceName, unknown - existingKeys.Count, existingKeys.Count - catalogKeys.Count, listings.Count) : string.Empty;
        if (catalogKeys.Count > 0) incomplete = $"{incomplete} {ProductBatchResultPolicy.HepsiburadaCatalogProcessNote}";
        if (refused == 0) return JobExecutionResult.SuccessWithNote(ProductBatchResultPolicy.IncompleteResultCode, incomplete.Trim());
        // The marketplace's own reason per refused SKU (Trendyol failureReasons, n11's task line text), so it shows on the card.
        var reasons = RejectionReasons(listings
            .Where(listing => !missingKeys.Contains(keyedBySku ? listing.ExternalSku! : listing.ExternalBarcode!) && !existingKeys.Contains(keyedBySku ? listing.ExternalSku! : listing.ExternalBarcode!))
            .Select(listing => resultByKey[keyedBySku ? listing.ExternalSku! : listing.ExternalBarcode!]));
        return succeeded + unknown == 0
            ? JobExecutionResult.Blocked("PRODUCT_BATCH_REJECTED", $"{marketplaceName} ürün yayınındaki tüm varyantlar reddedildi.{reasons}", payload.ExternalOperationId)
            : JobExecutionResult.Blocked("PRODUCT_BATCH_PARTIAL_FAILURE", $"{marketplaceName} ürün yayınında {refused} varyant reddedildi.{reasons}{incomplete}", payload.ExternalOperationId);
    }

    // A create batch the marketplace refused as a whole, without a line per product: nothing counts as created.
    // n11 drops a rejected task without per-SKU lines, PTT AVM cancels the whole send, and Pazarama ends a batch in
    // error (status 3) without naming any product.
    internal static (string Code, string Summary)? WholeBatchRejection(string? platformCode, string operationStatus)
    {
        if (!string.Equals(operationStatus, "REJECTED", StringComparison.OrdinalIgnoreCase)) return null;
        return platformCode?.ToUpperInvariant() switch
        {
            PlatformCodes.N11 => ("N11_TASK_REJECTED", "N11 ürün açma görevini reddetti; ürün açılmadı. Nedeni N11 satıcı panelindeki görev sonucunda görülebilir."),
            PlatformCodes.PttAvm => ("PTTAVM_PRODUCT_REJECTED", "PttAVM ürün gönderimini iptal etti; ürün açılmadı. Nedeni PttAVM satıcı panelinde görülebilir."),
            PlatformCodes.Pazarama => ("PAZARAMA_BATCH_REJECTED", "Pazarama ürün açma partisini hata durumuyla bitirdi ve hiçbir ürün için sonuç vermedi; ürün açılmış sayılmadı. Nedeni Pazarama satıcı panelindeki parti sonucunda görülebilir."),
            _ => null
        };
    }

    internal async Task<JobExecutionResult> ReconcileProductApproval(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        ProductApprovalReconciliationJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(payloadJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return JobExecutionResult.Blocked("PRODUCT_APPROVAL_PAYLOAD_INVALID", "Ürün onay uzlaştırma işi payload sözleşmesini sağlamıyor."); }
        if (payload?.LateRead is { } lateRead) return await ReReadRefusedHepsiburadaUpdateAsync(tenantId, connectionId, payload, lateRead, correlationId, cancellationToken);
        if (payload is null || payload.JobId == Guid.Empty || payload.ProductId == Guid.Empty || payload.ProfileId == Guid.Empty || string.IsNullOrWhiteSpace(payload.PayloadHash) || payload.DeadlineAt <= payload.StartedAt)
            return JobExecutionResult.Blocked("PRODUCT_APPROVAL_PAYLOAD_INVALID", "Ürün onay uzlaştırma işi zorunlu alanları eksik.");

        // Pazarama lists every product's approval state on two lists: one walk of them answers all of the connection's waiting cards at once, instead of each card's job asking per barcode.
        var connectionPlatform = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        if (string.Equals(connectionPlatform, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase) && products is IProductApprovalSnapshotPort snapshotPort)
            return await Approvals.ReconcileConnectionApprovals(tenantId, connectionId, payload, correlationId, snapshotPort, cancellationToken);
        return await Approvals.ReconcileProductApprovalCore(tenantId, connectionId, payload, correlationId, null, cancellationToken);
    }

    // notSent: the variants the update behind the check left out (ProductApprovalReconciliationJobPayload); untouched.
    internal async Task<JobExecutionResult> MarkApprovalResult(Guid tenantId, Guid connectionId, ChannelListingProfile profile, string status,
        string? rejectionCode, JobExecutionResult result, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? notSent = null)
    {
        profile.ActualStatus = status;
        profile.LastRejectionCode = SafeCode(rejectionCode);
        profile.BumpVersion();
        var listings = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).ToListAsync(cancellationToken);
        var candidates = listings.Where(x => !string.Equals(x.ActualStatus, "CREATE_REJECTED", StringComparison.Ordinal) && !string.Equals(x.ActualStatus, "UPDATE_REJECTED", StringComparison.Ordinal)
            && (notSent is null || !notSent.Contains(x.VariantId))).ToList();
        var variantIds = candidates.Select(x => x.VariantId).ToArray();
        var states = variantIds.Length == 0
            ? new Dictionary<Guid, MarketplaceListingState>()
            : await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        foreach (var listing in candidates)
        {
            // A variant already on sale (approved by an earlier check, or live before a send of only its new siblings)
            // stays on sale: the check could not settle the card, it did not see that variant leave sale.
            states.TryGetValue(listing.VariantId, out var state);
            var keepsLive = state is not null && ListingSaleStatePolicy.AfterUnsettledApproval(state.ActualStatus, status, rejectionCode) == ListingSaleStatePolicy.Live;
            if (keepsLive) { state!.LastRejectionCode = SafeCode(rejectionCode); state.BumpVersion(); continue; }
            listing.ActualStatus = status;
            listing.RejectionCode = SafeCode(rejectionCode);
            if (state is not null)
            {
                state.ActualStatus = status;
                state.LastRejectionCode = SafeCode(rejectionCode);
                state.BumpVersion();
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    // Whether the marketplace's batch result confirmed any barcode of this payload as there (its create job recorded it
    // SENT, or Trendyol refused it as a barcode the store already holds); see
    // ProductApprovalReconciliationPolicy.ShouldResetMissingPublication.
    internal async Task<bool> CreateConfirmedAsync(Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload payload, CancellationToken cancellationToken)
    {
        var createDedup = $"product-create:{connectionId:N}:{payload.ProductId:N}:{payload.PayloadHash}";
        return await (from job in db.IntegrationJobs.AsNoTracking()
                      join result in db.JobVariantResults.AsNoTracking() on new { job.TenantId, JobId = job.Id } equals new { result.TenantId, result.JobId }
                      where job.TenantId == tenantId && job.ConnectionId == connectionId && job.JobType == MarketplaceJobTypes.ProductCreate
                          && job.JobDedupKey == createDedup
                          && (result.Status == JobVariantResultPolicy.Sent
                              || (result.Reason != null && result.Reason.Contains(ProductBatchResultPolicy.BarcodeExistsMarker)))
                      select result.Id).AnyAsync(cancellationToken);
    }

    // The waiting approval checks of a publication Trendyol confirmed missing are closed. J6 (15 Nov 2026): they were closed
    // without a "jobs" event, so an İşlemler screen open in another tab kept showing them queued; one bulk event for all of
    // them (K2) is saved with the reset's own changes.
    internal static int CloseApprovalChecksOfMissingPublication(AppDbContext db, Guid tenantId, IEnumerable<IntegrationJob> relatedJobs, Guid currentJobId, DateTimeOffset now)
    {
        var closed = 0;
        foreach (var oldCheck in relatedJobs.Where(job => job.JobType == MarketplaceJobTypes.ProductApprovalReconcile && job.Id != currentJobId
            && job.Status is JobStatus.Pending or JobStatus.RetryScheduled))
        {
            Jobs.JobStateMachine.Cancel(db, oldCheck, now, "PRODUCT_MISSING_RESET", "Trendyol ilanının bulunmadığı doğrulandığı için eski durum kontrolü kapatıldı.", Jobs.JobEvent.None);
            closed++;
        }
        Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, closed);
        return closed;
    }

    internal async Task<JobExecutionResult> ResetMissingPublication(
        Guid tenantId,
        Guid connectionId,
        ChannelListingProfile profile,
        IReadOnlyCollection<ChannelListingVariant> listings,
        IReadOnlyDictionary<Guid, MarketplaceListingState> states,
        string payloadHash,
        Guid currentJobId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var productCreatePrefix = $"product-create:{connectionId:N}:{profile.ProductId:N}:";
        var productUpdatePrefix = $"product-update:{connectionId:N}:{profile.ProductId:N}:";
        var productArchivePrefix = $"product-archive:{connectionId:N}:{profile.ProductId:N}:";
        var approvalDedup = $"product-approval:{connectionId:N}:{profile.Id:N}:{payloadHash}";
        var approvalManualPrefix = $"{approvalDedup}:manual-v";
        var productCreateDedup = $"{productCreatePrefix}{payloadHash}";
        var relatedJobs = await db.IntegrationJobs.FromSqlInterpolated($"""
            SELECT * FROM integration.jobs
            WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId}
              AND (("JobType" = {MarketplaceJobTypes.ProductCreate} AND "JobDedupKey" LIKE {productCreatePrefix + "%"})
                OR ("JobType" = {MarketplaceJobTypes.ProductUpdate} AND "JobDedupKey" LIKE {productUpdatePrefix + "%"})
                OR ("JobType" = {MarketplaceJobTypes.ProductArchive} AND "JobDedupKey" LIKE {productArchivePrefix + "%"})
                OR ("JobType" = {MarketplaceJobTypes.ProductApprovalReconcile}
                    AND ("JobDedupKey" = {approvalDedup} OR "JobDedupKey" LIKE {approvalManualPrefix + "%"})))
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (relatedJobs.Any(job => job.Id != currentJobId && job.JobType != MarketplaceJobTypes.ProductApprovalReconcile
            && job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled))
            return JobExecutionResult.Retry("PRODUCT_WRITE_IN_PROGRESS", "Ürün için başka bir yayın işlemi sürüyor; durum kontrolü yeniden denenecek.", TimeSpan.FromMinutes(1));
        if (relatedJobs.Any(job => job.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && job.Id != currentJobId && job.Status == JobStatus.Leased))
            return JobExecutionResult.Retry("PRODUCT_APPROVAL_CHECK_IN_PROGRESS", "Başka bir durum kontrolü sürüyor; ürünün bulunmadığı doğrulaması yeniden denenecek.", TimeSpan.FromMinutes(1));

        var now = timeProvider.GetUtcNow();
        CloseApprovalChecksOfMissingPublication(db, tenantId, relatedJobs, currentJobId, now);
        var previousCreate = relatedJobs.SingleOrDefault(job => job.JobType == MarketplaceJobTypes.ProductCreate && job.JobDedupKey == productCreateDedup);
        if (previousCreate is not null)
        {
            previousCreate.JobDedupKey = $"{previousCreate.JobDedupKey}:not-found:{previousCreate.Id:N}";
            previousCreate.BumpVersion();
        }
        var previousApproval = relatedJobs.SingleOrDefault(job => job.JobType == MarketplaceJobTypes.ProductApprovalReconcile && job.JobDedupKey == approvalDedup);
        if (previousApproval is not null)
        {
            previousApproval.JobDedupKey = $"{previousApproval.JobDedupKey}:not-found:{previousApproval.Id:N}";
            previousApproval.BumpVersion();
        }

        profile.DesiredStatus = "DRAFT";
        profile.ActualStatus = "UNKNOWN";
        profile.LastRejectionCode = null;
        profile.BumpVersion();
        foreach (var listing in listings)
        {
            listing.DesiredStatus = "DRAFT";
            listing.ActualStatus = "UNKNOWN";
            listing.RejectionCode = null;
            if (states.TryGetValue(listing.VariantId, out var state))
            {
                state.DesiredStatus = "DRAFT";
                state.ActualStatus = "UNKNOWN";
                state.LastRejectionCode = null;
                state.PayloadHash = null;
                state.BumpVersion();
            }
        }

        await UnlinkMissingListingAsync(db, tenantId, connectionId, profile.ProductId, [.. listings.Select(x => x.VariantId)], cancellationToken);
        await ChannelOfferSendMarks.SettleAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return JobExecutionResult.Success();
    }

    // The card is not on the marketplace any more: its product and variant links on the connection go, and with them the
    // listing's last known values (MarketplaceKnownListingValueStore). Marked for removal; the caller unsends their offers (K-3, ChannelOfferSendMarks.SettleAsync) and saves.
    internal static async Task UnlinkMissingListingAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid productId, Guid[] variantIds, CancellationToken cancellationToken)
    {
        var productLink = await db.MarketplaceProductLinks.SingleOrDefaultAsync(
            x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId,
            cancellationToken);
        if (productLink is not null) db.MarketplaceProductLinks.Remove(productLink);
        var variantLinks = await db.MarketplaceVariantLinks.Where(
            x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId))
            .ToListAsync(cancellationToken);
        db.MarketplaceVariantLinks.RemoveRange(variantLinks);
        db.MarketplaceKnownListingValues.RemoveRange(await db.MarketplaceKnownListingValues.Where(
            x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToListAsync(cancellationToken));
    }

    private async Task EnsureApprovalReconciliationJob(Guid tenantId, Guid connectionId, Guid productId, Guid profileId, string payloadHash,
        string correlationId, CancellationToken cancellationToken, string? externalOperationId = null, TimeSpan? firstCheckDelay = null,
        IReadOnlyList<Guid>? notSentVariantIds = null, string? keySuffix = null)
    {
        var dedup = $"product-approval:{connectionId:N}:{profileId:N}:{payloadHash}{keySuffix}";
        var now = timeProvider.GetUtcNow();
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(jobId, productId, profileId, payloadHash, now, now.AddDays(7), externalOperationId, notSentVariantIds is { Count: > 0 } ? notSentVariantIds : null));
        // J4 (KUYRUK-8): a check with this key in any state is the check.
        await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductApprovalReconcile, payload, dedup, correlationId, now + (firstCheckDelay ?? TimeSpan.Zero))
        {
            Id = jobId,
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductApprovalReconcile, userInitiated: true),
            MaxAttempts = ProductApprovalReconcileMaxAttempts,
            CreatedAt = now
        }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
    }

    // A batch whose result did not come in four hours was most likely processed: unknown stays unknown, so this send's
    // variants become "result unknown" and the approval check reads their state from the marketplace (by barcode or stock
    // code, a read only; nothing is created again). The card no longer waits in review until refreshed by hand (scan
    // 2 Dec 2026, UK-4); the job stays in review with its code until a later success closes it (PublicationJobSupersession).
    private async Task<JobExecutionResult> ExpiredBatchResult(Guid tenantId, Guid connectionId, ChannelListingProfile profile, ProductPublicationJobPayload payload, string? platformCode, string correlationId, CancellationToken cancellationToken)
    {
        var isShopify = string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase);
        var listingVariantIds = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).Select(x => x.VariantId).ToListAsync(cancellationToken);
        var notSentByThisFile = await db.MarketplaceListingStates
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && listingVariantIds.Contains(x.VariantId) && x.PayloadHash != payload.PayloadHash)
            .Select(x => x.VariantId)
            .ToListAsync(cancellationToken);
        // The card claims nothing: its result is unknown until the check reads it (review of 2 Dec 2026, item 5a).
        if (!await AnotherSendOwnsProfile(tenantId, connectionId, profile.Id, payload.PayloadHash, cancellationToken))
        {
            profile.ActualStatus = ProductBatchResultPolicy.ResultUnknownStatus;
            profile.LastRejectionCode = null;
            profile.BumpVersion();
        }
        await SetListingStatus(tenantId, connectionId, profile.Id, ProductBatchResultPolicy.ResultUnknownStatus, null, cancellationToken, payload.PayloadHash);
        await EnsureApprovalReconciliationJob(tenantId, connectionId, payload.ProductId, profile.Id, payload.PayloadHash, correlationId, cancellationToken, payload.ExternalOperationId,
            isShopify ? ProductApprovalReconciliationPolicy.ShopifyFirstCheckDelay : null, notSentByThisFile.Count > 0 ? notSentByThisFile : null);
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.ManualReview("PRODUCT_BATCH_RESULT_EXPIRED", "Pazaryeri gönderimin sonucunu dört saatte bildirmedi; sonuç bilinmiyor, onay kontrolü ürünlerin durumunu pazaryerinden okuyor.", payload.ExternalOperationId);
    }

    // " Reddedilen: SKU (reason); …" for the refused lines that carry a reason, cut to stay readable; empty without one.
    internal static string RejectionReasons(IEnumerable<RemoteOperationLine> lines)
    {
        // Trendyol gives its reasons as failureReasons (Reasons); n11 and Pazarama write theirs as the line's status text.
        var parts = lines
            .Where(line => !line.Succeeded)
            .Select(line => (line.ExternalKey, Reason: line.Reasons is { Count: > 0 } reasons ? JobVariantResultPolicy.Reason(reasons) : JobVariantResultPolicy.Reason([line.Status])))
            .Where(item => item.Reason is not null)
            .Select(item => $"{item.ExternalKey} ({item.Reason})")
            .ToList();
        if (parts.Count == 0) return string.Empty;
        var text = " Reddedilen: " + string.Join("; ", parts);
        return text.Length <= 900 ? text : text[..897] + "…";
    }

    // The colour cards of the product's model family (same brand and model code), the product itself included.
    // The family request a PTT AVM publication went out as: the request of this publication's product job (the same
    // publication hash), with its parent barcode and each variant's colour and size. Null for a product sent without
    // variants, or when no such job is found.
    // AcceptedBarcodes: the variant barcodes a succeeded product job of this publication sent (its tracking result accepted them).
    internal async Task<(PttAvmProductPayloadRules.ProductDraft? Family, HashSet<string> AcceptedBarcodes)> PttAvmPublicationFamilyAsync(Guid tenantId, Guid connectionId, Guid productId, string publicationHash, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate && x.PayloadJson.Contains(publicationHash))
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new { x.PayloadJson, x.Status })
            .Take(50)
            .ToListAsync(cancellationToken);
        var payloads = jobs.Select(x => x.PayloadJson).ToList();
        return (PttAvmProductPayloadRules.PublicationFamily(payloads, productId, publicationHash),
            PttAvmProductPayloadRules.AcceptedFamilyBarcodes(jobs.Where(x => x.Status == JobStatus.Succeeded).Select(x => x.PayloadJson), publicationHash));
    }

    internal Task<List<Guid>> FamilyProductIdsAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) => FamilyProductIdsAsync(db, tenantId, productId, cancellationToken);

    internal static async Task<List<Guid>> FamilyProductIdsAsync(AppDbContext db, Guid tenantId, Guid productId, CancellationToken cancellationToken)
    {
        var card = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.BrandId, x.FamilyId }).SingleOrDefaultAsync(cancellationToken);
        var brandId = card?.BrandId;
        var modelCode = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .Select(x => x.ModelCode)
            .FirstOrDefaultAsync(cancellationToken);
        var ids = await ProductFamilyScope.ProductIdsAsync(db, tenantId, brandId, modelCode, db.ProductVariants.AsNoTracking(), cancellationToken, card?.FamilyId);
        if (!ids.Contains(productId)) ids.Add(productId);
        return ids;
    }
}
