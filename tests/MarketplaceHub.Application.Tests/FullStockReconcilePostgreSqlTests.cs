using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Kontrolü" (FullStockReconcilePolicy), owner 30 Nov 2026: a run sends the panel stock of EVERY eligible offer of
// a connection whatever its marks say, through the connection's stock reconciliation rounds and the normal
// PRICE_INVENTORY_SYNC pipeline. The marketplace below is scripted; all codes and quantities are made up.
[Collection("postgres-integration")]
public sealed partial class FullStockReconcilePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string Model = "FSR001";

    private sealed record Seed(GoldenRun Run, Dictionary<string, Guid> Variants, Guid CardA, Guid CardB, Dictionary<string, Guid> Extra);

    private sealed class Scripted
    {
        private readonly Dictionary<string, string> payloads = new(StringComparer.Ordinal);
        public List<string> Pushes { get; } = [];
        public bool RefuseAll { get; set; }

        public GoldenMarketplace Port(string platform)
        {
            var port = new GoldenMarketplace();
            port.Answers["inventory.Push"] = args =>
            {
                var json = (string)args[0]!;
                Pushes.Add(json);
                var id = $"batch-{Pushes.Count}";
                payloads[id] = json;
                return AdapterResult<RemoteOperationRef>.Success(new(id, "PRICE_INVENTORY", Start.AddMinutes(1)));
            };
            port.Answers["products.GetOperation"] = args =>
            {
                var root = JsonNode.Parse(payloads[(string)args[0]!])!;
                var keys = platform == "PTTAVM" && root is JsonArray
                    ? root.AsArray().Select(item => item!["Barcode"]?.GetValue<string>() ?? item!["barcode"]!.GetValue<string>()).ToList()
                    : root["items"]!.AsArray().Select(item => item!["barcode"]!.GetValue<string>()).ToList();
                return AdapterResult<RemoteOperationStatus>.Success(new((string)args[0]!, "COMPLETED", keys.Select(key => new RemoteOperationLine(key, !RefuseAll, null, RefuseAll ? "REFUSED" : null, false)).ToList()));
            };
            return port;
        }
    }

    // Cards A (A-S panel 0, never sent; A-M panel 5, sent before and marked current) and B (B-S panel 3, never sent), one
    // model; every offer marked current by the switch-on baseline. Optional extra connections share the tenant.
    private async Task<Seed> SeedAsync(string platform = "TRENDYOL", bool draftCard = false, params (string Platform, string Status, bool Writes)[] extra)
    {
        var run = new GoldenRun(fixture, platform) { ConnectionSettingsJson = "{\"ExternalWritesEnabled\":true}" };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        var variants = new Dictionary<string, Guid>();
        var extraConnections = new Dictionary<string, Guid>();
        Guid cardA = Guid.Empty, cardB = Guid.Empty;
        await run.SeedAsync(db =>
        {
            var connections = new List<(Guid Id, string Platform)> { (run.Connection.Id, platform) };
            foreach (var (code, status, writes) in extra)
            {
                var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = run.Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = code, Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"store-{code}", Status = status, ApiVersion = "V1", SettingsJson = writes ? "{\"ExternalWritesEnabled\":true}" : "{\"ExternalWritesEnabled\":false}" };
                db.PlatformConnections.Add(connection);
                connections.Add((connection.Id, code));
                extraConnections[code] = connection.Id;
            }
            foreach (var (connectionId, _) in connections)
                foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
                    db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = connectionId, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true });
            var number = 0;
            Guid Card(string letter, ProductStatus status, (string Size, decimal Available)[] sizes)
            {
                var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = $"Kazak {letter}", Status = status, CreatedAt = Start, UpdatedAt = Start };
                db.Products.Add(product);
                foreach (var (connectionId, code) in connections.Where(x => x.Platform == "PTTAVM"))
                    db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = connectionId, ProductId = product.Id, ExternalId = $"ptt-{letter}", ExternalCode = Model });
                foreach (var (size, available) in sizes)
                {
                    var key = $"{letter}-{size}";
                    var barcode = $"8697000{++number:00000}";
                    var variant = new ProductVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProductId = product.Id, Sku = $"{Model}-{letter}{size}", SkuNormalized = $"{Model}-{letter}{size}", Barcode = barcode, BarcodeNormalized = barcode, ModelCode = Model, OptionSignature = $"Renk=Renk{letter}|Beden={size}", CreatedAt = Start, UpdatedAt = Start };
                    variants[key] = variant.Id;
                    db.ProductVariants.Add(variant);
                    db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = available, Available = available, ProjectionVersion = 4 });
                    foreach (var (connectionId, code) in connections)
                    {
                        db.ChannelOffers.Add(new ChannelOffer { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = connectionId, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
                        // Hepsiburada addresses a listing by its hbSku (an "HB…" code) beside the merchant SKU; Shopify by its variant id.
                        var externalId = code switch { "HEPSIBURADA" => $"HBCV{barcode}", "SHOPIFY" => $"gid://shopify/ProductVariant/{barcode}", _ => barcode };
                        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = connectionId, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = barcode, ExternalSku = variant.Sku, Version = 1 });
                    }
                }
                return product.Id;
            }
            cardA = Card("A", ProductStatus.Active, [("S", 0m), ("M", 5m)]);
            cardB = Card("B", ProductStatus.Active, [("S", 3m)]);
            if (draftCard) Card("E", ProductStatus.Draft, [("S", 2m)]);
        });
        await using var context = fixture.CreateContext();
        foreach (var connection in await context.PlatformConnections.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync())
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(context, run.Tenant.Id, connection.Id, connection.PlatformCode, CancellationToken.None);
        await context.SaveChangesAsync();
        // A-M was sent before the switch-on and its marks are current: a full run sends it again anyway.
        var barcodeAm = await context.ProductVariants.Where(x => x.Id == variants["A-M"]).Select(x => x.Barcode).SingleAsync();
        await context.ChannelOffers.Where(x => x.TenantId == run.Tenant.Id && x.ConnectionId == run.Connection.Id && x.VariantId == variants["A-M"])
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentCode, barcodeAm).SetProperty(x => x.LastSentQuantity, 5m).SetProperty(x => x.LastSentAt, Start.AddDays(-1)));
        // These are the installation's own shop: it alone paces its control and starts it as often as it likes (HostWorkspace; HandPace takes it away).
        await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, run.Tenant.Id);
        return new(run, variants, cardA, cardB, extraConnections);
    }

    private FullStockReconcileService Service(AppDbContext db, int? batchSize = null, string platform = "TRENDYOL", TimeProvider? clock = null)
    {
        var settings = new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" };
        if (batchSize is { } size) settings[$"MarketplaceSync:FullStockReconcile:BatchSize:{platform}"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new(db, clock ?? new FrozenClock(Start), new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    // The oldest waiting job of a type, run once by the queue (its status follows the result).
    private async Task<JobExecutionResult?> RunNextAsync(Seed seed, GoldenMarketplace port, string jobType, string label)
    {
        IntegrationJob? job;
        await using (var db = fixture.CreateContext())
            job = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Run.Connection.Id && x.JobType == jobType && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync();
        if (job is null) return null;
        JobExecutionResult result = null!;
        for (var index = 0; index < 4; index++)
        {
            string payload;
            await using (var db = fixture.CreateContext())
                payload = await db.IntegrationJobs.Where(x => x.Id == job.Id).Select(x => x.PayloadJson).SingleAsync();
            seed.Run.Clock.Advance(TimeSpan.FromSeconds(30));
            result = await seed.Run.RunAsync($"{label}-{index}", jobType, port, payload, job.Id);
            if (result.Kind != JobCompletionKind.Retry || jobType != MarketplaceJobTypes.PriceInventorySync) break;
        }
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, result.Kind switch
            {
                JobCompletionKind.Succeeded => JobStatus.Succeeded,
                JobCompletionKind.Retry => JobStatus.RetryScheduled,
                JobCompletionKind.ManualReview => JobStatus.ManualReview,
                _ => JobStatus.Blocked
            }));
        return result;
    }

    private async Task<FullStockReconcileRun> RunRowAsync(Guid runId)
    {
        await using var db = fixture.CreateContext();
        return await db.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
    }

    // The whole run: a current-marked offer and never-sent ones go, stock and price together (owner, 2 Dec 2026), zero first,
    // recorded like a normal send; the preview's numbers (stock and price) are the ones sent; the completion notice is
    // written once; the payload equals the normal automatic composer's for the same offers once their stock is due.
    [PostgreSqlFact]
    public async Task FullRun_SendsEveryOffer_StockAndPrice_ZeroFirst_AsPreviewed_AndNotifiesOnce()
    {
        var seed = await SeedAsync();
        // Trendyol last confirmed A-M at 450; the panel price is 500, so its price goes up by 50.
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentSalePrice, 450m));
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        FullStockReconcilePreview preview;
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            preview = (await Service(db).PreviewAsync(seed.Run.Tenant.Id, new([seed.Run.Connection.Id]), CancellationToken.None)).Value!;
            var started = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(started.Succeeded, started.Error?.Message);
            runId = Assert.Single(started.Value!.Runs).Id;
        }
        var summary = Assert.Single(preview.Connections);
        Assert.Equal((3, 1, 2, 2), (summary.ToSend, summary.Zero, summary.Positive, summary.NeverSent));
        Assert.Equal((1, 1, 0, 2, 50m, 50m), (summary.PriceChanges, summary.PriceUp, summary.PriceDown, summary.PriceUnknown, summary.PriceChangeTotal, summary.PriceChangeLargest));
        Assert.Equal("Gönder: 3 teklif, 1 tanesi 0 stok; 1 teklifin fiyatı panel fiyatına çıkacak, ilk kez gönderilecek: 2", preview.ConfirmText);

        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "round-1"))!.ErrorCode);
        string batchPayload;
        await using (var db = fixture.CreateContext())
            batchPayload = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync)).PayloadJson;
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(batchPayload)!;
        Assert.Equal(PriceStockSendTriggers.FullReconcile, payload.Trigger);
        Assert.All(payload.Lines, line => Assert.True(!line.PriceOmitted && !line.QuantityOmitted && line.SalePrice == 500m));
        Assert.Equal(new[] { seed.Variants["A-S"], seed.Variants["A-M"], seed.Variants["B-S"] }.Order(), payload.Lines.Select(x => x.VariantId).Order());

        // Characterization: the normal composer, for the same offers once their stock is due, builds the same request.
        await using (var db = fixture.CreateContext())
        {
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, (long?)null));
            var normal = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { ProductId = seed.CardA, Automatic = true }, CancellationToken.None);
            Assert.Equal(normal.Value!.PayloadJson, payload.PayloadJson);
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, 4L));
        }

        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch-1"))!.Kind);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "round-2"))!.ErrorCode);
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, 3, 3, 0, 0), (run.Status, run.SentCount, run.AppliedCount, run.RejectedCount, run.UnknownCount));
        Assert.Equal(summary.ToSend, run.PlannedCount);
        await using (var check = fixture.CreateContext())
        {
            var log = await check.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToListAsync();
            Assert.Equal(3, log.Count);
            Assert.All(log, row => Assert.Equal((PriceStockSendTriggers.FullReconcile, PriceStockSendResults.Applied, 500m), (row.Trigger, row.Result, row.NewSalePrice)));
            // The send log keeps the price before and after.
            Assert.Equal(450m, log.Single(x => x.VariantId == seed.Variants["A-M"]).PreviousSalePrice);
            var offers = await check.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToListAsync();
            Assert.Equal(0m, offers.Single(x => x.VariantId == seed.Variants["A-S"]).LastSentQuantity);
            Assert.Equal(3m, offers.Single(x => x.VariantId == seed.Variants["B-S"]).LastSentQuantity);
        }
        // A round after the end starts nothing and writes no second notice.
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.StockReconciliation, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:stock-reconcile-short:{Guid.NewGuid():N}", EffectIdempotencyKey = $"e-{Guid.NewGuid():N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start.AddHours(1), Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "round-3");
        await using (var check = fixture.CreateContext())
        {
            Assert.Equal(1, await check.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.DoneKey(runId)));
            Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
        }
        Assert.Single(script.Pushes);
    }

    // Per-round cap and zero-first: one offer per round, the zero-stock one first; each round queues one batch.
    [PostgreSqlFact]
    public async Task Rounds_SendAtMostTheBatchSize_ZeroStockFirst()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Succeeded);
        var sentOrder = new List<Guid>();
        for (var round = 0; round < 3; round++)
        {
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"round-{round}"))!.ErrorCode);
            await using (var db = fixture.CreateContext())
            {
                var batch = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Pending).SingleAsync();
                var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!.Lines;
                sentOrder.Add(Assert.Single(lines).VariantId);
            }
            await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, $"batch-{round}");
        }
        Assert.Equal(seed.Variants["A-S"], sentOrder[0]);
        Assert.Equal(3, sentOrder.Distinct().Count());
    }

    // A second run sends everything again (the point), but two runs of a connection never overlap.
    [PostgreSqlFact]
    public async Task SecondRun_SendsEverythingAgain_ButRunsDoNotOverlap()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await using (var db = fixture.CreateContext())
        {
            var key = $"k-{Guid.NewGuid():N}";
            var first = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), key, "test", CancellationToken.None);
            Assert.True(first.Succeeded, first.Error?.Message);
            // The same press answers with its run; another way under its key is another request, refused.
            Assert.True((await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), key, "test", CancellationToken.None)).Value!.Replayed);
            var other = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id], FullStockReconcileModes.Shadow), key, "test", CancellationToken.None);
            Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
            var overlapping = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.Equal(FullStockReconcilePolicy.AlreadyRunningCode, overlapping.Error?.Code);
        }
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2");
        await using (var db = fixture.CreateContext())
        {
            var again = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(again.Succeeded, again.Error?.Message);
            Assert.Equal(3, Assert.Single(again.Value!.Runs).Planned);
        }
    }

    // The key names the stores the press asked for, not the ones that got a run: a wider start under it is refused, though its first
    // store has a run, while the honest repeat of a press that had to skip a store still answers with that press's run.
    [PostgreSqlFact]
    public async Task OneKeyAnswersOnlyForTheStoresItAskedFor()
    {
        var seed = await SeedAsync(extra: ("N11", "ACTIVE", true));
        var (a, b) = (seed.Run.Connection.Id, seed.Extra["N11"]);
        async Task<ServiceResult<FullStockReconcileStarted>> Start(string key, params Guid[] stores)
        {
            await using var db = fixture.CreateContext();
            return await Service(db).StartAsync(seed.Run.Tenant.Id, null, new(stores), key, "test", CancellationToken.None);
        }
        static void Refused(ServiceResult<FullStockReconcileStarted> answer) => Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (answer.Error?.Status, answer.Error?.Code));

        Assert.Equal(a, Assert.Single((await Start("dar", a)).Value!.Runs).ConnectionId);
        Refused(await Start("dar", a, b));
        Refused(await Start("dar", b));
        await using (var db = fixture.CreateContext()) Assert.Equal([a], await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).Select(x => x.ConnectionId).ToListAsync());

        // Store A is busy with that run: this press starts B alone and says so; the same press again is the same press.
        var partial = await Start("genis", a, b);
        Assert.Equal((b, 1), (Assert.Single(partial.Value!.Runs).ConnectionId, partial.Value.Skipped.Count));
        var again = await Start("genis", b, a);
        Assert.True(again.Value?.Replayed, again.Error?.Message);
        Assert.Equal(b, Assert.Single(again.Value!.Runs).ConnectionId);
        Refused(await Start("genis", b));

        // A run from before the list was kept answers for its own store only.
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == a).ExecuteUpdateAsync(set => set.SetProperty(x => x.RequestKey, FullStockReconcileRuns.RequestKeyHash("dar")));
        Assert.True((await Start("dar", a)).Value?.Replayed);
        Refused(await Start("dar", a, b));
    }

    private static IConfiguration SweepConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    private async Task<int> SweepAsync(DateTimeOffset? at = null)
    {
        await using var db = fixture.CreateContext();
        return await FullStockReconcileRuns.SweepAsync(db, SweepConfiguration(), at ?? Start.AddMinutes(1), CancellationToken.None);
    }

    private async Task AddRegularRoundAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.StockReconciliation, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:stock-reconcile-short:{Guid.NewGuid():N}", EffectIdempotencyKey = $"e-{Guid.NewGuid():N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start.AddSeconds(-1), Version = 1 }.Stamped());
        await db.SaveChangesAsync();
    }

    private async Task<int> OpenRoundsAsync(Guid runId)
    {
        await using var db = fixture.CreateContext();
        var prefix = FullStockReconcilePolicy.RoundPrefix(runId);
        return await db.IntegrationJobs.CountAsync(x => x.JobDedupKey.StartsWith(prefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled));
    }

    // The schedule is off unless the owner sets it: the scheduler's pass starts nothing; a due slot starts one scheduled run,
    // once, without any reconciliation policy; the regular reconciliation round never takes a batch.
    [PostgreSqlFact]
    public async Task Schedule_OffByDefault_StartsNothing_ADueSlotStartsOneRun_WithoutThePolicies()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await SweepAsync();
        await AddRegularRoundAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "off");
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            // Daily at 11:00 Istanbul; the pass runs at 12:01 Istanbul.
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }
        await SweepAsync();
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "due"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end");
        await SweepAsync(Start.AddMinutes(30));
        await using (var check = fixture.CreateContext())
        {
            var run = Assert.Single(await check.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToListAsync());
            Assert.Equal((FullStockReconcilePolicy.ScheduledTrigger, FullStockReconcilePolicy.Completed), (run.Trigger, run.Status));
            Assert.False(await check.ConnectionSyncPolicies.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ResourceType.StartsWith("STOCK_RECONCILE")));
        }
    }

    // WA-3 (scan of 2 Dec 2026): a schedule that fails to start does not stop the pass. The next schedule still starts its
    // run, the failed one keeps its slot due (tried again by the next pass) and says why on its flow row, and the failure
    // still reaches the caller's log.
    [PostgreSqlFact]
    public async Task AScheduleThatFailsToStart_LeavesTheOthersToStart_AndSaysWhy()
    {
        var seed = await SeedAsync("TRENDYOL", false, ("N11", "ACTIVE", true));
        var failing = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = failing, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Extra["N11"], Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
            await Assert.ThrowsAsync<InvalidOperationException>(() => FullStockReconcileRuns.SweepAsync(db, SweepConfiguration(), Start.AddMinutes(1), CancellationToken.None,
                new FullStockReconcileRuns.SweepFaults(BeforeStart: (schedule, _) => schedule.Id == failing ? throw new InvalidOperationException("plan failed") : Task.CompletedTask)));

        await using var check = fixture.CreateContext();
        Assert.True(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Extra["N11"]));
        Assert.False(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Run.Connection.Id));
        var failed = await check.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.Id == failing);
        Assert.Null(failed.LastStartedAt);
        Assert.StartsWith("Başlatılamadı", failed.LastSkipReason, StringComparison.Ordinal);
    }

    // Review of WA-3: a run whose watch fails does not leave the runs after it half-handled. Their connections are no
    // longer eligible; each is cancelled with its state saved, not only its waiting round.
    [PostgreSqlFact]
    public async Task ARunWhoseWatchFails_LeavesTheNextRunsCancelledInFull()
    {
        var seed = await SeedAsync("TRENDYOL", false, ("N11", "ACTIVE", true), ("HEPSIBURADA", "ACTIVE", true));
        var connections = new[] { seed.Run.Connection.Id, seed.Extra["N11"], seed.Extra["HEPSIBURADA"] };
        await using (var db = fixture.CreateContext())
            Assert.Equal(3, (await Service(db).StartAsync(seed.Run.Tenant.Id, null, new(connections), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs.Count);
        List<Guid> runIds;
        await using (var db = fixture.CreateContext())
        {
            runIds = await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync();
            await db.PlatformConnections.Where(x => connections.Contains(x.Id)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, "{\"ExternalWritesEnabled\":false}"));
        }

        await using (var db = fixture.CreateContext())
            await Assert.ThrowsAsync<InvalidOperationException>(() => FullStockReconcileRuns.SweepAsync(db, SweepConfiguration(), Start.AddMinutes(1), CancellationToken.None,
                new FullStockReconcileRuns.SweepFaults(BeforeWatch: (runId, _) => runId == runIds[0] ? throw new InvalidOperationException("watch failed") : Task.CompletedTask)));

        foreach (var runId in runIds.Skip(1))
        {
            var run = await RunRowAsync(runId);
            Assert.Equal(FullStockReconcilePolicy.Cancelled, run.Status);
            Assert.Null(run.CurrentJobId);
        }
        Assert.Equal(FullStockReconcilePolicy.Running, (await RunRowAsync(runIds[0])).Status);
    }

    // Switching the schedule on does not fire a slot that has already passed today.
    [PostgreSqlFact]
    public async Task EnablingTheSchedule_DoesNotFireAPastSlot()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            var saved = await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }
        await SweepAsync();
        await using var check = fixture.CreateContext();
        Assert.False(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
    }

    // A scheduled start makes the checks Başlat makes: a connection whose writes are off gets no run, and the slot is used.
    [PostgreSqlFact]
    public async Task ScheduledStart_SkipsAConnectionThatIsNotEligible()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            await db.PlatformConnections.Where(x => x.Id == seed.Run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, "{\"ExternalWritesEnabled\":false}"));
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }
        await SweepAsync();
        await using var check = fixture.CreateContext();
        Assert.False(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
        Assert.NotNull((await check.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id)).LastStartedAt);
    }

    // Owner decision of 1 Dec 2026: automatic writes switched off mid-run cancel the run outright (reason, one notice); it is
    // never resumed, and writes back on start nothing; a new run starts with a fresh summary.
    [PostgreSqlFact]
    public async Task WritesOffMidRun_CancelsTheRun_AndNothingContinuesIt()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        Guid runId;
        await using (var db = fixture.CreateContext())
            runId = Assert.Single((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await using (var db = fixture.CreateContext())
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ResourceType == MarketplaceExternalWritePolicies.Stock).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, false));
        Assert.Equal("FULL_STOCK_RECONCILE_CANCELLED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        var cancelled = await RunRowAsync(runId);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, cancelled.Status);
        Assert.Equal("Otomatik fiyat-stok yazması kapalı.", cancelled.PauseReason);
        await using (var db = fixture.CreateContext())
        {
            var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.CancelledKey(runId));
            Assert.Contains("1 teklif gönderildi, 2 teklif kaldı", notice.Message);
            Assert.Equal("FULL_STOCK_RECONCILE_NOT_PAUSED", (await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Error?.Code);
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ResourceType == MarketplaceExternalWritePolicies.Stock).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, true));
        }
        // Writes back on: nothing continues by itself.
        await SweepAsync();
        await AddRegularRoundAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "regular");
        Assert.Equal((FullStockReconcilePolicy.Cancelled, 1), ((await RunRowAsync(runId)).Status, (await RunRowAsync(runId)).Cursor));
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Succeeded);
    }

    // A batch whose job was cancelled from the job list (here one row, under the refusal rule's five) cancels the run; a batch still on its way
    // re-arms the run's own chain (one waiting round); a stranded chain gets its round back from the scheduler's pass.
    [PostgreSqlFact]
    public async Task Chain_ReArmsWhileInFlight_CancelsOnACancelledBatch_AndIsNeverStranded()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        Guid runId;
        await using (var db = fixture.CreateContext())
            runId = Assert.Single((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        Assert.Equal(1, await OpenRoundsAsync(runId));
        // The batch is still waiting: the round re-arms itself.
        Assert.Equal("FULL_STOCK_BATCH_IN_FLIGHT", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        Assert.Equal(1, await OpenRoundsAsync(runId));
        // Every round lost (cancelled by hand): the scheduler's pass gives the run its round back.
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.JobDedupKey.StartsWith(FullStockReconcilePolicy.RoundPrefix(runId))).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
        await SweepAsync();
        Assert.Equal(1, await OpenRoundsAsync(runId));
        // The batch itself is cancelled: the next round cancels the run.
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
        Assert.Equal("FULL_STOCK_RECONCILE_CANCELLED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3"))!.ErrorCode);
        var cancelled = await RunRowAsync(runId);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, cancelled.Status);
        Assert.Equal(1, cancelled.SkippedCount);
        Assert.Equal(0, cancelled.UnknownCount);
    }

    // Durdur (the owner's own stop): the run pauses, its waiting round goes, nothing is sent until Devam Et.
    [PostgreSqlFact]
    public async Task Stop_PausesTheRun_AndItsWaitingRound_UntilResume()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            runId = Assert.Single((await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
            var stopped = await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
            Assert.Equal((FullStockReconcilePolicy.Paused, FullStockReconcilePolicy.StoppedReason), (stopped.Value!.Status, stopped.Value.PauseReason));
            Assert.Equal(JobStatus.Cancelled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id)).Status);
        }
        await SweepAsync();
        Assert.Null(await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "after"));
        await using (var check = fixture.CreateContext())
            Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
        await using (var db = fixture.CreateContext())
            Assert.Equal(FullStockReconcilePolicy.Running, (await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Value!.Status);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "resumed"))!.ErrorCode);
    }

    // Scan of 1 Dec 2026 (O-1): Durdur leaves a batch already submitted to the marketplace to finish its poll and record its
    // answer; Devam Et then reads it and goes on after it. The owner's stop never turns into "İptal Edildi".
    [PostgreSqlFact]
    public async Task Stop_LetsASubmittedBatchFinish_AndResumeGoesOnAfterIt()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        Guid runId;
        await using (var db = fixture.CreateContext())
            runId = Assert.Single((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        // The batch is submitted (its poll waits): one run of the job, as the queue would.
        IntegrationJob batch;
        await using (var db = fixture.CreateContext())
            batch = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        Assert.Equal("PRICE_INVENTORY_BATCH_PENDING", (await seed.Run.RunAsync("submit", MarketplaceJobTypes.PriceInventorySync, port, batch.PayloadJson, batch.Id)).ErrorCode);
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.RetryScheduled));
            var stopped = await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
            Assert.Equal(FullStockReconcilePolicy.Paused, stopped.Value!.Status);
            Assert.Equal(JobStatus.RetryScheduled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == batch.Id)).Status);
        }
        // Its poll finishes and records the answer.
        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "poll"))!.Kind);
        await using (var db = fixture.CreateContext())
            Assert.Equal(FullStockReconcilePolicy.Running, (await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Value!.Status);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Running, 1, 0, 2), (run.Status, run.AppliedCount, run.UnknownCount, run.Cursor));
    }

    // O-1: a batch not yet sent is withdrawn by Durdur and its units come back: Devam Et sends them, none is skipped.
    [PostgreSqlFact]
    public async Task Stop_WithdrawsAnUnsentBatch_AndRewindsTheCursor()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        Guid runId;
        await using (var db = fixture.CreateContext())
            runId = Assert.Single((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await using (var db = fixture.CreateContext())
        {
            Assert.True((await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
            var withdrawn = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
            Assert.Equal((JobStatus.Cancelled, FullStockReconcilePolicy.BatchWithdrawnCode), (withdrawn.Status, withdrawn.LastErrorCode));
        }
        var stopped = await RunRowAsync(runId);
        Assert.Equal((0, 0, 0, (Guid?)null), (stopped.Cursor, stopped.ProcessedCount, stopped.SentCount, stopped.CurrentJobId));
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        await using (var check = fixture.CreateContext())
        {
            var again = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Pending);
            Assert.Equal(seed.Variants["A-S"], Assert.Single(JsonSerializer.Deserialize<PriceInventoryJobPayload>(again.PayloadJson)!.Lines).VariantId);
        }
        Assert.Equal(FullStockReconcilePolicy.Running, (await RunRowAsync(runId)).Status);
    }

    // O-6: a paused run says so when stopped again, and the owner can end it (cancelled with its counts and notice); then a
    // new run can start.
    [PostgreSqlFact]
    public async Task PausedRun_StopSaysAlreadyPaused_AndEndFinishesIt()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await using var db = fixture.CreateContext();
        var runId = Assert.Single((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
        Assert.True((await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);

        var again = await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
        var ended = await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
        var twice = await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);

        Assert.Equal((FullStockReconcilePolicy.AlreadyPausedCode, 409), (again.Error!.Code, again.Error.Status));
        Assert.Equal((FullStockReconcilePolicy.Cancelled, FullStockReconcilePolicy.EndedReason), (ended.Value!.Status, ended.Value.PauseReason));
        Assert.Equal(409, twice.Error!.Status);
        Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.CancelledKey(runId)));
        Assert.True((await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Succeeded);
        _ = port;
    }

    // A passive connection and one whose writes are off are shown as skipped and get no run.
    [PostgreSqlFact]
    public async Task PassiveAndWritesOffConnections_AreSkipped()
    {
        var seed = await SeedAsync("TRENDYOL", false, ("N11", "DISABLED", true), ("HEPSIBURADA", "ACTIVE", false));
        await using var db = fixture.CreateContext();
        var ids = new[] { seed.Run.Connection.Id, seed.Extra["N11"], seed.Extra["HEPSIBURADA"] };

        var preview = await Service(db).PreviewAsync(seed.Run.Tenant.Id, new(ids), CancellationToken.None);
        var started = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new(ids), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);

        var byPlatform = preview.Value!.Connections.ToDictionary(x => x.PlatformCode);
        Assert.True(byPlatform["TRENDYOL"].Eligible);
        Assert.Equal("Bağlantı pasif.", byPlatform["N11"].SkipReason);
        Assert.Equal("Bağlantının dış yazma ana anahtarı kapalı.", byPlatform["HEPSIBURADA"].SkipReason);
        Assert.Equal(seed.Run.Connection.Id, Assert.Single(started.Value!.Runs).ConnectionId);
        Assert.Equal(2, started.Value.Skipped.Count);
    }

    // PTT AVM: the stock goes with the price PTT AVM needs; a PTT AVM product holding a draft card is not sent and the
    // owner gets an issue for it.
    [PostgreSqlFact]
    public async Task PttAvm_SendsWithPrice_AndSkipsAProductHoldingADraft()
    {
        var withPrice = await SeedAsync("PTTAVM");
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).StartAsync(withPrice.Run.Tenant.Id, null, new([withPrice.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Succeeded);
        await RunNextAsync(withPrice, new Scripted().Port("PTTAVM"), MarketplaceJobTypes.StockReconciliation, "ptt");
        await using (var db = fixture.CreateContext())
        {
            var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == withPrice.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync)).PayloadJson)!.Lines;
            Assert.Equal(3, lines.Count);
            Assert.All(lines, line => Assert.False(line.PriceOmitted));
        }

        var draft = await SeedAsync("PTTAVM", draftCard: true);
        await using var context = fixture.CreateContext();
        var preview = await Service(context).PreviewAsync(draft.Run.Tenant.Id, new([draft.Run.Connection.Id]), CancellationToken.None);
        var started = await Service(context).StartAsync(draft.Run.Tenant.Id, null, new([draft.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
        var summary = Assert.Single(preview.Value!.Connections);
        Assert.Equal(0, summary.ToSend);
        Assert.Contains(summary.Excluded, x => x.Reason == StockResendPolicy.PttAvmDraftSiblingMessage && x.Count == 3);
        Assert.Equal(FullStockReconcilePolicy.NothingToSendCode, started.Error?.Code);
        Assert.Equal(3, await context.OperationalIssues.CountAsync(x => x.TenantId == draft.Run.Tenant.Id && x.Code == StockResendPolicy.PttAvmDraftSiblingCode && x.Status == IssueStatus.Open));
    }

    // A batch the marketplace refuses above the threshold pauses the run with a bell notice; Devam Et resumes it.
    [PostgreSqlFact]
    public async Task RefusedBatch_PausesTheRun_WithANotice_AndResumeContinues()
    {
        var seed = await SeedAsync();
        var script = new Scripted { RefuseAll = true };
        var port = script.Port("TRENDYOL");
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            // Two more never-sent offers of card B so the batch has the five lines the rule needs.
            foreach (var size in new[] { "M", "L", "XL" })
            {
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ProductId = seed.CardB, Sku = $"{Model}-B{size}", SkuNormalized = $"{Model}-B{size}", Barcode = $"8697999{size.Length}{size[0] % 10}", BarcodeNormalized = $"8697999{size.Length}{size[0] % 10}", ModelCode = Model, OptionSignature = $"Renk=RenkB|Beden={size}", CreatedAt = Start, UpdatedAt = Start };
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 1, Available = 1, ProjectionVersion = 4 });
                db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastStockProjectionVersion = 4 });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, VariantId = variant.Id, ExternalId = variant.Barcode, ExternalBarcode = variant.Barcode, ExternalSku = variant.Sku, Version = 1 });
            }
            await db.SaveChangesAsync();
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, "TRENDYOL", CancellationToken.None);
            await db.SaveChangesAsync();
            runId = Assert.Single((await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
        }
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        Assert.Equal("FULL_STOCK_RECONCILE_PAUSED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        var paused = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Paused, 6), (paused.Status, paused.RejectedCount));
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.StartsWith(FullStockReconcilePolicy.NoticeKeyPrefix + runId.ToString("N") + ":paused")));
            var resumed = await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
            Assert.Equal(FullStockReconcilePolicy.Running, resumed.Value!.Status);
        }
        script.RefuseAll = false;
        // The refused offers were never sent successfully: the run ends Eksik Bitti with them (live finding of 2 Dec 2026).
        Assert.Equal("FULL_STOCK_RECONCILE_INCOMPLETE", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3"))!.ErrorCode);
        Assert.Equal(6, (await RunRowAsync(runId)).MissingCount);
    }

    // ---- Pace (owner, 2 Dec 2026: "1,30 saat neden, hızlandıramıyor muyuz?") ----

    private async Task<DateTimeOffset> WaitingRoundAtAsync(Guid runId)
    {
        await using var db = fixture.CreateContext();
        var prefix = FullStockReconcilePolicy.RoundPrefix(runId);
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.JobDedupKey.StartsWith(prefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)).Select(x => x.AvailableAt).SingleAsync();
    }

    private async Task<int> BatchCountAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
    }

    private async Task<Guid> StartOneByOneAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return Assert.Single((await Service(db, batchSize: 1).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
    }

    // The next round no longer waits 15 minutes: it comes after the minimum gap, and the batch's own end brings it to a few
    // seconds after its answer was recorded; that round then queues the next batch at once.
    [PostgreSqlFact]
    public async Task Pace_TheNextBatchStartsOnTheResult_NotAfterFifteenMinutes()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var queuedAt = seed.Run.Clock.GetUtcNow();
        Assert.InRange(await WaitingRoundAtAsync(runId), queuedAt, queuedAt + TimeSpan.FromSeconds(70));
        // The batch's answer is recorded: the round is brought to a few seconds later.
        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1"))!.Kind);
        var answeredAt = seed.Run.Clock.GetUtcNow();
        Assert.InRange(await WaitingRoundAtAsync(runId), answeredAt - TimeSpan.FromMinutes(2), answeredAt + TimeSpan.FromSeconds(10));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        var run = await RunRowAsync(runId);
        Assert.Equal((2, 1), (run.Cursor, run.AppliedCount));
    }

    // The minimum gap and the hourly cap hold the next batch back (the answer is recorded meanwhile), and the round comes
    // back exactly when the gap is over.
    [PostgreSqlFact]
    public async Task Pace_KeepsTheMinimumGap_AndTheHourlyCap()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:MinGapSeconds"] = "600";
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        DateTimeOffset firstAt;
        await using (var db = fixture.CreateContext())
            firstAt = await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).Select(x => x.CreatedAt).SingleAsync();
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        Assert.Equal("FULL_STOCK_BATCH_PACED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "gap"))!.ErrorCode);
        Assert.Equal(1, await BatchCountAsync(seed));
        Assert.Equal(firstAt + TimeSpan.FromSeconds(600), await WaitingRoundAtAsync(runId));
        Assert.Equal((1, (Guid?)null), ((await RunRowAsync(runId)).AppliedCount, (await RunRowAsync(runId)).CurrentJobId));
        // A cap of one batch an hour: the next one waits for the hour after the first.
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:MinGapSeconds"] = "60";
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:MaxBatchesPerHour:TRENDYOL"] = "1";
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal("FULL_STOCK_BATCH_PACED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "cap"))!.ErrorCode);
        Assert.Equal(1, await BatchCountAsync(seed));
        Assert.Equal(firstAt + TimeSpan.FromHours(1), await WaitingRoundAtAsync(runId));
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "after"))!.ErrorCode);
    }

    // The first rate-limit answer a batch met halves the run's pace for the rest of it: the gap doubles.
    [PostgreSqlFact]
    public async Task Pace_HalvesAfterARateLimitAnswer()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:MinGapSeconds:TRENDYOL"] = "600";
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        IntegrationJob batch;
        await using (var db = fixture.CreateContext())
        {
            batch = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
            db.JobAttempts.Add(new JobAttempt { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, JobId = batch.Id, AttemptNumber = 1, StartedAt = Start, CompletedAt = Start, Succeeded = false, ErrorCode = "TRENDYOL_RATE_LIMITED" });
            await db.SaveChangesAsync();
        }
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        Assert.Equal("FULL_STOCK_BATCH_PACED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        Assert.True((await RunRowAsync(runId)).PaceHalved);
        Assert.Equal(batch.CreatedAt + TimeSpan.FromSeconds(1200), await WaitingRoundAtAsync(runId));
    }

    // Normal work goes first: while an order read of the connection is due, the run's next batch waits and looks again.
    [PostgreSqlFact]
    public async Task Pace_YieldsToADueOrderRead()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.OrderSync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:orders:{Guid.NewGuid():N}", EffectIdempotencyKey = $"e-{Guid.NewGuid():N}", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }
        Assert.Equal("FULL_STOCK_YIELDS", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "yield"))!.ErrorCode);
        Assert.Equal(1, await BatchCountAsync(seed));
        Assert.Equal(1, await OpenRoundsAsync(runId));
        // The order read is done: the run goes on.
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.OrderSync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "after"))!.ErrorCode);
    }

    // A run started before the deploy of 2 Dec 2026 (stock only, as the owner approved it): its round waits 15 minutes and
    // its queued batch is stock only. The scheduler's pass brings the round forward; it finishes without a single price
    // line, its remaining batches included (the run keeps the mode it was started with); cursor and counts stay exact.
    [PostgreSqlFact]
    public async Task OldRun_ContinuesUnderTheNewPace_AndFinishesStockOnly()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var now = seed.Run.Clock.GetUtcNow();
        await using (var db = fixture.CreateContext())
        {
            // As the old version left it: the batch stock only, the round 15 minutes away.
            var batch = await db.IntegrationJobs.SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
            var old = JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)! with { HoldPrice = true, ResendPrice = false };
            old = old with { Lines = old.Lines.Select(line => line with { PriceOmitted = true, PriceHeld = true }).ToList() };
            batch.PayloadJson = JsonSerializer.Serialize(old);
            await db.SaveChangesAsync();
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PriceMode, FullStockReconcilePolicy.StockOnlyMode));
            var prefix = FullStockReconcilePolicy.RoundPrefix(runId);
            await db.IntegrationJobs.Where(x => x.JobDedupKey.StartsWith(prefix) && x.Status == JobStatus.Pending).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, now + TimeSpan.FromMinutes(15)));
        }
        await SweepAsync(now);
        Assert.True(await WaitingRoundAtAsync(runId) <= now);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "old-batch");
        Assert.DoesNotContain("salePrice", script.Pushes[0], StringComparison.Ordinal);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b2");
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Running, 2, 1, 2), (run.Status, run.Cursor, run.AppliedCount, run.ProcessedCount));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b3");
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        Assert.Equal(3, script.Pushes.Count);
        Assert.All(script.Pushes, push => Assert.DoesNotContain("salePrice", push, StringComparison.Ordinal));
        await using var check = fixture.CreateContext();
        Assert.All(await check.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToListAsync(), row => Assert.Null(row.NewSalePrice));
    }

    // Kalan Süre: from the assumed pace before two batches have finished, from the run's own pace after.
    [PostgreSqlFact]
    public async Task RemainingTime_FollowsTheRunsOwnPace()
    {
        var seed = await SeedAsync();
        var runId = await StartOneByOneAsync(seed);
        await using var db = fixture.CreateContext();
        var row = await db.FullStockReconcileRuns.SingleAsync(x => x.Id == runId);
        Assert.Equal(15, FullStockReconcileRuns.View(row, Start.AddMinutes(1), 5).RemainingMinutes);
        row.Cursor = 2; row.CurrentJobId = null;
        // Two units in 10 minutes: the last one takes 5.
        Assert.Equal(5, FullStockReconcileRuns.View(row, row.CreatedAt.AddMinutes(10), 5).RemainingMinutes);
        // 50 of those 60 minutes were paused: the time it ran is still 10 minutes.
        row.PausedSeconds = 50 * 60;
        Assert.Equal(5, FullStockReconcileRuns.View(row, row.CreatedAt.AddMinutes(60), 5).RemainingMinutes);
        // Paused now (since minute 10): the time stops at the pause.
        row.PausedSeconds = 0; row.Status = FullStockReconcilePolicy.Paused; row.PausedAt = row.CreatedAt.AddMinutes(10); row.UpdatedAt = row.CreatedAt.AddMinutes(90);
        Assert.Equal(5, FullStockReconcileRuns.View(row, row.CreatedAt.AddMinutes(120), 5).RemainingMinutes);
    }

    // The full run's line is the normal automatic send's line, price included, on each marketplace the seed can build.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    public async Task FullRunLine_IsTheNormalAutomaticLine_PriceIncluded(string platform)
    {
        var seed = await SeedAsync(platform);
        FullStockReconcileRuns.Plan plan;
        PriceInventoryDraft normal;
        await using (var db = fixture.CreateContext())
        {
            var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seed.Run.Connection.Id);
            plan = await FullStockReconcileRuns.PlanAsync(db, seed.Run.Tenant.Id, connection, CancellationToken.None);
            var variantIds = plan.Units.SelectMany(unit => unit).ToArray();
            var full = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, ResendVariantIds = variantIds, ResendRideAlong = true, ResendPrice = true }, CancellationToken.None);
            // The same offers once their stock is due, built by the normal automatic send.
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, (long?)null));
            normal = (await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true }, CancellationToken.None)).Value!;
            Assert.True(full.Succeeded, full.Error?.Message);
            Assert.Equal(normal.PayloadJson, full.Value!.PayloadJson);
        }
        Assert.Equal(3, plan.Lines.Count);
        Assert.All(normal.Lines, line => Assert.False(line.PriceOmitted));
        Assert.All(plan.Lines, line => Assert.NotNull(line.SalePrice));
    }

    // The nightly price guard: a scheduled run whose plan changes known prices beyond the bound sends every stock and holds
    // every price (stock-only lines), and rings the bell once for the owner's decision.
    [PostgreSqlFact]
    public async Task ScheduledRun_WithTooManyPriceChanges_SendsTheStock_HoldsEveryPrice_AndAsksTheOwner()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentSalePrice, 300m));
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }
        // 500 against 300 is a change of two thirds, above the 30 % bound.
        await SweepAsync();
        await SweepAsync(Start.AddMinutes(2));
        var port = new Scripted().Port("TRENDYOL");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        await using var check = fixture.CreateContext();
        var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((FullStockReconcilePolicy.StockPriceMode, 3, FullStockReconcilePolicy.GuardHeld), (run.PriceMode, run.PriceHeldCount, run.PriceHeldReason));
        var batch = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!.Lines;
        Assert.Equal(3, lines.Count);
        Assert.All(lines, line => Assert.True(line.PriceOmitted && !line.QuantityOmitted));
        var notice = Assert.Single(await check.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToListAsync());
        Assert.Equal(FullStockReconcilePolicy.PriceGuardTitle, notice.Title);
    }

    // A scheduled run sends a first-ever price as any other (owner, 28 Dec 2026): offers whose price the marketplace never confirmed
    // go with it beside the one with a known price; nothing is held and no bell rings.
    [PostgreSqlFact]
    public async Task ScheduledRun_SendsFirstEverPrices_BesideKnownOnes()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentSalePrice, 480m).SetProperty(x => x.LastSentListPrice, 600m));
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }
        await SweepAsync();
        var port = new Scripted().Port("TRENDYOL");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        await using var check = fixture.CreateContext();
        var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((0, null), (run.PriceHeldCount, run.PriceHeldReason));
        var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync)).PayloadJson)!.Lines.ToDictionary(x => x.VariantId);
        Assert.Equal(3, lines.Count);
        Assert.All(lines.Values, line => Assert.False(line.PriceOmitted || line.QuantityOmitted));
        Assert.False(await check.PanelNotifications.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
    }

    // A scheduled start finds a manual run still open: it is skipped and says why; a clean scheduled run rings no bell.
    [PostgreSqlFact]
    public async Task ScheduledRun_SkipsAnOpenRunWithAReason_AndACleanOneRingsNoBell()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        Guid manual;
        await using (var db = fixture.CreateContext())
        {
            manual = Assert.Single((await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None)).Value!.Runs).Id;
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }
        await SweepAsync();
        await using (var check = fixture.CreateContext())
        {
            Assert.Equal(1, await check.FullStockReconcileRuns.CountAsync(x => x.TenantId == seed.Run.Tenant.Id));
            Assert.Equal(FullStockReconcilePolicy.SkippedOpenRunReason, (await check.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id)).LastSkipReason);
        }
        // The next day's slot, with no run open, starts a scheduled run; it finishes cleanly and rings nothing.
        await using (var db = fixture.CreateContext())
        {
            await db.FullStockReconcileRuns.Where(x => x.Id == manual).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Cancelled));
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
        }
        await SweepAsync(Start.AddDays(1).AddMinutes(1));
        Guid scheduled;
        await using (var check = fixture.CreateContext())
        {
            var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.Trigger == FullStockReconcilePolicy.ScheduledTrigger);
            scheduled = run.Id;
            Assert.Null((await check.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id)).LastSkipReason);
        }
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "s-b1");
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s2"))!.ErrorCode);
        await using (var check = fixture.CreateContext())
        {
            Assert.Equal(FullStockReconcilePolicy.Completed, (await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.Id == scheduled)).Status);
            Assert.False(await check.PanelNotifications.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.DoneKey(scheduled)));
        }
    }

    // A connection whose automatic writes are first switched on gets the daily default; a saved schedule is kept.
    [PostgreSqlFact]
    public async Task SwitchingTheWritesOn_GivesTheDailyDefault_OnlyWhereNoneIsSaved()
    {
        var seed = await SeedAsync("PAZARAMA");
        await using (var db = fixture.CreateContext())
        {
            await FullStockReconcileRuns.EnsureDefaultScheduleAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, "PAZARAMA", Start, CancellationToken.None);
            await db.SaveChangesAsync();
            var row = await db.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
            Assert.Equal((FullStockReconcilePolicy.Daily, 1, 55), (row.Frequency, row.Hour, row.Minute));
            await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Frequency, FullStockReconcilePolicy.Off));
        }
        await using (var db = fixture.CreateContext())
        {
            await FullStockReconcileRuns.EnsureDefaultScheduleAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, "PAZARAMA", Start, CancellationToken.None);
            await db.SaveChangesAsync();
            Assert.Equal(FullStockReconcilePolicy.Off, (await db.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id)).Frequency);
        }
    }

    // ---- Review of 2 Dec 2026: PTT AVM per product, prices checked again at send time, no surprise first run ----

    private async Task ConfirmPricesAsync(Seed seed, Guid connectionId, Dictionary<string, decimal?> confirmed)
    {
        await using var db = fixture.CreateContext();
        foreach (var (key, price) in confirmed)
        {
            var barcode = await db.ProductVariants.Where(x => x.Id == seed.Variants[key]).Select(x => x.Barcode).SingleAsync();
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == connectionId && x.VariantId == seed.Variants[key])
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentCode, price == null ? null : barcode).SetProperty(x => x.LastSentSalePrice, price).SetProperty(x => x.LastSentListPrice, price == null ? null : 600m));
        }
    }

    // Card B as a PTT AVM product of its own (the seed links both cards to one model code).
    private async Task SplitPttProductsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceProductLinks.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ProductId == seed.CardB).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalCode, "FSR002"));
        await db.ProductVariants.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ProductId == seed.CardB).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ModelCode, "FSR002"));
    }

    private async Task AddDailyScheduleAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, UpdatedAt = Start });
        await db.SaveChangesAsync();
    }

    private async Task<HashSet<Guid>> BatchVariantsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var payloads = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).Select(x => x.PayloadJson).ToListAsync();
        return payloads.SelectMany(json => JsonSerializer.Deserialize<PriceInventoryJobPayload>(json)!.Lines.Select(line => line.VariantId)).ToHashSet();
    }

    // PTT AVM takes no stock without its price: a product with a first-ever price goes whole beside the one with known prices, no
    // notice.
    [PostgreSqlFact]
    public async Task ScheduledPttAvm_SendsAProductWithAFirstEverPrice()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = null });
        await AddDailyScheduleAsync(seed);
        await SweepAsync();
        var port = new Scripted().Port("PTTAVM");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        var sent = await BatchVariantsAsync(seed);
        Assert.Equal(seed.Variants.Values.Order(), sent.Order());
        await using var check = fixture.CreateContext();
        var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((0, null), (run.PriceHeldCount, run.PriceHeldReason));
        Assert.False(await check.PanelNotifications.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
    }

    // PTT AVM: a product whose known price changes beyond the bound stays out too; the clean product goes.
    [PostgreSqlFact]
    public async Task ScheduledPttAvm_LeavesOutAProductBeyondTheBound_SendsTheCleanOne()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 300m, ["A-M"] = 300m, ["B-S"] = 500m });
        await AddDailyScheduleAsync(seed);
        await SweepAsync();
        var port = new Scripted().Port("PTTAVM");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        Assert.Equal([seed.Variants["B-S"]], (await BatchVariantsAsync(seed)).ToArray());
        await using var check = fixture.CreateContext();
        var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((2, FullStockReconcilePolicy.GuardHeld), (run.PriceHeldCount, run.PriceHeldReason));
    }

    // A price edited while a scheduled run goes is checked at send time: beyond the bound, its price is held (stock only).
    [PostgreSqlFact]
    public async Task ScheduledRun_ChecksPricesAgainAtSendTime()
    {
        var seed = await SeedAsync();
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        await AddDailyScheduleAsync(seed);
        await SweepAsync();
        await using (var db = fixture.CreateContext())
        {
            var run = await db.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
            Assert.Equal(0, run.PriceHeldCount);
            // After the start, the panel price of A-M goes to 900 (80 % up).
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 900m).SetProperty(x => x.ListPrice, 1000m).SetProperty(x => x.PriceVersion, 2L));
        }
        var port = new Scripted().Port("TRENDYOL");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        await using var check = fixture.CreateContext();
        var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync)).PayloadJson)!.Lines.ToDictionary(x => x.VariantId);
        Assert.True(lines[seed.Variants["A-M"]].PriceOmitted && !lines[seed.Variants["A-M"]].QuantityOmitted);
        Assert.False(lines[seed.Variants["B-S"]].PriceOmitted);
        var after = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((1, FullStockReconcilePolicy.GuardHeld), (after.PriceHeldCount, after.PriceHeldReason));
    }

    // FS-4 (scan of 2 Dec 2026): a PTT AVM product the send-time check holds (its price edited beyond the bound after the
    // batch was queued) is counted held once: the run ends complete, never missing it or counting it skipped.
    [PostgreSqlFact]
    public async Task ScheduledPttAvm_AProductHeldAtSendTime_IsCountedHeldOnly()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        await AddDailyScheduleAsync(seed);
        await SweepAsync();
        var port = new Scripted().Port("PTTAVM");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 900m).SetProperty(x => x.ListPrice, 1000m).SetProperty(x => x.PriceVersion, 2L));

        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1"))!.Kind);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s2");

        await using var check = fixture.CreateContext();
        var run = await check.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((FullStockReconcilePolicy.Completed, 1, FullStockReconcilePolicy.GuardHeld, 0, 0), (run.Status, run.PriceHeldCount, run.PriceHeldReason, run.MissingCount, run.SkippedCount));
    }

    // The list price goes by the same rule: sale prices known and unchanged, a list price that changes beyond the bound
    // is held at send time, stock only; one never confirmed has nothing to be compared with and goes.
    [PostgreSqlFact]
    public async Task ScheduledRun_HoldsAListPriceBeyondTheBound_AndSendsOneNeverConfirmed()
    {
        var seed = await SeedAsync();
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        await using (var db = fixture.CreateContext())
        {
            // A-M: Trendyol last confirmed a list price of 300 (the panel's is 600, 100 % up); B-S: no list price confirmed.
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentListPrice, 300m));
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentListPrice, (decimal?)null));
        }
        await AddDailyScheduleAsync(seed);
        await SweepAsync();
        var port = new Scripted().Port("TRENDYOL");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        await using var check = fixture.CreateContext();
        var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync)).PayloadJson)!.Lines.ToDictionary(x => x.VariantId);
        Assert.True(lines[seed.Variants["A-M"]].PriceOmitted);
        Assert.False(lines[seed.Variants["A-S"]].PriceOmitted || lines[seed.Variants["B-S"]].PriceOmitted);
        Assert.All(lines.Values, line => Assert.False(line.QuantityOmitted));
    }

    // The guard's notice rings once for an unchanged held set, not every night; a changed set rings again.
    [PostgreSqlFact]
    public async Task GuardNotice_RingsOncePerUnchangedHeldSet()
    {
        var seed = await SeedAsync();
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 300m, ["A-M"] = 300m, ["B-S"] = 500m });
        await AddDailyScheduleAsync(seed);
        async Task OfferStatusAsync(string key, string status)
        {
            await using var db = fixture.CreateContext();
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants[key]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status));
        }
        async Task NightAsync(int day)
        {
            await using (var db = fixture.CreateContext())
            {
                await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
                await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
            }
            await SweepAsync(Start.AddDays(day).AddMinutes(1));
        }
        async Task<int> NoticesAsync()
        {
            await using var check = fixture.CreateContext();
            return await check.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":price-guard:"));
        }
        await OfferStatusAsync("B-S", "PASSIVE");
        await NightAsync(0);
        await NightAsync(1);
        Assert.Equal(1, await NoticesAsync());
        // A new offer joins the held set: the next night rings again.
        await OfferStatusAsync("B-S", "ACTIVE");
        await NightAsync(2);
        Assert.Equal(2, await NoticesAsync());
        // One leaves it: a changed set too.
        await OfferStatusAsync("A-S", "PASSIVE");
        await NightAsync(3);
        Assert.Equal(3, await NoticesAsync());
    }

    // No surprise first run: a default given within the slot's grace (writes switched on at 02:30 for the 01:55 slot) does
    // not start tonight; the next day's slot does.
    [PostgreSqlFact]
    public async Task DefaultSchedule_GivenAfterTodaysSlot_FirstRunsAtTheNextSlot()
    {
        var seed = await SeedAsync("PAZARAMA");
        var at = new DateTimeOffset(2030, 1, 1, 23, 30, 0, TimeSpan.Zero); // 02:30 Istanbul, 2 Jan
        await using (var db = fixture.CreateContext())
        {
            await FullStockReconcileRuns.EnsureDefaultScheduleAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, "PAZARAMA", at, CancellationToken.None);
            await db.SaveChangesAsync();
        }
        await SweepAsync(at.AddMinutes(1));
        await using (var check = fixture.CreateContext())
            Assert.False(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
        await SweepAsync(new DateTimeOffset(2030, 1, 2, 22, 56, 0, TimeSpan.Zero)); // 01:56 Istanbul, 3 Jan
        await using (var check = fixture.CreateContext())
            Assert.True(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.Trigger == FullStockReconcilePolicy.ScheduledTrigger));
    }

    // The same when the owner switches a schedule on after today's slot (minute included): never that slot.
    [PostgreSqlFact]
    public async Task SwitchingOnAfterTodaysSlot_NeverFiresThatSlot()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            // Start is 12:00 Istanbul; the slot 11:40 passed twenty minutes ago.
            var saved = await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1, 40), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }
        await SweepAsync();
        await using var check = fixture.CreateContext();
        Assert.False(await check.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
    }

    // ---- Live finding of 2 Dec 2026: a dead batch is never skipped ----

    private async Task<IntegrationJob> OnlyBatchAsync(Seed seed, string? keyEnd = null)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && (keyEnd == null || x.JobDedupKey.EndsWith(keyEnd)) && !x.JobDedupKey.Contains(":retired:"));
    }

    // A batch that died after its retries without a result: the run pauses on the SAME batch (cursor and counts back at its
    // start, nothing skipped), and Devam Et sends that batch again under a new job.
    [PostgreSqlFact]
    public async Task DeadBatch_PausesOnTheSameBatch_AndDevamEtSendsItAgain()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var dead = await OnlyBatchAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == dead.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_OUTCOME_UNKNOWN").SetProperty(x => x.LastErrorSummary, "Fiyat-stok çağrısının sonucu kesinleşmedi."));
        Assert.Equal("FULL_STOCK_RECONCILE_PAUSED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        var paused = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Paused, 0, 0, 0, 0, (Guid?)null), (paused.Status, paused.Cursor, paused.ProcessedCount, paused.SentCount, paused.SkippedCount, paused.CurrentJobId));
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3"))!.ErrorCode);
        var again = await OnlyBatchAsync(seed, ":batch:0");
        Assert.NotEqual(dead.Id, again.Id);
        Assert.Equal(seed.Variants["A-S"], Assert.Single(JsonSerializer.Deserialize<PriceInventoryJobPayload>(again.PayloadJson)!.Lines).VariantId);
        Assert.Equal((1, 1, 0), ((await RunRowAsync(runId)).Cursor, (await RunRowAsync(runId)).ProcessedCount, (await RunRowAsync(runId)).SkippedCount));
    }

    // FS-1 (scan of 2 Dec 2026), the whole pipeline on Trendyol: Trendyol confirmed 3; a reconcile sends 4 and waits for its
    // answer; the stock goes back to 3 and the dispatch settles that without a request (3 is the confirmed value); the late
    // answer of the 4 arrives. The next reconcile scan must send the 3, not take the settled mark as sent.
    [PostgreSqlFact]
    public async Task Trendyol_AStaleAnswerAfterASettledEqualStock_IsCorrectedByTheNextScan()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var answer = port.Answers["products.GetOperation"];
        var answered = false;
        port.Answers["products.GetOperation"] = args => answered ? answer(args) : AdapterResult<RemoteOperationStatus>.Success(new((string)args[0]!, "IN_PROGRESS", []));
        var variant = seed.Variants["B-S"];
        async Task SetStockAsync(decimal available, long projection)
        {
            await using var db = fixture.CreateContext();
            await db.InventoryItems.Where(x => x.VariantId == variant && x.LocationCode == "MAIN").ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Available, available).SetProperty(x => x.OnHand, available).SetProperty(x => x.ProjectionVersion, projection));
        }
        await using (var db = fixture.CreateContext())
        {
            var barcode = await db.ProductVariants.Where(x => x.Id == variant).Select(x => x.Barcode).SingleAsync();
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Run.Connection.Id && x.VariantId == variant)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentCode, barcode).SetProperty(x => x.LastSentQuantity, 3m).SetProperty(x => x.LastSentSalePrice, 500m).SetProperty(x => x.LastSentListPrice, 600m));
        }
        async Task<List<PriceInventoryPushLine>> LinesOfVariantAsync()
        {
            await using var db = fixture.CreateContext();
            var payloads = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => x.PayloadJson).ToListAsync();
            return payloads.SelectMany(json => JsonSerializer.Deserialize<PriceInventoryJobPayload>(json)!.Lines).Where(line => line.VariantId == variant).ToList();
        }

        await SetStockAsync(4m, 5);
        await AddRegularRoundAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "scan-1");
        Assert.Equal(4m, Assert.Single(await LinesOfVariantAsync()).Quantity);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "send-4");
        await SetStockAsync(3m, 6);
        Assert.True((await seed.Run.RunAsync("dispatch", MarketplaceJobTypes.StockProjectionDispatch, port, JsonSerializer.Serialize(new { variantId = variant }))).Succeeded);
        Assert.Single(await LinesOfVariantAsync());
        answered = true;
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "answer-4");

        await AddRegularRoundAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "scan-2");

        var lines = await LinesOfVariantAsync();
        Assert.Equal(2, lines.Count);
        Assert.Equal(3m, lines[1].Quantity);
        Assert.False(lines[1].QuantityOmitted);
    }

    // CV-2 (scan of 2 Dec 2026): the last attempt of a batch ends unclear. Its lines are logged as unknown (before, the dead
    // job left no row at all), and the run still pauses on the same batch so Devam Et sends it again.
    [PostgreSqlFact]
    public async Task ALastUnclearAttempt_LogsItsLinesUnknown_AndThePauseKeepsTheBatch()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        port.Answers["inventory.Push"] = _ => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.TransientNetwork, "TRENDYOL_NETWORK_ERROR", "Bağlantı koptu.", null, null, null));
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var batch = await OnlyBatchAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AttemptCount, x => x.MaxAttempts));

        Assert.Equal("PRICE_INVENTORY_OUTCOME_UNKNOWN", (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1"))!.ErrorCode);
        await using (var db = fixture.CreateContext())
        {
            var rows = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobId == batch.Id).ToListAsync();
            Assert.NotEmpty(rows);
            Assert.All(rows, row => Assert.Equal((PriceStockSendResults.Unknown, "PRICE_INVENTORY_OUTCOME_UNKNOWN"), (row.Result, row.ErrorCode)));
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead));
        }
        Assert.Equal("FULL_STOCK_RECONCILE_PAUSED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        var paused = await RunRowAsync(runId);
        Assert.Equal((0, 0, (Guid?)null), (paused.Cursor, paused.SentCount, paused.CurrentJobId));
    }

    // Review of CV-2: the unclear last attempt's unknown rows are replaced, not doubled: by the same answer again (one row
    // per line), and by the send that follows when the attempt was given back (a worker stopped): its own rows only.
    [PostgreSqlFact]
    public async Task UnknownRowsOfAnUnclearLastAttempt_AreReplacedByTheNextSend()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var send = port.Answers["inventory.Push"];
        port.Answers["inventory.Push"] = _ => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.TransientNetwork, "TRENDYOL_NETWORK_ERROR", "Bağlantı koptu.", null, null, null));
        await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var batch = await OnlyBatchAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AttemptCount, x => x.MaxAttempts));
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!.Lines.Count;
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(lines, await db.PriceStockSendLogs.CountAsync(x => x.JobId == batch.Id && x.Result == PriceStockSendResults.Unknown));
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AttemptCount, 0).SetProperty(x => x.Status, JobStatus.RetryScheduled));
        }
        port.Answers["inventory.Push"] = send;

        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b2");

        await using var check = fixture.CreateContext();
        var rows = await check.PriceStockSendLogs.AsNoTracking().Where(x => x.JobId == batch.Id).ToListAsync();
        Assert.Equal(lines, rows.Count);
        Assert.DoesNotContain(rows, row => row.Result == PriceStockSendResults.Unknown);
    }

    // FS-2 (scan of 2 Dec 2026): the dead batch left its send record open (an unclear answer). After Devam Et the same batch
    // is built again from the same cursor; Durdur must still withdraw it before anything goes out.
    [PostgreSqlFact]
    public async Task ABatchBuiltAgainAfterADeadOne_IsWithdrawnByDurdur()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var dead = await OnlyBatchAsync(seed);
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.Id == dead.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_OUTCOME_UNKNOWN"));
            db.ExternalEffectRecords.Add(new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, EffectType = MarketplaceJobTypes.PriceInventorySync, IdempotencyKey = dead.EffectIdempotencyKey, CreatedAt = Start });
            await db.SaveChangesAsync();
        }
        Assert.Equal("FULL_STOCK_RECONCILE_PAUSED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2"))!.ErrorCode);
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3"))!.ErrorCode);
        var again = await OnlyBatchAsync(seed, ":batch:0");

        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);

        await using var check = fixture.CreateContext();
        var withdrawn = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == again.Id);
        Assert.Equal((JobStatus.Cancelled, FullStockReconcilePolicy.BatchWithdrawnCode), (withdrawn.Status, withdrawn.LastErrorCode));
        Assert.Equal((0, (Guid?)null), ((await RunRowAsync(runId)).Cursor, (await RunRowAsync(runId)).CurrentJobId));
    }

    // FS-2: a batch that reaches its SUBMIT while its run is not running (stopped, ended) sends nothing and its units return.
    [PostgreSqlFact]
    public async Task ABatchOfAStoppedRun_SendsNothingAtItsSubmit()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Paused));

        var result = await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");

        Assert.Equal(FullStockReconcilePolicy.BatchWithdrawnCode, result!.ErrorCode);
        Assert.Empty(script.Pushes);
        Assert.Equal((0, (Guid?)null), ((await RunRowAsync(runId)).Cursor, (await RunRowAsync(runId)).CurrentJobId));
    }

    // Review of FS-2: a batch of a cancelled (ended) run sends nothing either, but the run's counts stay as its cancel
    // notice gave them; only a paused run takes the units back for Devam Et.
    [PostgreSqlFact]
    public async Task ABatchOfACancelledRun_SendsNothing_AndLeavesTheRunsCounts()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var before = await RunRowAsync(runId);
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Cancelled));

        Assert.Equal(FullStockReconcilePolicy.BatchWithdrawnCode, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1"))!.ErrorCode);

        Assert.Empty(script.Pushes);
        var after = await RunRowAsync(runId);
        Assert.Equal((before.Cursor, before.ProcessedCount, before.SentCount), (after.Cursor, after.ProcessedCount, after.SentCount));
    }

    // A run of the version before this fix that moved past a dead batch (the live Hepsiburada run: batch 0 dead, Devam Et
    // counted it skipped and went on) ends "Eksik Bitti" with the dead batch's offers; Eksikleri Gönder sends exactly those.
    [PostgreSqlFact]
    public async Task OldRunPastADeadBatch_EndsIncomplete_AndSendMissingSendsExactlyItsOffers()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        var dead = await OnlyBatchAsync(seed);
        await using (var db = fixture.CreateContext())
        {
            // As the old version left it: batch 0 dead without a result, counted skipped, cursor past it, stock-only run.
            await db.IntegrationJobs.Where(x => x.Id == dead.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead));
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CurrentJobId, (Guid?)null).SetProperty(x => x.CurrentJobLines, 0)
                .SetProperty(x => x.SentCount, 0).SetProperty(x => x.SkippedCount, 1).SetProperty(x => x.PriceMode, FullStockReconcilePolicy.StockOnlyMode));
        }
        for (var round = 2; round <= 3; round++)
        {
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"r{round}"))!.ErrorCode);
            await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, $"b{round}");
        }
        Assert.Equal("FULL_STOCK_RECONCILE_INCOMPLETE", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        var ended = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 1, 0, 2), (ended.Status, ended.MissingCount, ended.SkippedCount, ended.AppliedCount));
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None);
            Assert.True(recovery.Succeeded, recovery.Error?.Message);
            recoveryId = recovery.Value!.Id;
            Assert.Equal((1, FullStockReconcilePolicy.StockOnlyMode), (recovery.Value.Planned, recovery.Value.PriceMode));
            Assert.Equal(409, (await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None)).Error!.Status);
        }
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "m1"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "mb1");
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "m2"))!.ErrorCode);
        Assert.Contains((await check()).Barcode!, script.Pushes[^1], StringComparison.Ordinal);
        Assert.Equal(FullStockReconcilePolicy.Completed, (await RunRowAsync(recoveryId)).Status);
        Assert.Equal(recoveryId, (await RunRowAsync(runId)).RecoveryRunId);

        async Task<ProductVariant> check()
        {
            await using var db = fixture.CreateContext();
            return await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == seed.Variants["A-S"]);
        }
    }

    // The live Hepsiburada run as it stands (2 Dec 07:37 UTC): PAUSED, both of its batches dead without a result, counted as
    // skipped and the cursor past them. Devam Et goes on; the run ends Eksik Bitti with both batches' offers and the skipped
    // count corrected; Eksikleri Gönder sends exactly those.
    [PostgreSqlFact]
    public async Task PausedOldRunPastTwoDeadBatches_ResumesEndsIncomplete_AndSendMissingSendsBoth()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        var dead = new List<Guid>();
        for (var round = 1; round <= 2; round++)
        {
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"r{round}"))!.ErrorCode);
            var batch = await OnlyBatchAsync(seed, $":batch:{round - 1}");
            dead.Add(batch.Id);
            await using var db = fixture.CreateContext();
            // As the old version left each one: dead without a result, counted skipped, the cursor kept.
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead));
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CurrentJobId, (Guid?)null).SetProperty(x => x.CurrentJobLines, 0)
                .SetProperty(x => x.SentCount, 0).SetProperty(x => x.SkippedCount, round).SetProperty(x => x.PriceMode, FullStockReconcilePolicy.StockOnlyMode));
        }
        await using (var db = fixture.CreateContext())
        {
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Paused).SetProperty(x => x.PauseReason, "Parti pazaryerine gönderilemedi."));
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.StockReconciliation && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
            Assert.True((await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        }
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b3");
        Assert.Equal("FULL_STOCK_RECONCILE_INCOMPLETE", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        var ended = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 2, 0, 1), (ended.Status, ended.MissingCount, ended.SkippedCount, ended.AppliedCount));
        await using (var db = fixture.CreateContext())
        {
            var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None);
            Assert.True(recovery.Succeeded, recovery.Error?.Message);
            Assert.Equal(2, recovery.Value!.Planned);
        }
    }

    // ---- Review of 2 Dec 2026: Eksikleri Gönder keeps a scheduled run's price rules; missing from the plan and the send log ----

    // A scheduled stock-and-price run whose guard held every price (A-S and B-S change beyond the bound) and whose batch died; the
    // run moved past it (as an older version did) and ends Eksik Bitti. deleteJobs: the dead job removed by the retention before the
    // end. older: a run of before 28 Dec 2026, which held two first-ever prices.
    private async Task<(Seed Seed, Guid RunId)> IncompleteScheduledRunAsync(bool deleteJobs = false, bool older = false)
    {
        var seed = await SeedAsync();
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = older ? null : 300m, ["A-M"] = 500m, ["B-S"] = older ? null : 300m });
        await AddDailyScheduleAsync(seed);
        await SweepAsync();
        var port = new Scripted().Port("TRENDYOL");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "s1"))!.ErrorCode);
        Guid runId;
        await using (var db = fixture.CreateContext())
        {
            var run = await db.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
            runId = run.Id;
            if (older)
                await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PriceHeldCount, 2).SetProperty(x => x.PriceHeldReason, FullStockReconcilePolicy.FirstPriceHeld)
                    .SetProperty(x => x.PriceHeldJson, JsonSerializer.Serialize(new[] { seed.Variants["A-S"], seed.Variants["B-S"] })));
            else Assert.Equal((3, FullStockReconcilePolicy.GuardHeld), (run.PriceHeldCount, run.PriceHeldReason));
            var batch = await db.IntegrationJobs.SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
            await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead));
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CurrentJobId, (Guid?)null).SetProperty(x => x.CurrentJobLines, 0).SetProperty(x => x.SentCount, 0).SetProperty(x => x.SkippedCount, 3));
            if (deleteJobs) await db.IntegrationJobs.Where(x => x.Id == batch.Id).ExecuteDeleteAsync();
        }
        Assert.Equal("FULL_STOCK_RECONCILE_INCOMPLETE", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 3), ((await RunRowAsync(runId)).Status, (await RunRowAsync(runId)).MissingCount));
        return (seed, runId);
    }

    private async Task<Dictionary<Guid, PriceInventoryPushLine>> RecoveryLinesAsync(Seed seed, Guid recoveryId)
    {
        var port = new Scripted().Port("TRENDYOL");
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "m1"))!.ErrorCode);
        await using var db = fixture.CreateContext();
        var key = FullStockReconcilePolicy.BatchDedupKey(recoveryId, 0);
        return JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.JobDedupKey == key)).PayloadJson)!.Lines.ToDictionary(x => x.VariantId);
    }

    // Eksikleri Gönder of a scheduled run: the summary first, and the prices held in it stay held (stock only) unless the owner
    // sends them too.
    [PostgreSqlFact]
    public async Task SendMissing_OfAScheduledRun_ShowsTheSummary_AndKeepsItsHeldPrices()
    {
        var (seed, runId) = await IncompleteScheduledRunAsync();
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            var preview = (await Service(db).MissingPreviewAsync(seed.Run.Tenant.Id, runId, CancellationToken.None)).Value!;
            Assert.Equal((3, true, 3), (preview.Preview.ToSend, preview.ScheduledOrigin, preview.HeldPrices));
            var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(SendHeldPrices: false), "test", CancellationToken.None);
            Assert.True(recovery.Succeeded, recovery.Error?.Message);
            recoveryId = recovery.Value!.Id;
            Assert.Equal((3, FullStockReconcilePolicy.GuardHeld), (recovery.Value.PriceHeld, recovery.Value.PriceHeldReason));
        }
        var lines = await RecoveryLinesAsync(seed, recoveryId);
        Assert.All(lines.Values, line => Assert.Equal((true, false), (line.PriceOmitted, line.QuantityOmitted)));
    }

    // A run of an older version held its first-ever prices: their recovery sends them, nothing of it waits for a word.
    [PostgreSqlFact]
    public async Task SendMissing_OfAnOlderRunThatHeldFirstEverPrices_SendsThem()
    {
        var (seed, runId) = await IncompleteScheduledRunAsync(older: true);
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(0, (await Service(db).MissingPreviewAsync(seed.Run.Tenant.Id, runId, CancellationToken.None)).Value!.HeldPrices);
            var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(SendHeldPrices: false), "test", CancellationToken.None);
            Assert.True(recovery.Succeeded, recovery.Error?.Message);
            recoveryId = recovery.Value!.Id;
            Assert.Equal((0, null), (recovery.Value.PriceHeld, recovery.Value.PriceHeldReason));
        }
        Assert.All((await RecoveryLinesAsync(seed, recoveryId)).Values, line => Assert.False(line.PriceOmitted || line.QuantityOmitted));
    }

    // The owner confirms the held prices in the summary: they go with the stock.
    [PostgreSqlFact]
    public async Task SendMissing_ConfirmedHeldPrices_GoWithTheStock()
    {
        var (seed, runId) = await IncompleteScheduledRunAsync();
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(SendHeldPrices: true), "test", CancellationToken.None);
            Assert.True(recovery.Succeeded, recovery.Error?.Message);
            recoveryId = recovery.Value!.Id;
            Assert.Equal((0, FullStockReconcilePolicy.ManualTrigger), (recovery.Value.PriceHeld, recovery.Value.Trigger));
        }
        var lines = await RecoveryLinesAsync(seed, recoveryId);
        Assert.All(lines.Values, line => Assert.False(line.PriceOmitted));
    }

    // The missing offers come from the run's plan and its send log: the dead job removed by the retention loses none.
    [PostgreSqlFact]
    public async Task Missing_CountsFromThePlanAndTheSendLog_EvenWhenTheDeadJobIsGone()
    {
        var (_, runId) = await IncompleteScheduledRunAsync(deleteJobs: true);
        Assert.Equal(3, (await RunRowAsync(runId)).MissingCount);
    }

    // ---- Live finding of 2 Dec 2026 (Hepsiburada): a refused line is still missing ----

    // A run whose first offer is applied and the other two refused: it ends Eksik Bitti with the two refused (only a
    // successful result counts as sent).
    private async Task<(Seed Seed, Scripted Script, GoldenMarketplace Port, Guid RunId)> RunWithRefusalsAsync()
    {
        var seed = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartOneByOneAsync(seed);
        for (var round = 1; round <= 3; round++)
        {
            script.RefuseAll = round > 1;
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"r{round}"))!.ErrorCode);
            await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, $"b{round}");
        }
        Assert.Equal("FULL_STOCK_RECONCILE_INCOMPLETE", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        var ended = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 2, 1, 2), (ended.Status, ended.MissingCount, ended.AppliedCount, ended.RejectedCount));
        return (seed, script, port, runId);
    }

    private async Task<HashSet<Guid>> PlannedOfAsync(Guid runId)
    {
        var run = await RunRowAsync(runId);
        return FullStockReconcileRuns.Units(run).SelectMany(unit => unit).ToHashSet();
    }

    // The refused offers go into Eksikleri Gönder (the applied one does not); the summary names them and their last code.
    [PostgreSqlFact]
    public async Task SendMissing_TakesTheRefusedOffers_NotTheApplied_AndShowsTheirLastRefusal()
    {
        var (seed, _, _, runId) = await RunWithRefusalsAsync();
        await using var db = fixture.CreateContext();
        var preview = (await Service(db).MissingPreviewAsync(seed.Run.Tenant.Id, runId, CancellationToken.None)).Value!;
        Assert.Equal((2, 2), (preview.Preview.ToSend, preview.PreviouslyRefused));
        Assert.Equal(2, Assert.Single(preview.Refusals!).Count);
        var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None);
        Assert.True(recovery.Succeeded, recovery.Error?.Message);
        Assert.Equal(new[] { seed.Variants["A-M"], seed.Variants["B-S"] }.Order(), (await PlannedOfAsync(recovery.Value!.Id)).Order());
    }

    // No double sending: while the recovery runs the button is refused; once it has sent everything, nothing is missing.
    [PostgreSqlFact]
    public async Task SendMissing_Twice_SendsNothingTwice()
    {
        var (seed, script, port, runId) = await RunWithRefusalsAsync();
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            recoveryId = (await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None)).Value!.Id;
            Assert.Equal(409, (await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None)).Error!.Status);
        }
        script.RefuseAll = false;
        for (var round = 1; round <= 2; round++)
        {
            Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"m{round}"))!.ErrorCode);
            await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, $"mb{round}");
        }
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "mend"))!.ErrorCode);
        Assert.Equal(FullStockReconcilePolicy.Completed, (await RunRowAsync(recoveryId)).Status);
        await using (var db = fixture.CreateContext())
            Assert.Equal(422, (await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None)).Error!.Status);
    }

    // The live case: the first run's recovery took only some of its missing offers (the version before this counted refused
    // ones as sent). When that recovery ends, the first run's refused offers are still missing: it ends Eksik Bitti too and
    // its own Eksikleri Gönder takes them.
    [PostgreSqlFact]
    public async Task RecoveryOfARecovery_StillCoversTheFirstRunsRefusedOffers()
    {
        var (seed, script, port, runId) = await RunWithRefusalsAsync();
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            recoveryId = (await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None)).Value!.Id;
            // As the earlier version planned it: the recovery holds only one of the two missing offers.
            var units = JsonSerializer.Serialize(new[] { new[] { seed.Variants["A-M"] } });
            await db.FullStockReconcileRuns.Where(x => x.Id == recoveryId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PlannedJson, units).SetProperty(x => x.UnitCount, 1).SetProperty(x => x.PlannedCount, 1));
        }
        script.RefuseAll = false;
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "m1"))!.ErrorCode);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "mb1");
        Assert.Equal("FULL_STOCK_RECONCILE_INCOMPLETE", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "mend"))!.ErrorCode);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 1), ((await RunRowAsync(recoveryId)).Status, (await RunRowAsync(recoveryId)).MissingCount));
        await using (var db = fixture.CreateContext())
        {
            var next = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, recoveryId, new(), "test", CancellationToken.None);
            Assert.True(next.Succeeded, next.Error?.Message);
            Assert.Equal([seed.Variants["B-S"]], (await PlannedOfAsync(next.Value!.Id)).ToArray());
        }
    }

    // The live Hepsiburada case after 12:09 UTC: the recovery ended COMPLETED under the earlier version while the first run
    // still has refused offers. The panel shows the recovery; it shows them missing and its Eksikleri Gönder takes them.
    [PostgreSqlFact]
    public async Task CompletedRecovery_WithTheFirstRunStillMissing_ShowsAndSendsThem()
    {
        var (seed, script, port, runId) = await RunWithRefusalsAsync();
        Guid recoveryId;
        await using (var db = fixture.CreateContext())
        {
            recoveryId = (await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None)).Value!.Id;
            var units = JsonSerializer.Serialize(new[] { new[] { seed.Variants["A-M"] } });
            await db.FullStockReconcileRuns.Where(x => x.Id == recoveryId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PlannedJson, units).SetProperty(x => x.UnitCount, 1).SetProperty(x => x.PlannedCount, 1));
        }
        script.RefuseAll = false;
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "m1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "mb1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "mend");
        await using (var db = fixture.CreateContext())
        {
            // As the earlier version ended it: COMPLETED, nothing missing.
            await db.FullStockReconcileRuns.Where(x => x.Id == recoveryId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed).SetProperty(x => x.MissingCount, 0).SetProperty(x => x.CreatedAt, Start.AddMinutes(5)));
            var shown = Assert.Single((await Service(db).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).Run!;
            Assert.Equal((recoveryId, FullStockReconcilePolicy.Completed, 1), (shown.Id, shown.Status, shown.Missing));
            Assert.Equal(1, (await Service(db).MissingPreviewAsync(seed.Run.Tenant.Id, recoveryId, CancellationToken.None)).Value!.Preview.ToSend);
            var next = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, recoveryId, new(), "test", CancellationToken.None);
            Assert.True(next.Succeeded, next.Error?.Message);
            Assert.Equal([seed.Variants["B-S"]], (await PlannedOfAsync(next.Value!.Id)).ToArray());
        }
    }
}
