using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PRF-011: an hourly cycle's read keeps only the rows that differ or could not be read once the cycle planned (its "same"
// rows go, their count stays). Each scenario runs on two tenants: one keeps the "same" rows (KeepSameRows, the behaviour
// before) and one does not. The marketplace requests, the batches, every line with its decision and judgement, and the run
// figures must be identical; only the stored "same" rows differ. All codes and quantities are made up.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private const string KeepSameRowsSetting = "MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows";

    // What a scenario sent and decided (compared between the two tenants), and what its reads stored (not compared).
    private sealed record HourlyTrace(List<string> Pushes, List<string> Batches, List<string> Plans, List<string> Runs, List<string> Lines, List<HourlyReadRows> Reads);

    private sealed record HourlyReadRows(int SameCounted, int SameStored, int OtherStored, bool SameRowsDropped);

    private async Task<HourlyTrace> HourlyCyclesAsync(bool keepSameRows, IReadOnlyList<ReadLine[]> reads)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        if (keepSameRows) seed.Run.Settings[KeepSameRowsSetting] = "true";
        var scripted = new Scripted();
        var port = scripted.Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var plans = new List<string>();
        var runIds = new List<Guid>();
        foreach (var read in reads)
        {
            if (runIds.Count > 0) seed.Run.Clock.Advance(TimeSpan.FromHours(1));
            var cycle = await CycleAsync(seed);
            Assert.Equal(FullStockReconcileCycles.Hourly, cycle!.Cycle);
            runIds.Add(cycle.Id);
            var started = await ReadCycleAsync(seed, port, cycle.Id, read);
            // The read's counts, as the comparison job's close writes them from its rows.
            await using (var db = fixture.CreateContext())
            {
                var readId = (await RunRowAsync(cycle.Id)).ReadComparisonRunId!.Value;
                var same = await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == readId && x.Outcome == MarketplaceComparisonOutcomes.Same);
                await db.MarketplaceComparisonRuns.Where(x => x.Id == readId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Same, same));
            }
            await OrdersReadAsync(seed, started.AddSeconds(30));
            plans.Add((await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"plan-{runIds.Count}"))!.ErrorCode ?? "");
            await DrainAsync(seed, port, cycle.Id);
        }

        var keys = seed.Variants.ToDictionary(x => x.Value, x => x.Key);
        var batches = (await BatchJobsAsync(seed)).Select(job => JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!.Lines
            .Select(line => $"{keys[line.VariantId]}:{line.Quantity}:{line.SalePrice}:{line.ListPrice}:{line.QuantityOmitted}:{line.PriceOmitted}")
            .Order(StringComparer.Ordinal)).Select(lines => string.Join(',', lines)).ToList();
        var runs = new List<string>();
        var lines = new List<string>();
        var stored = new List<HourlyReadRows>();
        for (var index = 0; index < runIds.Count; index++)
        {
            var run = await RunRowAsync(runIds[index]);
            runs.Add($"{index}|{run.Status}|{run.Phase}|{run.Breaker}|{run.ListingsRead}|{run.SameCount}|{run.DiffCount}|{run.DiffStockCount}|{run.DiffPriceCount}|{run.UnreadableNotSendableCount}|{run.WouldSendCount}|{run.PlannedCount}|{run.SentCount}|{run.OutcomeJson}");
            lines.AddRange((await LinesAsync(run.Id)).Select(line => $"{index}|{keys[line.VariantId]}|{line.ReadOutcome}|{line.Outcome}|{line.OutcomeNote}|{line.DiffFields}|{line.PanelStockAtRead}|{line.MarketStockAtRead}|{line.SendResult}|{line.SentQuantity}|{line.VerifyStock}")
                .Order(StringComparer.Ordinal));
            var readId = run.ReadComparisonRunId!.Value;
            await using var db = fixture.CreateContext();
            var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == readId);
            var view = (await new MarketplaceComparisonService(db, seed.Run.Clock).RunAsync(seed.Run.Tenant.Id, readId, CancellationToken.None)).Value!;
            stored.Add(new(comparison.Same,
                await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == readId && x.Outcome == MarketplaceComparisonOutcomes.Same),
                await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == readId && x.Outcome != MarketplaceComparisonOutcomes.Same),
                view.SameRowsDropped));
        }
        return new(scripted.Pushes, batches, plans, runs, lines, stored);
    }

    private static readonly Dictionary<string, ReadLine[][]> HourlyScenarios = new(StringComparer.Ordinal)
    {
        // Every offer equal (a first cycle): nothing goes.
        ["ALL_EQUAL"] = [[new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]],
        // A first cycle with a difference: the marketplace above the panel goes at once.
        ["SOME_DIFFERENT"] = [[new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 3)]],
        // Unknowns: a stock not in the answer (held hourly, K6) and one the send cannot change (Shopify-like locations).
        ["SOME_UNREADABLE"] = [[new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, null, StockNote: MarketplaceComparisonNotes.MultiLocation)]],
        // A first cycle whose read gave a candidate no row (NO_ROW, never "same"), beside a difference.
        ["FIRST_RUN_NO_ROW"] = [[new("A-M", 5, 7), new("B-S", 3, 3)]],
        // Different, then equal: A-M goes in the first cycle and the second cycle's read judges it closed; B-S below the panel
        // waits, is raised in the second cycle and judged closed by the third, whose read is all equal.
        ["DIFFERENT_THEN_EQUAL"] =
        [
            [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)],
            [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)],
            [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]
        ]
    };

    [PostgreSqlTheory]
    [InlineData("ALL_EQUAL")]
    [InlineData("SOME_DIFFERENT")]
    [InlineData("SOME_UNREADABLE")]
    [InlineData("FIRST_RUN_NO_ROW")]
    [InlineData("DIFFERENT_THEN_EQUAL")]
    public async Task HourlyRead_KeepsOnlyRowsThatDifferOrAreUnknown_AndSendsExactlyWhatItSentBefore(string scenario)
    {
        var reads = HourlyScenarios[scenario];
        var before = await HourlyCyclesAsync(keepSameRows: true, reads);
        var after = await HourlyCyclesAsync(keepSameRows: false, reads);

        Assert.Equal(before.Pushes, after.Pushes);
        Assert.Equal(before.Batches, after.Batches);
        Assert.Equal(before.Plans, after.Plans);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Lines, after.Lines);
        Assert.Equal(reads.Length, after.Reads.Count);
        for (var index = 0; index < reads.Length; index++)
        {
            var (kept, dropped) = (before.Reads[index], after.Reads[index]);
            var same = reads[index].Count(line => line.MarketStock == line.PanelStock && line.MarketSale == line.PanelSale);
            // The read's count of "same" results stays; before, every one was a stored row; now none is, and every other row stays.
            Assert.Equal((same, same, false), (kept.SameCounted, kept.SameStored, kept.SameRowsDropped));
            Assert.Equal((same, 0, kept.OtherStored, same > 0), (dropped.SameCounted, dropped.SameStored, dropped.OtherStored, dropped.SameRowsDropped));
        }
    }

    // The scenario that judges a send by the next read: A-M sent in the first cycle is closed by the second read (whose "same"
    // row for A-M was there when it judged), B-S raised in the second is closed by the third; nothing else went.
    [PostgreSqlFact]
    public async Task HourlyRead_DroppingSameRows_StillJudgesTheLastCyclesSendsClosed()
    {
        var trace = await HourlyCyclesAsync(keepSameRows: false, HourlyScenarios["DIFFERENT_THEN_EQUAL"]);
        Assert.Equal(["A-M", "B-S"], trace.Batches.Select(batch => batch.Split(':')[0]).ToList());
        Assert.Contains(trace.Lines, line => line.StartsWith($"0|A-M|{NightlyReadKinds.Different}|{NightlyReconcileOutcomes.Closed}|", StringComparison.Ordinal));
        Assert.Contains(trace.Lines, line => line.StartsWith($"1|B-S|{NightlyReadKinds.Different}|{NightlyReconcileOutcomes.Closed}|", StringComparison.Ordinal));
        Assert.All(trace.Reads, read => Assert.Equal(0, read.SameStored));
    }

    // The deep run of an hourly schedule (Cycle null) and every owner's or nightly read keep their "same" rows: a SHADOW
    // night's proof reads its read again; only an hourly cycle drops them, and only once its plan is saved.
    [PostgreSqlFact]
    public async Task DropSameRows_TouchesOnlyAnHourlyCyclePastItsRead()
    {
        var seed = await SeedAsync();
        var comparisonId = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceComparisonRuns.Add(new MarketplaceComparisonRun { Id = comparisonId, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, BatchId = comparisonId, Scope = "ALL", Fields = "STOCK", Status = MarketplaceComparisonStatuses.Completed, CreatedAt = Start, Purpose = MarketplaceComparisonPurposes.NightlyRead, Version = 1 });
            await db.SaveChangesAsync();
        }
        await CompleteComparisonAsync(seed, comparisonId, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 3)]);
        async Task<int> SameAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == comparisonId && x.Outcome == MarketplaceComparisonOutcomes.Same);
        }
        var configuration = HourlySweepConfiguration();
        async Task DropAsync(string? cycle, string? phase, Microsoft.Extensions.Configuration.IConfiguration? settings = null)
        {
            await using var db = fixture.CreateContext();
            var run = new FullStockReconcileRun { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Status = FullStockReconcilePolicy.Running, Trigger = FullStockReconcilePolicy.ScheduledTrigger, RequestKey = "test", PlannedJson = "[]", Cycle = cycle, Phase = phase };
            await FullStockReconcileHourly.DropSameRowsAsync(db, settings ?? configuration, run, comparisonId, CancellationToken.None);
        }
        await DropAsync(null, FullStockReconcilePhases.Send);
        await DropAsync(FullStockReconcileCycles.Hourly, FullStockReconcilePhases.Read);
        await DropAsync(FullStockReconcileCycles.Hourly, FullStockReconcilePhases.Send, HourlySweepConfiguration(new() { [KeepSameRowsSetting] = "true" }));
        Assert.Equal(2, await SameAsync());
        await DropAsync(FullStockReconcileCycles.Hourly, FullStockReconcilePhases.Done);
        Assert.Equal(0, await SameAsync());
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.MarketplaceComparisonRows.CountAsync(x => x.RunId == comparisonId));
    }
}
