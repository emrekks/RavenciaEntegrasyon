using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Kontrolü (Gecelik)", phase A4 (plan of 2 Dec 2026, §6): the morning summary, the problem record of the lines
// a night left open, and the gate in one place. Nothing here writes to a marketplace. Made-up codes and quantities.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // One DIFF night started by hand: read, plan, send, proof (a second proof when the first finds lines on their way).
    private async Task<Guid> NightAsync(Seed seed, GoldenMarketplace port, ReadLine[] read, ReadLine[] proof)
    {
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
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
            await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).VerifyComparisonRunId!.Value, proof);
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

    // §6.3: a night that leaves lines open opens one record per connection (kind, connection, the run as subject, the lines
    // as its count); more lines the next night ring again; "Görüldü" holds while the count does not grow, for a day; a clean
    // night closes it by itself; the lines it points to are the run's open ones.
    [PostgreSqlFact]
    public async Task OpenLines_AreOneProblemPerConnection_ThatGrowsHoldsASeenMarkForADay_AndClosesOnACleanNight()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ReconcileOpenDiff, seed.Run.Connection.Id, first.ToString("N"), 1, 1), (issue.Status, issue.Kind, issue.ConnectionId, issue.Subject, issue.OccurrenceCount, issue.OpenCount));
        Assert.Contains("1 teklifin farkı kapanmadı", issue.Summary, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, await OperationalProblems.Counted(db, seed.Run.Tenant.Id).CountAsync(x => x.Kind == OperationalIssueKinds.ReconcileOpenDiff));
            var lines = (await Service(db).LinesAsync(seed.Run.Tenant.Id, first, true, CancellationToken.None)).Value!;
            Assert.Equal((NightlyReconcileOutcomes.NotReflected, "OPEN"), (Assert.Single(lines).Outcome, lines[0].OutcomeKind));
            // The bell announces it once.
            await OperationalIssueAlerts.RaiseAsync(db, seed.Run.Clock.GetUtcNow(), CancellationToken.None);
            await OperationalIssueAlerts.RaiseAsync(db, seed.Run.Clock.GetUtcNow(), CancellationToken.None);
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.Payload != null && x.Payload.Contains(OperationalIssueAlerts.Token(issue.Id, 1))));
        }

        // More lines the next night: a new open for the bell.
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((2, 2), (issue.OccurrenceCount, issue.OpenCount));

        // Marked seen: the same count the next night keeps the mark...
        await using (var db = fixture.CreateContext())
            await db.OperationalIssues.Where(x => x.Id == issue.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.AcknowledgedAt, seed.Run.Clock.GetUtcNow()));
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        Assert.NotNull((await OpenDiffIssueAsync(seed))!.AcknowledgedAt);
        // ...a day after the mark it counts again.
        seed.Run.Clock.Advance(TimeSpan.FromHours(25));
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Null(issue.AcknowledgedAt);
        Assert.Equal(3, issue.OpenCount);

        // A clean night closes it by itself.
        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (issue.Status, issue.ResolutionKind));
    }

    // A night whose read fell back proves nothing: the record stays as it was.
    [PostgreSqlFact]
    public async Task ANightThatFellBack_LeavesTheRecordAsItWas()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var before = (await OpenDiffIssueAsync(seed))!;
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, [], MarketplaceComparisonStatuses.Failed, "Pazaryeri okuması reddedildi");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "fallback");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        var after = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((before.Status, before.OccurrenceCount, before.Subject, before.LastSeenAt), (after.Status, after.OccurrenceCount, after.Subject, after.LastSeenAt));
    }

    // The morning summary: per connection its way, its last night's line and the gate (one place); PTT AVM says FULL or
    // SHADOW only.
    [PostgreSqlFact]
    public async Task MorningSummary_GivesTheLastNightsLine_TheGate_AndPttAvmsRule()
    {
        var seed = await SeedAsync("TRENDYOL", false, ("PTTAVM", "ACTIVE", true));
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed);
        await using var db = fixture.CreateContext();
        var summary = await Service(db).NightlyAsync(seed.Run.Tenant.Id, CancellationToken.None);
        var trendyol = summary.Single(x => x.ConnectionId == seed.Run.Connection.Id);
        Assert.True(trendyol.DiffAllowed);
        Assert.Equal(FullStockReconcileModes.Diff, trendyol.LastRun!.Mode);
        Assert.Equal("3 okundu · 2 aynı · 1 fark (1 stok / 0 fiyat) · 1 gönderildi · 1 kapandı · 0 kapanmadı · 0 okunamadı", trendyol.Line);
        Assert.False(trendyol.Gate.Ready);
        var ptt = summary.Single(x => x.ConnectionId == seed.Extra["PTTAVM"]);
        Assert.Equal((false, FullStockReconcileModes.PttAvmDiffRefused, (string?)null), (ptt.DiffAllowed, ptt.DiffRefusedReason, ptt.Line));
        Assert.Equal([FullStockReconcileModes.PttAvmDiffRefused], ptt.Gate.Reasons);
        Assert.False(ptt.Gate.Ready);
    }
}
