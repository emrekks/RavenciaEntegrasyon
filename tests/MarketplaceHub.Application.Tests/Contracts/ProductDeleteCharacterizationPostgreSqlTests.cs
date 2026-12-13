using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Class split plan, slice K4 (12 Dec 2026): a product delete pinned before it moves out of CatalogService. The tests in
// PostgreSqlTenantIsolationTests already pin that the stock history (inventory, ledger, reservations) goes with the card,
// that an approval check and a price send of the card are cancelled, that the order line only loses its variant and that a
// price send also carrying another card refuses the delete. This class pins what that leaves open, on the model-composer
// golden's cards (three colour cards of one model, listed on six marketplaces): every table the delete reaches, row by row,
// for the deleted card, its sibling cards and another tenant; the transaction (a failure in the middle leaves everything as
// it was); which pending jobs are cancelled and which stay; a job writing to a marketplace; and a family send of a sibling.
[Collection("postgres-integration")]
public sealed class ProductDeleteCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static CatalogService Catalog(AppDbContext db, IConfiguration? configuration = null) =>
        CatalogServiceGraph.Create(db, null!, configuration ?? new ConfigurationBuilder().Build(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

    // The golden cards plus what a card gathers in use: stock movements of every kind, a reservation, a price history row,
    // listing states, a product link, an option with its value, and an order line.
    private async Task<(ModelComposerGoldenPostgreSqlTests.Seeded Seeded, Guid OrderLineId)> SeedAsync()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var tenantId = seeded.Tenant.Id;
        var connection = seeded.Connections.Single(x => x.PlatformCode == "TRENDYOL");
        await using var db = fixture.CreateContext();
        var items = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        foreach (var item in items)
        {
            StockLedgerEntry Entry(string movement, string source, decimal quantity) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, InventoryItemId = item.Id, MovementType = movement, QuantityDelta = quantity, SourceType = source, SourceId = Guid.NewGuid().ToString("D"), SourceEventId = "k4", IdempotencyKey = $"k4:{Guid.NewGuid():N}", OccurredAt = Start, RecordedAt = Start, CorrelationId = "k4" };
            db.StockLedgerEntries.AddRange(Entry("ADJUSTMENT", "MANUAL", 5m), Entry("ORDER_RESERVED", "ORDER_LINE", -1m));
            db.StockReservations.Add(new StockReservation { Id = Guid.CreateVersion7(), TenantId = tenantId, InventoryItemId = item.Id, SourceType = "ORDER_LINE", SourceId = Guid.NewGuid().ToString("D"), Quantity = 1 });
        }
        foreach (var offer in await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id).ToListAsync())
            db.ChannelPriceHistory.Add(new ChannelPriceHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OfferId = offer.Id, PriceVersion = 1, ListPrice = 900m, SalePrice = 630m, Currency = "TRY", Reason = "k4", ActorSource = "TEST", EffectiveAt = Start });
        foreach (var variant in variants)
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 1 });
        foreach (var card in seeded.Cards)
        {
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = $"content-{card.Id:N}", Version = 1 });
            var option = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, Label = "Beden", NormalizedKey = "BEDEN" };
            var value = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, OptionId = option.Id, Label = "M", NormalizedKey = "M" };
            db.ProductOptions.Add(option);
            db.ProductOptionValues.Add(value);
            db.VariantOptionValues.Add(new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variants.First(x => x.ProductId == card.Id).Id, OptionId = option.Id, OptionValueId = value.Id });
        }
        // One order with a line of every card, returned: a return claim, a return line and a return stock decision each.
        var orderId = Guid.CreateVersion7();
        db.Orders.Add(new Order { Id = orderId, TenantId = tenantId, ConnectionId = connection.Id, ExternalOrderId = $"k4-{orderId:N}", OrderNumber = $"k4-{orderId:N}", Currency = "TRY", GrossAmount = 630m, NetAmount = 630m, OrderedAt = Start.AddDays(-1), LastRemoteModifiedAt = Start.AddDays(-1), CustomerSnapshotJson = "{\"customerFirstName\":\"Test\"}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = Start, UpdatedAt = Start, Version = 1 }.Derived());
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, OrderId = orderId, ExternalClaimId = $"k4-claim-{orderId:N}", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = Start, CreatedAt = Start, UpdatedAt = Start };
        db.ReturnClaims.Add(claim);
        var lineIds = new List<Guid>();
        var returnLines = new List<ReturnLine>();
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id).ToListAsync();
        var media = await db.ProductMedia.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        foreach (var (card, index) in seeded.Cards.Select((card, index) => (card, index)))
        {
            var sold = variants.Where(x => x.ProductId == card.Id).OrderBy(x => x.SortOrder).First();
            var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = orderId, VariantId = sold.Id, ExternalLineId = $"k4-line-{index}", Sku = sold.Sku, TitleSnapshot = card.Title, OrderedQuantity = 1m, UnitPrice = 630m, VatRate = 10m, RawStatus = "Delivered", Version = 1 };
            db.OrderLines.Add(line);
            lineIds.Add(line.Id);
            returnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenantId, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = $"k4-return-{index}", Quantity = 1m });
            // What an import, the marketplace reads and the dashboard leave behind for a card.
            var candidate = new ImportMatchCandidate { Id = Guid.CreateVersion7(), TenantId = tenantId, SessionId = Guid.CreateVersion7(), StagingRecordId = Guid.CreateVersion7(), ProductId = card.Id, VariantId = sold.Id, MatchRule = "SKU", Status = "PENDING", SafeSummary = "k4", Version = 1 };
            db.ImportMatchCandidates.Add(candidate);
            db.ImportDecisions.Add(new ImportDecision { Id = Guid.CreateVersion7(), TenantId = tenantId, CandidateId = candidate.Id, Decision = ImportDecisionKind.Link, LinkProductId = card.Id, LinkVariantId = sold.Id, ActorUserId = Guid.CreateVersion7(), DecidedAt = Start, Version = 1 });
            db.FieldProvenance.Add(new FieldProvenance { Id = Guid.CreateVersion7(), TenantId = tenantId, SessionId = candidate.SessionId, ProductId = card.Id, VariantId = sold.Id, FieldName = "Title", StagingRecordId = candidate.StagingRecordId, ValueHash = "k4", AppliedAt = Start });
            db.ExternalIdentifierAliases.AddRange(
                new ExternalIdentifierAlias { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, EntityType = "PRODUCT", LocalId = card.Id, ExternalId = $"k4-product-{card.Id:N}", CreatedAt = Start },
                new ExternalIdentifierAlias { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, EntityType = "VARIANT", LocalId = sold.Id, ExternalId = $"k4-variant-{sold.Id:N}", CreatedAt = Start });
            db.ChannelInventoryObservations.Add(new ChannelInventoryObservation { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, VariantId = sold.Id, ExternalLocationId = "MAIN", Quantity = 5m, ObservedAt = Start, Version = 1 });
            db.ProductChangeEntries.Add(new ProductChangeEntry { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = card.Id, Kind = "STATUS", PreviousStatus = "DRAFT", NewStatus = "ACTIVE", Source = "EDITOR", CorrelationId = "k4", OccurredAt = Start });
            db.ChannelMediaOrders.Add(new ChannelMediaOrder { Id = Guid.CreateVersion7(), TenantId = tenantId, ProfileId = profiles.Single(x => x.ProductId == card.Id).Id, MediaId = media.Single(x => x.ProductId == card.Id).Id, SortOrder = 0 });
            db.DashboardLowStockProjections.Add(new DashboardLowStockProjection { TenantId = tenantId, ProductId = card.Id, Title = card.Title, TotalStock = 1m, UpdatedAt = Start });
        }
        db.ReturnLines.AddRange(returnLines);
        await db.SaveChangesAsync();
        var soldItems = await db.OrderLines.AsNoTracking().Where(x => lineIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.VariantId);
        foreach (var returnLine in returnLines)
            db.ReturnStockDispositions.Add(new ReturnStockDisposition { Id = Guid.CreateVersion7(), TenantId = tenantId, ClaimId = claim.Id, ReturnLineId = returnLine.Id, InventoryItemId = items.Single(x => x.VariantId == soldItems[returnLine.OrderLineId]).Id, Disposition = ReturnStockDispositionKind.Pass, Quantity = 1m, IdempotencyKey = $"k4-disposition-{returnLine.Id:N}", Reason = "k4", ActorUserId = Guid.CreateVersion7(), CreatedAt = Start });
        await db.SaveChangesAsync();
        return (seeded, lineIds[0]);
    }

    // The ids of every row the delete reaches for one card, per table, read before the delete: its own rows, its variants',
    // its inventory's, its offers', its media's, its profiles' and its import candidates'. The dashboard's low-stock row has
    // no id of its own and is named by the card. Counted afterwards by these ids alone (RemainingAsync), so a row is seen as
    // gone only when that very row is gone, not because a variant it was found through went first.
    private async Task<Dictionary<string, Guid[]>> RowIdsAsync(Guid tenantId, Guid productId)
    {
        await using var db = fixture.CreateContext();
        var variantIds = await db.ProductVariants.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync();
        var itemIds = await db.InventoryItems.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync();
        var offerIds = await db.ChannelOffers.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync();
        var optionIds = await db.ProductOptions.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync();
        var mediaIds = await db.ProductMedia.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync();
        var profileIds = await db.ChannelListingProfiles.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync();
        var candidateIds = await db.ImportMatchCandidates.Where(x => x.TenantId == tenantId && (x.ProductId == productId || x.VariantId != null && variantIds.Contains(x.VariantId.Value))).Select(x => x.Id).ToArrayAsync();
        return new Dictionary<string, Guid[]>
        {
            ["products"] = await db.Products.Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => x.Id).ToArrayAsync(),
            ["product_variants"] = variantIds,
            ["inventory_items"] = itemIds,
            ["stock_ledger_entries"] = await db.StockLedgerEntries.Where(x => x.TenantId == tenantId && itemIds.Contains(x.InventoryItemId)).Select(x => x.Id).ToArrayAsync(),
            ["stock_reservations"] = await db.StockReservations.Where(x => x.TenantId == tenantId && itemIds.Contains(x.InventoryItemId)).Select(x => x.Id).ToArrayAsync(),
            ["return_stock_dispositions"] = await db.ReturnStockDispositions.Where(x => x.TenantId == tenantId && itemIds.Contains(x.InventoryItemId)).Select(x => x.Id).ToArrayAsync(),
            ["channel_offers"] = offerIds,
            ["channel_price_history"] = await db.ChannelPriceHistory.Where(x => x.TenantId == tenantId && offerIds.Contains(x.OfferId)).Select(x => x.Id).ToArrayAsync(),
            ["channel_inventory_observations"] = await db.ChannelInventoryObservations.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(),
            ["channel_listing_profiles"] = profileIds,
            ["channel_listing_variants"] = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && (profileIds.Contains(x.ProfileId) || variantIds.Contains(x.VariantId))).Select(x => x.Id).ToArrayAsync(),
            ["channel_media_order"] = await db.ChannelMediaOrders.Where(x => x.TenantId == tenantId && (mediaIds.Contains(x.MediaId) || profileIds.Contains(x.ProfileId))).Select(x => x.Id).ToArrayAsync(),
            ["marketplace_listing_states"] = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(),
            ["marketplace_variant_links"] = await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(),
            ["marketplace_product_links"] = await db.MarketplaceProductLinks.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync(),
            ["product_media"] = mediaIds,
            ["product_size_charts"] = await db.ProductSizeCharts.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync(),
            ["product_attribute_assignments"] = await db.ProductAttributeAssignments.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync(),
            ["product_options"] = optionIds,
            ["product_option_values"] = await db.ProductOptionValues.Where(x => x.TenantId == tenantId && optionIds.Contains(x.OptionId)).Select(x => x.Id).ToArrayAsync(),
            ["variant_option_values"] = await db.VariantOptionValues.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id).ToArrayAsync(),
            ["import_match_candidates"] = candidateIds,
            ["import_decisions"] = await db.ImportDecisions.Where(x => x.TenantId == tenantId && candidateIds.Contains(x.CandidateId)).Select(x => x.Id).ToArrayAsync(),
            ["field_provenance"] = await db.FieldProvenance.Where(x => x.TenantId == tenantId && (x.ProductId == productId || x.VariantId != null && variantIds.Contains(x.VariantId.Value))).Select(x => x.Id).ToArrayAsync(),
            ["external_identifier_aliases"] = await db.ExternalIdentifierAliases.Where(x => x.TenantId == tenantId && (x.EntityType == "PRODUCT" && x.LocalId == productId || x.EntityType == "VARIANT" && variantIds.Contains(x.LocalId))).Select(x => x.Id).ToArrayAsync(),
            ["product_change_entries"] = await db.ProductChangeEntries.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id).ToArrayAsync(),
            ["low_stock"] = await db.DashboardLowStockProjections.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.ProductId).ToArrayAsync(),
        };
    }

    // How many of the given rows are still there, each table counted by its own ids.
    private async Task<Dictionary<string, int>> RemainingAsync(Dictionary<string, Guid[]> rows)
    {
        await using var db = fixture.CreateContext();
        return new Dictionary<string, int>
        {
            ["products"] = await db.Products.CountAsync(x => rows["products"].Contains(x.Id)),
            ["product_variants"] = await db.ProductVariants.CountAsync(x => rows["product_variants"].Contains(x.Id)),
            ["inventory_items"] = await db.InventoryItems.CountAsync(x => rows["inventory_items"].Contains(x.Id)),
            ["stock_ledger_entries"] = await db.StockLedgerEntries.CountAsync(x => rows["stock_ledger_entries"].Contains(x.Id)),
            ["stock_reservations"] = await db.StockReservations.CountAsync(x => rows["stock_reservations"].Contains(x.Id)),
            ["return_stock_dispositions"] = await db.ReturnStockDispositions.CountAsync(x => rows["return_stock_dispositions"].Contains(x.Id)),
            ["channel_offers"] = await db.ChannelOffers.CountAsync(x => rows["channel_offers"].Contains(x.Id)),
            ["channel_price_history"] = await db.ChannelPriceHistory.CountAsync(x => rows["channel_price_history"].Contains(x.Id)),
            ["channel_inventory_observations"] = await db.ChannelInventoryObservations.CountAsync(x => rows["channel_inventory_observations"].Contains(x.Id)),
            ["channel_listing_profiles"] = await db.ChannelListingProfiles.CountAsync(x => rows["channel_listing_profiles"].Contains(x.Id)),
            ["channel_listing_variants"] = await db.ChannelListingVariants.CountAsync(x => rows["channel_listing_variants"].Contains(x.Id)),
            ["channel_media_order"] = await db.ChannelMediaOrders.CountAsync(x => rows["channel_media_order"].Contains(x.Id)),
            ["marketplace_listing_states"] = await db.MarketplaceListingStates.CountAsync(x => rows["marketplace_listing_states"].Contains(x.Id)),
            ["marketplace_variant_links"] = await db.MarketplaceVariantLinks.CountAsync(x => rows["marketplace_variant_links"].Contains(x.Id)),
            ["marketplace_product_links"] = await db.MarketplaceProductLinks.CountAsync(x => rows["marketplace_product_links"].Contains(x.Id)),
            ["product_media"] = await db.ProductMedia.CountAsync(x => rows["product_media"].Contains(x.Id)),
            ["product_size_charts"] = await db.ProductSizeCharts.CountAsync(x => rows["product_size_charts"].Contains(x.Id)),
            ["product_attribute_assignments"] = await db.ProductAttributeAssignments.CountAsync(x => rows["product_attribute_assignments"].Contains(x.Id)),
            ["product_options"] = await db.ProductOptions.CountAsync(x => rows["product_options"].Contains(x.Id)),
            ["product_option_values"] = await db.ProductOptionValues.CountAsync(x => rows["product_option_values"].Contains(x.Id)),
            ["variant_option_values"] = await db.VariantOptionValues.CountAsync(x => rows["variant_option_values"].Contains(x.Id)),
            ["import_match_candidates"] = await db.ImportMatchCandidates.CountAsync(x => rows["import_match_candidates"].Contains(x.Id)),
            ["import_decisions"] = await db.ImportDecisions.CountAsync(x => rows["import_decisions"].Contains(x.Id)),
            ["field_provenance"] = await db.FieldProvenance.CountAsync(x => rows["field_provenance"].Contains(x.Id)),
            ["external_identifier_aliases"] = await db.ExternalIdentifierAliases.CountAsync(x => rows["external_identifier_aliases"].Contains(x.Id)),
            ["product_change_entries"] = await db.ProductChangeEntries.CountAsync(x => rows["product_change_entries"].Contains(x.Id)),
            ["low_stock"] = await db.DashboardLowStockProjections.CountAsync(x => rows["low_stock"].Contains(x.ProductId)),
        };
    }

    private static Dictionary<string, int> Counts(Dictionary<string, Guid[]> rows) => rows.ToDictionary(row => row.Key, row => row.Value.Length);

    // A card of the seed before any delete: 2 variants, listed on 6 marketplaces, linked on 2 (Hepsiburada, n11), and one row
    // in each table an import, a marketplace read, a return and the dashboard reach.
    private static readonly Dictionary<string, int> SeededCard = new()
    {
        ["products"] = 1,
        ["product_variants"] = 2,
        ["inventory_items"] = 2,
        ["stock_ledger_entries"] = 4,
        ["stock_reservations"] = 2,
        ["return_stock_dispositions"] = 1,
        ["channel_offers"] = 12,
        ["channel_price_history"] = 2,
        ["channel_inventory_observations"] = 1,
        ["channel_listing_profiles"] = 6,
        ["channel_listing_variants"] = 12,
        ["channel_media_order"] = 1,
        ["marketplace_listing_states"] = 2,
        ["marketplace_variant_links"] = 4,
        ["marketplace_product_links"] = 1,
        ["product_media"] = 1,
        ["product_size_charts"] = 1,
        ["product_attribute_assignments"] = 1,
        ["product_options"] = 1,
        ["product_option_values"] = 1,
        ["variant_option_values"] = 1,
        ["import_match_candidates"] = 1,
        ["import_decisions"] = 1,
        ["field_provenance"] = 1,
        ["external_identifier_aliases"] = 2,
        ["product_change_entries"] = 1,
        ["low_stock"] = 1,
    };

    private static IntegrationJob Job(Guid tenantId, Guid connectionId, string type, JobStatus status, string payload, string dedup) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        JobType = type,
        PayloadJson = payload,
        PayloadVersion = 1,
        PayloadHash = "k4",
        JobDedupKey = dedup,
        EffectIdempotencyKey = $"effect-{Guid.NewGuid():N}",
        Priority = 1,
        Status = status,
        AvailableAt = Start,
        MaxAttempts = 3,
        CorrelationId = "k4",
        CreatedAt = Start,
        // A leased job has always started an attempt (as on live); the lease reaper of other tests reads every tenant's rows.
        AttemptCount = status == JobStatus.Leased ? 1 : 0,
        LeaseTokenHash = status == JobStatus.Leased ? "lease" : null,
        LeaseExpiresAt = status == JobStatus.Leased ? DateTimeOffset.UtcNow.AddMinutes(5) : null,
        Version = 1
    }.Stamped();

    [PostgreSqlFact]
    public async Task ADelete_RemovesEveryRowOfTheCard_KeepsItsSiblingsOrderLineAndAnotherTenant_AndLeavesAnAuditRowAndAnEvent()
    {
        var (seeded, lineId) = await SeedAsync();
        var (otherTenant, _) = await SeedAsync();
        var tenantId = seeded.Tenant.Id;
        var target = seeded.Cards[0];
        var targetRows = await RowIdsAsync(tenantId, target.Id);
        Assert.Equal(SeededCard, Counts(targetRows));
        var siblingRows = await Task.WhenAll(seeded.Cards.Skip(1).Select(card => RowIdsAsync(tenantId, card.Id)));
        var otherRows = await Task.WhenAll(otherTenant.Cards.Select(card => RowIdsAsync(otherTenant.Tenant.Id, card.Id)));
        Guid targetAsset;
        await using (var read = fixture.CreateContext())
            targetAsset = await read.ProductMedia.Where(x => x.ProductId == target.Id).Select(x => x.FileAssetId).SingleAsync();

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var deleted = await Catalog(db).DeleteProductAsync(tenantId, target.Id, target.Version, CancellationToken.None, actorUserId: null, correlationId: "k4-delete");
            Assert.True(deleted.Succeeded, deleted.Error?.Message);
            Assert.Equal(new ProductDeleteResult(1, 0), deleted.Value);
        }

        Assert.All(await RemainingAsync(targetRows), row => Assert.Equal(0, row.Value));
        foreach (var rows in siblingRows.Concat(otherRows)) Assert.Equal(Counts(rows), await RemainingAsync(rows));
        await using var check = fixture.CreateContext();
        // The order and its line stay; the line only loses its variant.
        var line = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId);
        Assert.Null(line.VariantId);
        Assert.Equal(1, await check.Orders.CountAsync(x => x.TenantId == tenantId));
        Assert.Equal(3, await check.OrderLines.CountAsync(x => x.TenantId == tenantId));
        // The return and its lines stay too; only the card's return stock decision went with its inventory.
        Assert.Equal(1, await check.ReturnClaims.CountAsync(x => x.TenantId == tenantId));
        Assert.Equal(3, await check.ReturnLines.CountAsync(x => x.TenantId == tenantId));
        // The card's picture goes to the purge sweep; the siblings' stay active.
        Assert.Equal(OperationalDataMaintenanceService.PurgePendingStatus, (await check.FileAssets.AsNoTracking().SingleAsync(x => x.Id == targetAsset)).Status);
        Assert.Equal(2, await check.FileAssets.CountAsync(x => x.TenantId == tenantId && x.Status == "ACTIVE"));
        var audit = await check.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Action == ProductDeleteService.ProductDeletedAuditAction);
        Assert.Equal(("Product", target.Id.ToString("D"), "k4-delete"), (audit.TargetType, audit.TargetId, audit.CorrelationId));
        Assert.StartsWith($"Kalıcı silindi: {target.Title}; 2 varyant (", audit.Reason);
        Assert.EndsWith("bu silmede 1 kart, 0 bekleyen iş iptal edildi", audit.Reason);
        var announced = await check.IntegrationOutboxEvents.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "products" && x.OperationType == "deleted" && x.AggregateId == target.Id);
        Assert.Equal(("deleted", "Product", target.Version), (announced.OperationType, announced.AggregateType, announced.AggregateVersion));
        // The model keeps its other two cards.
        Assert.Equal(2, await check.Products.CountAsync(x => x.TenantId == tenantId));
    }

    // A failure in the middle of the delete (here a trigger refusing the card's own row, the last delete of the purge) undoes
    // the whole of it: the jobs it cancelled, the order line it unlinked and every row it removed come back.
    [PostgreSqlFact]
    public async Task AFailureInTheMiddleOfTheDelete_LeavesEverythingAsItWas()
    {
        var (seeded, lineId) = await SeedAsync();
        var tenantId = seeded.Tenant.Id;
        var target = seeded.Cards[0];
        var connection = seeded.Connections.Single(x => x.PlatformCode == "TRENDYOL");
        var waiting = Job(tenantId, connection.Id, MarketplaceJobTypes.ProductUpdate, JobStatus.Pending, "{}", $"product-update:{connection.Id:N}:{target.Id:N}:hash");
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(waiting);
            await db.SaveChangesAsync();
        }
        var before = await RowIdsAsync(tenantId, target.Id);
        var function = $"k4_refuse_{target.Id:N}";
        // Names and the id are generated by the test itself (no input), so the statements are built as text.
        var create = $$"""
            CREATE FUNCTION catalog.{{function}}() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF OLD."Id" = '{{target.Id:D}}' THEN RAISE EXCEPTION 'k4 refuses the card'; END IF; RETURN OLD; END $$;
            CREATE TRIGGER {{function}} BEFORE DELETE ON catalog.products FOR EACH ROW EXECUTE FUNCTION catalog.{{function}}();
            """;
        var drop = $"DROP TRIGGER IF EXISTS {function} ON catalog.products; DROP FUNCTION IF EXISTS catalog.{function}();";
        await using (var db = fixture.CreateContext())
            await db.Database.ExecuteSqlRawAsync(create);
        try
        {
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                await Assert.ThrowsAnyAsync<Exception>(() => Catalog(db).DeleteProductAsync(tenantId, target.Id, target.Version, CancellationToken.None));

            Assert.Equal(Counts(before), await RemainingAsync(before));
            await using var check = fixture.CreateContext();
            Assert.NotNull((await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId)).VariantId);
            Assert.Equal(JobStatus.Pending, (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == waiting.Id)).Status);
            Assert.False(await check.AuditLogs.AnyAsync(x => x.TenantId == tenantId && x.Action == ProductDeleteService.ProductDeletedAuditAction));
            Assert.False(await check.IntegrationOutboxEvents.AnyAsync(x => x.TenantId == tenantId && x.ResourceType == "products" && x.OperationType == "deleted" && x.AggregateId == target.Id));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlRawAsync(drop);
        }
    }

    // The jobs a delete cancels: a catalogue write still to run (create, update, archive, approval check, price send, stock
    // dispatch) naming the card (its id in a dedup key, its or its variants' ids in a payload). The rest stay: another job
    // type naming it (a product read), a finished or parked write of it, and every job of a sibling card.
    [PostgreSqlFact]
    public async Task ADelete_CancelsTheCardsWaitingCatalogueWrites_AndLeavesEveryOtherJob()
    {
        var (seeded, _) = await SeedAsync();
        var tenantId = seeded.Tenant.Id;
        var target = seeded.Cards[0];
        var sibling = seeded.Cards[1];
        var connection = seeded.Connections.Single(x => x.PlatformCode == "TRENDYOL");
        List<ProductVariant> variants;
        await using (var read = fixture.CreateContext())
            variants = await read.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        var targetVariant = variants.First(x => x.ProductId == target.Id);
        var siblingVariant = variants.First(x => x.ProductId == sibling.Id);
        string PriceSend(Guid variantId) => JsonSerializer.Serialize(new PriceInventoryJobPayload(Guid.CreateVersion7(), connection.Id, "SUBMIT", "h", "{}", [new(variantId, Guid.CreateVersion7(), "B", 1m, 100m, 90m, "TRY", 1, 1, "h")], null, null));
        var cancelled = new[]
        {
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductCreate, JobStatus.Pending, "{}", $"product-create:{connection.Id:N}:{target.Id:N}:hash"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductUpdate, JobStatus.RetryScheduled, "{}", $"product-update:{connection.Id:N}:{target.Id:N}:hash"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductArchive, JobStatus.Pending, $$"""{"ProductId":"{{target.Id:D}}"}""", $"archive-{Guid.NewGuid():N}"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductApprovalReconcile, JobStatus.Leased, $$"""{"ProductId":"{{target.Id:D}}"}""", $"product-approval:{connection.Id:N}:{Guid.NewGuid():N}:hash"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.PriceInventorySync, JobStatus.Pending, PriceSend(targetVariant.Id), $"price-{Guid.NewGuid():N}"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.StockProjectionDispatch, JobStatus.Pending, $$"""{"VariantId":"{{targetVariant.Id:D}}"}""", $"stock-{Guid.NewGuid():N}"),
        };
        var kept = new[]
        {
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductSync, JobStatus.Pending, $$"""{"ProductId":"{{target.Id:D}}"}""", $"sync-{Guid.NewGuid():N}"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductCreate, JobStatus.Succeeded, "{}", $"product-create:{connection.Id:N}:{target.Id:N}:old"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductUpdate, JobStatus.Blocked, "{}", $"product-update:{connection.Id:N}:{target.Id:N}:blocked"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductUpdate, JobStatus.ManualReview, "{}", $"product-update:{connection.Id:N}:{target.Id:N}:review"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.ProductCreate, JobStatus.Pending, "{}", $"product-create:{connection.Id:N}:{sibling.Id:N}:hash"),
            Job(tenantId, connection.Id, MarketplaceJobTypes.PriceInventorySync, JobStatus.Pending, PriceSend(siblingVariant.Id), $"price-{Guid.NewGuid():N}"),
        };
        var keptStatus = kept.ToDictionary(x => x.Id, x => x.Status);
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.AddRange([.. cancelled, .. kept]);
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var catalog = Catalog(db);
            Assert.Equal(cancelled.Length, (await catalog.PreviewProductDeleteAsync(tenantId, new([target.Id]), CancellationToken.None)).Value!.PendingJobCount);
            var deleted = await catalog.BulkDeleteProductsAsync(tenantId, new([target.Id]), CancellationToken.None);
            Assert.True(deleted.Succeeded, deleted.Error?.Message);
            Assert.Equal(new ProductDeleteResult(1, cancelled.Length), deleted.Value);
        }

        await using var check = fixture.CreateContext();
        var jobs = await check.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id);
        Assert.All(cancelled, job => Assert.Equal((JobStatus.Cancelled, "PRODUCT_DELETED", (string?)null), (jobs[job.Id].Status, jobs[job.Id].LastErrorCode, jobs[job.Id].LeaseTokenHash)));
        Assert.All(kept, job => Assert.Equal(keptStatus[job.Id], jobs[job.Id].Status));
        Assert.EndsWith($"bu silmede 1 kart, {cancelled.Length} bekleyen iş iptal edildi", (await check.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Action == ProductDeleteService.ProductDeletedAuditAction)).Reason);
    }

    // A catalogue write that is sending to a marketplace right now is waited for (15 seconds); while it still runs the
    // delete is refused and nothing is touched.
    [PostgreSqlFact]
    public async Task ADelete_WhileAWriteOfTheCardIsSending_WaitsThenRefusesAndTouchesNothing()
    {
        var (seeded, _) = await SeedAsync();
        var tenantId = seeded.Tenant.Id;
        var target = seeded.Cards[0];
        var connection = seeded.Connections.Single(x => x.PlatformCode == "TRENDYOL");
        var sending = Job(tenantId, connection.Id, MarketplaceJobTypes.ProductUpdate, JobStatus.Leased, "{}", $"product-update:{connection.Id:N}:{target.Id:N}:hash");
        var waiting = Job(tenantId, connection.Id, MarketplaceJobTypes.ProductCreate, JobStatus.Pending, "{}", $"product-create:{connection.Id:N}:{target.Id:N}:hash");
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.AddRange(sending, waiting);
            await db.SaveChangesAsync();
        }
        var before = await RowIdsAsync(tenantId, target.Id);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var refused = await Catalog(db).DeleteProductAsync(tenantId, target.Id, target.Version, CancellationToken.None);
            Assert.Equal(("PRODUCT_DELETE_JOB_RUNNING", 409), (refused.Error!.Code, refused.Error.Status));
        }
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(14), $"The delete answered after {watch.Elapsed} instead of waiting for the sending job.");

        Assert.Equal(Counts(before), await RemainingAsync(before));
        await using var check = fixture.CreateContext();
        Assert.Equal(JobStatus.Leased, (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == sending.Id)).Status);
        Assert.Equal(JobStatus.Pending, (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == waiting.Id)).Status);

        // The test's own still-open jobs are closed, so no lease of it is left for another test's reaper.
        await check.IntegrationJobs.Where(x => x.TenantId == tenantId && (x.Status == JobStatus.Leased || x.Status == JobStatus.Pending)).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Status, JobStatus.Cancelled).SetProperty(x => x.LeaseTokenHash, (string?)null).SetProperty(x => x.LeaseExpiresAt, (DateTimeOffset?)null));
    }

    // PTT AVM sends a model family as one product carrying every colour card; the send is queued under the card the user
    // published. Deleting another colour card of that family before the send runs leaves the send waiting (its dedup key
    // names the published card and its payload holds the deleted card's barcodes, not its ids, so the delete does not see
    // it). When it runs, the processor builds the family again from the database before sending
    // (ProductJobService.ProductCreate, PttAvmProductPayloadRules.SameVariantBarcodes): the deleted card's barcodes are gone,
    // so the job is blocked as PRODUCT_PUBLICATION_SUPERSEDED and nothing is sent to PTT AVM.
    [PostgreSqlFact]
    public async Task DeletingAColourCard_LeavesItsFamilysPttAvmSendWaiting_WhichIsThenBlockedAsSupersededWithoutSendingAnything()
    {
        var (seeded, _) = await SeedAsync();
        var tenantId = seeded.Tenant.Id;
        var published = seeded.Cards[0];
        var deletedCard = seeded.Cards[1];
        var connection = seeded.Connections.Single(x => x.PlatformCode == "PTTAVM");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        List<string> deletedBarcodes;
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.Id == connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, """{"ExternalWritesEnabled":true}"""));
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, Enabled = true, UserDefined = true });
            var profileIds = await db.ChannelListingProfiles.Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id).Select(x => x.Id).ToListAsync();
            await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && profileIds.Contains(x.ProfileId)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "DRAFT"));
            await db.SaveChangesAsync();
            deletedBarcodes = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == deletedCard.Id).Select(x => x.Barcode!).ToListAsync();
        }
        Guid sendId;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var queued = await Catalog(db, configuration).EnqueuePublicationAsync(tenantId, published.Id, connection.Id, "k4-family", "k4", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Code);
            sendId = queued.Value;
        }
        await using (var read = fixture.CreateContext())
        {
            var send = await read.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == sendId);
            Assert.All(deletedBarcodes, barcode => Assert.Contains(barcode, send.PayloadJson, StringComparison.Ordinal));
        }

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var deleted = await Catalog(db, configuration).DeleteProductAsync(tenantId, deletedCard.Id, deletedCard.Version, CancellationToken.None);
            Assert.True(deleted.Succeeded, deleted.Error?.Message);
            Assert.Equal(new ProductDeleteResult(1, 0), deleted.Value);
        }

        IntegrationJob after;
        await using (var check = fixture.CreateContext())
        {
            after = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == sendId);
            Assert.Equal(JobStatus.Pending, after.Status);
            Assert.All(deletedBarcodes, barcode => Assert.Contains(barcode, after.PayloadJson, StringComparison.Ordinal));
            Assert.False(await check.ProductVariants.AnyAsync(x => x.ProductId == deletedCard.Id));
        }

        // The queue runs the send: the processor refuses it before any call to PTT AVM.
        var port = new GoldenMarketplace();
        JobExecutionResult result;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            result = await new MarketplaceJobProcessor(db, port, port, port, port, port, port, port, port, null!, port, configuration, new GoldenClock(Start))
                .ProcessAsync(tenantId, connection.Id, after.JobType, after.PayloadJson, "k4-family", CancellationToken.None, after.Id);
        Assert.Equal((JobCompletionKind.Blocked, "PRODUCT_PUBLICATION_SUPERSEDED"), (result.Kind, result.ErrorCode));
        Assert.Empty(port.Calls);
    }
}
