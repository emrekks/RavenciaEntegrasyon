using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Kontrolü (Gecelik)", phase A4 (plan of 2 Dec 2026, §6): the morning summary, the problem record of the lines
// the nights really left open, and the gate in one place. Nothing here writes to a marketplace. Made-up codes and quantities.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private enum ProofEnd { Judged, Failed, Ended }

    // One night of the schedule (a DIFF run whose trigger is the schedule's): read, plan, send, proof (a second proof when the
    // first finds lines on their way), or a proof that fails or that the owner ends.
    private async Task<Guid> NightAsync(Seed seed, GoldenMarketplace port, ReadLine[] read, ReadLine[] proof, ProofEnd end = ProofEnd.Judged, string mode = FullStockReconcileModes.Diff)
    {
        var runId = await StartModeAsync(seed, mode);
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ScheduledTrigger));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, read);
        var planned = (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode;
        if (planned == "FULL_STOCK_RECONCILE_COMPLETED") return runId;
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(attempt == 0 ? 16 : 31));
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"verify-{attempt}");
            var verifyId = (await RunRowAsync(runId)).VerifyComparisonRunId!.Value;
            if (end == ProofEnd.Ended)
            {
                await using var db = fixture.CreateContext();
                Assert.True((await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
                break;
            }
            if (end == ProofEnd.Failed) await CompleteComparisonAsync(seed, verifyId, [], MarketplaceComparisonStatuses.Failed, "Pazaryeri okuması reddedildi");
            else await CompleteComparisonAsync(seed, verifyId, proof);
            if ((await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"proved-{attempt}"))!.ErrorCode != "FULL_STOCK_NIGHTLY_VERIFY_AGAIN") break;
        }
        Assert.Equal(FullStockReconcilePhases.Done, (await RunRowAsync(runId)).Phase);
        return runId;
    }

    private async Task<OperationalIssue?> OpenDiffIssueAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == FullStockReconcileIssues.Key(seed.Run.Connection.Id));
    }

    private static readonly ReadLine[] ReadTwoDifferent = [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 4)];
    // A stock the read could not see (no stock in the answer): the proof cannot judge it either (PTT AVM's nightly case).
    private static readonly ReadLine[] ReadAmUnknown = [new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, 3)];

    // §6.3: lines that really did not close open one record per connection only on the second night in a row; a small change
    // of the count rings nothing; "Görüldü" holds while the count does not grow clearly; a clean night closes it.
    [PostgreSqlFact]
    public async Task OpenLines_OpenOnTheSecondNight_RingOnlyOnClearGrowth_AndCloseOnACleanNight()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        Assert.Equal(1, FullStockReconcileNightly.Tally((await RunRowAsync(first)).OutcomeJson)[NightlyReconcileOutcomes.ProblemCountKey]);
        // One night's difference is no problem yet.
        Assert.Null(await OpenDiffIssueAsync(seed));

        var second = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ReconcileOpenDiff, seed.Run.Connection.Id, 1, 1), (issue.Status, issue.Kind, issue.ConnectionId, issue.OccurrenceCount, issue.OpenCount));
        Assert.Equal($"Son gece kontrolünde 1 teklifin farkı kapanmadı: {Model}.", issue.Summary);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await OperationalProblems.Counted(db, seed.Run.Tenant.Id).CountAsync(x => x.Kind == OperationalIssueKinds.ReconcileOpenDiff));
            var openLine = Assert.Single((await Service(db).LinesAsync(seed.Run.Tenant.Id, second, true, CancellationToken.None)).Value!);
            Assert.Equal((NightlyReconcileOutcomes.NotReflected, true), (openLine.Outcome, openLine.Problem));
            await OperationalIssueAlerts.RaiseAsync(db, seed.Run.Clock.GetUtcNow(), CancellationToken.None);
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.Payload != null && x.Payload.Contains(OperationalIssueAlerts.Token(issue.Id, 1))));
            // The overview and the morning summary show the record's own count.
            Assert.Equal(1, Assert.Single((await Service(db).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).OpenDiffProblem);
            Assert.Equal(1, (await Service(db).NightlyAsync(seed.Run.Tenant.Id, CancellationToken.None)).Single(x => x.ConnectionId == seed.Run.Connection.Id).OpenDiffProblem);
        }

        // One more line is no clear growth: the count follows, the bell stays quiet.
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((2, 1), (issue.OccurrenceCount, issue.OpenCount));

        // Marked seen at 2: the same count keeps the mark.
        await using (var db = fixture.CreateContext())
            await db.OperationalIssues.Where(x => x.Id == issue.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.AcknowledgedAt, seed.Run.Clock.GetUtcNow()).SetProperty(x => x.AcknowledgedStateCode, "2"));
        seed.Run.Clock.Advance(TimeSpan.FromHours(25));
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        Assert.NotNull((await OpenDiffIssueAsync(seed))!.AcknowledgedAt);

        // A clean night closes it by itself.
        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (issue.Status, issue.ResolutionKind));
    }

    // n11, 20 Dec 2026 (MarketplaceComparisonPolicy.DiscountShown): a sale price n11 took and shows discounted was a difference every
    // night (sent, applied, read lower again: NOT_REFLECTED), so the record opened ("9 teklifin farkı kapanmadı"). Read as unknown with
    // its reason, the next judged night sends nothing for it, leaves no open line and closes the record by itself.
    [PostgreSqlFact]
    public async Task APriceTheMarketplaceShowsDiscounted_IsNoOpenLine_AndTheNextNightClosesTheRecord()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        ReadLine[] lower = [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 452.43m), new("B-S", 3, 3)];
        await NightAsync(seed, port, lower, lower);
        await NightAsync(seed, port, lower, lower);
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Open, 1), (issue.Status, issue.OccurrenceCount));
        async Task<int> SendsAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        }
        var sendsBefore = await SendsAsync();

        ReadLine[] shown = [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 452.43m, SaleNote: MarketplaceComparisonNotes.MarketplaceDiscountShown), new("B-S", 3, 3)];
        var night = await NightAsync(seed, port, shown, shown);

        Assert.Equal(sendsBefore, await SendsAsync());
        var tally = FullStockReconcileNightly.Tally((await RunRowAsync(night)).OutcomeJson);
        Assert.Equal((1, 0), (tally[NightlyReconcileOutcomes.ProvenKey], tally[NightlyReconcileOutcomes.ProblemCountKey]));
        var line = Assert.Single(await LinesAsync(night));
        Assert.Equal((seed.Variants["A-M"], NightlyReconcileOutcomes.NotSendable, MarketplaceComparisonNotes.MarketplaceDiscountShown), (line.VariantId, line.Outcome, line.OutcomeNote));
        issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (issue.Status, issue.ResolutionKind));
    }

    [Fact]
    public void Growth_RingsOnlyWhenClear()
    {
        Assert.False(FullStockReconcileIssues.Grew(40, 38));
        Assert.False(FullStockReconcileIssues.Grew(40, 41));
        Assert.False(FullStockReconcileIssues.Grew(40, 49));
        Assert.True(FullStockReconcileIssues.Grew(40, 50));
        Assert.False(FullStockReconcileIssues.Grew(1, 5));
        Assert.True(FullStockReconcileIssues.Grew(1, 6));
    }

    private sealed class FixedLater(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Lines the proof could not judge (PTT AVM's values-only listings every night) are no problem: nights of them open nothing.
    [PostgreSqlFact]
    public async Task NightsOfUnprovenLinesOnly_OpenNothing()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
        await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
        var run = await RunRowAsync(first);
        Assert.Equal((1, 0), (run.NotProvenCount, FullStockReconcileNightly.Tally(run.OutcomeJson)[NightlyReconcileOutcomes.ProblemCountKey]));
        Assert.Null(await OpenDiffIssueAsync(seed));
    }

    // A night that did not judge (its read fell back, its proof failed, it was ended in its proof), a manual run and a FULL run
    // leave the record as it was; so does switching the connection to FULL, which reads nothing back (C-01), and the record's age. A read
    // that finds the difference gone closes it, and one that still shows it opens it again, naming the model.
    [PostgreSqlTheory]
    [InlineData("FALLBACK")]
    [InlineData("PROOF_FAILED")]
    [InlineData("ENDED")]
    [InlineData("MANUAL")]
    public async Task ANightThatDidNotJudge_LeavesTheRecord_AndOnlyAReadClosesIt(string how)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var before = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal(IssueStatus.Open, before.Status);
        if (how == "FALLBACK")
        {
            var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
            await using (var db = fixture.CreateContext())
                await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ScheduledTrigger));
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
            await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, [], MarketplaceComparisonStatuses.Failed, "Pazaryeri okuması reddedildi");
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "fallback");
            await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
            Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        }
        else if (how == "MANUAL")
        {
            // A clean manual run: it would close the record if it counted.
            var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
            await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ProofAllClosed);
            Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        }
        else await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed, how == "ENDED" ? ProofEnd.Ended : ProofEnd.Failed);
        var after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((before.Status, before.OccurrenceCount, before.LastSeenAt), (after.Status, after.OccurrenceCount, after.LastSeenAt));

        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1, 0, FullStockReconcileModes.Full), CancellationToken.None)).Succeeded);
        after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((before.Status, before.OccurrenceCount, before.LastSeenAt), (after.Status, after.OccurrenceCount, after.LastSeenAt));
        await using (var db = fixture.CreateContext())
        {
            await new OperationalIssueRetentionService(db, new FixedLater(seed.Run.Clock.GetUtcNow().AddDays(60))).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
            Assert.NotEqual(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
            // Closed the way the switch to FULL used to close it, with the difference still there.
            await db.OperationalIssues.Where(x => x.Id == after.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolutionKind, OperationalIssueKinds.ResolvedAuto));
        }
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Open, null, $"Son gece kontrolünde 1 teklifin farkı kapanmadı: {Model}."), (after.Status, after.ResolutionKind, after.Summary));
        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.ResolutionKind));
    }

    // A SHADOW night ended in its proof has no gate figure: it is no clean night for the gate.
    [PostgreSqlFact]
    public async Task AShadowNightEndedInItsProof_IsNoCleanNightForTheGate()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed, ProofEnd.Ended, FullStockReconcileModes.Shadow);
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, Assert.Single((await Service(db).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).Gate!.Nights);
        await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed, mode: FullStockReconcileModes.Shadow);
        await using (var check = fixture.CreateContext())
            Assert.Equal(1, Assert.Single((await Service(check).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).Gate!.Nights);
    }

    // The morning summary: per connection its way, its last scheduled night's line and the gate (one place); PTT AVM says FULL
    // or SHADOW only; a manual run is not "the last night".
    [PostgreSqlFact]
    public async Task MorningSummary_GivesTheLastNightsLine_TheGate_AndPttAvmsRule()
    {
        var seed = await SeedAsync("TRENDYOL", false, ("PTTAVM", "ACTIVE", true));
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed);
        var manual = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(manual)).ReadComparisonRunId!.Value, ProofAllClosed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await using var db = fixture.CreateContext();
        var summary = await Service(db).NightlyAsync(seed.Run.Tenant.Id, CancellationToken.None);
        var trendyol = summary.Single(x => x.ConnectionId == seed.Run.Connection.Id);
        Assert.True(trendyol.DiffAllowed);
        Assert.NotEqual(manual, trendyol.LastRun!.Id);
        Assert.Equal("3 okundu, 2 aynı, 1 fark (1 stok / 0 fiyat), 1 gönderildi, 1 kapandı, 0 kapanmadı, 0 okunamadı", trendyol.Line);
        Assert.Equal((0, true), (trendyol.OpenDiffProblem, trendyol.LastRun.Nightly!.Proven));
        Assert.False(trendyol.Gate.Ready);
        // The overview shows the newest run (the manual one) and, beside it, the same last night. The service's clock is frozen, so
        // both runs carry one CreatedAt; without index scans PostgreSQL met the night first and took it for the newest.
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET enable_indexscan = off");
        var overview = (await Service(db).OverviewAsync(seed.Run.Tenant.Id, null, CancellationToken.None)).Value!.Single(x => x.ConnectionId == seed.Run.Connection.Id);
        Assert.Equal((manual, trendyol.LastRun.Id), (overview.Run!.Id, overview.LastNightly!.Id));
        Assert.Equal((trendyol.LastRun.CompletedAt, trendyol.LastRun.Nightly.Line), (overview.LastNightly.CompletedAt, overview.LastNightly.Nightly!.Line));
        var ptt = summary.Single(x => x.ConnectionId == seed.Extra["PTTAVM"]);
        Assert.Equal((false, FullStockReconcileModes.PttAvmDiffRefused, (string?)null), (ptt.DiffAllowed, ptt.DiffRefusedReason, ptt.Line));
        Assert.Equal([FullStockReconcileModes.PttAvmDiffRefused], ptt.Gate.Reasons);
        Assert.False(ptt.Gate.Ready);
    }
}
