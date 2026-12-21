using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6, phase F2: the REAL automatic price/stock paths on the matrix, once with every switch off (each gate decides by its
// own checks, as before F2) and once with the measured families on WritePermission (the default). Row by row the outcome must be
// the same: whether the request reached the marketplace and passed the adapter's gate, the job's result and code, a slot's skip
// reason. With WritePermission deciding, its decision and the gate's own check never differed (Mismatched 0). ARC-012 F4 (19 Dec 2026)
// added the full-reconcile slots (FullReconcileSlot: the deep run's and the hourly cycle's schedule stage) to the same rows.
public sealed partial class WritePermissionPostgreSqlTests
{
    private static readonly WriteGateFamily[] BoundFamilies =
        [WriteGateFamily.ChangeEnqueue, WriteGateFamily.AutomaticDispatch, WriteGateFamily.AutomaticSubmit, WriteGateFamily.CatchUpSchedule, WriteGateFamily.FullReconcileStart,
            WriteGateFamily.FullReconcileSlot];

    // One row with the families bound or not: the switches go into the row's configuration (the job processor, the scheduler and
    // the sweep read it) and the container this flow's contexts carry (the outbox reads that one, WriteGateSwitches.Of).
    private async Task<string> BoundRowAsync(WriteGateLog decisions, GateState state, bool bound, int scheduleHour, Func<Seed, Task<string>> path)
    {
        var seed = await SeedAsync(state, scheduleHour);
        foreach (var family in BoundFamilies) seed.Run.Settings[WriteGateDecision.SwitchKey(family)] = bound ? "true" : "false";
        // The outbox reads its switches through its context from the container (WriteGateSwitches.Of): this flow's contexts carry one
        // holding the row's configuration and the test's decision log (WriteGateLog.Of), as the host's contexts carry the host's.
        using var services = new ServiceCollection().AddSingleton(new WriteGateSwitches(seed.Configuration)).AddSingleton(decisions).BuildServiceProvider();
        using var flow = PostgreSqlTenantIsolationFixture.UseServices(services);
        try { return $"{state} => {await path(seed)}"; }
        finally { await RetireAsync(seed); }
    }

    private async Task<string> CatchUpAsync(Seed seed)
    {
        await using (var db = fixture.CreateStrictContext())
            await new ScheduledJobProducer(db, new FrozenClock(Start), seed.Configuration).EnqueueDueAsync(CancellationToken.None);
        var scan = (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).SingleOrDefault(x => x.JobDedupKey.StartsWith("scheduled:stock-reconcile-short:", StringComparison.Ordinal));
        if (scan is null) return "no scan queued";
        var (result, _) = await RunJobAsync(seed, scan, Marketplace());
        var push = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault();
        return push is null ? $"scan {result.Kind} {result.ErrorCode}" : (await SubmitAsync(seed, push)).ToString();
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task BoundGates_TheRealPathsGiveTheSameOutcomes_WithAndWithoutWritePermissionDeciding(string platform)
    {
        var outcomes = new Dictionary<bool, List<string>> { [false] = [], [true] = [] };
        foreach (var bound in new[] { false, true })
        {
            var decisions = new WriteGateLog(logger: null);
            var rows = outcomes[bound];
            foreach (var state in States(platform))
            {
                rows.Add(await BoundRowAsync(decisions, state, bound, 12, async seed =>
                {
                    await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                    {
                        await StockProjectionOutbox.EnqueueAsync(db, seed.TenantId, [new StockProjectionChange(seed.VariantId, 1, "bound-change")], Start, CancellationToken.None);
                        await db.SaveChangesAsync();
                    }
                    return $"change {await DispatchAsync(seed)}";
                }));
                rows.Add(await BoundRowAsync(decisions, state, bound, 12, async seed =>
                {
                    await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                    {
                        await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), [seed.VariantId], Start, CancellationToken.None);
                        await db.SaveChangesAsync();
                    }
                    return $"follow-up {await DispatchAsync(seed)}";
                }));
            }
            foreach (var state in States(platform, rowsAlwaysPresent: true).Append(new GateState(platform, CatchUp: false)).Select(state => state with { Schedule = null }))
                rows.Add(await BoundRowAsync(decisions, state, bound, 12, async seed => $"catch-up {await CatchUpAsync(seed)}"));
            foreach (var hourly in new[] { false, true })
                foreach (var state in ScheduleStates(platform, hourly))
                    rows.Add(await BoundRowAsync(decisions, state, bound, hourly ? 13 : 12, async seed => $"{(hourly ? "hourly" : "nightly")} {await FullReconcileAsync(seed, hourly)}"));
            if (bound)
            {
                Assert.True(decisions.Compared > 0, "no bound gate was reached");
                Assert.True(decisions.Mismatched == 0, string.Join(Environment.NewLine, decisions.Recent.Select(x => $"{x.Path} {x.Stages} own={x.Own} evaluated={x.Evaluated} [{x.Reasons}]")));
                Assert.Equal(0, decisions.Failures);
                foreach (var path in new[] { "StockProjectionOutbox.EnqueueAsync [bound]", "StockProjectionOutbox.EnqueueSupersededAsync [bound]", "PriceStockService.StockProjectionGate [bound]",
                    "PriceStockService.SubmitGate (automatic) [bound]", "ScheduledJobProducer.EnqueueDueAsync (catch-up) [bound]", "FullStockReconcileRuns.StartScheduleAsync (gate) [bound]",
                    "FullStockReconcileRuns.StartScheduleAsync (deep run) [bound]", "FullStockReconcileRuns.StartScheduleAsync (hourly cycle) [bound]" })
                    Assert.True(decisions.Paths.GetValueOrDefault(path).Compared > 0, $"{path} was never decided: {string.Join(", ", decisions.Paths.Keys)}");
            }
            else Assert.Equal(0, decisions.Compared);
        }
        Assert.Equal(outcomes[false], outcomes[true]);
        // The matrix sends somewhere and refuses somewhere.
        Assert.Contains(outcomes[true], row => row.Contains("(True, ", StringComparison.Ordinal));
        Assert.Contains(outcomes[true], row => row.Contains("(False, ", StringComparison.Ordinal));
    }
}
