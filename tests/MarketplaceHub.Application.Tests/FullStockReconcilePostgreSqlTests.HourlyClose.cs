using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 20 Dec 2026 ("eski hata sonraki başarıyla düşer"; live: n11's record "9 teklifin farkı kapanmadı" stayed open after the
// 02:15 hourly cycle read all 3,370 listings with no difference left): a scheduled hourly cycle that read the whole list, tripped
// no breaker and found nothing open closes the nightly open-differences record (HourlyReconcilePolicy.ClearsOpenDiff,
// FullStockReconcileIssues.CloseByHourlyAsync). An incomplete read, a stopped cycle or a fallback closes nothing; an hourly cycle
// never opens the record or changes its count. Made-up codes and values.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // The record as two judged nights left it.
    private async Task OpenRecordAsync(Seed seed, int count)
    {
        await using var db = fixture.CreateContext();
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Run.Tenant.Id,
            DedupeKey = FullStockReconcileIssues.Key(seed.Run.Connection.Id),
            Code = FullStockReconcileIssues.Code,
            Kind = OperationalIssueKinds.ReconcileOpenDiff,
            ConnectionId = seed.Run.Connection.Id,
            Subject = count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Summary = NightlySummaryText.IssueSummary(count),
            Status = IssueStatus.Open,
            FirstSeenAt = Start.AddDays(-1),
            LastSeenAt = Start.AddHours(-10),
            OccurrenceCount = count
        });
        await db.SaveChangesAsync();
    }

    // Every candidate read: two the same, one whose sale price n11 shows discounted (an unknown the send cannot change).
    private static readonly ReadLine[] EverythingRead =
        [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 452.43m, SaleNote: MarketplaceComparisonNotes.MarketplaceDiscountShown), new("B-S", 3, 3)];

    // One hourly cycle of the schedule at the seed's clock, its read completed with these lines; the clock moves an hour after.
    private async Task<FullStockReconcileRun> HourAsync(Seed seed, ReadLine[] lines, string status = MarketplaceComparisonStatuses.Completed)
    {
        var cycle = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, cycle!.Cycle);
        await ReadCycleAsync(seed, new Scripted().Port("TRENDYOL"), cycle.Id, lines, status);
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        await RunNextAsync(seed, new Scripted().Port("TRENDYOL"), MarketplaceJobTypes.StockReconciliation, $"hour-{cycle.Id:N}");
        var done = await RunRowAsync(cycle.Id);
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        return done;
    }

    [PostgreSqlTheory]
    [InlineData(FullStockReconcileModes.Diff)]
    [InlineData(FullStockReconcileModes.Shadow)]
    public async Task AnHourlyCycleThatReadEverythingWithNothingOpen_ClosesTheRecord_SayingWhichCheckClosedIt(string mode)
    {
        var seed = await SeedAsync();
        await OpenRecordAsync(seed, 9);
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, mode);

        var cycle = await HourAsync(seed, EverythingRead);

        Assert.Equal((FullStockReconcilePolicy.Completed, (string?)null, (string?)null, 0, 1), (cycle.Status, cycle.Breaker, cycle.FallbackReason, cycle.DiffCount, cycle.UnreadableNotSendableCount));
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto, 9), (issue.Status, issue.ResolutionKind, issue.OccurrenceCount));
        Assert.StartsWith("Son gece kontrolünde 9 teklifin farkı kapanmamıştı. Saatlik kontrolde (", issue.Summary, StringComparison.Ordinal);
        Assert.EndsWith(") tüm teklifler okundu, kapanmamış fark kalmadı; kayıt kapatıldı.", issue.Summary, StringComparison.Ordinal);
        Assert.Empty(await BatchJobsAsync(seed));
        await using var db = fixture.CreateContext();
        Assert.Equal(0, await OperationalProblems.Counted(db, seed.Run.Tenant.Id).CountAsync(x => x.Kind == OperationalIssueKinds.ReconcileOpenDiff));
    }

    // A read that left a candidate unread (no row, no stock in the answer) or failed, and a cycle that found a difference, close
    // nothing: the record keeps its count and text. Once a cycle reads everything with nothing open, it closes.
    [PostgreSqlFact]
    public async Task AnIncompleteReadAStoppedCycleOrADifference_LeaveTheRecordAsItIs()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await OpenRecordAsync(seed, 9);
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        async Task StaysOpenAsync()
        {
            var issue = (await OpenDiffIssueAsync(seed))!;
            Assert.Equal((IssueStatus.Open, 9, NightlySummaryText.IssueSummary(9)), (issue.Status, issue.OccurrenceCount, issue.Summary));
        }

        // B-S has no row in the read (NO_ROW).
        Assert.Null((await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 5)])).Breaker);
        await StaysOpenAsync();
        // A-M's stock is not in the answer (an unknown the send could change).
        Assert.Null((await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, 3)])).Breaker);
        await StaysOpenAsync();
        // The read failed: the cycle stops (a breaker) and judges nothing.
        Assert.Equal(HourlyBreakers.ReadFailed, (await HourAsync(seed, [], MarketplaceComparisonStatuses.Failed)).Breaker);
        await StaysOpenAsync();
        // A difference: the cycle sends it, and the record waits for a cycle or a night with nothing open.
        var different = await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 480m), new("B-S", 3, 3)]);
        Assert.Equal(1, different.DiffCount);
        await DrainAsync(seed, new Scripted().Port("TRENDYOL"), different.Id);
        await StaysOpenAsync();

        await HourAsync(seed, EverythingRead);
        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }

    // An hourly cycle never opens the record, however many differences it finds in a row; only two judged nights do.
    [PostgreSqlFact]
    public async Task HourlyDifferences_NeverOpenTheRecord()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Shadow);
        ReadLine[] lower = [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 452.43m), new("B-S", 3, 1)];
        Assert.Equal(2, (await HourAsync(seed, lower)).DiffCount);
        Assert.Equal(2, (await HourAsync(seed, lower)).DiffCount);
        Assert.Null(await OpenDiffIssueAsync(seed));
    }

    // The guard of the closing itself: only a scheduled SHADOW or DIFF hourly cycle that tripped no breaker and did not fall back.
    [PostgreSqlFact]
    public async Task OnlyAScheduledHourlyCycleWithoutBreakerOrFallback_Closes()
    {
        var seed = await SeedAsync();
        await OpenRecordAsync(seed, 9);
        FullStockReconcileRun Run(Action<FullStockReconcileRun>? change = null)
        {
            var run = new FullStockReconcileRun
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Run.Tenant.Id,
                ConnectionId = seed.Run.Connection.Id,
                Status = FullStockReconcilePolicy.Completed,
                Trigger = FullStockReconcilePolicy.ScheduledTrigger,
                Mode = FullStockReconcileModes.Diff,
                Cycle = FullStockReconcileCycles.Hourly,
                RequestKey = "guard",
                PlannedJson = "[]",
                CreatedAt = Start
            };
            change?.Invoke(run);
            return run;
        }
        foreach (var refused in new[]
        {
            Run(run => run.FallbackReason = "Okuma kullanılamadı."), Run(run => run.Breaker = HourlyBreakers.ListingsDrop), Run(run => run.Mode = FullStockReconcileModes.Full),
            Run(run => run.Trigger = FullStockReconcilePolicy.ManualTrigger), Run(run => run.Cycle = null)
        })
        {
            await using var db = fixture.CreateContext();
            await FullStockReconcileIssues.CloseByHourlyAsync(db, refused, Start, CancellationToken.None);
            Assert.Equal(IssueStatus.Open, (await OpenDiffIssueAsync(seed))!.Status);
        }
        await using (var db = fixture.CreateContext())
            await FullStockReconcileIssues.CloseByHourlyAsync(db, Run(), Start, CancellationToken.None);
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, NightlySummaryText.ClosedByHourly(9, TimeZoneInfo.ConvertTime(Start, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul")))), (issue.Status, issue.Summary));
        Assert.Contains("Saatlik kontrolde (1 Ocak 2030 12:00)", issue.Summary, StringComparison.Ordinal);
    }
}
