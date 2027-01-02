using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The safety net for splitting PriceStockService.FullStockChainAsync (15 Dec 2026): a run's rounds walked one by one, each
// round's and batch's result and marketplace calls pinned, and every row of the tenant at the end, byte for byte. The stories
// cover what the assertion tests above check one number at a time: a whole run with its in-flight, paced and yielding rounds;
// a refused batch that pauses the run and Devam Et; a cancelled, a dead and an unclear batch; a run that is not running and a
// connection whose writes went off; batches the composer leaves empty (refused offers recorded, five in one round); a
// scheduled PTT AVM run whose send-time check holds every product. The goldens were written by the code before the split.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private static readonly string[] ChainStoryNames =
    [
        "full-run", "refused-pause-resume", "cancelled-batch", "dead-batch", "unclear-batch", "not-running-and-writes-off", "empty-batches", "pttavm-guard-holds-all"
    ];

    public static TheoryData<string> ChainStories => new(ChainStoryNames);

    [PostgreSqlTheory]
    [MemberData(nameof(ChainStories))]
    public async Task ChainGolden_AStoryRunsItsRoundsTheSameWay(string story)
    {
        using var culture = JobGolden.InvariantCulture();
        var seed = await (story switch
        {
            "full-run" => ChainFullRunAsync(),
            "refused-pause-resume" => ChainRefusedAsync(),
            "cancelled-batch" => ChainBatchEndedAsync(JobStatus.Cancelled, null, null),
            "dead-batch" => ChainBatchEndedAsync(JobStatus.Dead, "PRICE_INVENTORY_PUSH_FAILED", "Pazaryeri isteği reddetti."),
            "unclear-batch" => ChainBatchEndedAsync(JobStatus.Dead, "PRICE_INVENTORY_OUTCOME_UNKNOWN", "Fiyat-stok çağrısının sonucu kesinleşmedi; aynı değerler yeniden gönderilecek. Pazaryeri cevabı: NETWORK_TIMEOUT (HTTP yok) golden: NETWORK_TIMEOUT", sendFirst: true),
            "not-running-and-writes-off" => ChainNotRunningAsync(),
            "empty-batches" => ChainEmptyBatchesAsync(),
            "pttavm-guard-holds-all" => ChainPttGuardAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(story), story, null)
        });
        await NameChainRowsAsync(seed);
        await using var check = fixture.CreateContext();
        await HostMarker.ForgetAsync(check, seed.Run.Tenant.Id);
        JobGolden.Matches($"FullStockChain/{story}.golden.json", new { seed.Run.Runs, Tables = await JobGolden.TablesAsync(check, seed.Run.Tenant.Id, seed.Run.Known) }, seed.Run.Known);
    }

    private async Task<Guid> StartChainRunAsync(Seed seed, int? batchSize = null)
    {
        await using var db = fixture.CreateContext();
        var started = await Service(db, batchSize, seed.Run.Connection.PlatformCode).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id]), "golden-chain", "test", CancellationToken.None);
        Assert.True(started.Succeeded, started.Error?.Message);
        return Assert.Single(started.Value!.Runs).Id;
    }

    private async Task ResumeChainRunAsync(Seed seed, Guid runId)
    {
        await using var db = fixture.CreateContext();
        Assert.True((await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
    }

    private async Task EditChainAsync(Func<AppDbContext, Task> change)
    {
        await using var db = fixture.CreateContext();
        await change(db);
    }

    // Three more never-sent offers of card B (seeded ids), marked current like the others.
    private async Task AddChainVariantsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        foreach (var size in new[] { "M", "L", "XL" })
        {
            var barcode = $"8697999{size.Length}{size[0] % 10}";
            var variant = new ProductVariant { Id = seed.Run.NewId(), TenantId = seed.Run.Tenant.Id, ProductId = seed.CardB, Sku = $"{Model}-B{size}", SkuNormalized = $"{Model}-B{size}", Barcode = barcode, BarcodeNormalized = barcode, ModelCode = Model, OptionSignature = $"Renk=RenkB|Beden={size}", CreatedAt = Start, UpdatedAt = Start };
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = seed.Run.NewId(), TenantId = seed.Run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 1, Available = 1, ProjectionVersion = 4 });
            db.ChannelOffers.Add(new ChannelOffer { Id = seed.Run.NewId(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastStockProjectionVersion = 4 });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = seed.Run.NewId(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = variant.Sku, Version = 1 });
        }
        await db.SaveChangesAsync();
        await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, seed.Run.Connection.PlatformCode, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    // One by one: queued, still in flight, paced, yielding to a due order read, then on to the end.
    private async Task<Seed> ChainFullRunAsync()
    {
        var seed = await SeedAsync();
        // Ten minutes between batches, so the round right after a batch keeps its gap.
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:MinGapSeconds:TRENDYOL"] = "600";
        var port = new Scripted().Port("TRENDYOL");
        await StartChainRunAsync(seed, batchSize: 1);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2-in-flight");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3-paced");
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var orderRead = seed.Run.NewId();
        await EditChainAsync(async db =>
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = orderRead, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.OrderSync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = "scheduled:orders:golden-chain", EffectIdempotencyKey = "e-golden-chain-orders", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        });
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r4-yields");
        await EditChainAsync(async db => await db.IntegrationJobs.Where(x => x.Id == orderRead).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded)));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r5");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b2");
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r6");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b3");
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r7-end");
        return seed;
    }

    // Every line refused: the run pauses with its notice; Devam Et with the marketplace taking them ends it incomplete.
    private async Task<Seed> ChainRefusedAsync()
    {
        var seed = await SeedAsync();
        await AddChainVariantsAsync(seed);
        var script = new Scripted { RefuseAll = true };
        var port = script.Port("TRENDYOL");
        var runId = await StartChainRunAsync(seed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2-paused");
        await ResumeChainRunAsync(seed, runId);
        script.RefuseAll = false;
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3-end");
        return seed;
    }

    // The batch ended without being run to its end (cancelled from the job list, dead after its retries, or dead after an unclear
    // last attempt whose lines were logged unknown); the next round cancels or pauses the run, and Devam Et sends the batch again.
    private async Task<Seed> ChainBatchEndedAsync(JobStatus status, string? code, string? summary, bool sendFirst = false)
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartChainRunAsync(seed, batchSize: 1);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        if (sendFirst)
            await EditChainAsync(async db =>
            {
                var batch = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).Select(x => new { x.Id, x.PayloadJson }).SingleAsync();
                var line = System.Text.Json.JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!.Lines.Single();
                db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = seed.Run.NewId(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, PlatformCode = seed.Run.Connection.PlatformCode, JobId = batch.Id, VariantId = line.VariantId, OfferId = line.OfferId, Barcode = line.Barcode, Currency = "TRY", Result = PriceStockSendResults.Unknown, ErrorCode = PriceStockService.OutcomeUnknownCode, Trigger = PriceStockSendTriggers.FullReconcile, CreatedAt = Start });
                await db.SaveChangesAsync();
            });
        await EditChainAsync(async db => await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.LastErrorCode, code).SetProperty(x => x.LastErrorSummary, summary)));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2-batch-ended");
        if (status != JobStatus.Cancelled)
        {
            await ResumeChainRunAsync(seed, runId);
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3-after-resume");
        }
        return seed;
    }

    // A round of a run that is not running sends nothing; a connection whose writes went off cancels the run.
    private async Task<Seed> ChainNotRunningAsync()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartChainRunAsync(seed, batchSize: 1);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        await EditChainAsync(async db => await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Paused)));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2-not-running");
        await EditChainAsync(async db =>
        {
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Running));
            await db.PlatformConnections.Where(x => x.Id == seed.Run.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, "{\"ExternalWritesEnabled\":false}"));
            db.IntegrationJobs.Add(new IntegrationJob { Id = seed.Run.NewId(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.StockReconciliation, PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { connectionId = seed.Run.Connection.Id, fullStockRunId = runId }), PayloadVersion = 1, PayloadHash = "h", JobDedupKey = FullStockReconcilePolicy.RoundDedupKey(runId), EffectIdempotencyKey = "e-golden-chain-round", Status = JobStatus.Pending, AvailableAt = Start, CorrelationId = "t", CreatedAt = Start.AddHours(2), Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        });
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r3-writes-off");
        return seed;
    }

    // Every offer of the plan turned to another currency after the start: each batch is refused whole (the refusal recorded as the
    // offer's issue), five in one round, the sixth in the next, which ends the run.
    private async Task<Seed> ChainEmptyBatchesAsync()
    {
        var seed = await SeedAsync();
        await AddChainVariantsAsync(seed);
        var port = new Scripted().Port("TRENDYOL");
        await StartChainRunAsync(seed, batchSize: 1);
        await EditChainAsync(async db => await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Currency, "EUR")));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1-empty");
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2-end");
        return seed;
    }

    // A scheduled PTT AVM run: every product's price edited beyond the bound after the start; the send-time check holds each whole
    // product, so no batch is built and the run ends.
    private async Task<Seed> ChainPttGuardAsync()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        var port = new Scripted().Port("PTTAVM");
        var runId = await StartChainRunAsync(seed, batchSize: 2);
        await EditChainAsync(async db =>
        {
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ScheduledTrigger));
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 1100m).SetProperty(x => x.ListPrice, 1200m).SetProperty(x => x.PriceVersion, 2L));
        });
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r1");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "b1");
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "r2");
        return seed;
    }

    // Names for every row the stories make, by what the row is (its SKU, title, type and order of creation), so the golden reads
    // the same on every run whatever the ids are.
    private async Task NameChainRowsAsync(Seed seed)
    {
        var known = seed.Run.Known;
        var tenantId = seed.Run.Tenant.Id;
        await using var db = fixture.CreateContext();
        // The digest of the stores a start asked for differs with this run's random ids: only the key's own part is compared.
        await db.FullStockReconcileRuns.Where(x => x.TenantId == tenantId && x.RequestKey.IndexOf(":") == 40).ExecuteUpdateAsync(set => set.SetProperty(x => x.RequestKey, x => x.RequestKey.Substring(0, 40)));
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.Sku }).ToListAsync();
        var skuOf = variants.ToDictionary(x => x.Id, x => x.Sku);
        foreach (var variant in variants) known[variant.Id] = $"variant-{variant.Sku}";
        foreach (var product in await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.Title }).ToListAsync()) known[product.Id] = $"card-{product.Title}";
        foreach (var model in await db.ProductModels.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ModelCode }).ToListAsync()) known[model.Id] = $"model-{model.ModelCode}";
        foreach (var row in await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.VariantId }).ToListAsync()) known[row.Id] = $"inventory-{skuOf[row.VariantId]}";
        foreach (var row in await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.VariantId }).ToListAsync()) known[row.Id] = $"offer-{skuOf[row.VariantId]}";
        foreach (var row in await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.VariantId }).ToListAsync()) known[row.Id] = $"link-{skuOf[row.VariantId]}";
        foreach (var row in await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ExternalId }).ToListAsync()) known[row.Id] = $"product-link-{row.ExternalId}";
        foreach (var row in await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ResourceType }).ToListAsync()) known[row.Id] = $"policy-{row.ResourceType}";
        var runs = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => x.Id).ToListAsync();
        for (var index = 0; index < runs.Count; index++) known[runs[index]] = $"run-{index + 1}";
        var jobs = (await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.JobType, x.JobDedupKey, x.CreatedAt }).ToListAsync())
            .Select(x => new { x.Id, x.JobType, x.CreatedAt, Key = runs.Aggregate(x.JobDedupKey, (key, run) => key.Replace(run.ToString(), known[run], StringComparison.OrdinalIgnoreCase).Replace(run.ToString("N"), known[run], StringComparison.OrdinalIgnoreCase)) })
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.JobType, StringComparer.Ordinal).ThenBy(x => x.Key, StringComparer.Ordinal).ToList();
        for (var index = 0; index < jobs.Count; index++) known[jobs[index].Id] = $"job-{index + 1}-{jobs[index].JobType}";
    }
}
