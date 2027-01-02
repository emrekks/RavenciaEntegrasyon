using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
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
        Assert.Contains($"Kazak A ({Model}-AM): pazaryerinde 1.500,00 TL, panelde 500,00 TL.", notice.Message, StringComparison.Ordinal);

        await using (var db = fixture.CreateContext())
        {
            await db.FullStockReconcileRuns.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        }
        Assert.Equal(1, (await HourAsync(seed, read)).PriceHeldCount);
        Assert.Single(await GuardNoticesAsync(seed));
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

    // Prices still queued when the check reads (a bulk change): A-S in a dispatch, A-M in a send of several variants. Neither goes a second
    // time nor warns, absurd or not; B-S goes, and a queued job that carries A-S's stock alone would not hold its price.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Pending, true)]
    [InlineData(JobStatus.RetryScheduled, true)]
    [InlineData(JobStatus.Succeeded, false)]
    public async Task HourlyDiff_LeavesAPriceThatIsAlreadyQueued(JobStatus status, bool waits)
    {
        var seed = await CapOfOneAsync();
        PriceInventoryPushLine Line(string key, bool priceOmitted = false) => new(seed.Variants[key], Guid.CreateVersion7(), $"B{key}", 1, 600m, 500m, "TRY", 1, 1, "hash") { PriceOmitted = priceOmitted };
        await using (var db = fixture.CreateContext())
        {
            void Add(string type, string payload, string correlation)
            {
                var id = Guid.CreateVersion7();
                db.IntegrationJobs.Add(new IntegrationJob
                {
                    Id = id,
                    TenantId = seed.Run.Tenant.Id,
                    ConnectionId = seed.Run.Connection.Id,
                    JobType = type,
                    PayloadJson = payload,
                    PayloadHash = "h",
                    JobDedupKey = $"k-{id:N}",
                    EffectIdempotencyKey = $"e-{id:N}",
                    CorrelationId = correlation,
                    Status = status,
                    AvailableAt = Start.AddDays(5),
                    CreatedAt = Start.AddHours(-1),
                    Version = 1
                });
            }
            Add(MarketplaceJobTypes.StockProjectionDispatch, "{}", StockProjectionOutbox.CorrelationId(seed.Variants["A-S"]));
            Add(MarketplaceJobTypes.PriceInventorySync, JsonSerializer.Serialize(new PriceInventoryJobPayload(Guid.CreateVersion7(), seed.Run.Connection.Id, "SUBMIT", "h", "{}", [Line("A-M"), Line("B-S", priceOmitted: true)], null, null)), "panel-send");
            await db.SaveChangesAsync();
        }
        var run = await HourAsync(seed, [new("A-S", 0, 0, MarketSale: 485m), new("A-M", 5, 5, MarketSale: 1500m), new("B-S", 3, 3, MarketSale: 515m)]);
        Assert.Null(run.Breaker);
        var outcomes = (await LinesAsync(run.Id)).ToDictionary(line => line.VariantId, line => line.Outcome);
        await using var check = fixture.CreateContext();
        var batch = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix) && x.JobType == MarketplaceJobTypes.PriceInventorySync)).PayloadJson)!;
        Assert.Equal(waits ? 1 : 3, batch.Lines.Count);
        Assert.Contains(batch.Lines, line => line.VariantId == seed.Variants["B-S"] && !line.PriceOmitted);
        Assert.Equal((waits ? HourlyDecisions.InFlight : null, waits ? HourlyDecisions.InFlight : null), (outcomes[seed.Variants["A-S"]], outcomes[seed.Variants["A-M"]]));
        Assert.Equal(waits ? 0 : 1, (await GuardNoticesAsync(seed)).Count);
    }
}
