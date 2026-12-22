using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürünler › "Stok ve Fiyatı Yeniden Gönder" (StockResendPolicy, owner 30 Nov 2026). A selected card is its whole
// model (every colour card and variant, drafts left out), as the list's rows are. The window first reads what would go
// (PreviewStockResendAsync, no write, no marketplace call), then Gönder queues one PRICE_INVENTORY_SYNC job per marketplace
// whose automatic price/stock writes are open, built by the normal composer for exactly those variants with their stock
// marks bypassed (PriceInventoryComposer resendVariantIds); the marks themselves are not touched, so no other offer and
// no automatic pass sees anything new. The worker rebuilds the request the same way, waits for the order read the
// automatic send waits for, and records the send log with the trigger RESEND; the kind only picks its options (BuildOptions).
public sealed partial class InventoryService
{
    private const string StockResendAuditAction = "STOCK_RESEND_REQUESTED";
    private static readonly string[] StockResendPlatforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify];

    private sealed record StockResendScope(int ModelCount, int CardCount, IReadOnlyList<Guid> VariantIds, IReadOnlyList<Guid> ProductIds, string Kind);

    private sealed record StockResendBuild(PlatformConnection Connection, string? SkipReason, PriceInventoryDraft? Draft, IReadOnlyList<InvalidPriceInventoryOffer> Invalid, IReadOnlyList<string> MissingInventory, StockResendBuildOptions Options);

    public async Task<ServiceResult<StockResendPreview>> PreviewStockResendAsync(Guid tenantId, StockResendRequest request, CancellationToken cancellationToken)
    {
        var scope = await StockResendScopeAsync(tenantId, request, cancellationToken);
        if (!scope.Succeeded) return ServiceResult<StockResendPreview>.Fail(scope.Error!.Code, scope.Error.Message, scope.Error.Status);
        var (models, kind) = (scope.Value!, scope.Value!.Kind);
        // The window shows what goes once the owner confirms the cards a PTT AVM product carries beyond the selection.
        var builds = await StockResendBuildsAsync(tenantId, models.VariantIds, rideAlong: true, request, kind, cancellationToken);
        var selectedIds = models.VariantIds.ToHashSet();
        var lineVariantIds = builds.SelectMany(build => build.Draft?.Lines ?? []).Select(line => line.VariantId).Distinct().ToArray();
        var allVariantIds = models.VariantIds.Concat(lineVariantIds).Distinct().ToArray();
        var variants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && allVariantIds.Contains(x.Id))
            .Select(x => new { x.Id, x.Sku, x.ModelCode, x.ProductId, x.SortOrder })
            .ToListAsync(cancellationToken);
        var ordered = variants.OrderBy(x => x.ModelCode).ThenBy(x => x.ProductId).ThenBy(x => x.SortOrder).ThenBy(x => x.Id).ToList();
        var cardIds = variants.Select(x => x.ProductId).Distinct().ToArray();
        var cards = await StockResendCard.Query(db, tenantId, cardIds).ToDictionaryAsync(x => x.Id, cancellationToken);
        var selectedBrands = models.ProductIds.Select(id => cards.TryGetValue(id, out var card) ? card.BrandId : null).ToHashSet();
        string? StatusTag(Guid productId) => cards.TryGetValue(productId, out var card) && card.Status == ProductStatus.Archived ? "ARCHIVED" : null;
        var available = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && allVariantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.Available, cancellationToken);
        var connections = new List<StockResendConnectionPreview>();
        foreach (var build in builds)
        {
            var connection = build.Connection;
            var (priceNote, writesStock, writesPrice) = (StockResendPolicy.StoreNote(kind, connection.PlatformCode), StockResendPolicy.WritesStock(kind, connection.PlatformCode), StockResendPolicy.WritesPrice(kind, connection.PlatformCode));
            if (build.SkipReason is not null)
            {
                connections.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, false, build.SkipReason, priceNote, 0, [], WritesStock: writesStock, WritesPrice: writesPrice));
                continue;
            }
            var known = await StockResendKnownValues.ReadAsync(db, tenantId, connection.Id, allVariantIds, cancellationToken);
            var offers = (await db.ChannelOffers.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && allVariantIds.Contains(x.VariantId))
                    .Select(x => new { x.Id, x.VariantId, x.Status, x.SafetyStock, x.LastSentCode, x.LastSentQuantity, x.LastSentAt, x.LastSentSalePrice, x.LastSentListPrice })
                    .ToListAsync(cancellationToken))
                .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.First());
            // F4: "Son gönderilen" is what the marketplace confirmed as the offer's model row holds it (OfferConfirmed; the time is the
            // confirmation's), LastSent* only for an offer without one.
            var model = await OfferConfirmedReader.RowsAsync(db, tenantId, offers.Values.Select(x => x.Id), cancellationToken);
            var sent = offers.ToDictionary(pair => pair.Key, pair => model.TryGetValue(pair.Value.Id, out var state) ? OfferConfirmed.Model(state)
                : OfferConfirmed.Legacy(pair.Value.LastSentCode, pair.Value.LastSentQuantity, pair.Value.LastSentSalePrice, pair.Value.LastSentListPrice, pair.Value.LastSentAt));
            var linked = (await db.MarketplaceVariantLinks.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && allVariantIds.Contains(x.VariantId))
                    .Select(x => x.VariantId).ToListAsync(cancellationToken))
                .Concat(await (from profile in db.ChannelListingProfiles.AsNoTracking()
                               join listingVariant in db.ChannelListingVariants.AsNoTracking() on new { profile.TenantId, ProfileId = profile.Id } equals new { listingVariant.TenantId, listingVariant.ProfileId }
                               where profile.TenantId == tenantId && profile.ConnectionId == connection.Id && listingVariant.ExternalBarcode != null && allVariantIds.Contains(listingVariant.VariantId)
                               select listingVariant.VariantId).ToListAsync(cancellationToken))
                .ToHashSet();
            var lines = (build.Draft?.Lines ?? []).GroupBy(line => line.VariantId).ToDictionary(group => group.Key, group => group.First());
            var invalid = build.Invalid.GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.First().Message);
            var rows = new List<StockResendVariantRow>();
            var rideAlong = new List<(Guid ProductId, StockResendVariantRow Row)>();
            foreach (var variant in ordered)
            {
                var selected = selectedIds.Contains(variant.Id);
                if (!selected && !lines.ContainsKey(variant.Id)) continue;
                offers.TryGetValue(variant.Id, out var offer);
                sent.TryGetValue(variant.Id, out var last);
                var onHand = available.TryGetValue(variant.Id, out var value) ? value : 0m;
                var publishable = decimal.Floor(Math.Max(0, onHand - (offer?.SafetyStock ?? 0m)));
                var cardStatus = StatusTag(variant.ProductId);
                if (lines.TryGetValue(variant.Id, out var line))
                {
                    var row = known.Apply(new StockResendVariantRow(variant.Id, variant.Sku, variant.ModelCode, publishable, line.QuantityOmitted ? null : line.Quantity, last?.Quantity, last?.At, StockResendRowStates.Send, null,
                        line.PriceOmitted ? null : line.SalePrice, line.PriceOmitted ? null : line.ListPrice, last?.SalePrice, last?.ListPrice, cardStatus,
                        line.PriceOmitted && !line.QuantityOmitted ? line.PriceNote : null));
                    if (selected) rows.Add(row); else rideAlong.Add((variant.ProductId, row));
                    continue;
                }
                if (offer is null || !string.Equals(offer.Status, "ACTIVE", StringComparison.Ordinal) || !linked.Contains(variant.Id))
                {
                    rows.Add(known.Apply(new(variant.Id, variant.Sku, variant.ModelCode, publishable, null, last?.Quantity, last?.At,
                        StockResendRowStates.NotLinked, "Bağlı değil", LastSentSalePrice: last?.SalePrice,
                        LastSentListPrice: last?.ListPrice, CardStatus: cardStatus)));
                    continue;
                }
                var reason = invalid.TryGetValue(variant.Id, out var message) ? message
                    : !available.ContainsKey(variant.Id) ? "Panelde bu varyantın stok kaydı yok; gönderilmez."
                    : !writesStock ? StockResendPolicy.PriceOnlyNotSentReason
                    : "Gönderilmez: ilan bu mağazada canlı değil, kod pazaryerinde reddedilmiş ya da stok pazaryeri deposunda.";
                rows.Add(known.Apply(new(variant.Id, variant.Sku, variant.ModelCode, publishable, null, last?.Quantity, last?.At,
                    StockResendRowStates.NotSent, reason, LastSentSalePrice: last?.SalePrice, LastSentListPrice: last?.ListPrice,
                    CardStatus: cardStatus)));
            }
            var rideAlongCards = rideAlong.GroupBy(x => x.ProductId).Select(group =>
            {
                cards.TryGetValue(group.Key, out var card);
                return new StockResendRideAlongCard(group.Key, card?.Title ?? "Ürün kartı", card?.BrandName, !selectedBrands.Contains(card?.BrandId), StatusTag(group.Key), group.Select(x => x.Row).ToList());
            }).ToList();
            connections.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, true, null, priceNote, lines.Count, rows, rideAlongCards,
                lines.Values.Count(line => !line.PriceOmitted), writesStock, writesPrice));
        }
        return ServiceResult<StockResendPreview>.Ok(new(models.ModelCount, models.CardCount, models.VariantIds.Count, StockResendPolicy.MaxModels, StockResendPolicy.RequestWarning(kind, connections),
            StockResendPolicy.RequestNote(kind, connections.Where(x => x.Eligible && x.SendCount > 0).Select(x => x.PlatformCode)), connections,
            connections.Any(x => x.RideAlong is { Count: > 0 }), StockResendKinds.CarriesPrice(kind), kind));
    }

    public async Task<ServiceResult<StockResendQueued>> EnqueueStockResendAsync(Guid tenantId, Guid? actorUserId, StockResendRequest request, string idempotencyKey, string correlationId, CancellationToken cancellationToken)
    {
        var scope = await StockResendScopeAsync(tenantId, request, cancellationToken);
        if (!scope.Succeeded) return ServiceResult<StockResendQueued>.Fail(scope.Error!.Code, scope.Error.Message, scope.Error.Status);
        var (models, kind) = (scope.Value!, scope.Value!.Kind);
        // The chosen marketplaces are part of the request (a stock-only request's hash is as before).
        var chosen = StockResendPolicy.ChosenConnectionIds(request);
        var requestHash = Hash(chosen.Length == 0 ? idempotencyKey.Trim() : $"{idempotencyKey.Trim()}|{string.Join(",", chosen)}")[..32];
        var requestPrefix = StockResendPolicy.RequestPrefix(requestHash, kind);
        // Review of 30 Nov 2026 (four parallel requests opened eight jobs): the replay, the open-job check and the insert run
        // under the tenant's resend lock, so a second request at the same moment waits and is then refused.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var lockKey = $"{StockResendPolicy.DedupPrefix}{tenantId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
        // The same click again (its Idempotency-Key) answers with the jobs it queued, whatever their state.
        var replay = await (from job in db.IntegrationJobs.AsNoTracking()
                            join connection in db.PlatformConnections.AsNoTracking() on new { job.TenantId, Id = job.ConnectionId } equals new { connection.TenantId, Id = (Guid?)connection.Id }
                            where job.TenantId == tenantId && job.JobType == MarketplaceJobTypes.PriceInventorySync && job.JobDedupKey.StartsWith(requestPrefix)
                            select new { job.Id, job.ConnectionId, connection.PlatformCode, connection.DisplayName, job.PayloadJson }).ToListAsync(cancellationToken);
        if (replay.Any(job => !RequestKeyMatches.StockResend(job.PayloadJson, request, models.VariantIds))) return SalesResults.KeyConflict<StockResendQueued>("yeniden gönderim");
        if (replay.Count > 0)
            return ServiceResult<StockResendQueued>.Ok(new(models.ModelCount, replay.Select(job => new StockResendQueuedJob(job.ConnectionId!.Value, job.PlatformCode, job.DisplayName, job.Id, LineCount(job.PayloadJson))).ToList(), [], true));
        // Another request's resend still on its way: a second click does not queue a second set.
        var prefix = StockResendPolicy.DedupPrefix;
        if (await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken))
            return ServiceResult<StockResendQueued>.Fail(StockResendPolicy.InProgressCode, StockResendPolicy.InProgressMessage, 409);
        var builds = await StockResendBuildsAsync(tenantId, models.VariantIds, request.AcknowledgeRideAlong, request, kind, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var queued = new List<StockResendQueuedJob>();
        var skipped = new List<StockResendSkippedConnection>();
        foreach (var build in builds)
        {
            var connection = build.Connection;
            if (build.SkipReason is not null) { skipped.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, build.SkipReason)); continue; }
            // A PTT AVM product held back (a draft card in it, or cards outside the selection not confirmed) is reported.
            foreach (var code in new[] { StockResendPolicy.PttAvmDraftSiblingCode, StockResendPolicy.PttAvmRideAlongCode })
                if (build.Invalid.FirstOrDefault(x => x.Code == code) is { } held) skipped.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, held.Message));
            if (build.Draft is not { Lines.Count: > 0 } draft) { skipped.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, "Seçili modellerin bu mağazada gönderilebilecek bağlı varyantı yok.")); continue; }
            var dedup = StockResendPolicy.DedupKey(requestHash, connection.Id, kind);
            var id = Guid.CreateVersion7();
            // Automatic: the worker asks the same strict price and stock policies as an automatic send and rebuilds the request
            // the composer's automatic way (an offer it cannot send is left out and reported, not a failure of the batch).
            var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connection.Id, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null,
                Automatic: true, Trigger: PriceStockSendTriggers.Resend, HoldPrice: build.Options.HoldPrice, HoldStock: build.Options.HoldStock, ResendVariantIds: models.VariantIds,
                ResendRideAlong: request.AcknowledgeRideAlong, ResendPrice: build.Options.ResendPrice, ResendKind: kind, ResendProductIds: (request.ProductIds ?? []).Distinct().ToList()));
            var enqueued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connection.Id, MarketplaceJobTypes.PriceInventorySync, payload, dedup, correlationId, now)
            {
                Id = id,
                EffectIdempotencyKey = $"{dedup}:effect",
                Priority = JobPriorityPolicy.ForUser(MarketplaceJobTypes.PriceInventorySync),
                TriggerType = "user",
                MaxAttempts = 10,
                CreatedAt = now
            }, JobDedupPolicy.ReuseAnyWithKey, cancellationToken);
            queued.Add(new(connection.Id, connection.PlatformCode, connection.DisplayName, enqueued.JobId, draft.Lines.Count));
        }
        if (queued.Count == 0)
            return ServiceResult<StockResendQueued>.Fail(StockResendPolicy.NothingToSendCode, StockResendPolicy.NothingToSendPrefix + string.Join("; ", skipped.Select(x => $"{x.DisplayName}: {x.Reason.TrimEnd('.')}")) + ".", 422);
        var what = kind switch { StockResendKinds.StockAndPrice => ", stok ve fiyat", StockResendKinds.Price => ", fiyat", _ => "" };
        var sent = string.Join(", ", queued.Select(x => $"{x.DisplayName} {x.LineCount} satır"));
        var reason = $"{models.ModelCount} model, {models.VariantIds.Count} varyant{what}; {sent}{(request.AcknowledgeRideAlong ? "; seçilmeyen kartlar onaylandı" : "")}";
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = StockResendAuditAction,
            TargetType = "Product",
            TargetId = models.ProductIds[0].ToString("D"),
            Reason = reason.Length > 512 ? reason[..512] : reason,
            CorrelationId = correlationId,
            CreatedAt = now
        });
        // The jobs of every marketplace and the audit row are saved together: all or none.
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<StockResendQueued>.Ok(new(models.ModelCount, queued, skipped, false));
    }

    private static int LineCount(string payloadJson)
    {
        try { return JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)?.Lines.Count ?? 0; }
        catch (JsonException) { return 0; }
    }

    // The selected cards widened to their models (PriceInventoryComposer.ProductFamilyScopeAsync: the card and its non-draft
    // colour cards of the same brand and model code), drafts left out, within the caps.
    private async Task<ServiceResult<StockResendScope>> StockResendScopeAsync(Guid tenantId, StockResendRequest request, CancellationToken cancellationToken)
    {
        var selected = (request.ProductIds ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (selected.Length == 0) return ServiceResult<StockResendScope>.Fail("VALIDATION_FAILED", "En az bir ürün seçin.", 422);
        if (StockResendPolicy.Refusal(request) is { } refused) return ServiceResult<StockResendScope>.Fail("VALIDATION_FAILED", refused, 422);
        if (selected.Length > StockResendPolicy.MaxCards) return ServiceResult<StockResendScope>
            .Fail(StockResendPolicy.TooManyModelsCode,
                $"Bir seferde en fazla {StockResendPolicy.MaxCards} ürün kartı seçilebilir; tüm ürünler için gönderim ayrı bir karardır.", 422);
        var known = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && selected.Contains(x.Id)).Select(x => x.Id).ToListAsync(cancellationToken);
        if (known.Count == 0) return ServiceResult<StockResendScope>.Fail("RESOURCE_NOT_FOUND", "Seçili ürünler bulunamadı.", 404);
        var composer = new PriceInventoryComposer(db);
        var covered = new HashSet<Guid>();
        var families = new List<Guid[]>();
        foreach (var productId in known.Order())
        {
            if (covered.Contains(productId)) continue;
            var family = await composer.ProductFamilyScopeAsync(tenantId, productId, cancellationToken) ?? [productId];
            families.Add(family);
            covered.UnionWith(family);
            if (families.Count > StockResendPolicy.MaxModels) return ServiceResult<StockResendScope>.Fail(StockResendPolicy.TooManyModelsCode, StockResendPolicy.TooManyModelsMessage(families.Count), 422);
        }
        var drafts = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && covered.Contains(x.Id) && x.Status == ProductStatus.Draft).Select(x => x.Id).ToListAsync(cancellationToken);
        var productIds = covered.Except(drafts).Order().ToArray();
        if (productIds.Length == 0) return ServiceResult<StockResendScope>.Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage, 422);
        var variantIds = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId)).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(cancellationToken);
        if (variantIds.Count == 0) return ServiceResult<StockResendScope>.Fail("VALIDATION_FAILED", "Seçili ürünlerde varyant yok.", 422);
        // One request carries every line in one marketplace request (1,000 lines at most on each), so the variants are capped too.
        if (variantIds.Count > StockResendPolicy.MaxVariants) return ServiceResult<StockResendScope>
            .Fail(StockResendPolicy.TooManyModelsCode,
                $"Seçimde {variantIds.Count} varyant var; bir seferde en fazla {StockResendPolicy.MaxVariants} varyant yeniden gönderilir.",
                422);
        var modelCount = families.Count(family => family.Any(productIds.Contains));
        return ServiceResult<StockResendScope>.Ok(new(modelCount, productIds.Length, variantIds, productIds, StockResendPolicy.KindOf(request)!));
    }

    // Every marketplace connection of the tenant (or the ones the window chose), each either skipped with its reason or built
    // for the variants. A chosen id that is not one of the tenant's resend connections is refused by name, never dropped.
    // Options: StockResendPolicy.BuildOptions (the price in force as "Stok ve Fiyat Kontrolü" builds it; "Fiyat" holds the stock).
    private async Task<List<StockResendBuild>> StockResendBuildsAsync(Guid tenantId, IReadOnlyList<Guid> variantIds, bool rideAlong, StockResendRequest request, string kind, CancellationToken cancellationToken)
    {
        var chosen = StockResendPolicy.ChosenConnectionIds(request).ToHashSet();
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && StockResendPlatforms.Contains(x.PlatformCode) && (chosen.Count == 0 || chosen.Contains(x.Id)))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
            .ToListAsync(cancellationToken);
        var open = await AutomaticPriceStockWrites.OpenConnectionIdsAsync(db, tenantId, connections.Select(x => x.Id).ToArray(), cancellationToken);
        var builds = new List<StockResendBuild>();
        foreach (var unknown in chosen.Where(id => connections.All(connection => connection.Id != id)).Order())
            builds.Add(new(new PlatformConnection { Id = unknown, TenantId = tenantId, PlatformCode = "", DisplayName = "", Environment = "", ExternalStoreId = "", Status = "", ApiVersion = "" },
                StockResendPolicy.ConnectionNotFoundMessage, null, [], [], StockResendPolicy.BuildOptions(StockResendKinds.Stock, "")));
        foreach (var connection in connections)
        {
            var skip = StockResendSkipReason(connection, open.Contains(connection.Id));
            var options = StockResendPolicy.BuildOptions(kind, connection.PlatformCode);
            if (skip is not null) { builds.Add(new(connection, skip, null, [], [], options)); continue; }
            var composer = new PriceInventoryComposer(db);
            var build = await composer.BuildAsync(tenantId, connection.Id,
                new() { Automatic = true, HoldPrice = options.HoldPrice, HoldStock = options.HoldStock, ResendVariantIds = variantIds, ResendRideAlong = rideAlong, ResendPrice = options.ResendPrice }, cancellationToken);
            builds.Add(new(connection, null, build.Succeeded ? build.Value : null, composer.InvalidOrSaleClosed(connection.PlatformCode), build.Value?.MissingInventorySkus ?? [], options));
        }
        return builds;
    }

    // Why a connection takes no resend: passive, a test store, the external writes off, or its automatic price/stock writes
    // off (the owner's own switch decides where stock goes; the resend never opens a closed store).
    private string? StockResendSkipReason(PlatformConnection connection, bool automaticWritesOpen)
    {
        var active = connection.Status == "ACTIVE" || (connection.Status == "VERIFIED" && connection.PlatformCode is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm);
        if (!active) return "Bağlantı pasif; atlandı.";
        if (connection.PlatformCode == PlatformCodes.Hepsiburada && HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection)) return "Test mağazası bağlantısı; atlandı.";
        if (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection)) return "Bağlantı ortamı desteklenmiyor; atlandı.";
        if (PanelWritesBlocked(connection) is { } blocked) return blocked.Error!.Message;
        if (!automaticWritesOpen) return "Otomatik fiyat-stok yazması kapalı; atlandı.";
        return null;
    }
}
