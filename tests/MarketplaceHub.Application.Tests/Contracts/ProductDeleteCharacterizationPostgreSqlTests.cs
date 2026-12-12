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
        new(db, null!, configuration ?? new ConfigurationBuilder().Build(), new FrozenClock(Start), new MemoryCache(new MemoryCacheOptions()));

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
        var orderId = Guid.CreateVersion7();
        var lineId = Guid.CreateVersion7();
        db.Orders.Add(new Order { Id = orderId, TenantId = tenantId, ConnectionId = connection.Id, ExternalOrderId = $"k4-{orderId:N}", OrderNumber = $"k4-{orderId:N}", Currency = "TRY", GrossAmount = 630m, NetAmount = 630m, OrderedAt = Start.AddDays(-1), LastRemoteModifiedAt = Start.AddDays(-1), CustomerSnapshotJson = "{\"customerFirstName\":\"Test\"}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = Start, UpdatedAt = Start, Version = 1 }.Derived());
        var soldVariant = variants.First(x => x.ProductId == seeded.Cards[0].Id);
        db.OrderLines.Add(new OrderLine { Id = lineId, TenantId = tenantId, OrderId = orderId, VariantId = soldVariant.Id, ExternalLineId = "k4-line", Sku = soldVariant.Sku, TitleSnapshot = seeded.Cards[0].Title, OrderedQuantity = 1m, UnitPrice = 630m, VatRate = 10m, RawStatus = "Delivered", Version = 1 });
        await db.SaveChangesAsync();
        return (seeded, lineId);
    }

    // The rows each table holds for one card (its own, its variants', its inventory's, its offers' and its media's).
    private async Task<Dictionary<string, int>> RowsAsync(Guid tenantId, Guid productId)
    {
        await using var db = fixture.CreateContext();
        var variantIds = db.ProductVariants.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id);
        var itemIds = db.InventoryItems.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id);
        var offerIds = db.ChannelOffers.Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).Select(x => x.Id);
        var optionIds = db.ProductOptions.Where(x => x.TenantId == tenantId && x.ProductId == productId).Select(x => x.Id);
        return new Dictionary<string, int>
        {
            ["products"] = await db.Products.CountAsync(x => x.TenantId == tenantId && x.Id == productId),
            ["product_variants"] = await variantIds.CountAsync(),
            ["inventory_items"] = await itemIds.CountAsync(),
            ["stock_ledger_entries"] = await db.StockLedgerEntries.CountAsync(x => x.TenantId == tenantId && itemIds.Contains(x.InventoryItemId)),
            ["stock_reservations"] = await db.StockReservations.CountAsync(x => x.TenantId == tenantId && itemIds.Contains(x.InventoryItemId)),
            ["channel_offers"] = await offerIds.CountAsync(),
            ["channel_price_history"] = await db.ChannelPriceHistory.CountAsync(x => x.TenantId == tenantId && offerIds.Contains(x.OfferId)),
            ["channel_listing_profiles"] = await db.ChannelListingProfiles.CountAsync(x => x.TenantId == tenantId && x.ProductId == productId),
            ["channel_listing_variants"] = await db.ChannelListingVariants.CountAsync(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)),
            ["marketplace_listing_states"] = await db.MarketplaceListingStates.CountAsync(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)),
            ["marketplace_variant_links"] = await db.MarketplaceVariantLinks.CountAsync(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)),
            ["marketplace_product_links"] = await db.MarketplaceProductLinks.CountAsync(x => x.TenantId == tenantId && x.ProductId == productId),
            ["product_media"] = await db.ProductMedia.CountAsync(x => x.TenantId == tenantId && x.ProductId == productId),
            ["product_size_charts"] = await db.ProductSizeCharts.CountAsync(x => x.TenantId == tenantId && x.ProductId == productId),
            ["product_attribute_assignments"] = await db.ProductAttributeAssignments.CountAsync(x => x.TenantId == tenantId && x.ProductId == productId),
            ["product_options"] = await optionIds.CountAsync(),
            ["product_option_values"] = await db.ProductOptionValues.CountAsync(x => x.TenantId == tenantId && optionIds.Contains(x.OptionId)),
            ["variant_option_values"] = await db.VariantOptionValues.CountAsync(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)),
        };
    }

    // A card of the seed before any delete: 2 variants, listed on 6 marketplaces, linked on 2 (Hepsiburada, n11).
    private static readonly Dictionary<string, int> SeededCard = new()
    {
        ["products"] = 1,
        ["product_variants"] = 2,
        ["inventory_items"] = 2,
        ["stock_ledger_entries"] = 4,
        ["stock_reservations"] = 2,
        ["channel_offers"] = 12,
        ["channel_price_history"] = 2,
        ["channel_listing_profiles"] = 6,
        ["channel_listing_variants"] = 12,
        ["marketplace_listing_states"] = 2,
        ["marketplace_variant_links"] = 4,
        ["marketplace_product_links"] = 1,
        ["product_media"] = 1,
        ["product_size_charts"] = 1,
        ["product_attribute_assignments"] = 1,
        ["product_options"] = 1,
        ["product_option_values"] = 1,
        ["variant_option_values"] = 1,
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
        Assert.Equal(SeededCard, await RowsAsync(tenantId, target.Id));
        var siblingsBefore = await Task.WhenAll(seeded.Cards.Skip(1).Select(card => RowsAsync(tenantId, card.Id)));
        var otherBefore = await Task.WhenAll(otherTenant.Cards.Select(card => RowsAsync(otherTenant.Tenant.Id, card.Id)));
        Guid targetAsset;
        await using (var read = fixture.CreateContext())
            targetAsset = await read.ProductMedia.Where(x => x.ProductId == target.Id).Select(x => x.FileAssetId).SingleAsync();

        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var deleted = await Catalog(db).DeleteProductAsync(tenantId, target.Id, target.Version, CancellationToken.None, actorUserId: null, correlationId: "k4-delete");
            Assert.True(deleted.Succeeded, deleted.Error?.Message);
            Assert.Equal(new ProductDeleteResult(1, 0), deleted.Value);
        }

        Assert.All(await RowsAsync(tenantId, target.Id), row => Assert.Equal(0, row.Value));
        Assert.Equal(siblingsBefore, await Task.WhenAll(seeded.Cards.Skip(1).Select(card => RowsAsync(tenantId, card.Id))));
        Assert.Equal(otherBefore, await Task.WhenAll(otherTenant.Cards.Select(card => RowsAsync(otherTenant.Tenant.Id, card.Id))));
        await using var check = fixture.CreateContext();
        // The order and its line stay; the line only loses its variant.
        var line = await check.OrderLines.AsNoTracking().SingleAsync(x => x.Id == lineId);
        Assert.Null(line.VariantId);
        Assert.Equal(1, await check.Orders.CountAsync(x => x.TenantId == tenantId));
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
        var before = await RowsAsync(tenantId, target.Id);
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

            Assert.Equal(before, await RowsAsync(tenantId, target.Id));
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
        var before = await RowsAsync(tenantId, target.Id);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
        {
            var refused = await Catalog(db).DeleteProductAsync(tenantId, target.Id, target.Version, CancellationToken.None);
            Assert.Equal(("PRODUCT_DELETE_JOB_RUNNING", 409), (refused.Error!.Code, refused.Error.Status));
        }
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(14), $"The delete answered after {watch.Elapsed} instead of waiting for the sending job.");

        Assert.Equal(before, await RowsAsync(tenantId, target.Id));
        await using var check = fixture.CreateContext();
        Assert.Equal(JobStatus.Leased, (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == sending.Id)).Status);
        Assert.Equal(JobStatus.Pending, (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == waiting.Id)).Status);
    }

    // PTT AVM sends a model family as one product carrying every colour card; the send is queued under the card the user
    // published. Deleting another colour card of that family before the send runs leaves the send waiting: its dedup key
    // names the published card and its payload holds the deleted card's barcodes, not its ids, so the delete does not see it.
    // When it runs it sends the deleted card's variants to PTT AVM. Pinned as it is today (12 Dec 2026); not changed here.
    [PostgreSqlFact]
    [Trait("Finding", "FamilySendOutlivesDeletedColourCard")]
    public async Task DeletingAColourCard_LeavesItsFamilysWaitingPttAvmSend_WhichStillCarriesTheDeletedCardsBarcodes()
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

        await using var check = fixture.CreateContext();
        var after = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == sendId);
        Assert.Equal(JobStatus.Pending, after.Status);
        Assert.All(deletedBarcodes, barcode => Assert.Contains(barcode, after.PayloadJson, StringComparison.Ordinal));
        Assert.False(await check.ProductVariants.AnyAsync(x => x.ProductId == deletedCard.Id));
    }
}
