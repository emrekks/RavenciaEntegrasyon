using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The waits of "Stok ve Fiyat Kontrolü" that end by the clock: a nightly read held back by the owner's own comparison, and the
// day's deep run held back by an hourly cycle that is sending. All codes and quantities are made up.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // The owner's own comparison holds the connection's one open slot (no job row: nothing here closes it).
    private async Task<Guid> OwnersComparisonAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var id = Guid.CreateVersion7();
        db.MarketplaceComparisonRuns.Add(new MarketplaceComparisonRun
        {
            Id = id,
            TenantId = seed.Run.Tenant.Id,
            ConnectionId = seed.Run.Connection.Id,
            BatchId = id,
            Scope = MarketplaceComparisonPolicy.ScopeAll,
            Fields = MarketplaceComparisonFields.Stock,
            Status = MarketplaceComparisonStatuses.Running,
            CreatedAt = Start,
            Version = 1
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static void MoveTo(Seed seed, DateTimeOffset at) => seed.Run.Clock.Advance(at - seed.Run.Clock.GetUtcNow());

    [PostgreSqlFact]
    public async Task NightlyRead_WaitsForTheOwnersComparison_AndStartsOnceItEnded()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var owners = await OwnersComparisonAsync(seed);
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);

        Assert.Equal("FULL_STOCK_NIGHTLY_READ_WAITING", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "busy"))!.ErrorCode);
        var waiting = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Running, FullStockReconcilePhases.Read, (Guid?)null, (string?)null), (waiting.Status, waiting.Phase, waiting.ReadComparisonRunId, waiting.FallbackReason));
        await using (var db = fixture.CreateContext())
        {
            var next = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.StockReconciliation && x.Status == JobStatus.Pending);
            // Two minutes after the round (the harness clock ticks on by a few seconds while the round ends).
            var recheck = seed.Run.Clock.GetUtcNow() + FullStockReconcileNightly.ReadRecheck;
            Assert.InRange(next.AvailableAt, recheck.AddSeconds(-10), recheck);
            Assert.Equal(0, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            await db.MarketplaceComparisonRuns.Where(x => x.Id == owners).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, MarketplaceComparisonStatuses.Completed));
        }

        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "free"))!.ErrorCode);
        var reading = await RunRowAsync(runId);
        Assert.NotNull(reading.ReadComparisonRunId);
        Assert.NotEqual(owners, reading.ReadComparisonRunId);
    }

    // The slot stays taken for the whole deadline: the run sends in full, says why, and leaves the owner's comparison alone.
    [PostgreSqlFact]
    public async Task NightlyRead_WhoseSlotStaysTakenPastTheDeadline_SendsInFull()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var owners = await OwnersComparisonAsync(seed);
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);

        MoveTo(seed, Start.AddMinutes(58));
        Assert.Equal("FULL_STOCK_NIGHTLY_READ_WAITING", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "before"))!.ErrorCode);
        MoveTo(seed, Start.AddMinutes(60));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "after"))!.ErrorCode);

        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePhases.Send, 3, (Guid?)null), (run.Phase, run.PlannedCount, run.ReadComparisonRunId));
        Assert.StartsWith("Okuma başlatılamadı", run.FallbackReason, StringComparison.Ordinal);
        Assert.Equal(3, (await PendingBatchAsync(seed)).Lines.Count);
        await using var db = fixture.CreateContext();
        var untouched = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id);
        Assert.Equal((owners, MarketplaceComparisonStatuses.Running, false), (untouched.Id, untouched.Status, untouched.CancelRequested));
    }

    // An hourly cycle whose batch is on its way at the deep run's hour (13:00) is let finish: the slot stays due. Thirty minutes
    // into the slot it is closed and the deep run starts.
    [PostgreSqlFact]
    public async Task DeepRun_WaitsHalfAnHourForASendingHourlyCycle_ThenClosesIt()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 13, cycleMode: FullStockReconcileModes.Diff);
        var hourly = (await CycleAsync(seed))!;
        Assert.Equal(FullStockReconcileCycles.Hourly, hourly.Cycle);
        await ReadCycleAsync(seed, port, hourly.Id, [new("A-S", 0, 2), new("A-M", 5, 5), new("B-S", 3, 3)]);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        var sending = await RunOfAsync(seed, hourly.Id);
        Assert.Equal((FullStockReconcilePolicy.Running, FullStockReconcilePhases.Send, 1), (sending.Status, sending.Phase, sending.Cursor));
        async Task<DateTimeOffset?> SlotTakenAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).Select(x => x.LastStartedAt).SingleAsync();
        }
        var hourlySlot = await SlotTakenAsync();
        var deepSlot = Start.AddHours(1);

        foreach (var minute in new[] { 1, 29 })
        {
            MoveTo(seed, deepSlot.AddMinutes(minute));
            Assert.Null(await CycleAsync(seed));
            Assert.Equal(FullStockReconcilePolicy.Running, (await RunOfAsync(seed, hourly.Id)).Status);
            Assert.Equal(hourlySlot, await SlotTakenAsync());
        }

        MoveTo(seed, deepSlot.AddMinutes(30));
        var deep = await CycleAsync(seed);
        Assert.NotNull(deep);
        Assert.Equal(((string?)null, FullStockReconcileModes.Diff, FullStockReconcilePhases.Read), (deep!.Cycle, deep.Mode, deep.Phase));
        Assert.Equal(deepSlot, await SlotTakenAsync());
        var closed = await RunOfAsync(seed, hourly.Id);
        Assert.Equal((FullStockReconcilePolicy.Cancelled, FullStockReconcilePolicy.HourlyClosedForDeepRun), (closed.Status, closed.PauseReason));
    }

    // No marketplace takes more than 1,000 lines in one request: a larger configured batch is cut to that.
    [Theory]
    [InlineData("1000", 1000)]
    [InlineData("1001", 1000)]
    [InlineData("50000", 1000)]
    [InlineData("0", 1)]
    public void BatchSize_NeverPassesAThousandLines(string configured, int expected) =>
        Assert.Equal(expected, FullStockReconcileRuns.BatchSize(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MarketplaceSync:FullStockReconcile:BatchSize:TRENDYOL"] = configured }).Build(), "trendyol"));
}
