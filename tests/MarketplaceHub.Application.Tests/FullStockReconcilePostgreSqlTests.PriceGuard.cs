using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 2 Jan 2027: the hourly check sends a price difference by itself, however many there are; only an absurd one waits and warns,
// alone; a price already queued is neither sent twice nor a difference. Made-up codes and prices.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private async Task<Seed> CapOfOneAsync()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        foreach (var (key, value) in DiffCapOfOne) seed.Run.Settings[key] = value!;
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        return seed;
    }

    private async Task<Dictionary<Guid, PriceInventoryPushLine>> OnlyBatchLinesAsync(Seed seed) =>
        JsonSerializer.Deserialize<PriceInventoryJobPayload>(Assert.Single(await BatchJobsAsync(seed)).PayloadJson)!.Lines.ToDictionary(line => line.VariantId);

    private async Task<List<PanelNotification>> GuardNoticesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.Contains(":price-guard:")).ToListAsync();
    }

    // More price differences than the cap, each within reason: all go, nothing is held and nobody is warned. The same cap still stops a
    // cycle with as many stock differences (ACycleStoppedAtTheCap_...).
    [PostgreSqlFact]
    public async Task HourlyDiff_SendsEveryReasonablePrice_HoweverMany()
    {
        var seed = await CapOfOneAsync();
        var run = await HourAsync(seed, [new("A-S", 0, 0, MarketSale: 485m), new("A-M", 5, 5, MarketSale: 800m), new("B-S", 3, 3, MarketSale: 250m)]);
        Assert.Equal((null, 3, 0, 3, 0), (run.Breaker, run.DiffCount, run.DiffStockCount, run.WouldSendCount, run.PriceHeldCount));
        var lines = await OnlyBatchLinesAsync(seed);
        Assert.Equal(3, lines.Count);
        Assert.All(lines.Values, line => Assert.Equal((false, 500m), (line.PriceOmitted, line.SalePrice)));
        Assert.Empty(await GuardNoticesAsync(seed));
    }

    // One absurd price among them: it waits alone (its stock and the other prices go) and one notice names it with both prices; the next
    // hour finds the same and rings no more.
    [PostgreSqlFact]
    public async Task HourlyDiff_HoldsOnlyTheAbsurdPrice_AndWarnsOnce()
    {
        var seed = await CapOfOneAsync();
        ReadLine[] read = [new("A-S", 0, 0, MarketSale: 485m), new("A-M", 5, 5, MarketSale: 1500m), new("B-S", 3, 3, MarketSale: 515m)];
        var run = await HourAsync(seed, read);
        Assert.Equal((null, 1, FullStockReconcilePolicy.GuardHeld), (run.Breaker, run.PriceHeldCount, run.PriceHeldReason));
        var lines = await OnlyBatchLinesAsync(seed);
        Assert.Equal((true, false), (lines[seed.Variants["A-M"]].PriceOmitted, lines[seed.Variants["A-M"]].QuantityOmitted));
        Assert.False(lines[seed.Variants["A-S"]].PriceOmitted || lines[seed.Variants["B-S"]].PriceOmitted);
        var notice = Assert.Single(await GuardNoticesAsync(seed));
        Assert.Equal((FullStockReconcilePolicy.PriceGuardTitle, PanelNotificationSeverities.Warning), (notice.Title, notice.Severity));
        Assert.Contains("1 seçeneğin", notice.Message, StringComparison.Ordinal);
        Assert.Contains($"Kazak A ({Model}-AM): pazaryerinde 1500,00 TL, panelde 500,00 TL.", notice.Message, StringComparison.Ordinal);

        await using (var db = fixture.CreateContext())
        {
            await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        }
        Assert.Equal(1, (await HourAsync(seed, read)).PriceHeldCount);
        Assert.Single(await GuardNoticesAsync(seed));
    }

    // What the notice says: only the check leaves the price out. The next stock change of that variant takes the price in force along (owner, 18 Nov 2026).
    [PostgreSqlFact]
    public async Task APriceTheCheckHeld_GoesWithTheVariantsNextStockChange()
    {
        var seed = await CapOfOneAsync();
        await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 1500m), new("B-S", 3, 3)]);
        Assert.Contains("Seçeneğin stoğu değişince (örneğin bir satışta) panel fiyatı da gidebilir.", Assert.Single(await GuardNoticesAsync(seed)).Message, StringComparison.Ordinal);
        var variant = seed.Variants["A-M"];
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
            await db.InventoryItems.Where(x => x.VariantId == variant).ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 4m).SetProperty(x => x.Available, 4m).SetProperty(x => x.ProjectionVersion, 5));
        }
        Assert.True((await seed.Run.RunAsync("dispatch", MarketplaceJobTypes.StockProjectionDispatch, new Scripted().Port("TRENDYOL"), JsonSerializer.Serialize(new { variantId = variant }))).Succeeded);
        await using var after = fixture.CreateContext();
        var send = await after.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Pending);
        var line = Assert.Single(JsonSerializer.Deserialize<PriceInventoryJobPayload>(send.PayloadJson)!.Lines);
        Assert.Equal((variant, 4m, false, 500m), (line.VariantId, line.Quantity, line.PriceOmitted, line.SalePrice));
    }

    // A price edited after the plan is judged again when the batch is built, against what the read saw: 440 is near the confirmed 500 and
    // below half of the 900 the marketplace asks.
    [PostgreSqlFact]
    public async Task HourlyDiff_ChecksAnEditedPriceAgainstTheReadPrice_AtTheSend()
    {
        var seed = await CapOfOneAsync();
        var port = new Scripted().Port("TRENDYOL");
        var cycle = (await CycleAsync(seed))!;
        await ReadCycleAsync(seed, port, cycle.Id, [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 900m), new("B-S", 3, 3, MarketSale: 515m)]);
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        Assert.Equal(0, (await RunRowAsync(cycle.Id)).PriceHeldCount);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 440m).SetProperty(x => x.PriceVersion, 2L));
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(Assert.Single(await BatchJobsAsync(seed)).PayloadJson)!;
        Assert.Equal([seed.Variants["A-M"]], payload.GuardHeldVariantIds!);
        Assert.Contains("pazaryerinde 900,00 TL, panelde 440,00 TL", Assert.Single(await GuardNoticesAsync(seed)).Message, StringComparison.Ordinal);
    }

    // Delivered between the read and the send (the owner edited it and its own send went): what the marketplace confirmed since is no
    // difference any more, whatever the read saw.
    [PostgreSqlFact]
    public async Task HourlyDiff_APriceDeliveredSinceTheRead_IsNotHeldAtTheSend()
    {
        var seed = await CapOfOneAsync();
        var port = new Scripted().Port("TRENDYOL");
        var cycle = (await CycleAsync(seed))!;
        await ReadCycleAsync(seed, port, cycle.Id, [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 515m), new("B-S", 3, 3)]);
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"])
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 1200m).SetProperty(x => x.ListPrice, 1300m).SetProperty(x => x.PriceVersion, 2L).SetProperty(x => x.LastSentSalePrice, 1200m).SetProperty(x => x.LastSentListPrice, 1300m));
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        Assert.Null(JsonSerializer.Deserialize<PriceInventoryJobPayload>(Assert.Single(await BatchJobsAsync(seed)).PayloadJson)!.GuardHeldVariantIds);
        Assert.Empty(await GuardNoticesAsync(seed));
    }

    // Two absurd prices, then only one of them, then a third beside them: what was told is not told again, the new one alone is.
    [PostgreSqlFact]
    public async Task HourlyDiff_TellsOnlyANewAbsurdPrice()
    {
        var seed = await CapOfOneAsync();
        async Task<int> NextAsync(decimal small, decimal medium, decimal other)
        {
            Assert.Null((await HourAsync(seed, [new("A-S", 0, 0, MarketSale: small), new("A-M", 5, 5, MarketSale: medium), new("B-S", 3, 3, MarketSale: other)])).Breaker);
            await using (var db = fixture.CreateContext())
            {
                await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
                await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
            }
            return (await GuardNoticesAsync(seed)).Count;
        }
        Assert.Equal(1, await NextAsync(1500m, 1500m, 515m));
        Assert.Equal(1, await NextAsync(515m, 1500m, 515m));
        Assert.Equal(2, await NextAsync(1500m, 1500m, 1500m));
        Assert.Contains(await GuardNoticesAsync(seed), notice => notice.Message.Contains("1 seçeneğin", StringComparison.Ordinal) && notice.Message.Contains($"({Model}-BS)", StringComparison.Ordinal));
    }

    // Held is not told: a run from before this rule held every price of its plan without naming one, and where both prices of a variant are
    // far only the sale price is named, so the list price is told once it is what is left.
    [PostgreSqlFact]
    public async Task HourlyDiff_TellsWhatNoNoticeNamedYet()
    {
        var seed = await CapOfOneAsync();
        ReadLine[] read = [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 1500m, MarketList: 1700m), new("B-S", 3, 3)];
        async Task SettleAsync(AppDbContext db)
        {
            await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        }
        Assert.Equal(1, (await HourAsync(seed, read)).PriceHeldCount);
        await using (var db = fixture.CreateContext())
        {
            await db.PanelNotifications.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteDeleteAsync();
            await SettleAsync(db);
        }
        await HourAsync(seed, read);
        Assert.Contains("pazaryerinde 1500,00 TL", Assert.Single(await GuardNoticesAsync(seed)).Message, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext()) await SettleAsync(db);
        Assert.Equal(1, (await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 5, MarketList: 1700m), new("B-S", 3, 3)])).PriceHeldCount);
        Assert.Equal(2, (await GuardNoticesAsync(seed)).Count);
    }

    // An older send still open carries 500; the price judged is the 90 typed after it, so that send excuses nothing.
    [PostgreSqlFact]
    public async Task HourlyDiff_AnOlderQueuedPrice_ExcusesNoOtherPrice()
    {
        var seed = await CapOfOneAsync();
        await QueuePricesAsync(seed, JobStatus.Pending);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 90m).SetProperty(x => x.PriceVersion, 2L));
        var run = await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 7, MarketSale: 500m), new("B-S", 3, 3)]);
        Assert.Equal(1, run.PriceHeldCount);
        Assert.True(Assert.Single(await CheckBatchAsync(seed)).Value.PriceOmitted);
        Assert.Contains("panelde 90,00 TL", Assert.Single(await GuardNoticesAsync(seed)).Message, StringComparison.Ordinal);
    }

    // n11 showing its own campaign price is no price to compare with: a stock difference goes with its price, unheld.
    [PostgreSqlFact]
    public async Task HourlyDiff_ACampaignPriceTheReadCannotVouchFor_HoldsNothing()
    {
        var seed = await CapOfOneAsync();
        var run = await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 7, MarketSale: 200m, SaleNote: MarketplaceComparisonNotes.MarketplaceDiscountShown), new("B-S", 3, 3)]);
        Assert.Equal((null, 1, 0), (run.Breaker, run.DiffStockCount, run.PriceHeldCount));
        Assert.Empty(await GuardNoticesAsync(seed));
    }

    // Prices still queued when the check reads (a bulk change): A-S in a price edit's dispatch, A-M in a send of several variants. Neither
    // goes a second time nor warns, absurd or not; B-S goes, since the jobs that carry its stock alone say nothing of its price.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Pending, true)]
    [InlineData(JobStatus.RetryScheduled, true)]
    [InlineData(JobStatus.Succeeded, false)]
    public async Task HourlyDiff_LeavesAPriceThatIsAlreadyQueued(JobStatus status, bool waits)
    {
        var seed = await CapOfOneAsync();
        await QueuePricesAsync(seed, status);
        var run = await HourAsync(seed, [new("A-S", 0, 0, MarketSale: 485m), new("A-M", 5, 5, MarketSale: 1500m), new("B-S", 3, 3, MarketSale: 515m)]);
        Assert.Null(run.Breaker);
        var outcomes = (await LinesAsync(run.Id)).ToDictionary(line => line.VariantId, line => line.Outcome);
        var batch = await CheckBatchAsync(seed);
        Assert.Equal(waits ? 1 : 3, batch.Count);
        Assert.False(batch[seed.Variants["B-S"]].PriceOmitted);
        Assert.Equal((waits ? HourlyDecisions.InFlight : null, waits ? HourlyDecisions.InFlight : null), (outcomes[seed.Variants["A-S"]], outcomes[seed.Variants["A-M"]]));
        Assert.Equal(waits ? 0 : 1, (await GuardNoticesAsync(seed)).Count);
    }

    // A queued price beside a stock difference: the stock goes now and its line carries the same price; an absurd one is the owner's own
    // change under way, so it is neither held nor warned of.
    [PostgreSqlFact]
    public async Task HourlyDiff_AQueuedPriceBesideAStockDifference_WarnsOfNothing()
    {
        var seed = await CapOfOneAsync();
        await QueuePricesAsync(seed, JobStatus.Pending);
        var run = await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 7, MarketSale: 1500m), new("B-S", 3, 3)]);
        Assert.Equal((null, 1, 0), (run.Breaker, run.DiffStockCount, run.PriceHeldCount));
        var line = Assert.Single(await CheckBatchAsync(seed)).Value;
        Assert.Equal((seed.Variants["A-M"], false, false), (line.VariantId, line.PriceOmitted, line.QuantityOmitted));
        Assert.Empty(await GuardNoticesAsync(seed));
    }

    private async Task<Dictionary<Guid, PriceInventoryPushLine>> CheckBatchAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var batch = await db.IntegrationJobs.AsNoTracking()
            .SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix) && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        return JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!.Lines.ToDictionary(line => line.VariantId);
    }

    private async Task QueuePricesAsync(Seed seed, JobStatus status)
    {
        var (tenantId, connectionId) = (seed.Run.Tenant.Id, seed.Run.Connection.Id);
        PriceInventoryPushLine Line(string key, bool priceOmitted = false) => new(seed.Variants[key], Guid.CreateVersion7(), $"B{key}", 1, 600m, 500m, "TRY", 1, 1, "hash") { PriceOmitted = priceOmitted };
        string Payload(params PriceInventoryPushLine[] lines) => JsonSerializer.Serialize(new PriceInventoryJobPayload(Guid.CreateVersion7(), connectionId, "SUBMIT", "h", "{}", lines, null, null));
        await using var db = fixture.CreateContext();
        void Add(string type, string payload, string correlation)
        {
            var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, type, payload, $"k-{Guid.NewGuid():N}", correlation, Start.AddDays(5)) { CreatedAt = Start.AddHours(-1) });
            job.Status = status;
            db.IntegrationJobs.Add(job);
        }
        string Dispatch(string key, string source) => JsonSerializer.Serialize(new { variantId = seed.Variants[key], sourceEventId = source });
        Add(MarketplaceJobTypes.StockProjectionDispatch, Dispatch("A-S", $"price:{Guid.NewGuid():N}:p2"), StockProjectionOutbox.CorrelationId(seed.Variants["A-S"]));
        Add(MarketplaceJobTypes.StockProjectionDispatch, Dispatch("B-S", $"{Guid.NewGuid():D}"), StockProjectionOutbox.CorrelationId(seed.Variants["B-S"]));
        Add(MarketplaceJobTypes.PriceInventorySync, Payload(Line("B-S", priceOmitted: true)), StockProjectionOutbox.CorrelationId(seed.Variants["B-S"]));
        Add(MarketplaceJobTypes.PriceInventorySync, Payload(Line("A-M"), Line("B-S", priceOmitted: true)), "panel-send");
        await db.SaveChangesAsync();
    }
}
