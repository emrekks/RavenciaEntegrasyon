using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.ProductJobService;

namespace MarketplaceHub.Infrastructure.Persistence;

// PRODUCT_APPROVAL_RECONCILE's per-card check (split out of ProductJobService.ProductCreate.cs, 19 Dec 2026): the job's
// approval statuses read from the marketplace (or from Pazarama's lists for every waiting card of the connection), the
// identity checks, the statuses applied to the card's links and profile, and the Hepsiburada and Shopify checks of their own.
// Statements, calls, saves and results are those of the job service; it builds one per run (ProductJobService.Approvals)
// and the shared steps (links, the approval result, the missing publication reset) stay the job service's (jobs.).
internal sealed class ProductApprovalReconciler(ProductJobService jobs, AppDbContext db, IProductPort products, TimeProvider timeProvider, JobErrorMask? errorMask)
{
    // One card's approval check. listed holds statuses already read from the marketplace's lists (Pazarama); a barcode
    // not in it is asked on its own, as before.
    internal async Task<JobExecutionResult> ReconcileProductApprovalCore(Guid tenantId, Guid connectionId,
        ProductApprovalReconciliationJobPayload payload, string correlationId, IReadOnlyDictionary<string, RemotePublicationStatus>? listed,
        CancellationToken cancellationToken)
    {
        var job = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.JobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile, cancellationToken);
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.ProfileId && x.ProductId == payload.ProductId && x.ConnectionId == connectionId, cancellationToken);
        if (job is null || profile is null) return JobExecutionResult.Blocked("PRODUCT_APPROVAL_STATE_MISSING", "Onay uzlaştırma işi veya yayın kaydı bulunamadı.");
        var platformCode = await jobs.ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        // n11 follows the same status-query flow, keyed by stock code (the listing SKU)
        // instead of barcode; an approved stock code becomes the variant's n11 link.
        var isN11 = string.Equals(platformCode, PlatformCodes.N11, StringComparison.OrdinalIgnoreCase);
        var isPazarama = string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase);
        var isPttAvm = string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);
        var isShopify = string.Equals(platformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase);
        var marketplaceName = MarketplaceDisplayNames.Of(platformCode?.ToUpperInvariant(), "Pazaryeri");
        // Hepsiburada answers by merchantSku (the listing stock code; ReconcileHepsiburadaProductApproval): its check needs stock
        // codes, not barcodes (live 1 Dec 2026: an imported card's listing rows carry no barcode, 5 checks fell to review).
        var byStockCode = ProductApprovalReconciliationPolicy.KeyedByStockCode(platformCode);
        var keyLabel = byStockCode ? "stok kodu" : "barkod";
        Func<ChannelListingVariant, string?> approvalKey = item => byStockCode ? item.ExternalSku : item.ExternalBarcode;

        // A variant the update behind this check left out (Hepsiburada: no HB code link) is not in the marketplace's answer:
        // it is not checked and keeps its own state (and the hash of its own publication).
        IReadOnlyCollection<Guid>? notSent = payload.NotSentVariantIds is { Count: > 0 } leftOut ? leftOut.ToHashSet() : null;
        var listings = (await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).OrderBy(x => x.Id).ToListAsync(cancellationToken))
            .Where(x => notSent is null || !notSent.Contains(x.VariantId)).ToList();
        var allVariantIds = listings.Select(x => x.VariantId).ToArray();
        var states = allVariantIds.Length == 0
            ? new Dictionary<Guid, MarketplaceListingState>()
            : await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && allVariantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        // A variant already live from an earlier publication keeps that payload's hash when only its refused siblings were
        // sent again; it does not make this check stale.
        if (states.Values.Any(x => !string.Equals(x.PayloadHash, payload.PayloadHash, StringComparison.Ordinal) && !string.Equals(x.ActualStatus, "LIVE", StringComparison.Ordinal)))
            return JobExecutionResult.Blocked("PRODUCT_APPROVAL_SUPERSEDED", "Daha yeni bir ürün yayınlama payload'ı bulundu; eski onay işi güncel listing durumunu değiştirmedi.");
        if (await TenantReopening.WaitIsOverAsync(db, tenantId, payload.StartedAt, payload.DeadlineAt - payload.StartedAt, timeProvider.GetUtcNow(), cancellationToken))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_DEADLINE_EXPIRED",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_DEADLINE_EXPIRED",
                    ProductApprovalReconciliationPolicy.DeadlineExpiredMessage(platformCode, payload.StartedAt, payload.DeadlineAt)),
                cancellationToken, payload.NotSentVariantIds);
        if (listings.Count == 0 || states.Count != listings.Count)
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_STATE_INCOMPLETE",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_STATE_INCOMPLETE", "Onay uzlaştırması için listing state kayıtları eksik."),
                cancellationToken, payload.NotSentVariantIds);

        var candidates = listings.Where(x => !string.Equals(x.ActualStatus, "CREATE_REJECTED", StringComparison.Ordinal) && !string.Equals(x.ActualStatus, "UPDATE_REJECTED", StringComparison.Ordinal)).ToList();
        if (candidates.Count == 0 || candidates.Any(x => string.IsNullOrWhiteSpace(approvalKey(x))) || candidates.Select(approvalKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() != candidates.Count)
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_BARCODES_INVALID",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_BARCODES_INVALID",
                    $"Onay uzlaştırması için kabul edilmiş ve benzersiz {keyLabel} listesi bulunamadı."),
                cancellationToken, payload.NotSentVariantIds);

        if (string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase))
            return await ReconcileHepsiburadaProductApproval(tenantId, connectionId, payload, profile, listings, states, correlationId, cancellationToken);
        if (isShopify)
            return await ReconcileShopifyPublication(tenantId, connectionId, payload, profile, listings, candidates, states, correlationId, cancellationToken);

        // A Trendyol link made from the unapproved list holds the model code and barcodes, not Trendyol's ids: it settles
        // nothing and gives way to the ids the approval answers.
        var isTrendyol = string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase);
        bool IsPlaceholder(string? externalId) => isTrendyol && ProductApprovalReconciliationPolicy.IsTrendyolPlaceholderId(externalId);
        var remoteByBarcode = new Dictionary<string, RemotePublicationStatus>(StringComparer.OrdinalIgnoreCase);
        if (await ReadApprovalStatuses(tenantId, connectionId, payload, correlationId, listed, profile, candidates, approvalKey, isPttAvm, IsPlaceholder,
            marketplaceName, keyLabel, remoteByBarcode, cancellationToken) is { } readStop) return readStop;
        return await CheckApprovedIdentities(tenantId, connectionId, payload, profile, listings, candidates, states, remoteByBarcode, approvalKey,
            isN11, isPazarama, isPttAvm, isTrendyol, IsPlaceholder, marketplaceName, keyLabel, cancellationToken);
    }

    // Each candidate's marketplace status into remoteByBarcode: an approval recorded earlier, a PTT AVM family read, the
    // marketplace's lists (listed), or a read per barcode; null when every candidate has one.
    private async Task<JobExecutionResult?> ReadApprovalStatuses(Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload payload,
        string correlationId, IReadOnlyDictionary<string, RemotePublicationStatus>? listed, ChannelListingProfile profile, List<ChannelListingVariant> candidates,
        Func<ChannelListingVariant, string?> approvalKey, bool isPttAvm, Func<string?, bool> isPlaceholder, string marketplaceName, string keyLabel,
        Dictionary<string, RemotePublicationStatus> remoteByBarcode, CancellationToken cancellationToken)
    {
        // Variants an earlier check of this publication already approved keep their recorded identity instead of being
        // read again; the adapter reads one barcode per request, so this is what keeps a long wait cheap.
        var candidateVariantIds = candidates.Select(x => x.VariantId).ToArray();
        var settledProductId = await db.MarketplaceProductLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == payload.ProductId)
            .Select(x => x.ExternalId)
            .SingleOrDefaultAsync(cancellationToken);
        if (isPlaceholder(settledProductId)) settledProductId = null;
        var settledVariantIds = settledProductId is null
            ? new Dictionary<Guid, string>()
            : (await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && candidateVariantIds.Contains(x.VariantId))
                .ToListAsync(cancellationToken))
                .Where(x => !isPlaceholder(x.ExternalId))
                .ToDictionary(x => x.VariantId, x => x.ExternalId);
        // A PTT AVM model family is one product under the parent barcode; its variant barcodes are not products of
        // their own, so the card's variants are read together through that product.
        Dictionary<string, RemotePublicationStatus>? familyStatuses = null;
        if (isPttAvm && products is IProductFamilyStatusPort familyStatusPort
            && await jobs.PttAvmPublicationFamilyAsync(tenantId, connectionId, payload.ProductId, payload.PayloadHash, cancellationToken) is ({ } sentFamily, var acceptedBarcodes))
        {
            var waiting = candidates
                .Where(listing => !ProductApprovalReconciliationPolicy.IsSettledLive(listing.ActualStatus, settledProductId is not null, settledVariantIds.ContainsKey(listing.VariantId)))
                .Select(listing => approvalKey(listing)!)
                .ToList();
            var parentBarcode = sentFamily.Barcode.Trim();
            // The colour and size each barcode was sent with: PTT AVM may list a variant only by that name.
            var sentVariants = (sentFamily.Variants ?? []).GroupBy(x => x.Barcode, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.First(), StringComparer.OrdinalIgnoreCase);
            var queries = waiting.Select(barcode => sentVariants.TryGetValue(barcode, out var sent) ? new FamilyVariantQuery(barcode, sent.Color, sent.Size, acceptedBarcodes.Contains(barcode)) : new FamilyVariantQuery(barcode, null, null)).ToList();
            familyStatuses = new Dictionary<string, RemotePublicationStatus>(StringComparer.OrdinalIgnoreCase);
            if (waiting.Count > 0)
            {
                jobs.TrackRequest();
                var familyResult = await familyStatusPort.GetFamilyPublicationStatusAsync(jobs.Context(tenantId, connectionId, correlationId, $"product-approval:{profile.Id:N}:{parentBarcode}"), parentBarcode, queries, cancellationToken);
                if (!familyResult.IsSuccess)
                {
                    jobs.TrackResultFailure(familyResult.Error);
                    var adapterResult = JobExecutionResult.FromAdapterError(familyResult.Error!);
                    if (adapterResult.Kind == JobCompletionKind.Retry) return adapterResult;
                    return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", familyResult.Error!.Code,
                        JobExecutionResult.ManualReview(familyResult.Error.Code, familyResult.Error.SafeMessage, familyResult.Error.RemoteRequestId),
                        cancellationToken, payload.NotSentVariantIds);
                }
                foreach (var status in familyResult.Value!) familyStatuses.TryAdd(status.Barcode, status);
            }
        }
        foreach (var listing in candidates)
        {
            var barcode = approvalKey(listing)!;
            if (ProductApprovalReconciliationPolicy.IsSettledLive(listing.ActualStatus, settledProductId is not null, settledVariantIds.TryGetValue(listing.VariantId, out var settledVariantId)))
            {
                remoteByBarcode.Add(barcode, new RemotePublicationStatus(barcode, "APPROVED", settledProductId, settledVariantId, null, "{}"));
                continue;
            }
            if (familyStatuses is not null)
            {
                if (!familyStatuses.TryGetValue(barcode, out var familyStatus))
                    return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_CONTRACT_INVALID",
                        JobExecutionResult.ManualReview("PRODUCT_APPROVAL_CONTRACT_INVALID",
                            $"{marketplaceName} ürün durum yanıtı istenen {keyLabel} için sonuç içermiyor."),
                        cancellationToken, payload.NotSentVariantIds);
                remoteByBarcode.Add(barcode, familyStatus);
                continue;
            }
            if (listed is not null && listed.TryGetValue(barcode, out var listedStatus))
            {
                remoteByBarcode.Add(barcode, listedStatus with { Barcode = barcode });
                continue;
            }
            jobs.TrackRequest();
            var result = await products.GetPublicationStatusAsync(jobs.Context(tenantId, connectionId, correlationId, $"product-approval:{profile.Id:N}:{barcode}"), barcode, cancellationToken);
            if (!result.IsSuccess)
            {
                jobs.TrackResultFailure(result.Error);
                var adapterResult = JobExecutionResult.FromAdapterError(result.Error!);
                if (adapterResult.Kind == JobCompletionKind.Retry) return adapterResult;
                return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", result.Error!.Code,
                    JobExecutionResult.ManualReview(result.Error.Code, result.Error.SafeMessage, result.Error.RemoteRequestId), cancellationToken,
                    payload.NotSentVariantIds);
            }
            var remoteStatus = result.Value!;
            if (!string.Equals(remoteStatus.Barcode, barcode, StringComparison.OrdinalIgnoreCase))
                return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_CONTRACT_INVALID",
                    JobExecutionResult.ManualReview("PRODUCT_APPROVAL_CONTRACT_INVALID",
                        $"{marketplaceName} ürün durum yanıtı istenen {keyLabel} ile eşleşmedi."),
                    cancellationToken, payload.NotSentVariantIds);
            remoteByBarcode.Add(barcode, remoteStatus);
        }
        return null;
    }

    // The approved identities checked against the panel's product and variant links, then the statuses applied.
    private async Task<JobExecutionResult> CheckApprovedIdentities(Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload payload,
        ChannelListingProfile profile, List<ChannelListingVariant> listings, List<ChannelListingVariant> candidates, Dictionary<Guid, MarketplaceListingState> states,
        Dictionary<string, RemotePublicationStatus> remoteByBarcode, Func<ChannelListingVariant, string?> approvalKey, bool isN11, bool isPazarama, bool isPttAvm,
        bool isTrendyol, Func<string?, bool> isPlaceholder, string marketplaceName, string keyLabel, CancellationToken cancellationToken)
    {
        var localVariantIds = candidates.Select(x => x.VariantId).ToArray();
        // The variants Trendyol had approved before: one it no longer names is judged by its link, never reset to unpublished.
        var approvedBefore = isTrendyol ? await ApprovedListingAnswers.LinksAsync(db, tenantId, connectionId, localVariantIds, cancellationToken) : [];
        // A just-created n11 product can be missing from the product query for a while, so a
        // missing n11 stock code stays pending instead of resetting the publication.
        var resultUnknown = candidates.Any(x => x.ActualStatus == ProductBatchResultPolicy.ResultUnknownStatus);
        if (!isN11 && !isPazarama && !isPttAvm && approvedBefore.Count == 0 && candidates.Count == listings.Count
            && ProductApprovalReconciliationPolicy.ShouldResetMissingPublication(listings.Count, remoteByBarcode.Values.ToArray(), await jobs.CreateConfirmedAsync(tenantId, connectionId, payload, cancellationToken),
                resultUnknown, payload.StartedAt, resultUnknown ? timeProvider.GetUtcNow() : payload.StartedAt))
            return await jobs.ResetMissingPublication(tenantId, connectionId, profile, listings, states, payload.PayloadHash, payload.JobId, cancellationToken);

        var approvedStatuses = remoteByBarcode.Values.Where(x => x.Status == "APPROVED").ToList();
        if (approvedStatuses.Any(x => string.IsNullOrWhiteSpace(x.ExternalProductId) || string.IsNullOrWhiteSpace(x.ExternalVariantId)))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_IDENTIFIERS_MISSING",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_IDENTIFIERS_MISSING",
                    "Onaylanan ürün yanıtında contentId veya variantId bulunamadı."),
                cancellationToken, payload.NotSentVariantIds);
        var approvedContentIds = approvedStatuses.Select(x => x.ExternalProductId!).Distinct(StringComparer.Ordinal).ToList();
        var hasSplitApprovedContents = ProductApprovalReconciliationPolicy.HasSplitApprovedContents(remoteByBarcode.Values);
        var approvedVariantIds = approvedStatuses.Select(x => x.ExternalVariantId!).ToList();
        if (approvedVariantIds.Distinct(StringComparer.Ordinal).Count() != approvedVariantIds.Count)
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_VARIANT_ID_DUPLICATE",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_VARIANT_ID_DUPLICATE",
                    $"{marketplaceName} onay yanıtı birden fazla {keyLabel} için aynı variantId değerini döndürdü."),
                cancellationToken, payload.NotSentVariantIds);
        // n11 groups a model's colour cards under one product (productMainId is the model code), so its id is held by the
        // family's first approved card; a sibling card is then not a conflict and goes live without a product link.
        // Pazarama does the same: the family's cards share one groupCode (from the model code), its product identity.
        var contentHeldByFamily = false;
        // The card's own Trendyol link when it is only the unapproved list's placeholder (model code): replaced below by
        // the content the approval answered, or dropped when that content is a sibling card's of the same model.
        MarketplaceProductLink? placeholderProductLink = null;
        if (approvedContentIds.Count > 0)
        {
            var localProductLink = await db.MarketplaceProductLinks.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == payload.ProductId, cancellationToken);
            if (localProductLink is not null && isPlaceholder(localProductLink.ExternalId)) placeholderProductLink = localProductLink;
            var holders = await db.MarketplaceProductLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && approvedContentIds.Contains(x.ExternalId) && x.ProductId != payload.ProductId)
                .Select(x => x.ProductId)
                .ToListAsync(cancellationToken);
            // Trendyol may file a colour sent again from the unapproved list into a content a sibling card of the model
            // already holds; that card keeps the content and this one goes live by its variants.
            if (holders.Count > 0 && (isN11 || isPazarama || placeholderProductLink is not null))
            {
                var family = await jobs.FamilyProductIdsAsync(tenantId, payload.ProductId, cancellationToken);
                contentHeldByFamily = holders.All(family.Contains);
            }
            // A PTT AVM model family is one product under the parent barcode: every colour card's variants answer with
            // that product's id, which the family's first approved card holds.
            if (holders.Count > 0 && isPttAvm)
                contentHeldByFamily = holders.All((await jobs.FamilyProductIdsAsync(tenantId, payload.ProductId, cancellationToken)).Contains);
            if (holders.Count > 0 && !contentHeldByFamily)
                return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                    JobExecutionResult.ManualReview("PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                        $"{marketplaceName} ürün kimliği başka bir yerel ürünle eşleşiyor."),
                    cancellationToken, payload.NotSentVariantIds);
            if (localProductLink is not null && placeholderProductLink is null && !approvedContentIds.Contains(localProductLink.ExternalId, StringComparer.Ordinal))
                return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                    JobExecutionResult.ManualReview("PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                        $"Yerel ürün daha önce farklı bir {marketplaceName} ürün kimliğiyle eşleştirilmiş."),
                    cancellationToken, payload.NotSentVariantIds);
        }
        if (approvedVariantIds.Count > 0
            && await db.MarketplaceVariantLinks.AsNoTracking()
                .AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && approvedVariantIds.Contains(x.ExternalId)
                    && !localVariantIds.Contains(x.VariantId), cancellationToken))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                    $"{marketplaceName} varyant kimliği başka bir yerel varyantla eşleşiyor."),
                cancellationToken, payload.NotSentVariantIds);
        var approvedVariantByLocalId = candidates
            .Where(listing => remoteByBarcode[approvalKey(listing)!].Status == "APPROVED")
            .ToDictionary(listing => listing.VariantId, listing => remoteByBarcode[approvalKey(listing)!].ExternalVariantId!, EqualityComparer<Guid>.Default);
        var localVariantLinks = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && localVariantIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
        if (localVariantLinks.Any(link => approvedVariantByLocalId.TryGetValue(link.VariantId, out var expectedExternalId) && !string.Equals(link.ExternalId, expectedExternalId, StringComparison.Ordinal) && !isPlaceholder(link.ExternalId)))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                JobExecutionResult.ManualReview("PRODUCT_APPROVAL_IDENTITY_CONFLICT",
                    $"Yerel varyant daha önce farklı bir {marketplaceName} varyant kimliğiyle eşleştirilmiş."),
                cancellationToken, payload.NotSentVariantIds);

        // The barcode PTT AVM keeps the family by, as this publication's create request named it: the link carries it to every
        // later price and stock send (PttAvmPriceInventoryBuild).
        var familyCode = isPttAvm && approvedContentIds.Count == 1
            && (await jobs.PttAvmPublicationFamilyAsync(tenantId, connectionId, payload.ProductId, payload.PayloadHash, cancellationToken)).Family is { } sentFamily
            ? sentFamily.Barcode.Trim() : null;
        return await ApplyApprovalStatuses(tenantId, connectionId, payload, profile, listings, candidates, states, remoteByBarcode, approvalKey, isTrendyol, isPazarama,
            marketplaceName, approvedContentIds, hasSplitApprovedContents, contentHeldByFamily, familyCode, placeholderProductLink, approvedBefore, cancellationToken);
    }

    // The candidates' statuses and links written in one transaction, the card's roll-up, and the job's outcome.
    private async Task<JobExecutionResult> ApplyApprovalStatuses(Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload payload,
        ChannelListingProfile profile, List<ChannelListingVariant> listings, List<ChannelListingVariant> candidates, Dictionary<Guid, MarketplaceListingState> states,
        Dictionary<string, RemotePublicationStatus> remoteByBarcode, Func<ChannelListingVariant, string?> approvalKey, bool isTrendyol, bool isPazarama, string marketplaceName,
        List<string> approvedContentIds, bool hasSplitApprovedContents, bool contentHeldByFamily, string? familyCode, MarketplaceProductLink? placeholderProductLink,
        Dictionary<Guid, MarketplaceVariantLink> approvedBefore, CancellationToken cancellationToken)
    {
        var live = 0;
        var rejected = listings.Count - candidates.Count;
        var pending = 0;
        var exceptional = 0;
        var unconfirmedNotFound = 0;
        // Of the approved-before variants: those not found once (asked again) and those not found twice (gone).
        var askedAgain = 0;
        var missing = new HashSet<Guid>();
        string? firstCode = listings.Where(x => string.Equals(x.ActualStatus, "CREATE_REJECTED", StringComparison.Ordinal)
            || string.Equals(x.ActualStatus, "UPDATE_REJECTED", StringComparison.Ordinal))
            .Select(x => x.RejectionCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (placeholderProductLink is not null)
            await jobs.ReplacePlaceholderProductLink(placeholderProductLink.TenantId, placeholderProductLink.Id, contentHeldByFamily ? null : approvedContentIds[0], cancellationToken);
        else if (approvedContentIds.Count == 1 && !contentHeldByFamily)
            await jobs.UpsertMarketplaceProductLink(tenantId, connectionId, payload.ProductId, approvedContentIds[0], familyCode, cancellationToken);
        foreach (var listing in candidates)
        {
            var remote = remoteByBarcode[approvalKey(listing)!];
            var settled = approvedBefore.TryGetValue(listing.VariantId, out var approvedLink) ? ApprovedListingAnswers.Settle(approvedLink, remote, timeProvider.GetUtcNow()) : null;
            // The adapters answer only these shared words: a state they do not recognise is UNKNOWN and a closed listing
            // ARCHIVED, both of which go to review here (never read as waiting or live).
            var localStatus = settled ?? remote.Status switch
            {
                "APPROVED" => "LIVE",
                "PENDING_APPROVAL" => "APPROVAL_PENDING",
                // A barcode whose create was never confirmed stays unknown while not found, and goes to review after 24 h.
                "NOT_FOUND" => ProductApprovalReconciliationPolicy.NotFoundStatus(listing.ActualStatus, payload.StartedAt, timeProvider.GetUtcNow(), listing.RejectionCode),
                "REJECTED" => "REJECTED",
                "ARCHIVED" => "ARCHIVED",
                "LOCKED" => "LOCKED",
                "BLACKLISTED" => "BLACKLISTED",
                _ => "MANUAL_REVIEW"
            };
            var code = localStatus switch
            {
                "REJECTED" => SafeCode(remote.RejectionCode ?? "PRODUCT_APPROVAL_REJECTED"),
                "ARCHIVED" => "REMOTE_PRODUCT_ARCHIVED",
                "LOCKED" => "REMOTE_PRODUCT_LOCKED",
                "BLACKLISTED" => "REMOTE_PRODUCT_BLACKLISTED",
                "MANUAL_REVIEW" when remote.Status == "NOT_FOUND" => ProductApprovalReconciliationPolicy.UnconfirmedNotFoundCode,
                "MANUAL_REVIEW" => "PRODUCT_APPROVAL_STATUS_UNKNOWN",
                _ => null
            };
            listing.ActualStatus = localStatus;
            listing.DesiredStatus = "LIVE";
            listing.RejectionCode = code;
            if (states.TryGetValue(listing.VariantId, out var state))
            {
                state.DesiredStatus = "LIVE";
                // A variant that was live keeps its sale state while it is not found: its link holds the sends (ListingSendHold), and
                // lets them go again when a read sees the listing.
                state.ActualStatus = settled is null ? localStatus : ListingSaleStatePolicy.AfterUpdate(state.ActualStatus, localStatus);
                state.LastRejectionCode = code;
                state.BumpVersion();
            }

            switch (localStatus)
            {
                case ApprovedListingAnswers.Missing when settled is not null: missing.Add(listing.VariantId); break;
                case ApprovedListingAnswers.Pending when settled is not null: pending++; askedAgain++; break;
                case "LIVE":
                    await jobs.UpsertMarketplaceVariantLink(tenantId, connectionId, listing.VariantId, remote.ExternalVariantId!, cancellationToken, replacePlaceholder: isTrendyol);
                    live++;
                    break;
                case "REJECTED": rejected++; firstCode ??= code; break;
                case "APPROVAL_PENDING" or ProductBatchResultPolicy.ResultUnknownStatus: pending++; break;
                default:
                    exceptional++; firstCode ??= code;
                    if (code == ProductApprovalReconciliationPolicy.UnconfirmedNotFoundCode) unconfirmedNotFound++;
                    break;
            }
        }

        profile.DesiredStatus = "LIVE";
        if (exceptional > 0)
        {
            profile.ActualStatus = "MANUAL_REVIEW";
            profile.LastRejectionCode = hasSplitApprovedContents ? ProductApprovalReconciliationPolicy.SplitApprovedContentsCode : firstCode;
        }
        else if (pending > 0)
        {
            profile.ActualStatus = live + rejected > 0 ? "APPROVAL_PARTIAL_PENDING" : "APPROVAL_PENDING";
            profile.LastRejectionCode = hasSplitApprovedContents ? ProductApprovalReconciliationPolicy.SplitApprovedContentsCode : firstCode;
        }
        else if (live == listings.Count)
        {
            profile.ActualStatus = "LIVE";
            profile.LastRejectionCode = hasSplitApprovedContents ? ProductApprovalReconciliationPolicy.SplitApprovedContentsCode : null;
            if (!hasSplitApprovedContents)
                await jobs.MarkProductLinkPublished(tenantId, connectionId, payload.ProductId, cancellationToken);
        }
        else if (hasSplitApprovedContents && live > 0)
        {
            profile.ActualStatus = "PARTIAL_LIVE";
            profile.LastRejectionCode = ProductApprovalReconciliationPolicy.SplitApprovedContentsCode;
        }
        else if (missing.Count > 0 && rejected == 0)
        {
            // What is left is live; with nothing left the card's state is unknown and its links say "Bulunamadı" (ProductListingHealth).
            profile.ActualStatus = live > 0 ? "LIVE" : ApprovedListingAnswers.Missing;
            profile.LastRejectionCode = null;
        }
        else if (rejected == listings.Count)
        {
            profile.ActualStatus = "REJECTED";
            profile.LastRejectionCode = firstCode;
        }
        else
        {
            profile.ActualStatus = "PARTIAL_REJECTED";
            profile.LastRejectionCode = firstCode;
        }
        profile.BumpVersion();
        await jobs.RecordJobVariantResults(tenantId, payload.JobId, MarketplaceJobTypes.ProductApprovalReconcile, listings,
            candidates.ToDictionary(x => x.VariantId, x => remoteByBarcode[approvalKey(x)!].RejectionCode), cancellationToken, payload.PayloadHash, states);
        ApprovedListingAnswers.MarkResults(db, payload.JobId, missing);
        if (missing.Count > 0) await jobs.RecordListingNotFound(tenantId, connectionId, missing.Count, cancellationToken);
        // ARC-002 F5a: a Trendyol placeholder link that took the approved variant id (UpsertMarketplaceVariantLink) is a new address
        // (K-3); its offers are unsent right before the save.
        await ChannelOfferSendMarks.SettleAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await CreatedOfferPrices.RecordAsync(db, tenantId, connectionId, payload.ProductId, payload.PayloadHash,
            [.. candidates.Where(x => x.ActualStatus == "LIVE").Select(x => CreatedOfferPrices.Read(x.VariantId, remoteByBarcode[approvalKey(x)!].RawJson, namesPrices: isPazarama))], cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        if (ProductApprovalReconciliationPolicy.KeepsCheckingSiblings(exceptional, unconfirmedNotFound, pending))
            return JobExecutionResult.Retry("PRODUCT_APPROVAL_PENDING",
                $"{marketplaceName} ürün onayı kartın diğer varyantları için sürüyor; bulunamayan varyant incelemede.",
                ProductApprovalReconciliationPolicy.PendingRecheckDelay(payload.StartedAt, payload.DeadlineAt, timeProvider.GetUtcNow()));
        if (exceptional > 0) return JobExecutionResult.ManualReview(firstCode ?? "PRODUCT_APPROVAL_REVIEW_REQUIRED", $"{marketplaceName} ürün onayında operatör incelemesi gerektiren terminal durum oluştu.");
        if (pending > 0 && askedAgain == pending) return ApprovedListingAnswers.AskAgain(askedAgain);
        if (pending > 0) return JobExecutionResult.Retry("PRODUCT_APPROVAL_PENDING", $"{marketplaceName} ürün onayı henüz tamamlanmadı.",
            ProductApprovalReconciliationPolicy.PendingRecheckDelay(payload.StartedAt, payload.DeadlineAt, timeProvider.GetUtcNow()));
        if (live == listings.Count) return JobExecutionResult.Success();
        if (missing.Count > 0 && rejected == 0) return ApprovedListingAnswers.Ended(missing.Count);
        return rejected == listings.Count
            ? JobExecutionResult.Blocked("PRODUCT_APPROVAL_REJECTED", $"{marketplaceName} ürün onayı tüm varyantlar için reddedildi.")
            : JobExecutionResult.Blocked("PRODUCT_APPROVAL_PARTIAL_REJECTION", $"{marketplaceName} ürün onayı bazı varyantlar için reddedildi.");
    }

    // How many of a connection's other waiting approval checks one run settles with the lists it read.
    internal const int ConnectionApprovalSiblingLimit = 200;

    // Pazarama keeps every product's approval state on its approved and unapproved lists. The approval check that runs
    // walks those lists once (ProductApprovalReconciliationPolicy.ListWalkBudget decides whether that is cheaper than
    // asking per barcode) and settles with them its own card and every other card of the connection still waiting for
    // approval, each through the same per-card rules (identity checks, the family's shared group code, the profile's
    // LIVE / partial / rejected roll-up and the card's own deadline). A card the lists did not show is asked on its own,
    // as before. Every settled card's job is completed or rescheduled on its own schedule with a check recorded, so the
    // youngest waiting card sets the pace and the others are read along with it instead of each calling Pazarama.
    // Jobs queued before this change carry the same per-card payload and are settled the same way.
    internal async Task<JobExecutionResult> ReconcileConnectionApprovals(Guid tenantId, Guid connectionId,
        ProductApprovalReconciliationJobPayload payload, string correlationId, IProductApprovalSnapshotPort snapshotPort,
        CancellationToken cancellationToken)
    {
        var siblings = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.Id != payload.JobId
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AttemptCount < x.MaxAttempts)
            .OrderBy(x => x.CreatedAt)
            .Take(ConnectionApprovalSiblingLimit)
            .ToListAsync(cancellationToken);
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var waiting = new List<(IntegrationJob Job, ProductApprovalReconciliationJobPayload Payload)>();
        foreach (var sibling in siblings)
        {
            ProductApprovalReconciliationJobPayload? parsed = null;
            try { parsed = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(sibling.PayloadJson, options); }
            catch (JsonException) { }
            // A card whose payload does not hold runs on its own and is refused there.
            if (parsed is null || parsed.JobId != sibling.Id || parsed.ProductId == Guid.Empty || parsed.ProfileId == Guid.Empty || string.IsNullOrWhiteSpace(parsed.PayloadHash) || parsed.DeadlineAt <= parsed.StartedAt) continue;
            if (parsed.ProfileId == payload.ProfileId) continue;
            waiting.Add((sibling, parsed));
        }

        var profileIds = waiting.Select(x => x.Payload.ProfileId).Append(payload.ProfileId).Distinct().ToArray();
        var waitingBarcodes = await db.ChannelListingVariants.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && profileIds.Contains(x.ProfileId) && x.ActualStatus != "LIVE" && x.ActualStatus != "CREATE_REJECTED" && x.ActualStatus != "UPDATE_REJECTED", cancellationToken);
        var linkedVariants = await db.MarketplaceVariantLinks.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId, cancellationToken);
        var unsettledListings = await db.MarketplaceListingStates.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ActualStatus != "LIVE", cancellationToken);
        var budget = ProductApprovalReconciliationPolicy.ListWalkBudget(waitingBarcodes, linkedVariants, unsettledListings);
        if (budget == 0) return await ReconcileProductApprovalCore(tenantId, connectionId, payload, correlationId, null, cancellationToken);

        jobs.TrackRequest();
        var snapshot = await snapshotPort.ReadApprovalSnapshotAsync(jobs.Context(tenantId, connectionId, correlationId, $"product-approval-lists:{connectionId:N}"), budget, cancellationToken);
        if (!snapshot.IsSuccess)
        {
            jobs.TrackResultFailure(snapshot.Error);
            var adapterResult = JobExecutionResult.FromAdapterError(snapshot.Error!);
            // A quota or network refusal: this check waits like any other read. Anything else leaves this card to its
            // per-barcode lookup, which reports its own answer.
            if (adapterResult.Kind == JobCompletionKind.Retry) return adapterResult;
            return await ReconcileProductApprovalCore(tenantId, connectionId, payload, correlationId, null, cancellationToken);
        }

        var listed = snapshot.Value!.ByBarcode;
        var result = await ReconcileProductApprovalCore(tenantId, connectionId, payload, correlationId, listed, cancellationToken);
        if (result.Kind == JobCompletionKind.Retry && !JobWaitingPolicy.IsWaiting(result)) return result;
        foreach (var (sibling, siblingPayload) in waiting)
        {
            var settled = await ReconcileProductApprovalCore(tenantId, connectionId, siblingPayload, sibling.CorrelationId, listed, cancellationToken);
            // A per-barcode lookup the lists did not answer was refused for quota or network: the remaining cards run
            // on their own schedule instead.
            if (settled.Kind == JobCompletionKind.Retry && !JobWaitingPolicy.IsWaiting(settled)) break;
            await RecordSiblingApprovalCheck(sibling, settled, cancellationToken);
        }
        return result;
    }

    // Records on a card's own job the check another card's run made for it: one attempt, completed now, and the job
    // finished or planned for its next check, as the lease service would have done had the job run itself.
    private async Task RecordSiblingApprovalCheck(IntegrationJob job, JobExecutionResult result, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        job.AttemptCount++;
        if (JobWaitingPolicy.IsWaiting(result) && JobLeaseService.AllowanceAge(job, now) < JobWaitingPolicy.FreeWaitingWindow(job.JobType))
        {
            job.MaxAttempts++;
            job.WaitingChecks++;
        }
        var kind = result.Kind == JobCompletionKind.Retry && job.AttemptCount >= job.MaxAttempts ? JobCompletionKind.Dead : result.Kind;
        job.Status = kind switch
        {
            JobCompletionKind.Succeeded => JobStatus.Succeeded,
            JobCompletionKind.Retry => JobStatus.RetryScheduled,
            JobCompletionKind.Blocked when JobLeaseService.CancelsWhenSuperseded(result.ErrorCode) => JobStatus.Cancelled,
            JobCompletionKind.Blocked => JobStatus.Blocked,
            JobCompletionKind.ManualReview => JobStatus.ManualReview,
            _ => JobStatus.Dead
        };
        job.StartedAt ??= now;
        job.CompletedAt = kind == JobCompletionKind.Retry ? null : now;
        if (kind == JobCompletionKind.Retry)
            job.AvailableAt = now.Add(result.RetryAfter is { } delay && delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(5));
        job.LastErrorCode = kind == JobCompletionKind.Dead && result.Kind == JobCompletionKind.Retry ? result.ErrorCode ?? "MAX_ATTEMPTS_EXHAUSTED" : result.ErrorCode;
        // Written beside the lease service's completion, so it masks the connection's saved keys the same way (JobErrorMask).
        var summary = errorMask is null ? result.ErrorSummary : await errorMask.MaskedAsync(db, job.TenantId, job.ConnectionId, result.ErrorSummary, cancellationToken);
        job.LastErrorSummary = summary;
        job.BumpVersion();
        var attempt = new JobAttempt
        {
            Id = Guid.NewGuid(),
            TenantId = job.TenantId,
            JobId = job.Id,
            AttemptNumber = job.AttemptCount,
            StartedAt = now,
            CompletedAt = now,
            Succeeded = kind == JobCompletionKind.Succeeded,
            ErrorCode = job.LastErrorCode,
            ErrorSummary = summary is null ? "Bağlantının bekleyen ürünleriyle birlikte tek liste okumasında kontrol edildi." : $"{summary} Bağlantının bekleyen ürünleriyle birlikte tek liste okumasında kontrol edildi."
        };
        db.JobAttempts.Add(attempt);
        var outboxEvent = JobLeaseService.NewJobEvent(job, now);
        db.IntegrationOutboxEvents.Add(outboxEvent);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The job changed meanwhile (an operator cancelled or retried it): it keeps that change; the card's
            // listing state this check wrote stands, as it is what the marketplace answered.
            db.Entry(job).State = EntityState.Detached;
            db.Entry(attempt).State = EntityState.Detached;
            db.Entry(outboxEvent).State = EntityState.Detached;
        }
    }

    private async Task<JobExecutionResult> ReconcileHepsiburadaProductApproval(Guid tenantId, Guid connectionId,
        ProductApprovalReconciliationJobPayload payload, ChannelListingProfile profile, IReadOnlyList<ChannelListingVariant> listings,
        IReadOnlyDictionary<Guid, MarketplaceListingState> states, string correlationId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payload.ExternalOperationId))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "HEPSIBURADA_TRACKING_ID_REQUIRED",
                JobExecutionResult.ManualReview("HEPSIBURADA_TRACKING_ID_REQUIRED",
                    "Hepsiburada ürün durumunu uzlaştırmak için import trackingId bulunamadı."),
                cancellationToken, payload.NotSentVariantIds);

        jobs.TrackRequest();
        var operation = await products.GetOperationAsync(jobs.Context(tenantId, connectionId, correlationId, $"hepsiburada-product-approval:{profile.Id:N}:{payload.ExternalOperationId}"), payload.ExternalOperationId, cancellationToken);
        if (!operation.IsSuccess)
        {
            jobs.TrackResultFailure(operation.Error);
            var mapped = JobExecutionResult.FromAdapterError(operation.Error!);
            return mapped.Kind == JobCompletionKind.Retry
                ? mapped
                : await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", operation.Error!.Code,
                    JobExecutionResult.ManualReview(operation.Error.Code, operation.Error.SafeMessage, operation.Error.RemoteRequestId),
                    cancellationToken, payload.NotSentVariantIds);
        }
        if (string.Equals(operation.Value!.Status, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
            return JobExecutionResult.Retry("HEPSIBURADA_PRODUCT_IMPORT_PENDING", "Hepsiburada ürün dosyası hâlâ işleniyor.",
                ProductApprovalReconciliationPolicy.HepsiburadaRecheckDelay(payload.StartedAt, payload.DeadlineAt, timeProvider.GetUtcNow(), fileInProgress: true), payload.ExternalOperationId);
        if (!string.Equals(operation.Value.Status, "COMPLETED", StringComparison.OrdinalIgnoreCase))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "HEPSIBURADA_PRODUCT_IMPORT_STATUS_UNKNOWN",
                JobExecutionResult.ManualReview("HEPSIBURADA_PRODUCT_IMPORT_STATUS_UNKNOWN",
                    "Hepsiburada ürün dosyası tanınmayan terminal durum döndürdü.", payload.ExternalOperationId),
                cancellationToken, payload.NotSentVariantIds);

        // The trackingId answers the variants this file carried: a send of only a card's new sizes (PublicationUnsentVariants,
        // 5-11 Nov) leaves the sizes already on sale out of the file. Those keep the earlier payload's hash and stay as
        // they are (scan A-2, 13 Nov 2026: they fell to manual review with the whole card).
        var keptLive = listings.Count(listing => states.TryGetValue(listing.VariantId, out var held) && !string.Equals(held.PayloadHash, payload.PayloadHash, StringComparison.Ordinal));
        var allListings = listings;
        listings = listings.Where(listing => !states.TryGetValue(listing.VariantId, out var held) || string.Equals(held.PayloadHash, payload.PayloadHash, StringComparison.Ordinal)).ToList();
        var expectedSkus = listings.Select(x => x.ExternalSku ?? "").ToArray();
        // A product update's trackingId answers by hbSku (ProductUpdateStatus): read under each variant's stock code.
        var lines = (await jobs.HepsiburadaLinesByStockCodeAsync(tenantId, connectionId, operation.Value.Lines, allListings, cancellationToken)).Where(x => !string.IsNullOrWhiteSpace(x.ExternalKey)).ToList();
        // A line of this card's own size that a newer send now answers for (another payload's hash: live 1 Dec 2026, the
        // 16:29 update took over two sizes of the 13:31 create file) or that this check leaves out is not this check's:
        // it is set aside, not a broken answer. Only a code that is no size of the card breaks the contract.
        var cardSkus = (await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).Select(x => x.ExternalSku).ToListAsync(cancellationToken))
            .Where(sku => !string.IsNullOrWhiteSpace(sku)).Select(sku => sku!.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        lines = lines.Where(line => expectedSkus.Contains(line.ExternalKey.Trim(), StringComparer.OrdinalIgnoreCase) || !cardSkus.Contains(line.ExternalKey.Trim())).ToList();
        lines = HepsiburadaMissingLines.AsWaiting(lines, expectedSkus);
        if (listings.Count == 0
            || expectedSkus.Any(string.IsNullOrWhiteSpace)
            || expectedSkus.Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedSkus.Length
            || lines.Count != listings.Count
            || lines.GroupBy(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", JobExecutionResult.ManualReview("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID",
                $"Hepsiburada trackingId satırları merchantSku üzerinden listing'lerle bire bir eşleşmiyor (beklenen: {VariantIssueText.CodeList(expectedSkus)}; gelen: {VariantIssueText.CodeList(lines.Select(x => x.ExternalKey))}).",
                payload.ExternalOperationId), cancellationToken, payload.NotSentVariantIds);
        var byMerchantSku = lines.ToDictionary(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase);
        if (expectedSkus.Any(sku => !byMerchantSku.ContainsKey(sku)) || byMerchantSku.Keys.Any(sku => !expectedSkus.Contains(sku, StringComparer.OrdinalIgnoreCase)))
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID",
                JobExecutionResult.ManualReview("HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID",
                    "Hepsiburada trackingId sonucu eksik veya gönderilmemiş merchantSku içeriyor.", payload.ExternalOperationId),
                cancellationToken, payload.NotSentVariantIds);

        var variantIds = listings.Select(x => x.VariantId).ToArray();
        var existingLinks = await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var live = 0;
        var rejected = 0;
        var pending = 0;
        var manualReview = 0;
        var partlyApproved = 0;
        var catalogPending = 0;
        var pendingListing = new HashSet<Guid>();
        string? firstCode = null;
        foreach (var listing in listings)
        {
            var line = byMerchantSku[listing.ExternalSku!];
            var remoteStatus = line.Status?.ToUpperInvariant() ?? "";
            // A line Hepsiburada still processes (importStatus PROCESSING without a product status, Retryable) has no answer
            // yet: it waits like one in review (the check comes back within its deadline), never refused, never linked.
            // A file line refused with Hepsiburada's documented "Can not update product in matched or in catalog progress
            // status" (Katalog Sürecinde / Ön Katalog Eşleşen, hepsiburada-api-son.md :634-643) is the product already in
            // Hepsiburada's catalog process: it waits for Hepsiburada, it is not refused (live 1 Dec 2026, RYP003T04/11/12).
            // A create's file line only: an update of a listing on sale refused with that text keeps its normal handling.
            var inCatalogProcess = !line.Succeeded && !line.Retryable && !IsHepsiburadaUpdateLine(line) && HepsiburadaListingPendingPolicy.SaysInCatalogProcess(line);
            // The trackingId's answer does not change while the product waits there: a listing read (Ürün Aktar,
            // LISTING_VERIFY) that saw the variant on sale since settles it (review of 2 Dec 2026, item 7).
            var seenOnSale = inCatalogProcess && existingLinks.TryGetValue(listing.VariantId, out var seenLink) && seenLink.HealthStatus is null && await jobs.LinkEverConfirmedLiveAsync(seenLink, cancellationToken);
            if (inCatalogProcess && !seenOnSale) catalogPending++;
            var localStatus = seenOnSale ? "LIVE"
                : !line.Succeeded && line.Retryable || inCatalogProcess
                ? "APPROVAL_PENDING"
                : !line.Succeeded || remoteStatus is "MISSING_INFO" or "URUN_BILGILERI_EKSIK" or "REJECTED"
                ? "REJECTED"
                : remoteStatus is "MATCHED" or "SATISA_HAZIR" or "SALE_READY" or "UPDATE_APPROVED" or "UPDATE_PARTIALLY_APPROVED"
                    ? "LIVE"
                    : remoteStatus is "UPDATE_IN_REVIEW" or "WAITING" or "INCELENECEK" or "GOREV_ACILMIS" or "ESLESEN" or "PRE_MATCHED"
                        or "MATCHED_WITH_STAGED" or "ON_KATALOG_ESLESEN" or "CREATED" or "KATALOG_SURECINDE" or "APPROVAL_PENDING"
                        or "WAITING_APPROVAL"
                        ? "APPROVAL_PENDING"
                        : "MANUAL_REVIEW";
            var rejection = localStatus switch
            {
                "REJECTED" => SafeCode(line.ErrorCode ?? (remoteStatus == "MISSING_INFO" ? "PRODUCT_MISSING_INFO" : "PRODUCT_IMPORT_REJECTED")),
                "MANUAL_REVIEW" => "HEPSIBURADA_PRODUCT_STATUS_UNKNOWN",
                _ => null
            };
            if (localStatus == "LIVE" && !seenOnSale)
            {
                if (string.IsNullOrWhiteSpace(line.ExternalId)
                    || await db.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalId == line.ExternalId && x.VariantId != listing.VariantId, cancellationToken)
                    || (existingLinks.TryGetValue(listing.VariantId, out var priorLink) && !string.Equals(priorLink.ExternalId, line.ExternalId, StringComparison.Ordinal)))
                {
                    localStatus = "MANUAL_REVIEW";
                    rejection = "HEPSIBURADA_PRODUCT_IDENTITY_CONFLICT";
                }
                else
                    // A create's file line (not an update of a listing on sale) says the product matched; its listing may not
                    // be on the listing service yet: no price or stock until a listing read sees it.
                    await jobs.UpsertMarketplaceVariantLink(tenantId, connectionId, listing.VariantId, line.ExternalId, cancellationToken, listingPending: !IsHepsiburadaUpdateLine(line));
                if (remoteStatus == "UPDATE_PARTIALLY_APPROVED" && localStatus == "LIVE") { rejection = "HEPSIBURADA_UPDATE_PARTIALLY_APPROVED"; partlyApproved++; }
            }
            // Only a link never confirmed live (no listing read, no lookup found, no applied price/stock send) waits for its
            // listing: a variant on sale is never taken off price/stock sends by this path (review of 1 Dec 2026).
            else if (inCatalogProcess && existingLinks.TryGetValue(listing.VariantId, out var catalogLink) && !await jobs.LinkEverConfirmedLiveAsync(catalogLink, cancellationToken)
                && HepsiburadaListingPendingPolicy.MarkPending(catalogLink, timeProvider.GetUtcNow()))
                pendingListing.Add(listing.VariantId);
            // A product waiting for its listing that Hepsiburada refused or could not tell: the wait ends, shown with the reason.
            if (localStatus is "REJECTED" or "MANUAL_REVIEW" && existingLinks.TryGetValue(listing.VariantId, out var waitingLink))
                HepsiburadaListingPendingPolicy.EndPending(waitingLink, rejection, timeProvider.GetUtcNow());
            // İşlem Takibi names a variant that waits for its listing ("onay bekliyor").
            if (db.MarketplaceVariantLinks.Local.Any(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == listing.VariantId && x.HealthStatus == MarketplaceVariantLinkHealth.ListingPending))
                pendingListing.Add(listing.VariantId);
            listing.ActualStatus = localStatus;
            listing.DesiredStatus = "LIVE";
            listing.RejectionCode = rejection;
            if (states.TryGetValue(listing.VariantId, out var state))
            {
                // An update of a variant on sale that waits in review or was refused leaves it selling what it had.
                state.ActualStatus = ListingSaleStatePolicy.AfterImportResult(state.ActualStatus, localStatus);
                state.DesiredStatus = "LIVE";
                state.LastRejectionCode = rejection;
                state.BumpVersion();
            }
            switch (localStatus)
            {
                case "LIVE": live++; break;
                case "REJECTED": rejected++; firstCode ??= rejection; break;
                case "APPROVAL_PENDING": pending++; break;
                default: manualReview++; firstCode ??= rejection; break;
            }
        }

        // The sizes left out of this file were already on sale (the stale-payload check above lets only LIVE ones by).
        live += keptLive;
        profile.DesiredStatus = "LIVE";
        profile.LastRejectionCode = firstCode;
        profile.ActualStatus = manualReview > 0 ? "MANUAL_REVIEW"
            : pending > 0 ? (live + rejected > 0 ? "APPROVAL_PARTIAL_PENDING" : "APPROVAL_PENDING")
            : live == allListings.Count ? "LIVE"
            : rejected == allListings.Count ? "REJECTED"
            : "PARTIAL_REJECTED";
        profile.BumpVersion();
        await jobs.RecordJobVariantResults(tenantId, payload.JobId, MarketplaceJobTypes.ProductApprovalReconcile, listings,
            listings.ToDictionary(x => x.VariantId, x => WaitingReason(x, byMerchantSku[x.ExternalSku!])
                ?? (pendingListing.Contains(x.VariantId) ? MarketplaceVariantLinkHealth.ListingPendingReason : LineReason(byMerchantSku[x.ExternalSku!]))), cancellationToken, payload.PayloadHash, states);
        // Settled by the trackingId alone, no listing read: the price its create carried is not recorded here. The next listing verification
        // that shows the variant at that price records it, LIVE by then or not (VariantLinkBookkeeping.MarkVariantLinksSeen, CreatedOfferPrices).
        await db.SaveChangesAsync(cancellationToken);
        if (manualReview > 0) return JobExecutionResult.ManualReview(firstCode ?? "HEPSIBURADA_PRODUCT_STATUS_UNKNOWN", "Hepsiburada ürün durum eşlemesi veya HB SKU kimliği belirsiz; manuel inceleme gerekir.", payload.ExternalOperationId);
        // A product waiting in Hepsiburada's catalog process from an earlier upload: the trackingId answers the same until a
        // listing read sees it or the deadline ends the wait, so it is read seldom (HepsiburadaListingPendingPolicy.CatalogProcessRecheck).
        if (pending > 0 && pending == catalogPending)
            return JobExecutionResult.Retry("HEPSIBURADA_PRODUCT_CATALOG_PROCESS",
                $"Hepsiburada ürün katalog sürecinde. {ProductBatchResultPolicy.HepsiburadaCatalogProcessNote}",
                ProductApprovalReconciliationPolicy.NotPastDeadline(HepsiburadaListingPendingPolicy.CatalogProcessRecheck(timeProvider.GetUtcNow() - payload.StartedAt), payload.DeadlineAt, timeProvider.GetUtcNow()), payload.ExternalOperationId);
        if (pending > 0) return JobExecutionResult.Retry("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", "Hepsiburada ürün inceleme/eşleşme süreci henüz tamamlanmadı.",
            ProductApprovalReconciliationPolicy.HepsiburadaRecheckDelay(payload.StartedAt, payload.DeadlineAt, timeProvider.GetUtcNow()), payload.ExternalOperationId);
        if (rejected > 0) return JobExecutionResult.Blocked(rejected == allListings.Count ? "HEPSIBURADA_PRODUCT_REJECTED"
            : "HEPSIBURADA_PRODUCT_PARTIAL_REJECTION",
            $"Hepsiburada ürün import sonucu eksik bilgi veya ret içeriyor.{RejectionReasons(listings.Where(x => x.ActualStatus == "REJECTED").Select(x => byMerchantSku[x.ExternalSku!]))}",
            payload.ExternalOperationId);
        if (partlyApproved > 0) return JobExecutionResult.SuccessWithNote("HEPSIBURADA_UPDATE_PARTIALLY_APPROVED", $"{partlyApproved} varyantın güncellemesi Hepsiburada'da kısmen onaylandı; yalnız onaylanan alanlar uygulandı.");
        return JobExecutionResult.Success();
    }

    // What Hepsiburada said on an accepted line that still waits ("Görev açılmış" and what its task asks for); null when nothing.
    private static string? WaitingReason(ChannelListingVariant listing, RemoteOperationLine line) =>
        listing.ActualStatus == "APPROVAL_PENDING" && line.Succeeded ? JobVariantResultPolicy.Reason(line.Reasons ?? []) : null;

    internal const string ShopifyHiddenCode = "SHOPIFY_PRODUCT_HIDDEN";

    // Shopify answers each SKU at once. Every SKU missing from the store resets the card to unpublished; every SKU on
    // an active product makes it live. A draft product or a SKU not shown yet waits for the next check; anything else
    // (a read that fails, an archived product, an unknown status) leaves the state for a person to look at instead of guessing. A model family shares one Shopify product, so no product
    // link is written here: the store's product is not this card's alone.
    private async Task<JobExecutionResult> ReconcileShopifyPublication(
        Guid tenantId,
        Guid connectionId,
        ProductApprovalReconciliationJobPayload payload,
        ChannelListingProfile profile,
        IReadOnlyList<ChannelListingVariant> listings,
        IReadOnlyList<ChannelListingVariant> candidates,
        IReadOnlyDictionary<Guid, MarketplaceListingState> states,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var remote = new List<RemotePublicationStatus>(candidates.Count);
        foreach (var listing in candidates)
        {
            var sku = listing.ExternalSku!;
            jobs.TrackRequest();
            var result = await products.GetPublicationStatusAsync(jobs.Context(tenantId, connectionId, correlationId, $"product-approval:{profile.Id:N}:{sku}"), sku, cancellationToken);
            if (!result.IsSuccess)
            {
                jobs.TrackResultFailure(result.Error);
                var adapterResult = JobExecutionResult.FromAdapterError(result.Error!);
                if (adapterResult.Kind == JobCompletionKind.Retry) return adapterResult;
                return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", result.Error!.Code, JobExecutionResult.ManualReview(result.Error.Code, result.Error.SafeMessage, result.Error.RemoteRequestId), cancellationToken);
            }
            remote.Add(result.Value!);
        }

        if (candidates.Count == listings.Count
            && ProductApprovalReconciliationPolicy.ShouldResetMissingShopifyPublication(listings.Count, remote, await jobs.CreateConfirmedAsync(tenantId, connectionId, payload, cancellationToken), payload.StartedAt, timeProvider.GetUtcNow()))
            return await jobs.ResetMissingPublication(tenantId, connectionId, profile, listings, states, payload.PayloadHash, payload.JobId, cancellationToken);
        // A draft product or a SKU Shopify does not show yet waits like a pending approval elsewhere (until the
        // deadline); an archived product or a status the adapter does not know goes to review.
        if (remote.Count == candidates.Count
            && remote.All(status => status.Status is "APPROVED" or "PENDING_APPROVAL" or "NOT_FOUND")
            && remote.Any(status => status.Status is "PENDING_APPROVAL" or "NOT_FOUND"))
            return JobExecutionResult.Retry("PRODUCT_APPROVAL_PENDING", "Shopify ürünü henüz etkin değil veya stok kodu henüz görünmüyor.",
                ProductApprovalReconciliationPolicy.PendingRecheckDelay(payload.StartedAt, payload.DeadlineAt, timeProvider.GetUtcNow()));
        if (remote.Count != candidates.Count || remote.Any(status => !string.Equals(status.Status, "APPROVED", StringComparison.Ordinal)))
        {
            var missing = remote.Where(status => !string.Equals(status.Status, "APPROVED", StringComparison.Ordinal)).Select(status => new VariantIssueText.Line(status.Barcode, status.Status));
            return await jobs.MarkApprovalResult(tenantId, connectionId, profile, "MANUAL_REVIEW", "SHOPIFY_PUBLICATION_PARTIAL",
                JobExecutionResult.ManualReview("SHOPIFY_PUBLICATION_PARTIAL",
                    $"Shopify'da bu kartın varyantlarının hepsi etkin bir üründe değil: {VariantIssueText.Listed(missing)}."),
                cancellationToken);
        }

        foreach (var (listing, index) in candidates.Select((listing, index) => (listing, index)))
        {
            listing.ActualStatus = "LIVE";
            listing.RejectionCode = null;
            if (states.TryGetValue(listing.VariantId, out var state))
            {
                state.ActualStatus = "LIVE";
                state.LastRejectionCode = null;
                state.BumpVersion();
            }
            // The variant link (not the product link): Shopify answered this SKU's own variant id.
            await jobs.EnsureLiveListingLink(tenantId, connectionId, listing, ShopifyVariantIdOrNull(remote[index].ExternalVariantId), createIfMissing: true, cancellationToken);
        }
        profile.ActualStatus = candidates.Count == listings.Count ? "LIVE" : "PARTIAL_FAILURE";
        profile.LastRejectionCode = null;
        profile.BumpVersion();
        await jobs.RecordJobVariantResults(tenantId, payload.JobId, MarketplaceJobTypes.ProductApprovalReconcile, listings, null, cancellationToken, payload.PayloadHash, states);
        await CreatedOfferPrices.SaveAndRecordAsync(db, tenantId, connectionId, payload.ProductId, payload.PayloadHash, [.. candidates.Select(x => new CreatedOfferPrices.Approved(x.VariantId))], cancellationToken);
        // Right after a send Shopify may still answer from before its publication: nothing is said then.
        return remote.Any(status => status.Hidden)
            && !await ShopifyPublicationHistory.SentLatelyAsync(db, tenantId, connectionId, [.. candidates.Select(x => x.ExternalSku!)], timeProvider.GetUtcNow(), cancellationToken)
            ? JobExecutionResult.SuccessWithNote(ShopifyHiddenCode, "Ürün Shopify'da etkin ama Online Store'da gizli; panel görünürlüğüne dokunmadı. Göstermek için Shopify yönetim panelinde ürünü Online Store kanalında yayınlayın.")
            : JobExecutionResult.Success();
    }
}
