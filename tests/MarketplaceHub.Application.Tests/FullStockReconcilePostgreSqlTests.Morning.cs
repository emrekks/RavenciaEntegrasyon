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

    // One night of the schedule (a DIFF run whose trigger is the schedule's; byHand: the owner's own start): read, plan, send, proof (a second proof when the
    // first finds lines on their way), or a proof that fails or that the owner ends.
    private async Task<Guid> NightAsync(Seed seed, GoldenMarketplace port, ReadLine[] read, ReadLine[] proof, ProofEnd end = ProofEnd.Judged, string mode = FullStockReconcileModes.Diff,
        bool byHand = false)
    {
        var runId = await StartModeAsync(seed, mode);
        await using (var db = fixture.CreateContext())
            if (!byHand) await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ScheduledTrigger));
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
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Diff);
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

    // A night that did not judge (its read fell back, its proof failed, it was ended in its proof) and a FULL run
    // leave the record as it was; so does switching the connection to FULL, which reads nothing back (C-01), and the record's age. A read
    // that finds the difference gone closes it, and one that still shows it opens it again, naming the model.
    [PostgreSqlTheory]
    [InlineData("FALLBACK")]
    [InlineData("PROOF_FAILED")]
    [InlineData("ENDED")]
    public async Task ANightThatDidNotJudge_LeavesTheRecord_AndOnlyAReadClosesIt(string how)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Diff);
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
        else await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed, how == "ENDED" ? ProofEnd.Ended : ProofEnd.Failed);
        var after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((before.Status, before.OccurrenceCount, before.LastSeenAt), (after.Status, after.OccurrenceCount, after.LastSeenAt));

        await ScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Full);
        after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((before.Status, before.OccurrenceCount, before.LastSeenAt), (after.Status, after.OccurrenceCount, after.LastSeenAt));
        await using (var db = fixture.CreateContext())
        {
            await new OperationalIssueRetentionService(db, new FixedLater(seed.Run.Clock.GetUtcNow().AddDays(60))).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
            Assert.NotEqual(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
            // Closed the way the switch to FULL used to close it, with the difference still there.
            await db.OperationalIssues.Where(x => x.Id == after.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.ResolutionKind, OperationalIssueKinds.ResolvedAuto));
        }
        await ScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Diff);
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Open, null, $"Son gece kontrolünde 1 teklifin farkı kapanmadı: {Model}."), (after.Status, after.ResolutionKind, after.Summary));
        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.ResolutionKind));
    }

    private async Task ScheduleAsync(Seed seed, string frequency, string mode, string? cycleMode = null)
    {
        await using var db = fixture.CreateContext();
        Assert.True((await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(frequency, 11, 1, 0, mode, cycleMode), CancellationToken.None)).Succeeded);
    }

    // A control started by hand closes the record as a night does, with the owner's schedule on FULL too: only when it read the whole list and
    // every difference the nights left open is gone. It changes no count and opens nothing.
    [PostgreSqlTheory]
    [InlineData(FullStockReconcileModes.Diff)]
    [InlineData(FullStockReconcileModes.Shadow)]
    public async Task AControlStartedByHand_ClosesTheRecord_OnlyWhenItReadEveryDifferenceGone(string mode)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Diff);
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent, byHand: true);
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent, byHand: true);
        Assert.Null(await OpenDiffIssueAsync(seed));
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await ScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Full);
        async Task StaysAsync()
        {
            var issue = (await OpenDiffIssueAsync(seed))!;
            Assert.Equal((IssueStatus.Open, 1, 1), (issue.Status, issue.OccurrenceCount, issue.OpenCount));
        }

        // Still there; not read this time; a proof that failed.
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent, mode: mode, byHand: true);
        await StaysAsync();
        await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown, mode: mode, byHand: true);
        await StaysAsync();
        await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed, ProofEnd.Failed, mode, byHand: true);
        await StaysAsync();
        // A run that read chosen models only says nothing of the rest.
        await using (var db = fixture.CreateContext())
        {
            var last = await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).FirstAsync();
            await db.MarketplaceComparisonRuns.Where(x => x.Id == last.ReadComparisonRunId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Scope, MarketplaceComparisonPolicy.ScopeModels));
            last.OutcomeJson = $$"""{"{{NightlyReconcileOutcomes.ProvenKey}}":1,"{{NightlyReconcileOutcomes.ProblemCountKey}}":0}""";
            await db.FullStockReconcileLines.Where(x => x.RunId == last.Id).ExecuteDeleteAsync();
            await FullStockReconcileIssues.RecordAsync(db, last, seed.Run.Clock.GetUtcNow(), CancellationToken.None);
        }
        await StaysAsync();

        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed, mode: mode, byHand: true);

        var closed = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed.Status, closed.ResolutionKind));
        Assert.StartsWith("Son gece kontrolünde 1 teklifin farkı kapanmamıştı. Elle başlatılan kontrolde (", closed.Summary, StringComparison.Ordinal);
    }

    // While no control that reads is scheduled the open record says so, with the last read's time and what the owner can do; a reading
    // schedule takes the note out. A record from before the note gets it in the daily upkeep.
    [PostgreSqlFact]
    public async Task AnOpenRecord_SaysThatNothingChecksItAnyMore_WhileNoReadingControlIsScheduled()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Diff);
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var last = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var plain = $"Son gece kontrolünde 1 teklifin farkı kapanmadı: {Model}.";
        async Task<string> SummaryAsync() => (await OpenDiffIssueAsync(seed))!.Summary;
        async Task<string> NoteAsync(Guid runId) => NightlySummaryText.NotChecked(plain,
            TimeZoneInfo.ConvertTime((await RunRowAsync(runId)).CompletedAt!.Value, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul")), true);
        Assert.Equal(plain, await SummaryAsync());
        var note = await NoteAsync(last);
        seed.Run.Clock.Advance(TimeSpan.FromHours(30));

        foreach (var (frequency, mode, cycle, reads) in new (string, string, string?, bool)[]
        {
            (FullStockReconcilePolicy.Daily, FullStockReconcileModes.Full, null, false), (FullStockReconcilePolicy.Off, FullStockReconcileModes.Diff, null, false),
            (FullStockReconcilePolicy.Daily, FullStockReconcileModes.Shadow, null, true), (FullStockReconcilePolicy.Off, FullStockReconcileModes.Full, null, false),
            (FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Full, FullStockReconcileModes.Shadow, true), (FullStockReconcilePolicy.Weekly, FullStockReconcileModes.Diff, null, true)
        })
        {
            await ScheduleAsync(seed, frequency, mode, cycle);
            Assert.Equal(reads ? plain : note, await SummaryAsync());
        }

        await using (var db = fixture.CreateContext())
        {
            await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Frequency, FullStockReconcilePolicy.Off));
            await new OperationalIssueRetentionService(db, seed.Run.Clock).RefreshOpenDifferencesAsync(true, CancellationToken.None);
        }
        Assert.Equal(note, await SummaryAsync());
        // A control started by hand that still sees the difference is the last time it was looked at.
        var manual = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent, byHand: true);
        Assert.Equal(await NoteAsync(manual), await SummaryAsync());
        Assert.NotEqual(note, await SummaryAsync());
    }

    // A schedule that reads but cannot start (the writes are off: the start's own condition, a SHADOW night too) says so, and nothing of
    // switching them on; the upkeep takes the note out once they are on again.
    [PostgreSqlTheory]
    [InlineData(FullStockReconcileModes.Shadow)]
    [InlineData(FullStockReconcileModes.Diff)]
    public async Task AnOpenRecord_SaysThatTheControlCannotRun_WhileTheWritesAreOff(string mode)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, mode, 3);
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var plain = (await OpenDiffIssueAsync(seed))!.Summary;
        async Task<string> UpkeepAsync(bool globalWrites = true)
        {
            await using var db = fixture.CreateContext();
            await new OperationalIssueRetentionService(db, seed.Run.Clock).RefreshOpenDifferencesAsync(globalWrites, CancellationToken.None);
            return (await OpenDiffIssueAsync(seed))!.Summary;
        }
        async Task PoliciesAsync(bool enabled)
        {
            await using var db = fixture.CreateContext();
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == seed.Run.Tenant.Id && x.ResourceType == MarketplaceExternalWritePolicies.Price).ExecuteUpdateAsync(set => set.SetProperty(x => x.Enabled, enabled));
        }
        async Task MasterAsync(string settings)
        {
            await using var db = fixture.CreateContext();
            await db.PlatformConnections.Where(x => x.Id == seed.Run.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.SettingsJson, settings));
        }
        void Says(string reason, string summary)
        {
            Assert.StartsWith($"{plain} Bu fark artık kontrol edilmiyor: {reason} olduğu için Stok ve Fiyat Kontrolü çalışamıyor, en son ", summary, StringComparison.Ordinal);
            Assert.EndsWith("tarihinde bakıldı.", summary, StringComparison.Ordinal);
        }
        Assert.Equal(plain, await UpkeepAsync());

        await PoliciesAsync(false);
        Says("otomatik fiyat-stok yazması kapalı", await UpkeepAsync());
        // The night really does not start: its slot closes with the same reason.
        await using (var db = fixture.CreateContext())
        {
            // 03:05 of the next day in Istanbul, five minutes past the slot.
            var slot = new DateTimeOffset(Start.UtcDateTime.Date.AddDays(1), TimeSpan.Zero).AddMinutes(5);
            var before = await db.FullStockReconcileRuns.CountAsync(x => x.TenantId == seed.Run.Tenant.Id);
            await FullStockReconcileRuns.SweepAsync(db, SweepConfiguration(), slot, CancellationToken.None);
            Assert.Equal(before, await db.FullStockReconcileRuns.CountAsync(x => x.TenantId == seed.Run.Tenant.Id));
            Assert.Equal("Otomatik fiyat-stok yazması kapalı.", await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).Select(x => x.LastSkipReason).SingleAsync());
        }
        await PoliciesAsync(true);
        Assert.Equal(plain, await UpkeepAsync());

        await MasterAsync("{\"ExternalWritesEnabled\":false}");
        Says("bağlantının dış yazma ana anahtarı kapalı", await UpkeepAsync());
        await MasterAsync("{\"ExternalWritesEnabled\":true}");
        Says("dış yazma sistem genelinde kapalı", await UpkeepAsync(globalWrites: false));
        Assert.Equal(plain, await UpkeepAsync());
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
