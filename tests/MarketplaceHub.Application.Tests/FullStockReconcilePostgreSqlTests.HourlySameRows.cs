using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PRF-011: an hourly cycle's read keeps no "same" rows once the cycle planned (their count stays; every other result stays
// listed). Each scenario runs on two tenants: one keeps the "same" rows (KeepSameRows, the behaviour before) and one does
// not (or cannot: its delete is refused). The marketplace requests, the batches, the plan results, every line with its
// decision and judgement, and the run figures must be identical; only the stored "same" rows differ. Two turns of one run
// in READ: only one plans. All codes and quantities are made up.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private const string KeepSameRowsSetting = "MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows";

    // One hourly cycle: its read; when its order read finished, in seconds from the read's start (30: caught up; -240: before
    // the read, so a raise seen the hour before is parked); settings in force while it plans.
    private sealed record HourlyStep(ReadLine[] Read, int OrdersReadSeconds = 30, Dictionary<string, string?>? Settings = null);

    // What a scenario sent and decided (compared between the two tenants), and what its reads stored (not compared).
    private sealed record HourlyTrace(List<string> Pushes, List<string> Batches, List<string> Plans, List<string> Runs, List<string> Lines, List<HourlyReadRows> Reads);

    // SameKept: the "same" results still kept beside the rows once the cycle ended (MarketplaceComparisonSameLedger).
    private sealed record HourlyReadRows(int SameCounted, int SameStored, int OtherStored, bool SameRowsDropped, int SameKept = 0);

    // Aside: the read keeps its "same" results beside its rows, as the hourly read does since PRF-011's second step; the
    // database refuses any "same" row of the tenant, so none is ever written.
    private enum SameRows { Kept, Dropped, DeleteRefused, Aside }

    private async Task<HourlyTrace> HourlyCyclesAsync(SameRows mode, IReadOnlyList<HourlyStep> steps)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        if (mode == SameRows.Kept) seed.Run.Settings[KeepSameRowsSetting] = "true";
        var scripted = new Scripted();
        var port = scripted.Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        // A refused delete: the database refuses to delete this tenant's "same" comparison rows (a lock, a deadlock, a timeout).
        // Its names come from the tenant's id only.
        var trigger = $"test_refuse_same_{seed.Run.Tenant.Id:N}";
        async Task DdlAsync(params string[] statements)
        {
            await using var db = fixture.CreateContext();
            foreach (var statement in statements) await db.Database.ExecuteSqlRawAsync(statement);
        }
        if (mode == SameRows.DeleteRefused)
            await DdlAsync($"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused by test'; END $f$",
                $"CREATE TRIGGER {trigger} BEFORE DELETE ON catalog.marketplace_comparison_rows FOR EACH ROW WHEN (OLD.\"TenantId\" = '{seed.Run.Tenant.Id}'::uuid AND OLD.\"Outcome\" = 'SAME') EXECUTE FUNCTION {trigger}()");
        if (mode == SameRows.Aside)
            await DdlAsync($"CREATE FUNCTION {trigger}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'a same row was written'; END $f$",
                $"CREATE TRIGGER {trigger} BEFORE INSERT OR UPDATE ON catalog.marketplace_comparison_rows FOR EACH ROW WHEN (NEW.\"TenantId\" = '{seed.Run.Tenant.Id}'::uuid AND NEW.\"Outcome\" = 'SAME') EXECUTE FUNCTION {trigger}()");
        var plans = new List<string>();
        var runIds = new List<Guid>();
        try
        {
            foreach (var step in steps)
            {
                if (runIds.Count > 0) seed.Run.Clock.Advance(TimeSpan.FromHours(1));
                var cycle = await CycleAsync(seed);
                Assert.Equal(FullStockReconcileCycles.Hourly, cycle!.Cycle);
                runIds.Add(cycle.Id);
                var started = await ReadCycleAsync(seed, port, cycle.Id, step.Read, sameAside: mode == SameRows.Aside);
                // The read's counts, as the comparison job's close writes them from its rows and its kept results.
                await using (var db = fixture.CreateContext())
                {
                    var readId = (await RunRowAsync(cycle.Id)).ReadComparisonRunId!.Value;
                    var same = await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == readId && x.Outcome == MarketplaceComparisonOutcomes.Same)
                        + await MarketplaceComparisonSameLedger.CountAsync(db, seed.Run.Tenant.Id, readId, CancellationToken.None);
                    await db.MarketplaceComparisonRuns.Where(x => x.Id == readId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Same, same));
                }
                await OrdersReadAsync(seed, started.AddSeconds(step.OrdersReadSeconds));
                foreach (var (key, value) in step.Settings ?? []) seed.Run.Settings[key] = value;
                plans.Add((await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"plan-{runIds.Count}"))!.ErrorCode ?? "");
                foreach (var key in (step.Settings ?? []).Keys) seed.Run.Settings.Remove(key);
                await DrainAsync(seed, port, cycle.Id);
            }
        }
        finally
        {
            if (mode is SameRows.DeleteRefused or SameRows.Aside)
                await DdlAsync($"DROP TRIGGER IF EXISTS {trigger} ON catalog.marketplace_comparison_rows", $"DROP FUNCTION IF EXISTS {trigger}()");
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
                view.SameRowsDropped,
                await MarketplaceComparisonSameLedger.CountAsync(db, seed.Run.Tenant.Id, readId, CancellationToken.None)));
        }
        return new(scripted.Pushes, batches, plans, runs, lines, stored);
    }

    private static HourlyStep[] Steps(ReadLine[][] reads) => reads.Select(read => new HourlyStep(read)).ToArray();

    private static readonly Dictionary<string, string?> DiffCapOfOne = new()
    {
        ["MarketplaceSync:FullStockReconcile:Hourly:MaxDiffOffers"] = "1",
        ["MarketplaceSync:FullStockReconcile:Hourly:MaxDiffShare"] = "1",
        ["MarketplaceSync:FullStockReconcile:Hourly:MinDiffCap"] = "0"
    };

    private static readonly Dictionary<string, HourlyStep[]> HourlyScenarios = new(StringComparer.Ordinal)
    {
        // Every offer equal (a first cycle): nothing goes.
        ["ALL_EQUAL"] = Steps([[new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]]),
        // A first cycle with a difference: the marketplace above the panel goes at once.
        ["SOME_DIFFERENT"] = Steps([[new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 3)]]),
        // Unknowns: a stock not in the answer (held hourly, K6) and one the send cannot change (Shopify-like locations).
        ["SOME_UNREADABLE"] = Steps([[new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, null, StockNote: MarketplaceComparisonNotes.MultiLocation)]]),
        // A first cycle whose read gave a candidate no row (NO_ROW, never "same"), beside a difference.
        ["FIRST_RUN_NO_ROW"] = Steps([[new("A-M", 5, 7), new("B-S", 3, 3)]]),
        // Different, then equal: A-M goes in the first cycle and the second cycle's read judges it closed; B-S below the panel
        // waits, is raised in the second cycle and judged closed by the third, whose read is all equal.
        ["DIFFERENT_THEN_EQUAL"] = Steps([
            [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)],
            [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)],
            [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]]),
        // The reviewer's sequence: B-S below the panel seen first (waits); then A-M above goes at once and B-S, seen again
        // with the order read behind, is parked and raised by ParkedAsync after the read's "same" rows went; a turn over the
        // difference cap (sends nothing, K9 skipped); a turn whose read lost listings (ListingsDrop); an all-equal turn that
        // judges the second turn's sends closed.
        ["REVIEW_SEQUENCE"] =
        [
            new([new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)]),
            new([new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)], OrdersReadSeconds: -240),
            new([new("A-S", 0, 0), new("A-M", 5, 8), new("B-S", 3, 6)], Settings: DiffCapOfOne),
            new([new("A-M", 5, 5), new("B-S", 3, 3)]),
            new([new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)])
        ]
    };

    private static void AssertSameSends(HourlyTrace before, HourlyTrace after)
    {
        Assert.Equal(before.Pushes, after.Pushes);
        Assert.Equal(before.Batches, after.Batches);
        Assert.Equal(before.Plans, after.Plans);
        Assert.Equal(before.Runs, after.Runs);
        Assert.Equal(before.Lines, after.Lines);
    }

    private static int SameIn(HourlyStep step) => step.Read.Count(line => line.MarketStock == line.PanelStock && line.MarketSale == line.PanelSale);

    [PostgreSqlTheory]
    [InlineData("ALL_EQUAL")]
    [InlineData("SOME_DIFFERENT")]
    [InlineData("SOME_UNREADABLE")]
    [InlineData("FIRST_RUN_NO_ROW")]
    [InlineData("DIFFERENT_THEN_EQUAL")]
    [InlineData("REVIEW_SEQUENCE")]
    public async Task HourlyRead_KeepsNoSameRows_AndSendsExactlyWhatItSentBefore(string scenario)
    {
        var steps = HourlyScenarios[scenario];
        var before = await HourlyCyclesAsync(SameRows.Kept, steps);
        var after = await HourlyCyclesAsync(SameRows.Dropped, steps);

        AssertSameSends(before, after);
        Assert.Equal(steps.Length, after.Reads.Count);
        for (var index = 0; index < steps.Length; index++)
        {
            var (kept, dropped) = (before.Reads[index], after.Reads[index]);
            var same = SameIn(steps[index]);
            // The read's count of "same" results stays; before, every one was a stored row; now none is, and every other row stays.
            Assert.Equal((same, same, false), (kept.SameCounted, kept.SameStored, kept.SameRowsDropped));
            Assert.Equal((same, 0, kept.OtherStored, same > 0), (dropped.SameCounted, dropped.SameStored, dropped.OtherStored, dropped.SameRowsDropped));
        }
    }

    // PRF-011, second step: the read never writes a "same" row (the database refuses one for this tenant); its "same" results
    // are kept beside the rows. The requests, the batches, the plan results, every line with its decision and judgement (K9's
    // proof by an all-"same" read included) and the run figures are those of the read that wrote every "same" row; the read
    // counts the same "same" results, and once the cycle planned nothing of them is left.
    [PostgreSqlTheory]
    [InlineData("ALL_EQUAL")]
    [InlineData("SOME_DIFFERENT")]
    [InlineData("SOME_UNREADABLE")]
    [InlineData("FIRST_RUN_NO_ROW")]
    [InlineData("DIFFERENT_THEN_EQUAL")]
    [InlineData("REVIEW_SEQUENCE")]
    public async Task HourlyRead_WritesNoSameRow_AndPlansAndSendsExactlyAsTheRowsDid(string scenario)
    {
        var steps = HourlyScenarios[scenario];
        var rows = await HourlyCyclesAsync(SameRows.Kept, steps);
        var aside = await HourlyCyclesAsync(SameRows.Aside, steps);

        AssertSameSends(rows, aside);
        for (var index = 0; index < steps.Length; index++)
        {
            var (kept, asideRead) = (rows.Reads[index], aside.Reads[index]);
            var same = SameIn(steps[index]);
            Assert.Equal((same, same, 0), (kept.SameCounted, kept.SameStored, kept.SameKept));
            Assert.Equal((same, 0, kept.OtherStored, 0), (asideRead.SameCounted, asideRead.SameStored, asideRead.OtherStored, asideRead.SameKept));
            Assert.Equal(same > 0, asideRead.SameRowsDropped);
        }
    }

    // What the reviewer's sequence itself does: the parked raise goes after the delete, the cap and the lost listings send
    // nothing and judge nothing, and the all-equal turn closes the second turn's two sends.
    [PostgreSqlFact]
    public async Task HourlyRead_ReviewSequence_ParkedRaiseGoes_BreakersHold_AndTheLastTurnClosesTheSends()
    {
        var trace = await HourlyCyclesAsync(SameRows.Dropped, HourlyScenarios["REVIEW_SEQUENCE"]);
        Assert.Equal(["A-M", "B-S"], trace.Batches.Select(batch => batch.Split(':')[0]).ToList());
        Assert.Equal(["FULL_STOCK_RECONCILE_COMPLETED", "FULL_STOCK_BATCH_QUEUED", "FULL_STOCK_RECONCILE_COMPLETED", "FULL_STOCK_RECONCILE_COMPLETED", "FULL_STOCK_RECONCILE_COMPLETED"], trace.Plans);
        Assert.Contains(trace.Runs, run => run.StartsWith($"2|{FullStockReconcilePolicy.Completed}|{FullStockReconcilePhases.Done}|{HourlyBreakers.DiffCap}|", StringComparison.Ordinal));
        Assert.Contains(trace.Runs, run => run.StartsWith($"3|{FullStockReconcilePolicy.Completed}|{FullStockReconcilePhases.Done}|{HourlyBreakers.ListingsDrop}|", StringComparison.Ordinal));
        Assert.Contains(trace.Lines, line => line.StartsWith($"1|A-M|{NightlyReadKinds.Different}|{NightlyReconcileOutcomes.Closed}|", StringComparison.Ordinal));
        Assert.Contains(trace.Lines, line => line.StartsWith($"1|B-S|{NightlyReadKinds.Different}|{NightlyReconcileOutcomes.Closed}|", StringComparison.Ordinal));
        Assert.All(trace.Reads, read => Assert.Equal(0, read.SameStored));
    }

    // Review item 1: the database refuses the delete after the plan was saved. The cycle neither fails nor changes: the same
    // requests, batches, plan results, lines and figures as when the rows are kept; the rows simply stay.
    [PostgreSqlTheory]
    [InlineData("DIFFERENT_THEN_EQUAL")]
    [InlineData("REVIEW_SEQUENCE")]
    public async Task HourlyRead_ARefusedDelete_NeitherFailsTheCycleNorChangesTheSend(string scenario)
    {
        var steps = HourlyScenarios[scenario];
        var before = await HourlyCyclesAsync(SameRows.Kept, steps);
        var refused = await HourlyCyclesAsync(SameRows.DeleteRefused, steps);
        AssertSameSends(before, refused);
        for (var index = 0; index < steps.Length; index++)
            Assert.Equal((SameIn(steps[index]), false), (refused.Reads[index].SameStored, refused.Reads[index].SameRowsDropped));
    }

    // Review item 2: two turns of one run in READ (the first turn's lease ran out; the retry loaded the run before the first
    // one's plan was saved). The first plans, judges the previous cycle and drops the "same" rows; the late turn finds the
    // run claimed and touches nothing: the lines stay, the previous cycle's judgement stays, no batch is added.
    [PostgreSqlFact]
    public async Task HourlyRead_ALateSecondTurnOfTheSameRead_PlansNothing_AndDeletesNothing()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var first = await CycleAsync(seed);
        var read = await ReadCycleAsync(seed, port, first!.Id, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)]);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan-1");
        await DrainAsync(seed, port, first.Id);

        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var second = await CycleAsync(seed);
        var read2 = await ReadCycleAsync(seed, port, second!.Id, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)]);
        await OrdersReadAsync(seed, read2.AddSeconds(30));
        // The late turn loads the run while it still reads.
        await using var late = fixture.CreateContext();
        var stale = await late.FullStockReconcileRuns.SingleAsync(x => x.Id == second.Id);
        var connection = await late.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seed.Run.Connection.Id);
        Assert.Equal(FullStockReconcilePhases.Read, stale.Phase);
        // The first turn plans: A-M again (not reflected), B-S raised.
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan-2"))!.ErrorCode);
        var linesBefore = (await LinesAsync(second.Id)).Select(x => $"{x.Id}|{x.Outcome}|{x.UpdatedAt:O}").Order(StringComparer.Ordinal).ToList();
        var judgedBefore = (await LinesAsync(first.Id)).Select(x => $"{x.Id}|{x.Outcome}|{x.OutcomeNote}|{x.UpdatedAt:O}").Order(StringComparer.Ordinal).ToList();
        var batchesBefore = (await BatchJobsAsync(seed)).Count;
        Assert.NotEmpty(linesBefore);

        var result = await FullStockReconcileNightly.RoundAsync(late, HourlySweepConfiguration(), stale, connection, seed.Run.Clock.GetUtcNow(), "late", null, CancellationToken.None);
        Assert.Equal(FullStockReconcileNightly.PlanTakenCode, result!.ErrorCode);
        Assert.Equal(linesBefore, (await LinesAsync(second.Id)).Select(x => $"{x.Id}|{x.Outcome}|{x.UpdatedAt:O}").Order(StringComparer.Ordinal).ToList());
        Assert.Equal(judgedBefore, (await LinesAsync(first.Id)).Select(x => $"{x.Id}|{x.Outcome}|{x.OutcomeNote}|{x.UpdatedAt:O}").Order(StringComparer.Ordinal).ToList());
        Assert.Equal(batchesBefore, (await BatchJobsAsync(seed)).Count);
        Assert.Equal(FullStockReconcilePhases.Send, (await RunRowAsync(second.Id)).Phase);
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
        // A "same" result kept beside the rows (an hourly read since PRF-011's second step) goes by the same rule.
        await using (var db = fixture.CreateContext())
        {
            MarketplaceComparisonSameLedger.AddRead(db, seed.Run.Tenant.Id, comparisonId, [new(seed.Variants["A-S"], 3, "A-S", "0", [])], Start);
            await db.SaveChangesAsync();
        }
        async Task<int> SameAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.MarketplaceComparisonRows.CountAsync(x => x.RunId == comparisonId && x.Outcome == MarketplaceComparisonOutcomes.Same)
                + await MarketplaceComparisonSameLedger.CountAsync(db, seed.Run.Tenant.Id, comparisonId, CancellationToken.None);
        }
        var configuration = HourlySweepConfiguration();
        async Task DropAsync(string? cycle, string? phase, Microsoft.Extensions.Configuration.IConfiguration? settings = null)
        {
            await using var db = fixture.CreateContext();
            var run = new FullStockReconcileRun { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Status = FullStockReconcilePolicy.Running, Trigger = FullStockReconcilePolicy.ScheduledTrigger, RequestKey = "test", PlannedJson = "[]", Cycle = cycle, Phase = phase };
            await FullStockReconcileHourly.DropSameRowsAsync(db, settings ?? configuration, run, comparisonId);
        }
        await DropAsync(null, FullStockReconcilePhases.Send);
        await DropAsync(FullStockReconcileCycles.Hourly, FullStockReconcilePhases.Read);
        await DropAsync(FullStockReconcileCycles.Hourly, FullStockReconcilePhases.Send, HourlySweepConfiguration(new() { [KeepSameRowsSetting] = "true" }));
        Assert.Equal(3, await SameAsync());
        await DropAsync(FullStockReconcileCycles.Hourly, FullStockReconcilePhases.Done);
        Assert.Equal(0, await SameAsync());
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.MarketplaceComparisonRows.CountAsync(x => x.RunId == comparisonId));
    }
}
