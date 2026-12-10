using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Hourly checking (plan of 5 Dec 2026, S1), the independent review's findings: the deep run is never dropped behind an
// hourly cycle, a stuck cycle ends, the listings baseline is the last trusted read, the read-to-send race covers every line,
// an untrusted read proves nothing, K8 (quota) and K7 (three failed cycles). Start is 12:00 Istanbul. Made-up values.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private async Task<FullStockReconcileRun> RunOfAsync(Seed seed, Guid id)
    {
        await using var db = fixture.CreateContext();
        return await db.FullStockReconcileRuns.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.Id == id);
    }

    // Finding 2: an hourly cycle still reading at the deep run's hour is closed and the deep run starts (not skipped).
    [PostgreSqlFact]
    public async Task DeepRun_IsNeverDroppedBehindAnOpenHourlyCycle()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 13, cycleMode: FullStockReconcileModes.Shadow);
        var hourly = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, hourly!.Cycle);
        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read"))!.ErrorCode);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(61));
        var deep = await CycleAsync(seed);
        Assert.NotNull(deep);
        Assert.Equal(((string?)null, FullStockReconcileModes.Diff), (deep!.Cycle, deep.Mode));
        var closed = await RunOfAsync(seed, hourly.Id);
        Assert.Equal((FullStockReconcilePolicy.Cancelled, FullStockReconcilePolicy.HourlyClosedForDeepRun), (closed.Status, closed.PauseReason));
    }

    // Finding 2: a paused hourly cycle is ended after the stuck time, saying why, and the next cycle starts.
    [PostgreSqlFact]
    public async Task AStuckHourlyCycle_IsEnded_AndTheCyclesGoOn()
    {
        var seed = await SeedAsync();
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Shadow);
        var paused = await CycleAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == paused!.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Paused).SetProperty(x => x.PausedAt, Start.AddMinutes(1)));
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(125));
        var next = await CycleAsync(seed);
        Assert.NotNull(next);
        Assert.Equal(FullStockReconcileCycles.Hourly, next!.Cycle);
        var ended = await RunOfAsync(seed, paused!.Id);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, ended.Status);
        Assert.Contains("duraklatılmış", ended.PauseReason, StringComparison.Ordinal);
    }

    // Finding 3: a low read never becomes the baseline: the next read as low still trips.
    [PostgreSqlFact]
    public async Task ListingsDrop_KeepsTheLastTrustedReadAsItsBaseline()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        ReadLine[] whole = [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)];
        ReadLine[] part = [new("A-M", 5, 5), new("B-S", 3, 3)];
        var first = await CycleAsync(seed);
        await ReadCycleAsync(seed, port, first!.Id, whole);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "whole");
        foreach (var step in new[] { "low-1", "low-2" })
        {
            seed.Run.Clock.Advance(TimeSpan.FromHours(1));
            var low = await CycleAsync(seed);
            await ReadCycleAsync(seed, port, low!.Id, part);
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, step);
            Assert.Equal(HourlyBreakers.ListingsDrop, (await RunOfAsync(seed, low.Id)).Breaker);
        }
    }

    // Finding 4: a price-only difference whose panel stock rose after the read with a cancellation of the variant since the
    // read: the stock it would send is above what the read saw, so nothing goes for it this cycle.
    [PostgreSqlFact]
    public async Task HourlyDiff_APriceLineWhosePanelStockRoseAfterTheRead_WithACancellation_IsNotSent()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var cycle = await CycleAsync(seed);
        var read = await ReadCycleAsync(seed, port, cycle!.Id, [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 450m), new("B-S", 3, 3)]);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await using (var db = fixture.CreateContext())
        {
            await db.InventoryItems.Where(x => x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 7m).SetProperty(x => x.Available, 7m).SetProperty(x => x.ProjectionVersion, 5));
            var orderId = Guid.CreateVersion7();
            var at = read.AddSeconds(40).ToUniversalTime();
            db.Orders.Add(new Order { Id = orderId, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, ExternalOrderId = "HR-CANCEL", OrderNumber = "HR-CANCEL", Currency = "TRY", GrossAmount = 500m, NetAmount = 500m, OrderedAt = at.AddDays(-1), LastRemoteModifiedAt = at, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "CANCELLED", CreatedAt = at.AddDays(-1), UpdatedAt = at, Version = 1 }.Derived());
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, OrderId = orderId, VariantId = seed.Variants["A-M"], ExternalLineId = "line-1", Sku = "A-M", TitleSnapshot = "Kazak", OrderedQuantity = 1m, UnitPrice = 500m, VatRate = 10m, RawStatus = "Cancelled", CancelledAt = at, Version = 1 });
            await db.SaveChangesAsync();
        }
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await DrainAsync(seed, port, cycle.Id);
        Assert.Empty(await BatchJobsAsync(seed));
        var line = Assert.Single(await LinesAsync(cycle.Id));
        Assert.Equal((seed.Variants["A-M"], HourlyDecisions.WaitConfirmation), (line.VariantId, line.Outcome));
        Assert.Equal((FullStockReconcilePolicy.Completed, 0), ((await RunOfAsync(seed, cycle.Id)).Status, (await RunOfAsync(seed, cycle.Id)).MissingCount));
    }

    // Finding 5: a read that tripped a breaker judges nothing; the previous cycle's send waits for the next trusted read.
    [PostgreSqlFact]
    public async Task AnUntrustedRead_DoesNotJudgeThePreviousCyclesSends()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var first = await CycleAsync(seed);
        var read = await ReadCycleAsync(seed, port, first!.Id, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 3)]);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await DrainAsync(seed, port, first.Id);
        Line SentLine() => new(this, first.Id, seed.Variants["A-M"]);

        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var low = await CycleAsync(seed);
        await ReadCycleAsync(seed, port, low!.Id, [new("A-M", 5, 5), new("B-S", 3, 3)]);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "low");
        Assert.Equal(HourlyBreakers.ListingsDrop, (await RunOfAsync(seed, low.Id)).Breaker);
        Assert.Null((await SentLine().LoadAsync()).Outcome);

        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var good = await CycleAsync(seed);
        await ReadCycleAsync(seed, port, good!.Id, [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "good");
        Assert.Equal(NightlyReconcileOutcomes.Closed, (await SentLine().LoadAsync()).Outcome);
    }

    private sealed record Line(FullStockReconcilePostgreSqlTests Owner, Guid RunId, Guid VariantId)
    {
        public async Task<FullStockReconcileLine> LoadAsync() => Assert.Single(await Owner.LinesAsync(RunId), x => x.VariantId == VariantId);
    }

    // K8: a cycle does not start while the connection's catalogue read waits on a full quota bucket; it says why.
    [PostgreSqlFact]
    public async Task K8_AFullReadQuota_SkipsTheCycle_WithItsReason()
    {
        var seed = await SeedAsync();
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Shadow);
        var key = $"test:{Guid.NewGuid():N}:listing";
        var now = seed.Run.Clock.GetUtcNow();
        MarketplaceHub.Infrastructure.Jobs.QuotaPressure.Shared.Learn(seed.Run.Connection.Id, MarketplaceJobTypes.MarketplaceComparison, [key], now);
        using var waiter = MarketplaceHub.Infrastructure.Jobs.QuotaPressure.Shared.BeginWait(key, now.AddMinutes(-1));
        Assert.Null(await CycleAsync(seed));
        await using var db = fixture.CreateContext();
        Assert.Equal(FullStockReconcilePolicy.SkippedQuotaReason, (await db.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id)).LastSkipReason);
    }

    // K7: three cycles whose read failed in a row put the hourly check's cursor at three failures (the issue sync opens the
    // "art arda başarısız" record from it); the next trusted read resets it (the record closes).
    [PostgreSqlFact]
    public async Task K7_ThreeFailedCyclesInARow_MarkTheCursorFailing_AndAGoodCycleResetsIt()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Shadow);
        async Task<SyncCursor?> CursorAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.SyncCursors.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ResourceType == FullStockReconcileHourly.HealthCursor);
        }
        for (var cycle = 0; cycle < 3; cycle++)
        {
            if (cycle > 0) seed.Run.Clock.Advance(TimeSpan.FromHours(1));
            var run = await CycleAsync(seed);
            await ReadCycleAsync(seed, port, run!.Id, [], MarketplaceComparisonStatuses.Failed);
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"failed-{cycle}");
        }
        var failing = await CursorAsync();
        Assert.Equal(3, failing!.ConsecutiveFailureCount);
        Assert.True(AttentionNoticePolicy.IsFailing(failing.ConsecutiveFailureCount, failing.LastErrorAt, seed.Run.Clock.GetUtcNow()));
        Assert.StartsWith(HourlyBreakers.ReadFailed, failing.LastError, StringComparison.Ordinal);
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var good = await CycleAsync(seed);
        await ReadCycleAsync(seed, port, good!.Id, [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "good");
        Assert.Equal(0, (await CursorAsync())!.ConsecutiveFailureCount);
    }
}
