using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner rule (18 Nov 2026): a variant linked to a marketplace listing without an offer there is sent at the panel price
// and the panel stock; an offer whose "Özel Fiyat" is on (FollowsPanelPrice false) keeps its own price. The missing offer
// is opened as a real record that follows the panel price (FollowsPanelPrice true), so the send, the send marks, the send
// log, the price history and the editor's price matrix all take their usual path.
// An offer is opened when the automatic price/stock writes of a connection are switched on (AutomaticPriceStockWrites.SaveWithBaselineAsync),
// when the owner opens them for a connection from Entegrasyonlar, for the variants a pressed "Eşleştirmeyi Dene" (ModelMatchJob) or
// "Ürün Eşleme" (MappedVariantOffers.cs) links on Trendyol, Hepsiburada and Shopify, and, while a connection's automatic writes are on, by its
// catch-up pass (OpenMissingAsync), so a linked variant never stays without one. A connection whose writes are off gets none by itself.
// Every opened offer counts as sent at its values (decision B), so opening it queues nothing: it goes with a later change of its stock or
// panel price, or with the connection's next full stock and price check, which sends every offer (FullStockReconcileRuns.PlanAsync).
// One exception: the catch-up pass leaves a variant whose panel stock moved after it was linked waiting (MarkMovedStockAsync).
// Unknown stays unknown: a variant without a panel sale price above zero, with a list price below it, or without a VAT
// rate gets no offer and is counted for the owner.
internal static class PanelPriceOffers
{
    public const string Reason = "Panel fiyatıyla açıldı (teklif kaydı yoktu)";
    public const string AuditAction = "CHANNEL_OFFERS_OPENED_AT_PANEL_PRICE";

    public sealed record Candidate(Guid VariantId, string Sku, Guid ProductId, decimal? VariantSalePrice, decimal? ProductSalePrice, decimal? VariantListPrice, decimal? ProductListPrice, decimal? VatRate, string? VatInclusion);

    public sealed record Counts(int LinkedWithoutOffer, int Openable, int MissingPanelPrice, int MissingVat);

