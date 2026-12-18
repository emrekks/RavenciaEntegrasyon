using System.Reflection;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The store, the changes and the queue the tests of StockDecreaseFirstPostgreSqlTests work with.
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    private sealed record Store(Tenant Tenant, PlatformConnection Connection, Product Product, ProductVariant Variant, ChannelOffer Offer, Order Order);

    // One product with one variant on sale in the store: 10 in stock, never sent, the automatic price and stock sends on, no
    // order read to wait for (the order guard has its own tests).
    private async Task<Store> SeedStoreAsync(string platform)
    {
        var now = DateTimeOffset.UtcNow.AddHours(-2);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"sdf-{Guid.NewGuid():N}"[..30], DisplayName = "stok düşüşü", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Stok düşüşü ürünü", Description = "test", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = NewVariant(tenant, product, "SD-1", "869300000101", "Beden=S");
        var connection = NewConnection(tenant, platform);
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "sdf-order",
            OrderNumber = "sdf-order",
            Currency = "TRY",
            GrossAmount = 120m,
            NetAmount = 120m,
            OrderedAt = now,
            LastRemoteModifiedAt = now,
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "CREATED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var offer = NewOffer(tenant, connection, variant);
        await using var db = database.CreateContext();
        db.Tenants.Add(tenant);
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(NewStock(tenant, variant));
        AddConnection(db, tenant, connection, product);
        db.ChannelOffers.Add(offer);
        db.MarketplaceVariantLinks.Add(NewLink(tenant, connection, variant));
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return new(tenant, connection, product, variant, offer, order);
    }

    // Another store of the same tenant selling the same variant.
    private async Task<Store> AddConnectionAsync(Store store, string platform)
    {
        var connection = NewConnection(store.Tenant, platform);
        var offer = NewOffer(store.Tenant, connection, store.Variant);
        await using var db = database.CreateContext();
        AddConnection(db, store.Tenant, connection, store.Product);
        db.ChannelOffers.Add(offer);
        db.MarketplaceVariantLinks.Add(NewLink(store.Tenant, connection, store.Variant));
        await db.SaveChangesAsync();
        return store with { Connection = connection, Offer = offer };
    }

    // A second size of the product in the same store; returns its offer.
    private async Task<Guid> AddSiblingAsync(Store store)
    {
        var variant = NewVariant(store.Tenant, store.Product, "SD-2", "869300000102", "Beden=M");
        var offer = NewOffer(store.Tenant, store.Connection, variant);
        await using var db = database.CreateContext();
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(NewStock(store.Tenant, variant));
        db.ChannelOffers.Add(offer);
        db.MarketplaceVariantLinks.Add(NewLink(store.Tenant, store.Connection, variant));
        await db.SaveChangesAsync();
        return offer.Id;
    }

    private static void AddConnection(AppDbContext db, Tenant tenant, PlatformConnection connection, Product product)
    {
        db.PlatformConnections.Add(connection);
        foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true, Version = 1 });
        if (connection.PlatformCode == "PTTAVM")
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = "SD-MODEL", ExternalCode = "SD-MODEL" });
    }

    private static PlatformConnection NewConnection(Tenant tenant, string platform) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = platform,
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{\"ExternalWritesEnabled\":true}",
        Version = 1
    };

    private static ProductVariant NewVariant(Tenant tenant, Product product, string sku, string barcode, string options) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ProductId = product.Id,
        Sku = sku,
        SkuNormalized = sku,
        Barcode = barcode,
        BarcodeNormalized = barcode,
        ModelCode = "SD-MODEL",
        OptionSignature = options,
        CreatedAt = product.CreatedAt,
        UpdatedAt = product.UpdatedAt,
        Version = 1
    };

    private static InventoryItem NewStock(Tenant tenant, ProductVariant variant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        VariantId = variant.Id,
        LocationCode = "MAIN",
        OnHand = 10m,
        Available = 10m,
        ProjectionVersion = 1,
        Version = 1
    };

    private static ChannelOffer NewOffer(Tenant tenant, PlatformConnection connection, ProductVariant variant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        VariantId = variant.Id,
        ListPrice = 150m,
        SalePrice = 120m,
        Currency = "TRY",
        VatRate = 20m,
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = "ACTIVE",
        PriceVersion = 1,
        Version = 1
    };

    private static MarketplaceVariantLink NewLink(Tenant tenant, PlatformConnection connection, ProductVariant variant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        VariantId = variant.Id,
        ExternalId = connection.PlatformCode switch { "HEPSIBURADA" => $"HBV0{variant.Barcode}", "SHOPIFY" => $"gid://shopify/ProductVariant/{variant.Barcode}", _ => variant.Barcode! },
        ExternalBarcode = variant.Barcode,
        ExternalSku = variant.Sku,
        Version = 1
    };

    // What changes the stock or the price.

    private static OrderLine NewLine(Store store, decimal quantity) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = store.Tenant.Id,
        OrderId = store.Order.Id,
        VariantId = store.Variant.Id,
        ExternalLineId = $"line-{Guid.NewGuid():N}"[..20],
        Sku = store.Variant.Sku,
        TitleSnapshot = store.Variant.Sku,
        OrderedQuantity = quantity,
        UnitPrice = 120m,
        VatRate = 20m,
        RawStatus = "Created"
    };

    private Task SellAsync(Store store, decimal quantity) => ProjectAsync(store, (NewLine(store, quantity), -60));

    // What an order read does with the lines it brings (OrderIngestionService.ProjectOrderReservations), in one save.
    private async Task ProjectAsync(Store store, params (OrderLine Line, int ModifiedMinutesAgo)[] lines)
    {
        await using var db = database.CreateContext();
        var project = typeof(MarketplaceJobProcessor).GetMethod("ProjectOrderReservations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var sources = lines.Select(x => (x.Line, DateTimeOffset.UtcNow.AddMinutes(x.ModifiedMinutesAgo))).ToList();
        await (Task)project.Invoke(Processor(db), [store.Tenant.Id, store.Connection.Id, sources, CancellationToken.None])!;
        await db.SaveChangesAsync();
    }

    private async Task PullCatalogStockAsync(Store store, decimal stock)
    {
        await using var db = database.CreateContext();
        var variant = await db.ProductVariants.SingleAsync(x => x.Id == store.Variant.Id);
        var remote = new RemoteCatalogVariant("sd-ext", store.Variant.Sku, null, null, new Dictionary<string, string>(), false, null, null, null, stock, "TRY", "{}");
        var upsert = typeof(CatalogImportService).GetMethod("UpsertCatalogOfferAndInventory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)upsert.Invoke(Processor(db).CatalogImport, [store.Tenant.Id, store.Connection.Id, variant, remote, null, DateTimeOffset.UtcNow, CancellationToken.None, false, false, true, true, false])!;
        await db.SaveChangesAsync();
    }

    private static InventoryService Inventory(AppDbContext db) => new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), TimeProvider.System, WritesOn());

    private async Task AdjustAsync(Store store, decimal delta)
    {
        await using var db = database.CreateContext();
        var result = await Inventory(db).AdjustAsync(store.Tenant.Id, Actor, store.Variant.Id, new StockAdjustmentCommand(delta, "Sayım farkı", $"adjust-{Guid.NewGuid():N}"), $"key-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
    }

    private async Task CountAsync(Store store, decimal onHand)
    {
        await using var db = database.CreateContext();
        var current = await db.InventoryItems.AsNoTracking().Where(x => x.VariantId == store.Variant.Id).Select(x => x.OnHand).SingleAsync();
        var result = await Inventory(db).SetOnHandAsync(store.Tenant.Id, Actor, store.Variant.Id, new StockSetCommand(onHand, current, "Sayım", $"count-{Guid.NewGuid():N}"), $"key-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
    }

    private async Task EditPriceAsync(Store store, Guid offerId, decimal salePrice)
    {
        await using var db = database.CreateContext();
        var version = await db.ChannelOffers.AsNoTracking().Where(x => x.Id == offerId).Select(x => x.Version).SingleAsync();
        var result = await Inventory(db).UpdateOfferAsync(store.Tenant.Id, Actor, offerId, version, new(160m, salePrice, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Fiyat düzenleme"), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
    }

    // The queue.

    // Price sends already waiting in the store's queue for ten minutes (each a product of its own): younger than
    // JobPriorityPolicy.PriceSendAging, so they keep the price place.
    private async Task QueuePriceJobsAsync(Store store, int count)
    {
        await using var db = database.CreateContext();
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        for (var number = 0; number < count; number++)
            JobEnqueuer.Add(db, new IntegrationJobRequest(store.Tenant.Id, store.Connection.Id, MarketplaceJobTypes.PriceInventorySync, "{}", $"queued-price:{store.Connection.Id:N}:{number}", "test", at.AddSeconds(number))
            {
                Priority = JobPriorityPolicy.For(MarketplaceJobTypes.PriceInventorySync, userInitiated: true),
                CreatedAt = at.AddSeconds(number)
            });
        await db.SaveChangesAsync();
    }

    // A price edit and a sale of the variant, the edit's dispatch run first: the send it queued carries the sale's stock too.
    // The sale's own dispatch still waits. Returns the waiting send.
    private async Task<IntegrationJob> QueueSameValuesAsPriceEditAsync(Store store)
    {
        await EditPriceAsync(store, store.Offer.Id, 130m);
        await SellAsync(store, 1m);
        await RunUnleasedAsync(Assert.Single(await DispatchesAsync(store, "price")), ended: true);
        var send = Assert.Single(await SendsAsync(store));
        Assert.Equal((JobPriorityPolicy.Interactive, 9m), (send.Priority, Assert.Single(Payload(send.PayloadJson).Lines).Quantity));
        return send;
    }

    private async Task<HashSet<Guid>> AllDispatchIdsAsync()
    {
        await using var db = database.CreateContext();
        return [.. await db.IntegrationJobs.AsNoTracking().Where(x => x.JobType == MarketplaceJobTypes.StockProjectionDispatch).Select(x => x.Id).ToListAsync()];
    }

    // The store's dispatches of one kind of change, told by the change that queued them ("order", "manual", "price").
    private async Task<List<IntegrationJob>> DispatchesAsync(Store store, string kind)
    {
        await using var db = database.CreateContext();
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == store.Connection.Id && x.JobType == MarketplaceJobTypes.StockProjectionDispatch).OrderBy(x => x.CreatedAt).ToListAsync();
        return jobs.Where(job => JsonDocument.Parse(job.PayloadJson).RootElement.GetProperty("sourceEventId").GetString() is { } source
            && (kind == "order" ? source.Contains(":committed:", StringComparison.Ordinal) : source.StartsWith($"{kind}:", StringComparison.Ordinal))).ToList();
    }

    // The store's price and stock sends, without the pile of QueuePriceJobsAsync.
    private async Task<List<IntegrationJob>> SendsAsync(Store store)
    {
        await using var db = database.CreateContext();
        return await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.ConnectionId == store.Connection.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && !x.JobDedupKey.StartsWith("queued-price:"))
            .OrderBy(x => x.CreatedAt).ToListAsync();
    }

    // Everything of a job but its priority and its row version.
    private static string Snapshot(IntegrationJob job)
    {
        var copy = JsonSerializer.SerializeToNode(job)!.AsObject();
        copy.Remove(nameof(IntegrationJob.Priority));
        copy.Remove(nameof(IntegrationJob.Version));
        return copy.ToJsonString();
    }

    private static PriceInventoryJobPayload Payload(string json) => JsonSerializer.Deserialize<PriceInventoryJobPayload>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    // The next job of the "yazma" lane, leased as the dispatcher leases it (LaneRuntime: the lane's filters in turn).
    private async Task<LeasedJob?> LeaseNextWriteAsync()
    {
        var writes = DispatcherLanes.All().First(lane => lane.Name == DispatcherLanes.Writes);
        foreach (var filter in DispatcherLanes.LeaseFilters(writes))
        {
            await using var db = database.CreateContext();
            if (await JobLeases.For(db, database.TokenHasher, TimeProvider.System).TryLeaseAsync(TimeSpan.FromMinutes(5), filter.MaximumPriority, filter.MinimumPriority, CancellationToken.None,
                includedJobTypes: [.. filter.IncludedJobTypes], excludedJobTypes: [.. filter.ExcludedJobTypes], fairness: new JobFairness(TimeSpan.FromMinutes(15), [], [])) is { } job) return job;
        }
        return null;
    }

    private Task<LeasedJob?> LeaseJobAsync(AppDbContext db, Guid jobId) =>
        JobLeases.For(db, database.TokenHasher, TimeProvider.System).TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobId: jobId);

    private async Task<bool> CompleteAsync(LeasedJob job, JobExecutionResult result)
    {
        await using var db = database.CreateContext();
        return await JobLeases.For(db, database.TokenHasher, TimeProvider.System).CompleteAsync(job.Id, job.LeaseToken, result, CancellationToken.None);
    }

    private async Task<JobExecutionResult> ProcessAsync(LeasedJob job)
    {
        await using var db = database.CreateContext();
        return await Processor(db).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
    }

    // A leased dispatch run to its end.
    private async Task RunAsync(LeasedJob job)
    {
        var result = await ProcessAsync(job);
        Assert.True(result.Succeeded, $"{result.ErrorCode} {result.ErrorSummary}");
        Assert.True(await CompleteAsync(job, result));
    }

    // A dispatch run without the queue (its lease is not what the test looks at); ended: the queue takes it as done.
    private async Task RunUnleasedAsync(IntegrationJob job, bool ended = false)
    {
        await using var db = database.CreateContext();
        var result = await Processor(db).ProcessAsync(job.TenantId, job.ConnectionId!.Value, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None, job.Id);
        Assert.True(result.Succeeded, $"{result.ErrorCode} {result.ErrorSummary}");
        if (ended) await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
    }

    private static MarketplaceJobProcessor Processor(AppDbContext db) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOn(), TimeProvider.System);

    private static IConfiguration WritesOn() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    private async Task UntilSomeoneWaitsForARowAsync()
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await using (var db = database.CreateContext())
                if (await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync() > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail("Nothing waited for the leased row within 10 s.");
    }

    // Holds a save open between its UPDATE and the transaction's commit.
    private sealed class BeforeCommit : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => reached.Task;

        public void Release() => release.TrySetResult();

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            reached.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromMinutes(1), cancellationToken);
            return result;
        }
    }

    // A database of this class alone, dropped at its end: what is leased next depends on every job in the queue.
    public sealed class QueueDatabase : IAsyncLifetime
    {
        private readonly bool available = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        private readonly string name = $"mh_stock_first_{Guid.NewGuid():N}"[..40];
        private string connectionString = "";

        public TokenHasher TokenHasher { get; } = new(System.Text.Encoding.UTF8.GetBytes("stock-decrease-first-key-32-bytes!!"));

        public AppDbContext CreateContext(IInterceptor? interceptor = null)
        {
            var builder = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString);
            if (interceptor is not null) builder.AddInterceptors(interceptor);
            return new(builder.Options);
        }

        public async Task InitializeAsync()
        {
            if (!available) return;
            await AdminAsync($"CREATE DATABASE \"{name}\"");
            connectionString = new Npgsql.NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString()) { Database = name }.ConnectionString;
            await using var db = CreateContext();
            await db.Database.MigrateAsync();
        }

        public async Task DisposeAsync()
        {
            if (available) await AdminAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)");
        }

        public async Task EmptyQueueAsync()
        {
            if (!available) return;
            await using var db = CreateContext();
            await db.JobAttempts.ExecuteDeleteAsync();
            await db.IntegrationJobs.ExecuteDeleteAsync();
        }

        private static async Task AdminAsync(string sql)
        {
            var admin = new Npgsql.NpgsqlConnectionStringBuilder(PostgreSqlTenantIsolationFixture.ConnectionString()) { Database = "postgres", Pooling = false };
            await using var connection = new Npgsql.NpgsqlConnection(admin.ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
