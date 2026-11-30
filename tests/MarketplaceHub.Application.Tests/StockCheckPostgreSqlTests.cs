using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The stock difference control's read (STOCK_CHECK) and its screen's reads against the real schema, with a scripted
// marketplace (no marketplace is called): what it stores, what it compares, what it holds, and that it writes nothing a
// marketplace or the panel's stock would see.
[Collection("postgres-integration")]
public sealed class StockCheckPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task A_read_stores_the_marketplace_stock_compares_it_and_confirms_a_difference_only_on_the_second_read()
    {
        var seed = await Seed("TRENDYOL");
        var clock = new MovableClock(Start);
        var port = new ScriptedProductPort { Catalog = seed.Catalog() };

        var first = await Check(seed, port, clock);
        Assert.True(first.Succeeded, first.ErrorSummary);
        Assert.Equal("STOCK_CHECK_COMPLETED", first.ErrorCode);

        await using (var db = fixture.CreateContext())
        {
            var higher = await Comparison(db, seed, seed.Higher.Id);
            Assert.Equal((StockCheckStates.Pending, StockCheckDirections.MarketplaceHigher, 2m, 0m, 2m), (higher.State, higher.Direction, higher.MarketplaceQuantity, higher.PanelQuantity, higher.Difference));
            // Panel 5, safety stock 1: the panel would send 4, the marketplace holds 4.
            var safety = await Comparison(db, seed, seed.Safety.Id);
            Assert.Equal((StockCheckStates.Match, 4m, 4m), (safety.State, safety.PanelQuantity, safety.MarketplaceQuantity));
            var lower = await Comparison(db, seed, seed.Lower.Id);
            Assert.Equal((StockCheckStates.Pending, StockCheckDirections.MarketplaceLower, -7m), (lower.State, lower.Direction, lower.Difference));
            // A listing whose answer carries no stock is named, never compared.
            var noStock = await Comparison(db, seed, seed.NoStock.Id);
            Assert.Equal((StockCheckStates.NotComparable, StockCheckReasons.NoStockInAnswer), (noStock.State, noStock.Reason));
            // The listing no panel variant carries is listed, not dropped.
            var unmatched = await db.ChannelUnmatchedListings.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id);
            Assert.Equal(("869199999999", "NO_LINK", 9m), (unmatched.ExternalCode, unmatched.Reason, unmatched.Quantity));
            var observation = await db.ChannelInventoryObservations.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Higher.Id);
            Assert.Equal((StockCheckPolicy.ListingLocation, 2m, (decimal?)null), (observation.ExternalLocationId, observation.Quantity, observation.PreviousQuantity));
        }

        clock.Advance(TimeSpan.FromHours(4));
        var second = await Check(seed, port, clock);
        Assert.True(second.Succeeded, second.ErrorSummary);
        await using (var db = fixture.CreateContext())
        {
            var higher = await Comparison(db, seed, seed.Higher.Id);
            Assert.Equal((StockCheckStates.Different, 2), (higher.State, higher.ConsecutiveDifferentReads));
            Assert.Equal(Start, higher.DifferentSince);
            var observation = await db.ChannelInventoryObservations.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Higher.Id);
            Assert.Equal((2m, Start), (observation.PreviousQuantity, observation.PreviousObservedAt!.Value));
            // Nothing a marketplace or the panel's stock would see: no job queued, offers and stock untouched.
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Higher.Id);
            Assert.Equal((1L, (DateTimeOffset?)null, (decimal?)null), (offer.Version, offer.LastSentAt, offer.LastSentQuantity));
            Assert.Equal(0m, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == seed.Higher.Id)).OnHand);
            Assert.False(await db.StockLedgerEntries.AnyAsync(x => x.TenantId == seed.Tenant.Id));
        }
    }

    [PostgreSqlFact]
    public async Task A_listing_the_next_complete_read_does_not_see_leaves_the_comparison_and_an_unmatched_listing_that_matches_now_leaves_its_list()
    {
        var seed = await Seed("TRENDYOL");
        var clock = new MovableClock(Start);
        Assert.True((await Check(seed, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);
        clock.Advance(TimeSpan.FromHours(4));
        var shorter = seed.Catalog().Where(product => product.Variants.All(variant => variant.Barcode != "869100000003" && variant.Barcode != "869199999999")).ToList();
        Assert.True((await Check(seed, new ScriptedProductPort { Catalog = shorter }, clock)).Succeeded);
        await using var db = fixture.CreateContext();
        Assert.False(await db.ChannelStockComparisons.AnyAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == seed.Lower.Id));
        Assert.False(await db.ChannelUnmatchedListings.AnyAsync(x => x.TenantId == seed.Tenant.Id));
    }

    [PostgreSqlFact]
    public async Task An_order_of_the_variant_after_the_read_holds_its_row_instead_of_claiming_a_difference()
    {
        var seed = await Seed("TRENDYOL");
        var clock = new MovableClock(Start);
        // The order came in while the read ran: the marketplace may have counted it, the panel took it off.
        await AddOrder(seed, seed.Higher.Id, Start.AddSeconds(30));
        Assert.True((await Check(seed, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);
        await using var db = fixture.CreateContext();
        var row = await Comparison(db, seed, seed.Higher.Id);
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.OrderAfterRead, 0), (row.State, row.Reason, row.ConsecutiveDifferentReads));
        // The other rows are compared as usual.
        Assert.Equal(StockCheckStates.Pending, (await Comparison(db, seed, seed.Lower.Id)).State);
    }

    [PostgreSqlFact]
    public async Task A_price_stock_send_in_flight_holds_every_row_of_the_connection()
    {
        var seed = await Seed("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            var id = Guid.CreateVersion7();
            db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"psi:{id:N}", EffectIdempotencyKey = $"psi:{id:N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "psi", CreatedAt = Start, Version = 1 });
            await db.SaveChangesAsync();
        }
        Assert.True((await Check(seed, new ScriptedProductPort { Catalog = seed.Catalog() }, new MovableClock(Start))).Succeeded);
        await using var check = fixture.CreateContext();
        Assert.Equal((StockCheckStates.Held, StockCheckReasons.SendInFlight), ((await Comparison(check, seed, seed.Higher.Id)).State, (await Comparison(check, seed, seed.Higher.Id)).Reason));
        Assert.Equal(StockCheckStates.Held, (await Comparison(check, seed, seed.Safety.Id)).State);
    }

    [PostgreSqlFact]
    public async Task The_comparison_waits_for_an_order_read_that_started_after_the_read_and_holds_what_it_still_does_not_cover()
    {
        var seed = await Seed("TRENDYOL", readsOrders: true, orderReadAt: Start.AddMinutes(-3));
        var clock = new MovableClock(Start);
        var port = new ScriptedProductPort { Catalog = seed.Catalog() };

        var waiting = await Check(seed, port, clock, sameJob: true);
        Assert.Equal(OrderFreshnessGatePolicy.WaitCode, waiting.ErrorCode);
        await using (var db = fixture.CreateContext())
            Assert.Equal(StockCheckReasons.AwaitingCompare, (await Comparison(db, seed, seed.Higher.Id)).Reason);

        // The order read never caught up: after the bounded wait the rows are held, not compared.
        clock.Advance(StockCheckPolicy.OrderReadMaxWait);
        var done = await Check(seed, port, clock, sameJob: true);
        Assert.True(done.Succeeded, done.ErrorSummary);
        Assert.Equal(1, port.FullReads);
        await using (var db = fixture.CreateContext())
            Assert.Equal((StockCheckStates.Held, StockCheckReasons.OrderReadPending), ((await Comparison(db, seed, seed.Higher.Id)).State, (await Comparison(db, seed, seed.Higher.Id)).Reason));

        // An order read that started after the next read and finished: compared.
        clock.Advance(TimeSpan.FromHours(4));
        await using (var db = fixture.CreateContext())
            await db.SyncCursors.Where(x => x.ConnectionId == seed.Connection.Id && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastAttemptAt, clock.GetUtcNow().AddMinutes(1)).SetProperty(x => x.LastSuccessAt, clock.GetUtcNow().AddMinutes(2)));
        Assert.True((await Check(seed, port, clock)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var row = await Comparison(db, seed, seed.Higher.Id);
            // The held read did not count: this is the first read of the run.
            Assert.Equal((StockCheckStates.Pending, 1), (row.State, row.ConsecutiveDifferentReads));
        }
    }

    [PostgreSqlFact]
    public async Task The_screen_reads_count_list_and_export_only_the_tenants_own_rows()
    {
        var seed = await Seed("HEPSIBURADA");
        var other = await Seed("TRENDYOL");
        var clock = new MovableClock(Start);
        Assert.True((await Check(seed, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);
        Assert.True((await Check(other, new ScriptedProductPort { Catalog = other.Catalog() }, clock)).Succeeded);
        clock.Advance(TimeSpan.FromHours(4));
        Assert.True((await Check(seed, new ScriptedProductPort { Catalog = seed.Catalog() }, clock)).Succeeded);

        await using var db = fixture.CreateContext();
        var service = new StockDifferenceService(db);
        var card = Assert.Single(await service.SummaryAsync(seed.Tenant.Id, CancellationToken.None));
        Assert.Equal((seed.Connection.Id, 3, 1, 2, 1, 1, 0, 1, 1), (card.ConnectionId, card.Compared, card.Matching, card.Different, card.MarketplaceHigher, card.MarketplaceLower, card.Pending, card.NotComparable, card.Unmatched));
        Assert.Equal(clock.GetUtcNow(), card.LastReadAt);

        var page = await service.ListAsync(seed.Tenant.Id, new StockDifferenceQuery(), 1, 50, CancellationToken.None);
        Assert.Equal(2, page.TotalCount);
        // The oversell risk first.
        Assert.Equal([seed.Higher.Id, seed.Lower.Id], page.Items.Select(x => x.VariantId).ToArray());
        Assert.Equal(("Pazaryeri Fazla", "Farklı"), (page.Items[0].DirectionLabel, page.Items[0].StateLabel));
        var higherOnly = await service.ListAsync(seed.Tenant.Id, new StockDifferenceQuery(Directions: [StockCheckDirections.MarketplaceHigher]), 1, 50, CancellationToken.None);
        Assert.Equal([seed.Higher.Id], higherOnly.Items.Select(x => x.VariantId).ToArray());
        var bySearch = await service.ListAsync(seed.Tenant.Id, new StockDifferenceQuery(Search: "SC-LOWER"), 1, 50, CancellationToken.None);
        Assert.Equal([seed.Lower.Id], bySearch.Items.Select(x => x.VariantId).ToArray());
        // Another tenant sees none of it, even naming the connection.
        Assert.Equal(0, (await service.ListAsync(other.Tenant.Id, new StockDifferenceQuery(ConnectionId: seed.Connection.Id), 1, 50, CancellationToken.None)).TotalCount);
        Assert.Equal(0, (await service.UnmatchedAsync(other.Tenant.Id, seed.Connection.Id, 1, 50, CancellationToken.None)).TotalCount);
        Assert.Equal(1, (await service.UnmatchedAsync(seed.Tenant.Id, null, 1, 50, CancellationToken.None)).TotalCount);

        var export = await service.ExportAsync(seed.Tenant.Id, new StockDifferenceQuery(), CancellationToken.None);
        using var stream = new MemoryStream(export.Content);
        var sheet = MarketplaceHub.Infrastructure.Imports.ImportFileReader.ReadXlsxTable(stream, 10_000_000);
        Assert.Equal("Stok Kodu", sheet.Headers[3]);
        Assert.Equal(["SC-HIGHER", "SC-LOWER"], sheet.Rows.Select(row => row.Cells[3]).ToArray());
    }

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, ProductVariant Higher, ProductVariant Safety, ProductVariant Lower, ProductVariant NoStock)
    {
        // Higher: panel 0, marketplace 2. Safety: panel 5 less safety 1, marketplace 4. Lower: panel 10, marketplace 3.
        // NoStock: the answer carries no stock. And a listing no panel variant carries.
        public List<RemoteCatalogProduct> Catalog() =>
        [
            Remote(Higher.Barcode!, 2m), Remote(Safety.Barcode!, 4m), Remote(Lower.Barcode!, 3m), Remote(NoStock.Barcode!, null), Remote("869199999999", 9m)
        ];
    }

    private async Task<Seeded> Seed(string platform, bool readsOrders = false, DateTimeOffset? orderReadAt = null)
    {
        var tenant = NewTenant($"stock-check-{platform.ToLowerInvariant()}");
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} stok",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        var variants = new[] { ("SC-HIGHER", "869100000001", 0m, 0m), ("SC-SAFETY", "869100000002", 5m, 1m), ("SC-LOWER", "869100000003", 10m, 0m), ("SC-NOSTOCK", "869100000004", 6m, 0m) }
            .Select(x => (Pair: NewVariant(tenant, x.Item1, x.Item2), OnHand: x.Item3, Safety: x.Item4)).ToList();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        foreach (var (pair, onHand, safety) in variants)
        {
            db.Products.Add(pair.Product);
            db.ProductVariants.Add(pair.Variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = pair.Variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = pair.Variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = safety, Status = "ACTIVE" });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = pair.Variant.Id, ExternalId = pair.Variant.Barcode!, ExternalBarcode = pair.Variant.Barcode, ExternalSku = pair.Variant.Sku, Version = 1 });
        }
        if (readsOrders)
        {
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 180, OverlapSeconds = 600, Enabled = true });
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = orderReadAt, LastSuccessAt = orderReadAt?.AddSeconds(20) });
        }
        await db.SaveChangesAsync();
        return new(tenant, connection, variants[0].Pair.Variant, variants[1].Pair.Variant, variants[2].Pair.Variant, variants[3].Pair.Variant);
    }

    private async Task AddOrder(Seeded seed, Guid variantId, DateTimeOffset orderedAt)
    {
        await using var db = fixture.CreateContext();
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Connection.Id,
            ExternalOrderId = $"SC-{Guid.NewGuid():N}",
            OrderNumber = $"SC-{Guid.NewGuid():N}"[..20],
            Currency = "TRY",
            GrossAmount = 120m,
            NetAmount = 120m,
            OrderedAt = orderedAt,
            LastRemoteModifiedAt = orderedAt,
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "NEW",
            CreatedAt = orderedAt,
            UpdatedAt = orderedAt
        };
        db.Orders.Add(order);
        db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, OrderId = order.Id, VariantId = variantId, ExternalLineId = $"L-{Guid.NewGuid():N}", Sku = "SC", TitleSnapshot = "Ürün", OrderedQuantity = 1, UnitPrice = 120m, VatRate = 20m, RawStatus = "Created" });
        await db.SaveChangesAsync();
    }

    private readonly Dictionary<Guid, Guid> runningJobs = [];

    // One STOCK_CHECK run through the processor; sameJob continues the job of the connection's last run (a deferred slice).
    private async Task<JobExecutionResult> Check(Seeded seed, ScriptedProductPort port, TimeProvider clock, bool sameJob = false)
    {
        if (!sameJob || !runningJobs.TryGetValue(seed.Connection.Id, out var jobId)) runningJobs[seed.Connection.Id] = jobId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), clock);
        return await processor.ProcessAsync(seed.Tenant.Id, seed.Connection.Id, MarketplaceJobTypes.StockCheck, JsonSerializer.Serialize(new { connectionId = seed.Connection.Id }), $"stock-check-{jobId:N}", CancellationToken.None, jobId);
    }

    private static Task<ChannelStockComparison> Comparison(AppDbContext db, Seeded seed, Guid variantId) =>
        db.ChannelStockComparisons.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.Connection.Id && x.VariantId == variantId);

    private static RemoteCatalogProduct Remote(string barcode, decimal? stock) =>
        new($"P-{barcode}", $"M-{barcode}", $"İlan {barcode}", "", null, null, null, null, [],
            [new RemoteCatalogVariant(barcode, barcode, barcode, $"M-{barcode}", new Dictionary<string, string>(), false, 120m, 150m, 20m, stock, "TRY", "{}")], "{}");

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Start, UpdatedAt = Start, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku, string barcode)
    {
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Stok farkı testi", Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode, OptionSignature = sku, CreatedAt = Start, UpdatedAt = Start };
        return (product, variant);
    }

    private sealed class MovableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public void Advance(TimeSpan by) => now = now.Add(by);
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The marketplace: a whole-catalog read answers Catalog in one page; every other call is refused, so a test that
    // reached a write would fail.
    private sealed class ScriptedProductPort : IProductPort
    {
        public IReadOnlyList<RemoteCatalogProduct> Catalog { get; init; } = [];
        public int FullReads { get; private set; }

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            FullReads++;
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(Catalog, null, false, Catalog.Count)));
        }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
