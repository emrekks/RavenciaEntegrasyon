using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The publication: Yayınla (one card or many), Platformlarda Güncelle (PTT AVM's own update included), Pazarama's sale
// switch, Durumu Yenile and the publication status, with the queue rules they share (dedup and effect keys, reuse or
// retirement of an earlier job, the write switches). DI builds one a scope (AddCatalogClasses) over the scope's DbContext, configuration
// and clock; the facade hands it the ICatalogService publication members.
internal sealed class CatalogPublicationService(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider)
{
    public async Task<ServiceResult<BulkPublicationResult>> EnqueueBulkPublicationAsync(Guid tenantId, Guid userId, BulkPublicationCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var productIds = (command.ProductIds ?? []).Distinct().ToList();
        var connectionIds = (command.ConnectionIds ?? []).Distinct().ToList();
        if (productIds.Count == 0 || connectionIds.Count == 0) return CatalogResults.Invalid<BulkPublicationResult>("productIds", "En az bir ürün ve bir platform seçin.");
        if (productIds.Count > 1000) return CatalogResults.Invalid<BulkPublicationResult>("productIds", "Tek seferde en fazla 1000 ürün kartı yayınlanabilir.");
        var selected = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && productIds.Contains(x.Id)).ToListAsync(cancellationToken);
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id)).Select(x => new { x.Id, x.PlatformCode, x.SettingsJson }).ToListAsync(cancellationToken);
        if (connections.Count != connectionIds.Count) return CatalogResults.Invalid<BulkPublicationResult>("connectionIds", "Seçilen platform bulunamadı.");
        var queued = 0; var skipped = 0; var failed = new List<BulkPublicationFailure>(); var jobs = new List<BulkPublicationJob>();
        // A card deleted since the list loaded it is reported on its own instead of refusing every other card of the slice.
        foreach (var missingId in productIds.Where(id => selected.All(product => product.Id != id)))
            foreach (var connectionId in connectionIds)
                failed.Add(new(missingId, "", connectionId, "PRODUCT_NOT_FOUND", "Ürün kartı bulunamadı; silinmiş olabilir. Listeyi yenileyip yeniden seçin."));
        var selectedIds = selected.Select(x => x.Id).ToHashSet();
        // PTT AVM and Shopify send a model family as one product that carries every colour card, so a selected card goes
        // with the cards of its family, as in the editor: each card gets a job of its own that follows the family's send.
        var familyIds = new HashSet<Guid>();
        if (connections.Any(x => SendsModelFamily(x.PlatformCode)))
            foreach (var product in selected.Where(product => !familyIds.Contains(product.Id)))
                familyIds.UnionWith(await CatalogQueries.ProductFamilyProductIdsAsync(db, tenantId, product, cancellationToken));
        familyIds.ExceptWith(selectedIds);
        var products = familyIds.Count == 0 ? selected
            : [.. selected, .. await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && familyIds.Contains(x.Id) && x.Status == ProductStatus.Active).ToListAsync(cancellationToken)];
        // A selected draft is refused on its own (no price, profile or job is written for it); the other cards go on.
        foreach (var draftCard in products.Where(x => ProductDraftPolicy.IsDraft(x.Status)))
            foreach (var connectionId in connectionIds)
                failed.Add(new(draftCard.Id, draftCard.Title, connectionId, ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage));
        products = [.. products.Where(x => !ProductDraftPolicy.IsDraft(x.Status))];
        var cardIds = products.Select(x => x.Id).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var variantIds = variants.Select(x => x.Id).ToList();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).KnownOnMarketplace(db, tenantId).Select(x => new { x.ConnectionId, x.VariantId, x.HealthStatus }).ToListAsync(cancellationToken);
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && cardIds.Contains(x.ProductId) && connectionIds.Contains(x.ConnectionId)).ToListAsync(cancellationToken);
        var brandOf = products.ToDictionary(x => x.Id, x => x.BrandId);
        // An offer of another colour card of the variant's model family (same brand and model code) among this request's cards.
        ChannelOffer? FamilyOffer(ProductVariant variant, Guid? brandId)
        {
            var modelCode = variant.ModelCode?.Trim();
            if (string.IsNullOrEmpty(modelCode)) return null;
            return offers.FirstOrDefault(offer => variants.Any(item => item.Id == offer.VariantId && item.ProductId != variant.ProductId
                && string.Equals(item.ModelCode?.Trim(), modelCode, StringComparison.OrdinalIgnoreCase) && brandOf.GetValueOrDefault(item.ProductId) == brandId));
        }
        // Every card is priced and given its listing profile before any is queued: a PTT AVM or Shopify family request
        // needs the price of every card of the family, so a card queued before its siblings were priced was refused
        // (live 2026-10-29: MZ053TCD, eight cards; seven refused with CHANNEL_OFFER_REQUIRED, only the last went out).
        var running = await RunningPublicationWorkAsync(tenantId, connectionIds, cancellationToken);
        var ready = new List<(CatalogCard Product, Guid ConnectionId)>();
        foreach (var product in products.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id))
        {
            var productVariants = variants.Where(x => x.ProductId == product.Id).ToList();
            foreach (var connectionId in connectionIds)
            {
                // A family card the user did not select goes only where the family is one product.
                if (!selectedIds.Contains(product.Id) && !SendsModelFamily(connections.Single(x => x.Id == connectionId).PlatformCode)) continue;
                // A card already on this marketplace, or on its way there, is left as it is (BulkPublicationSkip, the bulk window's check too).
                var profile = profiles.FirstOrDefault(x => x.ProductId == product.Id && x.ConnectionId == connectionId);
                var cardLinks = links.Where(link => link.ConnectionId == connectionId && productVariants.Any(variant => variant.Id == link.VariantId)).Select(link => link.HealthStatus).ToList();
                var working = PublicationCardStates.Working(running, connections.Single(x => x.Id == connectionId).PlatformCode, connectionId, product.Id, profile?.Id);
                if (BulkPublicationSkip.StateOf(profile?.ActualStatus, cardLinks, product.Status == ProductStatus.Archived, working) is not null)
                {
                    if (selectedIds.Contains(product.Id)) skipped++;
                    continue;
                }
                // The store's missing price rows, planned as the publish window's check plans them (PublicationOfferPlan).
                var (newOffers, priceRefusal) = PublicationOfferPlan.Missing(tenantId, connectionId,
                    product, productVariants, offers, variant => FamilyOffer(variant, product.BrandId));
                if (priceRefusal is not null)
                {
                    failed.Add(Failure(product, connectionId, priceRefusal));
                    continue;
                }
                foreach (var offer in newOffers)
                {
                    db.ChannelOffers.Add(offer);
                    db.ChannelPriceHistory.Add(new ChannelPriceHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OfferId = offer.Id, PriceVersion = 1, ListPrice = offer.ListPrice, SalePrice = offer.SalePrice, Currency = offer.Currency, Reason = "Toplu yayın fiyatı", ActorSource = $"USER:{userId:D}", EffectiveAt = timeProvider.GetUtcNow() });
                }
                offers.AddRange(newOffers);
                var trackedProfile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == product.Id && x.ConnectionId == connectionId, cancellationToken);
                if (trackedProfile is null) db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, ConnectionId = connectionId, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN", Enabled = true });
                else if (!trackedProfile.Enabled) { trackedProfile.Enabled = true; trackedProfile.BumpVersion(); }
                await db.SaveChangesAsync(cancellationToken);
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                ready.Add((product, connectionId));
            }
        }
        var leftOut = new List<BulkPublicationLeftOut>();
        foreach (var (product, connectionId) in ready)
        {
            var enqueued = await EnqueuePublicationWithSkippedAsync(tenantId, product.Id, connectionId, $"{idempotencyKey}:{product.Id:N}:{connectionId:N}", correlationId, cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            if (enqueued.Value is { } sent)
            {
                queued++;
                jobs.Add(new(product.Id, connectionId, sent.JobId));
                if (sent.SkippedVariants.Count > 0) leftOut.Add(new(product.Id, product.Title, connectionId, sent.SkippedVariants));
            }
            else failed.Add(Failure(product, connectionId, enqueued.Error!));
        }
        return ServiceResult<BulkPublicationResult>.Ok(new(queued, skipped, failed, jobs, leftOut));
    }

    private static BulkPublicationFailure Failure(CatalogCard product, Guid connectionId, ServiceError refusal) =>
        new(product.Id, product.Title, connectionId, refusal.Code, refusal.Message, PublicationGapCatalog.Of(refusal, product.BrandId, product.CategoryId));

    // Whether a variant of the card is one the marketplace no longer knows there (ProductListingHealth.CountsAsMissing).
    private async Task<bool> HasMissingVariantAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var product = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.Status }).SingleOrDefaultAsync(cancellationToken);
        if (product is null || product.Status == ProductStatus.Archived) return false;
        var brokenHealth = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId
                && (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound || link.HealthStatus == MarketplaceVariantLinkHealth.Rejected)
                && db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == link.VariantId && variant.ProductId == productId))
            .KnownOnMarketplace(db, tenantId)
            .Select(link => link.HealthStatus)
            .FirstOrDefaultAsync(cancellationToken);
        if (brokenHealth is null) return false;
        var profileStatus = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId)
            .Select(x => x.ActualStatus)
            .FirstOrDefaultAsync(cancellationToken);
        return ProductListingHealth.CountsAsMissing(brokenHealth, productArchived: false, profileStatus);
    }

    // A draft is never sent to a marketplace (ProductDraftPolicy): no publication, product update or price/stock send.
    private Task<bool> IsDraftProductAsync(Guid tenantId, Guid productId, CancellationToken cancellationToken) =>
        EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == tenantId && x.Id == productId && x.Status == ProductStatus.Draft, cancellationToken);

    private static ServiceResult<T> DraftSendBlocked<T>() => ServiceResult<T>.Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage, 422);

    // A Trendyol card imported from the unapproved list: an imported profile and a product link that is no approved
    // contentId (that list gives none; ProductUpdateComposer.ApprovedContentId).
    private async Task<bool> IsTrendyolUnapprovedImportAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (!KeepsUnapprovedList(platformCode)) return false;
        var linkId = await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId).Select(x => x.ExternalId).SingleOrDefaultAsync(cancellationToken);
        if (ProductUpdateComposer.ApprovedContentId(linkId) is not null) return false;
        var imported = await db.ChannelListingProfiles.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId && x.Source == ChannelListingProfileSource.MarketplaceImport, cancellationToken);
        if (imported && linkId is not null) return true;
        // A card whose variants Trendyol still reviews or refused (their listing APPROVAL_PENDING or REJECTED) is on its
        // unapproved list whoever sent it: a create would send the same barcodes again (owner, 15 Nov 2026: MZ056).
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync(cancellationToken);
        return (await ProductUpdateComposer.HeldVariantIdsAsync(db, tenantId, connectionId, variantIds, cancellationToken)).Length > 0;
    }

    // The marketplaces where one product carries a model family's every colour card (one request sends them all).
    internal static bool ApprovalCheckHolds(string platformCode) => platformCode != PlatformCodes.PttAvm; // a send there retires the check
    internal static bool KeepsUnapprovedList(string? platformCode) => platformCode == PlatformCodes.Trendyol;
    internal static bool SendsModelFamily(string platformCode) => platformCode is PlatformCodes.PttAvm or PlatformCodes.Shopify;

    public async Task<ServiceResult<Guid>> EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        JobIdOf(await EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, shopifyUpdateOnly: false, cancellationToken));

    public Task<ServiceResult<PublicationEnqueued>> EnqueuePublicationWithSkippedAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, shopifyUpdateOnly: false, cancellationToken);

    private static ServiceResult<Guid> JobIdOf(ServiceResult<PublicationEnqueued> result) =>
        result.Succeeded ? ServiceResult<Guid>.Ok(result.Value!.JobId) : ServiceResult<Guid>.Fail(result.Error!.Code, result.Error.Message, result.Error.Status, result.Error.FieldErrors);

    internal const string ShopifyMatchedOutsidePanelMessage = "Bu renk kartı Shopify'da panelden açılmamış bir ürüne eşleşmiş; eksik varyantlar o ürüne panelden eklenemez (yanına ikinci bir ürün açılırdı), gönderim yapılmadı. Eksik varyantları Shopify yönetim panelinden ürüne ekleyin.";

    // The card has a variant Shopify knows (a link not broken) but none the panel's own send put live there.
    private async Task<bool> ShopifyCardMatchedOutsidePanelAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).Select(x => x.Id).ToListAsync(cancellationToken);
        var matched = await db.MarketplaceVariantLinks.AsNoTracking().AnyAsync(link => link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId)
            && link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected, cancellationToken);
        if (!matched) return false;
        var publishedHere = await (from listing in db.ChannelListingVariants.AsNoTracking()
                                   join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                                   where listing.TenantId == tenantId && profile.ConnectionId == connectionId && profile.ProductId == productId && listing.ActualStatus == "LIVE"
                                   select listing.Id).AnyAsync(cancellationToken);
        return !publishedHere;
    }

    // shopifyUpdateOnly: "Platformlarda Güncelle" on Shopify, the same productSet marked so it only writes a product that is
    // already there (ShopifyHttpClient.UpdateOnlyKey).
    private async Task<ServiceResult<PublicationEnqueued>> EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, bool shopifyUpdateOnly, CancellationToken cancellationToken)
    {
        if (await IsDraftProductAsync(tenantId, productId, cancellationToken)) return DraftSendBlocked<PublicationEnqueued>();
        if (!shopifyUpdateOnly && await PublicationUnsentVariants.CutRefusalAsync(db, tenantId, productId, connectionId, sendRefused: false, cancellationToken) is { } cutCard)
            return ServiceResult<PublicationEnqueued>.Fail(cutCard.Code, cutCard.Message, cutCard.Status);
        // A card whose approval check still follows accepted variants is not sent again meanwhile: a send of its other
        // variants takes them out of that check, which then stops as superseded and leaves the accepted ones unfollowed
        // (review of 2 Dec 2026). PTT AVM is the exception: its send retires the waiting check and goes again whole.
        if (await ApprovalCheckHoldsCardAsync(tenantId, productId, connectionId, cancellationToken))
            return ServiceResult<PublicationEnqueued>.Fail(PublicationWriteInProgressCode, PublicationWriteInProgressMessage, 409);
        // A product Trendyol holds on its unapproved list (imported from it, waiting or rejected) is already there: a
        // create would send the same barcodes again. Yayınla sends the whole card to unapproved-bulk-update instead,
        // which puts a rejected product back into review (owner, 14 Nov 2026; offline doc "Ürün Filtreleme - Onaysız
        // Ürün v2").
        if (!shopifyUpdateOnly && await IsTrendyolUnapprovedImportAsync(tenantId, productId, connectionId, cancellationToken))
        {
            var update = await EnqueueProductUpdateCoreAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken, fields: null);
            return update.Succeeded
                ? ServiceResult<PublicationEnqueued>.Ok(new(update.Value, []))
                : ServiceResult<PublicationEnqueued>.Fail(update.Error!.Code, update.Error.Message, update.Error.Status, update.Error.FieldErrors);
        }
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        var draftResult = await BuildSendAsync(tenantId, productId, connectionId, connection, shopifyUpdateOnly, run: null, cancellationToken);
        if (draftResult.Error?.Code == "PRODUCT_ALREADY_LIVE" && await PublicationUnsentVariants.CutRefusalAsync(db, tenantId, productId, connectionId, sendRefused: true, cancellationToken) is { } partlyCut)
            return ServiceResult<PublicationEnqueued>.Fail(partlyCut.Code, partlyCut.Message, partlyCut.Status);
        if (!draftResult.Succeeded) return ServiceResult<PublicationEnqueued>.Fail(draftResult.Error!.Code, draftResult.Error.Message, draftResult.Error.Status, draftResult.Error.FieldErrors);
        var draft = draftResult.Value!;
        if (shopifyUpdateOnly) draft = draft with { PayloadJson = ShopifyHttpClient.MarkUpdateOnly(draft.PayloadJson) };
        // Read before the listings below turn QUEUED: the job tells by it whose product a missing handle means.
        var matchedOutsidePanel = shopifyUpdateOnly && await ShopifyCardMatchedOutsidePanelAsync(tenantId, productId, connectionId, cancellationToken)
            && !await ShopifyMatchedCard.OpenedHereBeforeAsync(db, tenantId, connectionId, productId, cancellationToken);
        var dedup = $"product-create:{connectionId:N}:{productId:N}:{draft.PayloadHash}";
        var existing = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey == dedup, cancellationToken);
        // A PTT AVM family send that finished may still not have done what it should (PTT AVM ignored the variants of an
        // earlier request): a resend goes out again. The adapter reads PTT AVM first and adds only the variants it lacks,
        // and sends nothing when it holds them all; a listed product whose variants it cannot read is refused
        // (PTTAVM_FAMILY_VARIANTS_NOT_READ), never sent its variants a second time.
        var isPttAvm = connection!.PlatformCode == PlatformCodes.PttAvm;
        // A card whose variant the marketplace no longer knows goes again even when its payload did not change: the
        // earlier send succeeded, but what it created is gone. So does one refused or sent otherwise since (PublicationResend),
        // and every Shopify update: its adapter compares the content with what Shopify holds and writes only a difference.
        if (existing is not null && await ReuseOrRetirePublicationJobAsync(existing, dedup, reuseSucceeded: !isPttAvm && !shopifyUpdateOnly
            && !await HasMissingVariantAsync(tenantId, productId, connectionId, cancellationToken)
            && await PublicationResend.StillStandsAsync(db, existing, productId, connectionId, cancellationToken), cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<PublicationEnqueued>.Ok(new(existing.Id, draft.SkippedVariants));
        }
        // Another send of the card (a create with an older payload, an update or an archive) still running would answer for
        // the same barcodes: a second create is not queued beside it (scan 2 Dec 2026, UK-1; Durumu Yenile's rule).
        if (await HasRunningProductWriteAsync(tenantId, productId, connectionId, cancellationToken))
            return ServiceResult<PublicationEnqueued>.Fail(PublicationWriteInProgressCode, PublicationWriteInProgressMessage, 409);

        var profile = await db.ChannelListingProfiles.SingleAsync(x => x.TenantId == tenantId && x.Id == draft.ProfileId && x.ConnectionId == connectionId, cancellationToken);
        if (isPttAvm) await RetireWaitingApprovalChecksAsync(tenantId, connectionId, profile.Id, cancellationToken);
        profile.ExternalCategoryId = draft.ExternalCategoryId;
        profile.ExternalBrandId = draft.ExternalBrandId;
        profile.DesiredStatus = "LIVE";
        profile.ActualStatus = "QUEUED";
        // A send that only adds barcodes to a card Trendyol split into colour contents keeps that mark, so a later update
        // still writes the card content by content.
        if (!draft.AddsToListing) profile.LastRejectionCode = null;
        profile.BumpVersion();

        foreach (var variant in draft.Variants)
        {
            var listing = await db.ChannelListingVariants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProfileId == profile.Id && x.VariantId == variant.VariantId, cancellationToken);
            if (listing is null)
            {
                listing = new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProfileId = profile.Id, VariantId = variant.VariantId, DesiredStatus = "LIVE", ActualStatus = "QUEUED" };
                db.ChannelListingVariants.Add(listing);
            }
            listing.ExternalSku = variant.Sku;
            listing.ExternalBarcode = string.IsNullOrWhiteSpace(variant.Barcode) ? null : variant.Barcode;
            listing.DesiredStatus = "LIVE";
            listing.ActualStatus = "QUEUED";
            listing.RejectionCode = null;

            var state = await db.MarketplaceListingStates.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variant.VariantId, cancellationToken);
            if (state is null)
            {
                state = new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.VariantId, DesiredStatus = "LIVE", ActualStatus = "QUEUED", Version = 1 };
                db.MarketplaceListingStates.Add(state);
            }
            else state.BumpVersion();
            state.DesiredStatus = "LIVE";
            state.ActualStatus = "QUEUED";
            state.LastRejectionCode = null;
            state.PayloadHash = draft.PayloadHash;
        }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, productId, profile.Id, "SUBMIT", draft.PayloadHash, draft.PayloadJson, null, null, MatchedOutsidePanel: matchedOutsidePanel));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductCreate, payload, dedup, correlationId, now)
        {
            Id = jobId,
            EffectIdempotencyKey = $"{dedup}:{NormalizeKey(idempotencyKey)}",
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductCreate, userInitiated: true),
            TriggerType = "user",
            MaxAttempts = 10,
            CreatedAt = timeProvider.GetUtcNow()
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<PublicationEnqueued>.Ok(new(jobId, draft.SkippedVariants));
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var concurrent = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey == dedup, cancellationToken);
            if (concurrent is not null) return ServiceResult<PublicationEnqueued>.Ok(new(concurrent.Id, draft.SkippedVariants));
            throw;
        }
    }

    // What the send of a card can be refused for, in one place: the store's gates, then the marketplace's own composer. Yayınla
    // runs it with no dry run and stops on the first refusal; the publish window's check runs the same lines with one, which
    // notes them all (PublicationDryRun). A rule added here or in a composer is therefore in the window too.
    // family: a check's one build of a model family, shared by its cards (SharedFamilyBuild); the gates above it are each card's own.
    private async Task<ServiceResult<ProductPublicationDraft>> BuildSendAsync(Guid tenantId, Guid productId, Guid connectionId, PlatformConnection? connection, bool shopifyUpdateOnly,
        PublicationDryRun? run, CancellationToken cancellationToken, SharedFamilyBuild? family = null)
    {
        if (await CheckStoreAsync(connection, run, cancellationToken) is { } closed) return closed;
        // A Shopify product the panel did not open (matched by an import) has another handle: the family's productSet
        // would open a second product beside it instead of adding the missing variants to it.
        var isShopify = connection!.PlatformCode == PlatformCodes.Shopify;
        if (isShopify && !shopifyUpdateOnly && await ShopifyCardMatchedOutsidePanelAsync(tenantId, productId, connectionId, cancellationToken))
            if (run.Stops(Refuse("SHOPIFY_PRODUCT_NOT_PANEL_OWNED", ShopifyMatchedOutsidePanelMessage, 409)) is { } refusal) return refusal;
        // Yayınla sends a matched card's variants not on the marketplace yet (PublicationUnsentVariants); n11 keeps its own
        // rule, and PTT AVM and Shopify send the whole family, their adapters adding only what the product lacks.
        Task<ServiceResult<ProductPublicationDraft>> ComposeAsync(PublicationDryRun? noted) => isShopify
            ? new ShopifyProductPublicationComposer(db, configuration, noted?.Shared).BuildAsync(tenantId, productId, connectionId, cancellationToken, noted)
            : new ProductPublicationComposer(db, configuration, noted?.Shared, timeProvider).BuildAsync(tenantId, productId, connectionId, cancellationToken, onlyUnsentVariants: true, run: noted);
        var built = family is null || run is null ? await ComposeAsync(run) : await family.AnswerAsync(run, ComposeAsync);
        // Variants added to a card already on Trendyol join its live content: a value a first send would leave out stops them when
        // Trendyol may hold it (PublicationLeftOutHistory); one the panel never sent there goes on without it, as on a new card.
        if (built.Value is { AddsToListing: true } draft
            && await PublicationLeftOutHistory.MayHoldAsync(db, tenantId, connectionId, productId, draft.LeftOutValues, timeProvider.GetUtcNow(), cancellationToken) is { Count: > 0 } held)
            return Refuse(PublicationValueRefusal.Code, PublicationValueRefusal.WouldDelete("Trendyol", held)).On(held);
        return built;
    }

    // One sentence for Yayınla and Platformlarda Güncelle, on every marketplace.
    internal const string WritesClosedMessage = "Bu mağazaya dış yazma kapalı; Entegrasyonlar sayfasında bağlantının dış yazma anahtarını açın (sunucudaki genel anahtar da açık olmalıdır).";

    private static ServiceResult<ProductPublicationDraft> Refuse(string code, string message, int status = 422) => ServiceResult<ProductPublicationDraft>.Fail(code, message, status);

    // The store itself: active, a supported environment, both write switches on, and the evidence its marketplace asks for.
    private async Task<ServiceResult<ProductPublicationDraft>?> CheckStoreAsync(PlatformConnection? connection, PublicationDryRun? run, CancellationToken cancellationToken)
    {
        if (connection is null || connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm)
            || !IntegrationRuntimePolicy.IsManualProductWriteReady(connection))
            return Refuse("ACTIVE_CONNECTION_REQUIRED", "Yayın için etkin bir mağaza bağlantısı gerekir; bağlantıyı Entegrasyonlar ekranından etkinleştirin.");
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection))
            return Refuse("ENVIRONMENT_INVALID", "Yayın yalnız test ya da canlı mağaza bağlantısında yapılabilir.");
        // Every platform and environment needs both write switches (the server flag and the connection's own). n11 has no sandbox, so its
        // write evidence can only follow a first live write: the switches are its gate.
        if (!WritesEnabled(connection.SettingsJson))
            if (run.Stops(Refuse("EXTERNAL_WRITES_DISABLED", WritesClosedMessage)) is { } refusal) return refusal;
        if (connection.PlatformCode == PlatformCodes.Shopify && !await HasShopifyPublicationEvidenceAsync(connection, run?.Shared, cancellationToken))
            if (run.Stops(Refuse("SHOPIFY_PUBLICATION_SCOPES_REQUIRED",
                "Shopify ürün yayını için PRODUCT_WRITE, INVENTORY_WRITE, PUBLICATION_READ ve PUBLICATION_WRITE izinleri aynı bağlantı/ortamda doğrulanmalıdır.")) is { } refusal) return refusal;
        if (connection.PlatformCode == PlatformCodes.Hepsiburada)
        {
            if (!string.Equals(configuration["Hepsiburada:AuthenticationMode"], "BASIC", StringComparison.OrdinalIgnoreCase))
                if (run.Stops(Refuse("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", "Hepsiburada giriş bilgileri test hesabında doğrulanana kadar ürün yayını başlatılamaz.")) is { } refusal) return refusal;
            if (!await HasHepsiburadaPublicationEvidenceAsync(connection, run?.Shared, cancellationToken))
                if (run.Stops(Refuse("HEPSIBURADA_WRITE_CAPABILITY_EVIDENCE_REQUIRED",
                    "Hepsiburada bağlantısında bu mağaza ve ortam için doğrulanmış fiyat ve stok yazma kanıtı yok; Entegrasyonlar'dan bağlantıyı test edin.")) is { } refusal) return refusal;
        }
        if (connection.PlatformCode == PlatformCodes.PttAvm && PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, await db.ConnectionSyncPolicies.AsNoTracking()
                .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.ResourceType == MarketplaceExternalWritePolicies.Manual)
                .Select(x => (bool?)x.Enabled)
                .SingleOrDefaultAsync(run?.Shared, cancellationToken)) != PttAvmManualWriteDecision.Allowed)
            if (run.Stops(Refuse(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage)) is { } refusal) return refusal;
        return null;
    }

    // The publish window's check of one card on one store: what Yayınla would answer, without sending. Every refusal is noted in
    // `run`; the state says whether the card is there or on its way, which Yayınla skips instead of refusing. LeftOut: the
    // optional values a first send goes without (a warning). family: see BuildSendAsync; what the card itself is (a draft, on its
    // way, there already, matched outside the panel) is read for every card, never taken from a sibling.
    internal async Task<(string State, IReadOnlyList<PublicationLeftOutValue> LeftOut)> CheckAsync(CatalogCard card, PlatformConnection connection, PublicationCardStates states,
        PublicationDryRun run, CancellationToken cancellationToken, SharedFamilyBuild? family = null)
    {
        var (tenantId, productId) = (card.TenantId, card.Id);
        if (ProductDraftPolicy.IsDraft(card.Status))
        {
            run.Note(DraftSendBlocked<Guid>().Error!);
            return (PublicationReadinessStates.Blocked, []);
        }
        if (states.InProgress(productId)) return (PublicationReadinessStates.InProgress, []);
        if (states.BulkSkip(card) is { } passedOver) return (passedOver, []);
        // A card cut from the store is refused as there; PTT AVM and Shopify send the whole family again, so their composers never answer
        // "already there" and the card's record does.
        if (states.WhollyCut(productId) || SendsModelFamily(connection.PlatformCode) && states.Listed(productId) && !await HasMissingVariantAsync(tenantId, productId, connection.Id, cancellationToken)) return (PublicationReadinessStates.AlreadyThere, []);
        ServiceError? refusal;
        IReadOnlyList<PublicationLeftOutValue> leftOut = [];
        if (states.TrendyolUnapproved(productId))
        {
            // Yayınla sends such a card as an update of what Trendyol holds: the update's composer answers for it.
            refusal = (await CheckStoreAsync(connection, run, cancellationToken))?.Error
                ?? (await new ProductUpdateComposer(db, configuration, timeProvider).BuildAsync(tenantId, productId, connection.Id, cancellationToken, ProductUpdateFields.Sections(null).Value, run)).Error;
        }
        else
        {
            var built = await BuildSendAsync(tenantId, productId, connection.Id, connection, shopifyUpdateOnly: false, run, cancellationToken, family);
            (refusal, leftOut) = (built.Error, built.Value?.LeftOutValues ?? []);
        }
        if (refusal is not null && PublicationGapCatalog.StateCodes.TryGetValue(refusal.Code, out var state)) return (state, []);
        if (refusal is not null) run.Note(refusal);
        return (run.Refusals.Count > 0 ? PublicationReadinessStates.Blocked : PublicationReadinessStates.Ready, leftOut);
    }

    // A form not saved yet has no card to build: what hangs on the store and the chosen brand is checked by the same lines.
    internal async Task CheckUnsavedAsync(PlatformConnection connection, Guid? brandId, PublicationDryRun run, CancellationToken cancellationToken)
    {
        if ((await CheckStoreAsync(connection, run, cancellationToken))?.Error is { } closed) { run.Note(closed); return; }
        if (connection.PlatformCode == PlatformCodes.N11 && N11ProductPublicationComposer.PublishSettings(connection.SettingsJson).ShipmentTemplate is null)
            run.Note(new(N11ProductPublicationComposer.ShipmentTemplateCode, N11ProductPublicationComposer.ShipmentTemplateMessage, 422));
        if (brandId is not null && PlatformProfile.TryOf(connection.PlatformCode) is { ReadsBrandList: true } platform
            && (await BrandMappingRequirement.ReadAsync(db, connection.TenantId, connection.Id, brandId, platform.DisplayName, cancellationToken)).Refusal is { } unmapped)
            run.Note(new(BrandMappingRequirement.Code, unmapped, 422));
    }

    // A product matched to a marketplace listing gets its listing profile only from a product sync that reads the
    // products' information (ImportedListingProfiles); the update never makes one (owner decision 6 Nov 2026), and a card
    // without one is refused with what to run (ImportedListingProfiles.MissingPublicationMessage). On such a profile the
    // card's values go: a field the update sends that the card lacks stops it here, before anything is queued, and the
    // notices say where the card's value went in place of the profile's.
    public async Task<ServiceResult<ProductUpdateQueued>> EnqueueProductUpdateWithNoticesAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? fields = null, Guid? sendGroupId = null, bool bulk = false)
    {
        var card = await ImportedProfileCardAsync(tenantId, productId, connectionId, cancellationToken);
        if (card is not null && ImportedProfileCardFallbacks.EmptyCardField(card.PlatformCode, card.PlatformName, card.ShortLabel, card.Source, card.ProfileDeliveryDays, card.CardDeliveryDays, fields) is { } empty)
            return ServiceResult<ProductUpdateQueued>.Fail(ImportedProfileCardFallbacks.EmptyCardFieldCode, empty, 422, new Dictionary<string, string[]> { ["deliveryDays"] = [empty] });
        // The variants the update left out (a Hepsiburada variant not on Hepsiburada yet), named back to the panel.
        var skipped = new List<ProductUpdateSkippedVariant>();
        var leftOut = new List<string>();
        var held = new List<ProductUpdateHeld>();
        var queued = await EnqueueProductUpdateCoreAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken, fields, sendGroupId, skipped, leftOut, held, bulk);
        if (!queued.Succeeded) return ServiceResult<ProductUpdateQueued>.Fail(queued.Error!.Code, queued.Error.Message, queued.Error.Status, queued.Error.FieldErrors);
        // A held field did not go, so no notice may say its value was sent.
        var sent = held.Count == 0 ? fields : [.. (fields ?? [.. ProductUpdateFields.Known]).Where(field => !held.Any(part => part.Fields.Contains(field.Trim(), StringComparer.OrdinalIgnoreCase)))];
        var notices = card is null ? []
            : ImportedProfileCardFallbacks.Notices(card.PlatformCode, card.PlatformName, card.LongLabel, card.Source, card.ProfileDeliveryDays, card.ProfileWarranty, card.CardDeliveryDays, card.CardWarrantyMonths, sent, bulk);
        return ServiceResult<ProductUpdateQueued>.Ok(new(queued.Value, notices, skipped, leftOut.Count > 0 ? leftOut : null, held.FirstOrDefault()));
    }

    private sealed record ImportedProfileCard(string PlatformCode, string PlatformName, string ShortLabel, string LongLabel, string? Source, int? ProfileDeliveryDays, string? ProfileWarranty, int? CardDeliveryDays, int? CardWarrantyMonths);

    // The card and its marketplace-import profile, or null when the profile is the panel's own (or there is none).
    private async Task<ImportedProfileCard?> ImportedProfileCardAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var profile = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId)
            .Select(x => new { x.Source, x.DeliveryTimeDays, x.Warranty }).SingleOrDefaultAsync(cancellationToken);
        if (profile?.Source != ChannelListingProfileSource.MarketplaceImport) return null;
        var product = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => new { x.Title, x.DeliveryDays, x.WarrantyMonths }).SingleOrDefaultAsync(cancellationToken);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (product is null || platformCode is null) return null;
        var modelCode = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ModelCode != null).OrderBy(x => x.SortOrder).Select(x => x.ModelCode).FirstOrDefaultAsync(cancellationToken);
        var title = product.Title.Trim();
        var shortLabel = string.IsNullOrWhiteSpace(modelCode) ? title : modelCode.Trim();
        var longLabel = string.IsNullOrWhiteSpace(modelCode) ? title : $"{modelCode.Trim()} ({title})";
        return new(platformCode, ListingVerificationPolicy.PlatformName(platformCode), shortLabel, longLabel, profile.Source, profile.DeliveryTimeDays, profile.Warranty, product.DeliveryDays, product.WarrantyMonths);
    }

    // skipped, when given, receives the variants the update leaves out (ProductUpdateDraft.SkippedVariants). held receives the picked
    // fields that stay behind (ProductUpdateDraft.Held); a caller that cannot say so (Yayınla) is refused instead.
    private async Task<ServiceResult<Guid>> EnqueueProductUpdateCoreAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? fields, Guid? sendGroupId = null, List<ProductUpdateSkippedVariant>? skipped = null, List<string>? leftOut = null, List<ProductUpdateHeld>? held = null,
        bool bulk = false)
    {
        // Shopify takes the product whole (ShopifyProductPublicationComposer): an update is the publication's productSet again
        // under the handle the panel gave the product, which Shopify applies to that product in place. The picked fields do
        // not narrow it (price and stock ride along), and the send never creates a product.
        if (await IsDraftProductAsync(tenantId, productId, cancellationToken)) return DraftSendBlocked<Guid>();
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode == PlatformCodes.Shopify) return JobIdOf(await EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, shopifyUpdateOnly: true, cancellationToken));
        if (platformCode == PlatformCodes.PttAvm) return await EnqueuePttAvmProductUpdateAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, fields, cancellationToken);
        var sections = ProductUpdateFields.Sections(fields, bulk);
        if (!sections.Succeeded) return ServiceResult<Guid>.Fail(sections.Error!.Code, sections.Error.Message, sections.Error.Status);
        // Pazarama takes the VAT rate alone (no content update API): a pick without it has nothing to send there.
        if (platformCode == PlatformCodes.Pazarama && fields is not null && !fields.Any(field => string.Equals(field?.Trim(), ProductUpdateFields.VatRate, StringComparison.OrdinalIgnoreCase)))
            return ServiceResult<Guid>.Fail(ProductUpdateFields.UnsupportedCode, ProductUpdateFields.NotTakenMessage(PlatformCodes.Pazarama, fields) ?? "Pazarama'ya API ile yalnız KDV oranı gider.", 422);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || connection.PlatformCode is not (PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Pazarama or PlatformCodes.N11) || !IntegrationRuntimePolicy.IsManualProductWriteReady(connection)) return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Güncelleme için etkin bir mağaza bağlantısı gerekir; bağlantıyı Entegrasyonlar ekranından etkinleştirin.", 422);
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return ServiceResult<Guid>.Fail("ENVIRONMENT_INVALID", "Güncelleme yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422);
        // Every platform and environment needs both write switches (the server flag and the connection's own), a STAGE connection too.
        if (!WritesEnabled(connection.SettingsJson))
            return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", WritesClosedMessage, 422);
        // An n11 update takes the picked fields one by one (N11ProductUpdateComposer), not the Trendyol request sections.
        var build = connection.PlatformCode == PlatformCodes.N11
            ? await new N11ProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, fields, cancellationToken)
            : await new ProductUpdateComposer(db, configuration, timeProvider).BuildAsync(tenantId, productId, connectionId, cancellationToken, sections.Value);
        if (!build.Succeeded) return ServiceResult<Guid>.Fail(build.Error!.Code, build.Error.Message, build.Error.Status, build.Error.FieldErrors);
        var draft = build.Value!;
        if (draft.SkippedVariants is { } notListed) skipped?.AddRange(notListed);
        if (draft.LeftOutValues is { } goesWithout) leftOut?.AddRange(goesWithout.Select(PublicationValueRefusal.LeftOutLabel));
        if (draft.Held is { } stayed && held is null) return ServiceResult<Guid>.Fail(stayed.Code, stayed.Message, 422);
        if (draft.Held is { } behind) held!.Add(behind);
        var dedup = $"product-update:{connectionId:N}:{productId:N}:{draft.Publication.PayloadHash}";
        var existing = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey == dedup, cancellationToken);
        if (existing is not null && await ReuseOrRetirePublicationJobAsync(existing, dedup, reuseSucceeded: false, cancellationToken)) { await transaction.CommitAsync(cancellationToken); return ServiceResult<Guid>.Ok(existing.Id); }
        // The update before it is still running (21-3, VLY-1): a second one would stop it at its next step, its unsent fields and
        // the marketplace's answer lost. Refused as a second publication is.
        if (await HasRunningProductWriteAsync(tenantId, productId, connectionId, cancellationToken)) return ServiceResult<Guid>.Fail(PublicationWriteInProgressCode, PublicationWriteInProgressMessage, 409);

        var profile = await db.ChannelListingProfiles.SingleAsync(x => x.TenantId == tenantId && x.Id == draft.ProfileId, cancellationToken);
        profile.DesiredStatus = "LIVE"; profile.ActualStatus = "UPDATE_QUEUED"; profile.LastRejectionCode = null; profile.BumpVersion();
        // Only the variants the update sends take its hash; a variant it leaves out keeps its own state (and hash).
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && draft.Variants.Select(v => v.VariantId).Contains(x.VariantId)).ToListAsync(cancellationToken);
        // A refusal a variant kept is an earlier send's: this one starts clean. The answer writes only the variants it refuses, so an
        // accepted update was counted as refused for the old one and the card read "Güncelleme Reddedildi" for good (scan 1 Jan 2027).
        var refusedBefore = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id && x.ActualStatus == ListingSaleStatePolicy.UpdateRejected
            && draft.Variants.Select(v => v.VariantId).Contains(x.VariantId)).ToListAsync(cancellationToken);
        foreach (var state in states.Where(state => state.ActualStatus == ListingSaleStatePolicy.UpdateRejected)) state.ActualStatus = ListingSaleStatePolicy.Unknown;
        foreach (var listing in refusedBefore)
        {
            listing.ActualStatus = states.FirstOrDefault(state => state.VariantId == listing.VariantId)?.ActualStatus == ListingSaleStatePolicy.Live ? ListingSaleStatePolicy.Live : ListingSaleStatePolicy.Unknown;
            listing.RejectionCode = null;
        }
        foreach (var state in states) { state.DesiredStatus = "LIVE"; state.PayloadHash = draft.Publication.PayloadHash; state.BumpVersion(); }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var phase = draft.Publication.Mode == "APPROVED" ? "SUBMIT_CONTENT" : "SUBMIT_UNAPPROVED";
        // Trendyol sends the cards of one send together (TrendyolUpdateGroups); other marketplaces keep one request a card.
        var group = connection.PlatformCode == PlatformCodes.Trendyol && sendGroupId is { } groupId && groupId != Guid.Empty ? groupId : (Guid?)null;
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, productId, profile.Id, phase, draft.Publication.Mode, draft.Publication.PayloadHash, draft.Publication.UnapprovedPayloadJson, draft.Publication.ApprovedContentPayloadJson, draft.Publication.ApprovedVariantPayloadJson, draft.Publication.ApprovedDeliveryPayloadJson, null, null, SendGroupId: group, NotSentVariantIds: draft.SkippedVariantIds is { Count: > 0 } ? draft.SkippedVariantIds : null, Fields: RunningSendPolicy.NormalizedFields(fields)));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductUpdate, payload, dedup, correlationId, now) { Id = jobId, EffectIdempotencyKey = $"{dedup}:{NormalizeKey(idempotencyKey)}", Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true), TriggerType = "user", MaxAttempts = 12, CreatedAt = now });
        return await SavePublicationJobAsync(transaction, tenantId, MarketplaceJobTypes.ProductUpdate, dedup, jobId, cancellationToken);
    }

    // Pazarama: close (or reopen) mapped products for sale by barcode. There is no listing profile behind a
    // mapped product, so the job carries the barcodes itself; the connection write switch is the gate.
    // The Pazarama barcode panel goes the way every "Satışa Aç / Satışa Kapat" on one marketplace goes (SaleStatusService).
    public Task<ServiceResult<Guid>> EnqueuePazaramaSaleStatusAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> barcodes, bool close, string idempotencyKey, string correlationId, CancellationToken cancellationToken, Guid? actor = null) =>
        new SaleStatusService(db, configuration, timeProvider).EnqueueBarcodesAsync(tenantId, actor, connectionId, barcodes, close, idempotencyKey, correlationId, cancellationToken);

    public async Task<ServiceResult<Guid>> RequestPublicationStatusRefreshAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var result = await RequestCardPublicationStatusRefreshAsync(tenantId, productId, connectionId, cancellationToken);
        if (!result.Succeeded) return result;
        // Shopify, n11, Pazarama (one groupCode) and PTT AVM (one product under the parent barcode) hold a model family's
        // colour cards in one marketplace product, so one refresh reads all the cards: each sibling with a publication on
        // this connection gets its own read-only check (one that cannot is skipped).
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleAsync(cancellationToken);
        if (platformCode is not (PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm)) return result;
        var product = await EffectiveCatalog.Products(db).SingleAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken);
        var familyIds = await CatalogQueries.ProductFamilyProductIdsAsync(db, tenantId, product, cancellationToken);
        // On PTT AVM a card the family's send carried may have no listing profile at all: it is taken into that send.
        var siblings = platformCode == PlatformCodes.PttAvm ? familyIds.Where(id => id != productId).ToList() : await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && familyIds.Contains(x.ProductId) && x.ProductId != productId)
            .Select(x => x.ProductId)
            .ToListAsync(cancellationToken);
        foreach (var siblingId in siblings)
        {
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            await RequestCardPublicationStatusRefreshAsync(tenantId, siblingId, connectionId, cancellationToken);
        }
        return result;
    }

    private async Task<ServiceResult<Guid>> RequestCardPublicationStatusRefreshAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        // Trendyol, Hepsiburada, Shopify, n11, Pazarama and PTT AVM read the publication state back; Hepsiburada by the
        // tracking id of its last import, Shopify and n11 by each variant's stock code, Trendyol, Pazarama and PTT AVM by
        // barcode. A refusal names the store and why it was refused (PublicationStatusRefreshPolicy).
        var refusal = PublicationStatusRefreshPolicy.Refusal(connection);
        if (connection is null || refusal is not null)
            return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", refusal ?? "Bağlantı bulunamadı; yayın durumu sorgulanamadı.", 422);
        var platformName = PublicationStatusRefreshPolicy.PlatformName(connection.PlatformCode);
        if (connection.PlatformCode == PlatformCodes.PttAvm && await AdoptPttAvmFamilySendAsync(tenantId, productId, connectionId, cancellationToken) is { } adoptionRefusal)
            return adoptionRefusal;

        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is null || !await db.Products.AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken))
            return ServiceResult<Guid>.Fail("PUBLICATION_PROFILE_REQUIRED", "Bu ürün ve mağaza için önce bir yayın işi başlatılmalıdır.", 404);

        var listingVariants = await db.ChannelListingVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id)
            .Select(x => x.VariantId)
            .ToListAsync(cancellationToken);
        if (listingVariants.Count == 0)
            return ServiceResult<Guid>.Fail("PUBLICATION_STATE_REQUIRED", $"Güncellenecek {platformName} yayın kaydı bulunamadı.", 409);

        var states = await db.MarketplaceListingStates
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && listingVariants.Contains(x.VariantId))
            .ToListAsync(cancellationToken);
        // A variant live from an earlier publication keeps that payload's hash when only refused siblings were sent again;
        // the check follows the newer payload the other variants carry.
        var pendingStates = states.Where(x => !string.Equals(x.ActualStatus, "LIVE", StringComparison.Ordinal)).ToList();
        var payloadHashes = (pendingStates.Count > 0 ? pendingStates : states).Select(x => x.PayloadHash).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToArray();
        if (states.Count != listingVariants.Count || payloadHashes.Length != 1)
            return ServiceResult<Guid>.Fail("PUBLICATION_STATE_REQUIRED", $"Yayın durumu eşitlenemedi; önce ürünü {platformName} pazaryerine gönderin.", 409);

        var productJobs = await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive)
            && (x.JobDedupKey.StartsWith($"product-create:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")))
            .ToListAsync(cancellationToken);
        if (productJobs.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled))
            return ServiceResult<Guid>.Fail("PUBLICATION_WRITE_IN_PROGRESS", "Ürün için devam eden bir yayın veya güncelleme var. İşlem tamamlandıktan sonra durumu yenileyin.", 409);

        // Hepsiburada answers the state of a product import by its tracking id, kept on the last create or update job.
        string? trackingId = null;
        if (connection.PlatformCode == PlatformCodes.Hepsiburada)
        {
            trackingId = productJobs.OrderByDescending(x => x.CreatedAt).Select(x => ExternalOperationIdOf(x.PayloadJson)).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));
            if (trackingId is null)
                return ServiceResult<Guid>.Fail("PUBLICATION_STATE_REQUIRED", "Hepsiburada takip kodu bulunamadı; ürünü Hepsiburada'ya yeniden gönderin.", 409);
        }

        var payloadHash = payloadHashes[0]!;
        var approvalDedup = $"product-approval:{connectionId:N}:{profile.Id:N}:{payloadHash}";
        var manualPrefix = $"{approvalDedup}:manual-v";
        var approvalJobs = await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && (x.JobDedupKey == approvalDedup || x.JobDedupKey.StartsWith(manualPrefix)))
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var leased = approvalJobs.FirstOrDefault(x => x.Status == JobStatus.Leased);
        if (leased is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(leased.Id);
        }
        var existing = approvalJobs.FirstOrDefault();
        if (existing?.Status is JobStatus.Pending or JobStatus.RetryScheduled)
        {
            Jobs.JobStateMachine.Requeue(db, existing, timeProvider.GetUtcNow(), Jobs.JobEvent.Publish);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return ServiceResult<Guid>.Ok(existing.Id);
            }
            catch (DbUpdateConcurrencyException)
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
                return ServiceResult<Guid>.Fail("PUBLICATION_REFRESH_CONFLICT", "Yayın durumu aynı anda güncellendi. Biraz sonra yeniden deneyin.", 409);
            }
        }

        var now = timeProvider.GetUtcNow();
        profile.BumpVersion();
        var jobId = Guid.CreateVersion7();
        var dedup = existing is null ? approvalDedup : $"{manualPrefix}{profile.Version}";
        var payload = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(jobId, productId, profile.Id, payloadHash, now, now.AddDays(7), trackingId));
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductApprovalReconcile, payload, dedup, $"publication-status:{productId:N}", now)
        {
            Id = jobId,
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductApprovalReconcile, userInitiated: true),
            TriggerType = "user",
            MaxAttempts = (7 * 24 * 12) + 1,
            CreatedAt = now
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(jobId);
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return ServiceResult<Guid>.Fail("PUBLICATION_REFRESH_CONFLICT", "Yayın durumu aynı anda güncellendi. Biraz sonra yeniden deneyin.", 409);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return ServiceResult<Guid>.Fail("PUBLICATION_REFRESH_CONFLICT", "Yayın durumu aynı anda yenilendi. Sayfayı yenileyip tekrar deneyin.", 409);
        }
    }

    // A PTT AVM colour card without a publication of its own (no listing variant on this connection) whose variants
    // the family's latest send carried and finished (PttAvmFamilySend.Carrying) is taken into that send, as the job of
    // its own would have followed it: profile, listing variants and listing states record the send (BATCH_SUBMITTED,
    // the send's payload hash), and the check the refresh then queues reads every variant's state from PTT AVM. Nothing
    // is assumed about PTT AVM: the card's state stays the send's until that check reads it. Any other card is left as
    // it is. Runs in the refresh's transaction; a refusal is returned while the family is being sent.
    private async Task<ServiceResult<Guid>?> AdoptPttAvmFamilySendAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken);
        if (product is null || product.Status == ProductStatus.Archived) return null;
        var profile = await db.ChannelListingProfiles.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        if (profile is not null && await db.ChannelListingVariants.AnyAsync(x => x.TenantId == tenantId && x.ProfileId == profile.Id, cancellationToken)) return null;
        var variants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        if (variants.Count == 0 || variants.Any(x => string.IsNullOrWhiteSpace(x.Barcode) || string.IsNullOrWhiteSpace(x.Sku))) return null;

        var familyKeys = (await CatalogQueries.ProductFamilyProductIdsAsync(db, tenantId, product, cancellationToken)).Select(id => id.ToString("N")).ToList();
        var prefix = $"product-create:{connectionId:N}:";
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate
                && x.JobDedupKey.StartsWith(prefix) && familyKeys.Contains(x.JobDedupKey.Substring(prefix.Length, 32)))
            .Select(x => new { x.Status, x.PayloadJson, x.CreatedAt })
            .ToListAsync(cancellationToken);
        if (jobs.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled))
            return ServiceResult<Guid>.Fail("PUBLICATION_WRITE_IN_PROGRESS", "Model ailesi PttAVM'ye gönderiliyor. Gönderim tamamlandıktan sonra durumu yenileyin.", 409);
        var send = PttAvmFamilySend.Carrying(variants.Select(x => x.Barcode!.Trim()).ToList(), jobs.Select(x => (x.PayloadJson, x.Status == JobStatus.Succeeded, x.CreatedAt)));
        if (send is null) return null;

        if (profile is null)
        {
            profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, ConnectionId = connectionId, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED", Version = 1 };
            db.ChannelListingProfiles.Add(profile);
        }
        else
        {
            profile.DesiredStatus = "LIVE";
            profile.ActualStatus = "BATCH_SUBMITTED";
            profile.LastRejectionCode = null;
            profile.BumpVersion();
        }
        var variantIds = variants.Select(x => x.Id).ToArray();
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        foreach (var variant in variants)
        {
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = variant.Sku.Trim(), ExternalBarcode = variant.Barcode!.Trim(), DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED" });
            if (!states.TryGetValue(variant.Id, out var state))
            {
                state = new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "BATCH_SUBMITTED", Version = 1 };
                db.MarketplaceListingStates.Add(state);
            }
            else state.BumpVersion();
            state.DesiredStatus = "LIVE";
            state.ActualStatus = "BATCH_SUBMITTED";
            state.LastRejectionCode = null;
            state.PayloadHash = send.PayloadHash;
        }
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    public async Task<ServiceResult<PublicationStatusView>> GetPublicationStatusAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!await EffectiveCatalog.Products(db).AnyAsync(x => x.TenantId == tenantId && x.Id == productId, cancellationToken) || !await db.PlatformConnections.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken)) return CatalogResults.NotFound<PublicationStatusView>();
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        IReadOnlyList<PublicationLineView> lines = profile is null ? Array.Empty<PublicationLineView>() : await (from listing in db.ChannelListingVariants.AsNoTracking()
                                                                                                                 join variant in db.ProductVariants.AsNoTracking() on new { listing.TenantId, listing.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                                                                                                                 where listing.TenantId == tenantId && listing.ProfileId == profile.Id
                                                                                                                 orderby variant.Sku
                                                                                                                 select new PublicationLineView(variant.Id, variant.Sku, variant.Barcode, listing.DesiredStatus, listing.ActualStatus, listing.RejectionCode)).ToListAsync(cancellationToken);
        var createPrefix = $"product-create:{connectionId:N}:{productId:N}:";
        var hasProfile = profile is not null;
        var approvalPrefix = hasProfile ? $"product-approval:{connectionId:N}:{profile!.Id:N}:" : "";
        var job = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ((x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(createPrefix)) || (x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")) || (x.JobType == MarketplaceJobTypes.ProductArchive && x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")) || (hasProfile && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.JobDedupKey.StartsWith(approvalPrefix))))
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        var history = await PublicationLeftOutHistory.ReadAsync(db, tenantId, connectionId, productId, timeProvider.GetUtcNow(), cancellationToken);
        if (profile is not null && await TrendyolOwnWebColors.ColoursAsync(db, profile, timeProvider.GetUtcNow(), cancellationToken) is { } ownWebColors) history = history with { OwnWebColors = ownWebColors };
        return ServiceResult<PublicationStatusView>.Ok(new(productId, connectionId, profile?.Id, profile?.DesiredStatus, profile?.ActualStatus, profile?.LastRejectionCode, job?.Id, job is null ? null : JobWire(job.Status), lines, history));
    }

    // The products list's rejection reason: the profile's last one, only while the card's status is a refusal.
    internal static string? PlatformRejectionReason(string? status, string? lastRejectionCode) =>
        status?.Trim().ToUpperInvariant() is "REJECTED" or "PARTIAL_REJECTED" && !string.IsNullOrWhiteSpace(lastRejectionCode)
            ? lastRejectionCode.Trim()
            : null;

    // A variant listing's rejection reason, only while the listing itself is refused.
    internal static string? VariantRejectionReason(string? listingStatus, string? rejectionCode) =>
        listingStatus?.Trim().ToUpperInvariant() == "REJECTED" && !string.IsNullOrWhiteSpace(rejectionCode) ? rejectionCode.Trim() : null;

    internal static bool IsPlatformUpdateInProgress(string? status) => ProductListingHealth.IsUpdateInFlight(status) || status?.Trim().ToUpperInvariant() is
        "QUEUED" or "UPDATE_QUEUED" or "BATCH_SUBMITTED" or "BATCH_IN_PROGRESS" or ProductBatchResultPolicy.ResultUnknownStatus or "CREATE_ACCEPTED" or "IMPORT_SUBMITTED" or "IMPORT_IN_PROGRESS" or "IMPORT_ACCEPTED" or "UPDATE_SUBMITTED" or "UPDATE_IN_PROGRESS" or
        "APPROVAL_PENDING" or "APPROVAL_PARTIAL_PENDING" or "ARCHIVE_QUEUED" or "ARCHIVE_BATCH_SUBMITTED" or "ARCHIVE_RECONCILING" or
        "UNARCHIVE_QUEUED";

    private bool WritesEnabled(string settingsJson) => configuration.GetValue<bool>("FeatureFlags:ExternalWrites") && ConnectionSettings.ExternalWritesEnabled(settingsJson);


    private static string? ExternalOperationIdOf(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("ExternalOperationId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task<bool> HasHepsiburadaPublicationEvidenceAsync(PlatformConnection connection, PublicationSharedReads? shared, CancellationToken cancellationToken)
    {
        // A STAGE (SIT) connection does not require PRODUCT_WRITE: that evidence is produced by the SIT
        // product import itself. PRICE_WRITE/INVENTORY_WRITE stay required; PRODUCTION requires all three.
        var required = HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection);
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && required.Contains(x.Code))
            .ToListAsync(shared, cancellationToken);
        return required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    private async Task<bool> HasShopifyPublicationEvidenceAsync(PlatformConnection connection, PublicationSharedReads? shared, CancellationToken cancellationToken)
    {
        var required = new[]
        {
            MarketplaceCapabilities.ProductWrite,
            MarketplaceCapabilities.InventoryWrite,
            MarketplaceCapabilities.PublicationRead,
            MarketplaceCapabilities.PublicationWrite
        };
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && required.Contains(x.Code))
            .ToListAsync(shared, cancellationToken);
        return required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    private static string NormalizeKey(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim())));

    // K6: a queued or running job with the same payload is reused. A finished one (blocked, cancelled, dead,
    // manual review, or a succeeded update/archive) gives up its dedup key ("...:retired:{id}") so the same
    // payload can be queued again; before, a Blocked or Cancelled create was returned forever and an update
    // or archive hit the unique (TenantId, JobType, JobDedupKey) index with a 500. A succeeded create is still
    // reused while it stands (reuseSucceeded), so the marketplace is not sent a payload it already took.
    private async Task<bool> ReuseOrRetirePublicationJobAsync(IntegrationJob job, string dedup, bool reuseSucceeded, CancellationToken cancellationToken)
    {
        if (job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled || reuseSucceeded && job.Status == JobStatus.Succeeded) return true;
        var retiredKey = $"{dedup}:retired:{job.Id:N}";
        await db.IntegrationJobs
            .Where(x => x.TenantId == job.TenantId && x.Id == job.Id && x.JobDedupKey == dedup)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.JobDedupKey, retiredKey), cancellationToken);
        return false;
    }

    internal const string PublicationWriteInProgressCode = "PUBLICATION_WRITE_IN_PROGRESS";

    internal const string PublicationWriteInProgressMessage = "Ürün için devam eden bir yayın, güncelleme ya da onay kontrolü var. İş bitince yeniden deneyin ya da İşlem Takibi'nden işi iptal edin.";

    // The card's approval check on this connection still runs (PTT AVM excepted: a send there retires it).
    private async Task<bool> ApprovalCheckHoldsCardAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (platformCode is null || !ApprovalCheckHolds(platformCode)) return false;
        var profileId = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(cancellationToken);
        return profileId is { } id && await HasWaitingApprovalCheckAsync(tenantId, connectionId, id, cancellationToken);
    }

    // A product create, update or archive of the card on this connection still queued, running or waiting to retry.
    private Task<bool> HasRunningProductWriteAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && (x.JobDedupKey.StartsWith($"product-create:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-update:{connectionId:N}:{productId:N}:")
                || x.JobDedupKey.StartsWith($"product-archive:{connectionId:N}:{productId:N}:")), cancellationToken);

    // The product writes (connection, product) and approval checks (connection, listing profile) still queued, running or
    // waiting on these connections, read once for a bulk publication and its check (from their dedup keys, "<kind>:<connection>:<id>:...").
    internal async Task<(HashSet<(Guid, Guid)> Writes, HashSet<(Guid, Guid)> Checks)> RunningPublicationWorkAsync(Guid tenantId, IReadOnlyCollection<Guid> connectionIds, CancellationToken cancellationToken)
    {
        var keys = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId != null && connectionIds.Contains(x.ConnectionId.Value)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
                && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate || x.JobType == MarketplaceJobTypes.ProductArchive || x.JobType == MarketplaceJobTypes.ProductApprovalReconcile))
            .Select(x => x.JobDedupKey)
            .ToListAsync(cancellationToken);
        var writes = new HashSet<(Guid, Guid)>();
        var checks = new HashSet<(Guid, Guid)>();
        foreach (var parts in keys.Select(key => key.Split(':')))
        {
            if (parts.Length < 3 || !Guid.TryParseExact(parts[1], "N", out var connection) || !Guid.TryParseExact(parts[2], "N", out var id)) continue;
            if (parts[0] is "product-create" or "product-update" or "product-archive") writes.Add((connection, id));
            else if (parts[0] == "product-approval") checks.Add((connection, id));
        }
        return (writes, checks);
    }

    // An approval check of the card's listing on this connection still queued, running or waiting for its next read.
    private Task<bool> HasWaitingApprovalCheckAsync(Guid tenantId, Guid connectionId, Guid profileId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled)
            && x.JobDedupKey.StartsWith($"product-approval:{connectionId:N}:{profileId:N}:"), cancellationToken);

    // A card sent again stops its waiting approval checks: they follow the earlier send (a family whose variants PTT AVM
    // never added waits seven days for nothing) and would mark the card while the new send is out. Their dedup key is
    // freed so the new send's own check can be queued under it.
    private async Task RetireWaitingApprovalChecksAsync(Guid tenantId, Guid connectionId, Guid profileId, CancellationToken cancellationToken)
    {
        var prefix = $"product-approval:{connectionId:N}:{profileId:N}:";
        var waiting = await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
                && x.JobDedupKey.StartsWith(prefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var check in waiting)
        {
            Jobs.JobStateMachine.Cancel(db, check, now, "PRODUCT_APPROVAL_SUPERSEDED", "Ürün yeniden gönderildi; eski onay kontrolü kapatıldı.", Jobs.JobEvent.Publish);
            check.JobDedupKey = $"{check.JobDedupKey}:resent:{check.Id:N}";
        }
    }

    // A concurrent request that queued the same payload first wins; its job is returned instead of a 500.
    private async Task<ServiceResult<Guid>> SavePublicationJobAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, Guid tenantId, string jobType, string dedup, Guid jobId, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return ServiceResult<Guid>.Ok(jobId);
        }
        catch (DbUpdateException)
        {
            await transaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            var concurrent = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == jobType && x.JobDedupKey == dedup, cancellationToken);
            if (concurrent is not null) return ServiceResult<Guid>.Ok(concurrent.Id);
            throw;
        }
    }

    private static string JobWire(JobStatus value) => value switch { JobStatus.RetryScheduled => "RETRY_SCHEDULED", JobStatus.ManualReview => "MANUAL_REVIEW", _ => value.ToString().ToUpperInvariant() };

    // "Platformlarda Güncelle" on PTT AVM: a ProductUpdate job with one phase (SUBMIT_UNAPPROVED, the PTT AVM update
    // payload of PttAvmProductUpdateComposer). It is a manual write like the publication: the write switches, the
    // connection's MANUAL_WRITE policy (PttAvmManualWritePolicy) and a ready PTT AVM connection are checked here and
    // again by the worker and the adapter. The picked fields narrow the request (PTT AVM keeps a field left out).
    private async Task<ServiceResult<Guid>> EnqueuePttAvmProductUpdateAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, IReadOnlyCollection<string>? fields, CancellationToken cancellationToken)
    {
        var picked = PttAvmProductUpdateFields.Parse(fields);
        if (!picked.Succeeded) return ServiceResult<Guid>.Fail(picked.Error!.Code, picked.Error.Message, picked.Error.Status);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.PttAvm, cancellationToken);
        if (connection is null || !IntegrationRuntimePolicy.IsManualProductWriteReady(connection)) return ServiceResult<Guid>.Fail("ACTIVE_CONNECTION_REQUIRED", "Güncelleme için ACTIVE veya doğrulanmış PttAVM bağlantısı gerekir.", 422);
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return ServiceResult<Guid>.Fail("ENVIRONMENT_INVALID", "Güncelleme yalnız test ya da canlı mağaza bağlantısında yapılabilir.", 422);
        if (!WritesEnabled(connection.SettingsJson)) return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", WritesClosedMessage, 422);
        var manualPolicy = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == MarketplaceExternalWritePolicies.Manual)
            .Select(x => (bool?)x.Enabled)
            .SingleOrDefaultAsync(cancellationToken);
        if (PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, manualPolicy) != PttAvmManualWriteDecision.Allowed)
            return ServiceResult<Guid>.Fail(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage, 422);

        var build = await new PttAvmProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, picked.Value!, cancellationToken);
        if (!build.Succeeded) return ServiceResult<Guid>.Fail(build.Error!.Code, build.Error.Message, build.Error.Status, build.Error.FieldErrors);
        var draft = build.Value!;
        var dedup = $"product-update:{connectionId:N}:{productId:N}:{draft.Publication.PayloadHash}";
        var existing = await db.IntegrationJobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey == dedup, cancellationToken);
        if (existing is not null && await ReuseOrRetirePublicationJobAsync(existing, dedup, reuseSucceeded: false, cancellationToken)) { await transaction.CommitAsync(cancellationToken); return ServiceResult<Guid>.Ok(existing.Id); }
        // The update before it is still running (21-3, VLY-1): a second one would stop it at its next step, its unsent fields and
        // the marketplace's answer lost. Refused as a second publication is.
        if (await HasRunningProductWriteAsync(tenantId, productId, connectionId, cancellationToken)) return ServiceResult<Guid>.Fail(PublicationWriteInProgressCode, PublicationWriteInProgressMessage, 409);

        var profile = await db.ChannelListingProfiles.SingleAsync(x => x.TenantId == tenantId && x.Id == draft.ProfileId, cancellationToken);
        profile.DesiredStatus = "LIVE"; profile.ActualStatus = "UPDATE_QUEUED"; profile.LastRejectionCode = null; profile.BumpVersion();
        // The job reports on every listing of the card, so every listing's state carries this update's hash (an older
        // job of the card then stops as superseded).
        var listingVariantIds = await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProfileId == profile.Id).Select(x => x.VariantId).ToListAsync(cancellationToken);
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && listingVariantIds.Contains(x.VariantId)).ToListAsync(cancellationToken);
        if (states.Count != listingVariantIds.Count) return ServiceResult<Guid>.Fail("PRODUCT_UPDATE_STATE_INCOMPLETE", "Kartın PttAVM yayın kayıtları eksik; önce yayın durumunu yenileyin.", 409);
        foreach (var state in states) { state.DesiredStatus = "LIVE"; state.PayloadHash = draft.Publication.PayloadHash; state.BumpVersion(); }

        var jobId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, productId, profile.Id, "SUBMIT_UNAPPROVED", draft.Publication.Mode, draft.Publication.PayloadHash, draft.Publication.UnapprovedPayloadJson, "", "", "", null, null, Fields: RunningSendPolicy.NormalizedFields(fields)));
        Jobs.JobEnqueuer.Add(db,
            new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductUpdate, payload, dedup, correlationId, now)
            {
                Id = jobId,
                EffectIdempotencyKey = $"{dedup}:{NormalizeKey(idempotencyKey)}",
                Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true),
                TriggerType = "user",
                MaxAttempts = 12,
                CreatedAt = now
            });
        return await SavePublicationJobAsync(transaction, tenantId, MarketplaceJobTypes.ProductUpdate, dedup, jobId, cancellationToken);
    }
}