    // The variants of a connection linked to a live listing code but without an offer there, active and on an active card.
    public static async Task<List<Candidate>> CandidatesAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? variantIds = null)
    {
        var scope = variantIds?.Distinct().ToArray();
        var query = from link in db.MarketplaceVariantLinks.AsNoTracking()
                    join variant in db.ProductVariants.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { variant.TenantId, VariantId = variant.Id }
                    join card in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { card.TenantId, ProductId = card.Id }
                    join model in db.ProductModels.AsNoTracking() on new { card.TenantId, Id = card.FamilyId } equals new { model.TenantId, Id = (Guid?)model.Id } into models
                    from model in models.DefaultIfEmpty()
                    where link.TenantId == tenantId && link.ConnectionId == connectionId && link.ExternalId != ""
                        // A link the owner cut sends nothing, so it gets no offer either.
                        && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked)
                        && variant.Status == ProductStatus.Active && card.Status == ProductStatus.Active && card.ArchivedAt == null
                        && !db.ChannelOffers.Any(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.VariantId == link.VariantId)
                        && (scope == null || scope.Contains(link.VariantId))
                    orderby variant.Id
                    select new Candidate(variant.Id, variant.Sku, card.Id, variant.DefaultSalePrice, card.DefaultSalePrice, variant.DefaultListPrice, card.DefaultListPrice,
                        model == null ? null : model.VatRate, model == null ? null : model.VatInclusion);
        return await query.ToListAsync(cancellationToken);
    }

    public static Counts Count(string platformCode, IReadOnlyCollection<Candidate> candidates)
    {
        int openable = 0, missingPrice = 0, missingVat = 0;
        foreach (var candidate in candidates)
        {
            if (PanelPriceOfferPolicy.PanelPrices(platformCode, candidate.VariantSalePrice, candidate.ProductSalePrice, candidate.VariantListPrice, candidate.ProductListPrice) is null) missingPrice++;
            else if (candidate.VatRate is null) missingVat++;
            else openable++;
        }
        return new(candidates.Count, openable, missingPrice, missingVat);
    }

    // Why a linked variant has no offer, in the owner's words (null candidate: the variant or its card is not on sale; linkedElsewhere:
    // the link was there when the job ran, so the job opened nothing for it).
    public static string WhyNotOpened(string platformCode, Candidate? candidate, bool linkedElsewhere) =>
        candidate is null ? "varyant panelde satışta değil"
        : PanelPriceOfferPolicy.PanelPrices(platformCode, candidate.VariantSalePrice, candidate.ProductSalePrice, candidate.VariantListPrice, candidate.ProductListPrice) is null
            ? CatalogPricePolicy.EffectiveSalePrice(null, candidate.VariantSalePrice, candidate.ProductSalePrice) is null ? "panelde satış fiyatı yok" : "liste fiyatı satış fiyatından küçük"
        : candidate.VatRate is null ? "KDV oranı boş"
        : linkedElsewhere ? "bu sırada başka bir işlemle bağlandı" : "pazaryeri fiyatını bildirmedi";

    // Adds the missing offers of a connection to the caller's unit of work, each counting as sent at its values (B): its
    // price mark is the one the platform's build computes and its stock mark the variant's current stock version. Nothing
    // is queued. Every marketplace opens them (owner, 18 Nov 2026: the price in force goes with every stock send anyway).
    public static async Task<Counts> OpenAsync(AppDbContext db, Guid tenantId, Guid connectionId, string platformCode, Guid? actorUserId, DateTimeOffset now, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? variantIds = null,
        bool audited = true)
    {
        if (!PanelPriceOfferPolicy.OpensOffers(platformCode)) return new(0, 0, 0, 0);
        var candidates = await CandidatesAsync(db, tenantId, connectionId, cancellationToken, variantIds);
        // An offer this unit of work already adds (a retry, another path of the same request) is not added twice.
        var adding = db.ChannelOffers.Local.Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId).Select(offer => offer.VariantId).ToHashSet();
        candidates.RemoveAll(candidate => adding.Contains(candidate.VariantId));
        var counts = Count(platformCode, candidates);
        if (counts.Openable == 0) return counts;
        var safetyStock = await db.ConnectionInventoryPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .Select(x => (decimal?)x.DefaultSafetyStock)
            .FirstOrDefaultAsync(cancellationToken) ?? 0m;
        var openVariantIds = candidates.Select(candidate => candidate.VariantId).ToArray();
        var stockVersions = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && openVariantIds.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.ProjectionVersion })
            .ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
        var opened = 0;
        foreach (var candidate in candidates)
        {
            if (PanelPriceOfferPolicy.PanelPrices(platformCode, candidate.VariantSalePrice, candidate.ProductSalePrice, candidate.VariantListPrice, candidate.ProductListPrice) is not { } prices || candidate.VatRate is not { } vatRate) continue;
            var vatInclusion = ChannelOfferPricePolicy.IsKnownVatInclusion(candidate.VatInclusion ?? "") ? candidate.VatInclusion!.Trim().ToUpperInvariant() : "INCLUDED";
            var offer = new ChannelOffer
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                VariantId = candidate.VariantId,
                ListPrice = prices.ListPrice,
                SalePrice = prices.SalePrice,
                Currency = "TRY",
                VatRate = decimal.Round(vatRate, 4, MidpointRounding.ToEven),
                VatInclusion = vatInclusion,
                RoundingMode = "HALF_EVEN",
                SafetyStock = decimal.Round(Math.Max(0m, safetyStock), 4, MidpointRounding.ToEven),
                Status = "ACTIVE",
                FollowsPanelPrice = true,
                PriceVersion = 1,
                Version = 1
            };
            // B: counts as sent at its values; the marketplace's own values stay unknown (no LastSent* values).
            offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash(platformCode, offer);
            offer.LastStockProjectionVersion = stockVersions.TryGetValue(candidate.VariantId, out var stockVersion) ? stockVersion : null;
            db.ChannelOffers.Add(offer);
            db.ChannelPriceHistory.Add(new ChannelPriceHistory
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                OfferId = offer.Id,
                PriceVersion = 1,
                ListPrice = offer.ListPrice,
                SalePrice = offer.SalePrice,
                Currency = offer.Currency,
                Reason = Reason,
                ActorSource = actorUserId is { } user ? $"USER:{user:D}" : "SYSTEM",
                EffectiveAt = now
            });
            opened++;
        }
        if (audited) db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = AuditAction,
            TargetType = "PlatformConnection",
            TargetId = connectionId.ToString("D"),
            Reason = $"{platformCode}: panel fiyatıyla {opened} teklif açıldı (gönderilmiş sayıldı, pazaryerine bir şey gitmedi); panel fiyatı olmayan {counts.MissingPanelPrice}, KDV'si olmayan {counts.MissingVat} beden açılmadı.",
            CorrelationId = $"panel-price-offers:{connectionId:N}",
            CreatedAt = now
        });
        return counts with { Openable = opened };
    }

    // The catch-up pass of a connection whose automatic writes are on (PriceStockService.ReconcileStock) opens what is missing before it looks
    // for what to send (owner, 31 Dec 2026: nobody should have to press "Eksik Teklifleri Aç"): a link made before this rule, a price or a
    // VAT rate saved after the link. The offers count as sent like every other one opened here, except where the stock moved since the link.
    // Many at once wait for a read of the store's own prices first (LateOfferPrices).
    public static async Task OpenMissingAsync(AppDbContext db, Guid tenantId, Guid connectionId, IConfiguration configuration, string correlationId, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        var platformCode = connection.PlatformCode;
        if (!PanelPriceOfferPolicy.OpensOffers(platformCode)) return;
        var candidates = await CandidatesAsync(db, tenantId, connectionId, cancellationToken);
        var openable = candidates.Where(x => Count(platformCode, [x]).Openable > 0).ToList();
        if (openable.Count == 0) return;
        var now = timeProvider.GetUtcNow();
        var many = openable.Count > LateOfferPrices.ReadFirstAbove;
        if (await LateOfferPrices.ReadAsync(db, configuration, connection, [.. openable.Select(x => x.VariantId)], many, correlationId, now, cancellationToken) is not { } store) return;
        var farOff = openable.Count(x => FirstSendPolicy.FarOff(store.GetValueOrDefault(x.VariantId)?.Sale,
            PanelPriceOfferPolicy.PanelPrices(platformCode, x.VariantSalePrice, x.ProductSalePrice, x.VariantListPrice, x.ProductListPrice)?.SalePrice));
        if (farOff > 0)
        {
            await LateOfferPrices.FarOffNoticeAsync(db, connection, farOff, openable.Count, now, cancellationToken);
            return;
        }
        if (many)
        {
            var notShown = openable.Where(x => !store.ContainsKey(x.VariantId)).Select(x => x.VariantId).ToHashSet();
            if (notShown.Count > LateOfferPrices.ReadFirstAbove) await LateOfferPrices.NotShownNoticeAsync(db, connection, notShown.Count, now, cancellationToken);
            if (notShown.Count == openable.Count) return;
            candidates.RemoveAll(x => notShown.Contains(x.VariantId));
        }
        try
        {
            await OpenAsync(db, tenantId, connectionId, platformCode, null, now, cancellationToken, [.. candidates.Select(x => x.VariantId)]);
            var opened = db.ChannelOffers.Local.Where(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && db.Entry(offer).State == EntityState.Added).ToDictionary(offer => offer.VariantId);
            foreach (var (variantId, offer) in opened)
                if (store.TryGetValue(variantId, out var there)) (offer.LastSentSalePrice, offer.LastSentListPrice) = (there.Sale, there.List);
            await MarkMovedStockAsync(db, tenantId, connectionId, opened, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException conflict) when (IsOfferUniqueViolation(conflict))
        {
            // Somebody opened some of them meanwhile: the next pass opens those still missing.
            db.ChangeTracker.Clear();
        }
    }

    // A sale or a count that moved the panel stock after the variant was linked had no offer to go with, so the marketplace still shows the
    // stock from before it and could sell a piece that is gone: such an offer is opened as waiting, and the pass that opened it sends it.
    // The link's id is a UUIDv7, so it says when the link was made; a link with another kind of id says nothing and its offer counts as sent.
    // Only movements of the stock on hand count: a baseline, a shipment's progress or a marketplace read tells nothing about a stale store.
    private static async Task MarkMovedStockAsync(AppDbContext db, Guid tenantId, Guid connectionId, Dictionary<Guid, ChannelOffer> opened, CancellationToken cancellationToken)
    {
        var variantIds = opened.Keys.ToArray();
        var movements = MarketplaceStockImportPolicy.OnHandMovementTypes;
        var rows = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                          join item in db.InventoryItems.AsNoTracking() on new { link.TenantId, link.VariantId } equals new { item.TenantId, item.VariantId }
                          where link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId) && item.LocationCode == "MAIN"
                          select new
                          {
                              link.VariantId,
                              LinkId = link.Id,
                              MovedAt = db.StockLedgerEntries.Where(entry => entry.TenantId == tenantId && entry.InventoryItemId == item.Id && movements.Contains(entry.MovementType)).Max(entry => (DateTimeOffset?)entry.RecordedAt)
                          }).ToListAsync(cancellationToken);
        foreach (var row in rows)
            if (row.LinkId.Version == 7 && row.MovedAt?.ToUnixTimeMilliseconds() > LinkedAtMilliseconds(row.LinkId))
                opened[row.VariantId].LastStockProjectionVersion = null;
    }

    // Whether a link or an offer was made before that time, by its own id; one with another kind of id is an old one.
    internal static bool MadeBefore(Guid id, DateTimeOffset at) => id.Version != 7 || LinkedAtMilliseconds(id) < at.ToUnixTimeMilliseconds();

    private static long LinkedAtMilliseconds(Guid linkId) => (long)(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(linkId.ToByteArray(bigEndian: true)) >> 16);

    // A variant's panel price as a change left it, and whether it had one saved before (PanelPriceOfferPolicy.FollowsOnPanelChange).
    public sealed record PanelPriceChange(decimal? VariantSalePrice, decimal? ProductSalePrice, decimal? VariantListPrice, decimal? ProductListPrice, bool SavedBefore, string? VatInclusion = null);

    // A panel price the owner changed reaches the offers that follow it (Özel Fiyat off): their prices become the new panel
    // price, as a new price version with its history row, in the caller's unit of work. The caller queues the returned
    // offers (StockProjectionOutbox.EnqueuePriceChangesAsync: only to a connection whose automatic writes are open). An
    // change that says how the model keeps the panel price (VatInclusion: one read from a marketplace, so always written as the model keeps it)
    // gives the offer the same, a passive one too: no later send adds the VAT to a price that holds it, or leaves it out of one that does not. An
    // offer the same change prices itself (skipOfferIds) and one with Özel Fiyat on keep theirs; without a panel price
    // (0, empty, list below sale) nothing changes.
    public static async Task<List<ChannelOffer>> RepriceFollowersAsync(AppDbContext db, Guid tenantId, IReadOnlyDictionary<Guid,
        PanelPriceChange> changes, IReadOnlySet<Guid> skipOfferIds, string reason, string actorSource, DateTimeOffset now,
        CancellationToken cancellationToken, bool keepSendMarks = false, IReadOnlyDictionary<Guid, string>? knownPlatforms = null,
        Guid? exceptConnectionId = null)
    {
        var repriced = new List<ChannelOffer>();
        if (changes.Count == 0) return repriced;
        var platforms = knownPlatforms ?? await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.PlatformCode }).ToDictionaryAsync(x => x.Id, x => x.PlatformCode, cancellationToken);
        var withVat = changes.Values.Any(change => change.VatInclusion is not null);
        foreach (var chunk in changes.Keys.Chunk(2_000))
        {
            var offers = await db.ChannelOffers.Where(x => x.TenantId == tenantId && chunk.Contains(x.VariantId) && (withVat || x.Status == "ACTIVE")
                && x.FollowsPanelPrice != false && (exceptConnectionId == null || x.ConnectionId != exceptConnectionId))
                .ToListAsync(cancellationToken);
            foreach (var offer in offers.OrderBy(x => x.Id))
            {
                var change = changes[offer.VariantId];
                if (skipOfferIds.Contains(offer.Id) || !PanelPriceOfferPolicy.FollowsOnPanelChange(offer.FollowsPanelPrice, change.SavedBefore)) continue;
                var platformCode = platforms.GetValueOrDefault(offer.ConnectionId);
                if (PanelPriceOfferPolicy.PanelPrices(platformCode, change.VariantSalePrice, change.ProductSalePrice, change.VariantListPrice, change.ProductListPrice) is not { } panel) continue;
                var keptOtherwise = change.VatInclusion is not null && !string.Equals(offer.VatInclusion, change.VatInclusion, StringComparison.OrdinalIgnoreCase);
                if (!keptOtherwise && (offer.Status != "ACTIVE" || offer.SalePrice == panel.SalePrice && offer.ListPrice == panel.ListPrice)) continue;
                // keepSendMarks ("Doldur"): an offer marked as sent at its old price stays marked at its new one, so the pull
                // queues nothing and no reconcile scan sends it; the price goes with the variant's next stock send.
                var markedAsSent = keepSendMarks && platformCode is not null && offer.LastPriceHash == PriceInventoryComposer.CurrentPriceHash(platformCode, offer);
                // The price the marketplace was known to hold before the pull (nothing confirmed, so the stored price read
                // from it) is kept as the known one (LastSent* without a code): Pazarama, which refuses an equal price,
                // compares with it, so the new price goes with the next stock send; the send log shows it as previous.
                // A price kept without VAT whose rate is unknown is not known either: nothing is kept, never 0.
                if (keepSendMarks && offer.LastSentSalePrice is null && !OfferModelVat.PriceUnknown(offer, offer.VatRate))
                    (offer.LastSentSalePrice, offer.LastSentListPrice) = (PriceInventoryComposer.OutboundSalePrice(offer), PriceInventoryComposer.OutboundListPrice(offer));
                offer.SalePrice = panel.SalePrice;
                offer.ListPrice = panel.ListPrice;
                if (keptOtherwise) offer.VatInclusion = change.VatInclusion!;
                offer.PriceVersion++;
                offer.BumpVersion();
                if (markedAsSent) offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash(platformCode!, offer);
                db.ChannelPriceHistory.Add(new ChannelPriceHistory
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    OfferId = offer.Id,
                    PriceVersion = offer.PriceVersion,
                    ListPrice = offer.ListPrice,
                    SalePrice = offer.SalePrice,
                    Currency = offer.Currency,
                    Reason = reason,
                    ActorSource = actorSource,
                    EffectiveAt = now
                });
                repriced.Add(offer);
            }
        }
        return repriced;
    }

    // A variant's panel price as a file left it, kept with or without VAT as its model says (CardsKeptWithoutVatAsync).
    public static PanelPriceChange ChangeOf(ProductVariant variant, Product card, bool savedBefore, IReadOnlySet<Guid> withoutVat) =>
        new(variant.DefaultSalePrice, card.DefaultSalePrice, variant.DefaultListPrice, card.DefaultListPrice, savedBefore, PanelPriceOfferPolicy.PanelVatInclusion(withoutVat.Contains(card.Id) ? ChannelOfferPricePolicy.VatExcluded : null));

    // The cards whose model keeps its panel price without VAT (KDV Dahil mi: Hayır).
    public static async Task<HashSet<Guid>> CardsKeptWithoutVatAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> cardIds, CancellationToken cancellationToken)
    {
        var kept = new HashSet<Guid>();
        foreach (var chunk in cardIds.Distinct().Chunk(2_000))
            kept.UnionWith(await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && chunk.Contains(x.Id) && x.VatInclusion == ChannelOfferPricePolicy.VatExcluded).Select(x => x.Id).ToListAsync(cancellationToken));
        return kept;
    }

    // A unique-index refusal on the offers: another request opened the same offer meanwhile (the retry reads it as there).
    public static bool IsOfferUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is Npgsql.PostgresException { SqlState: "23505" } postgres
        && (postgres.ConstraintName?.Contains("channel_offers", StringComparison.OrdinalIgnoreCase) == true || postgres.TableName == "channel_offers");
}
