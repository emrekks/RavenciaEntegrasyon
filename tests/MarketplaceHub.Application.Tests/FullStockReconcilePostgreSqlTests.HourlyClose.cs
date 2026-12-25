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
    // nothing: the record keeps its count and text (no night's lines are here to say the unread variant was not counted). Once a cycle reads everything with nothing open, it closes.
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

    // B13-3: two nights left A-M open. An hourly cycle that cannot read A-M leaves the record; one that reads A-M closed and
    // cannot read B-S (no stock in the answer), which no night counted, closes it, as the next night would.
    [PostgreSqlTheory]
    [InlineData("A-M", false)]
    [InlineData("B-S", true)]
    public async Task AnHourlyCycleThatCannotReadAVariant_ClosesOnlyWhenNoNightLeftItOpen(string unread, bool closes)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        for (var night = 0; night < 2; night++) await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        Assert.Equal((IssueStatus.Open, 1), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.OccurrenceCount));
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        // One minute past the next full hour: the hourly slot has just come.
        var time = seed.Run.Clock.GetUtcNow();
        seed.Run.Clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(time.Ticks % TimeSpan.TicksPerHour) + TimeSpan.FromMinutes(1));

        var cycle = await HourAsync(seed, [.. new ReadLine[] { new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3) }.Select(line => line.Key == unread ? line with { MarketStock = null } : line)]);

        Assert.Equal((0, (string?)null), (cycle.DiffCount, cycle.Breaker));
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal(closes ? IssueStatus.Resolved : IssueStatus.Open, issue.Status);
        if (closes) Assert.EndsWith("okunamayan 1 teklif gecenin saydığı farklardan değil. Kayıt kapatıldı.", issue.Summary, StringComparison.Ordinal);
    }

    // B13-3: a size without a listing is counted and written apart from one the read could not read. B-S has no link on the
    // connection: "ilanı yok", unless an ambiguous listing of the read could be its. A-M is linked and has no row: unread.
    [PostgreSqlTheory]
    [InlineData(false, 1, 1, "1 ilanı yok, 1 okunamadı")]
    [InlineData(true, 0, 2, "2 okunamadı")]
    public async Task ASizeWithoutAListing_IsCountedApartFromAnUnreadOne(bool ambiguous, int notListed, int unread, string text)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteDeleteAsync();
        var cycle = await CycleAsync(seed);
        await ReadCycleAsync(seed, new Scripted().Port("TRENDYOL"), cycle!.Id, [new("A-S", 0, 0)]);
        if (ambiguous)
        {
            await using var db = fixture.CreateContext();
            var readId = (await RunRowAsync(cycle.Id)).ReadComparisonRunId!.Value;
            db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, RunId = readId, Outcome = MarketplaceComparisonOutcomes.Unmatched, RelatedVariantIds = seed.Variants["B-S"].ToString("N") });
            await db.SaveChangesAsync();
        }
        await RunNextAsync(seed, new Scripted().Port("TRENDYOL"), MarketplaceJobTypes.StockReconciliation, "plan");

        await using var check = fixture.CreateContext();
        var figures = Assert.Single((await Service(check).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).Run!.Nightly!;
        Assert.Equal((notListed, unread), (figures.NotListed, figures.UnreadableHeld));
        Assert.EndsWith(text, figures.Line, StringComparison.Ordinal);
        var line = Assert.Single(await LinesAsync(cycle.Id), x => x.VariantId == seed.Variants["B-S"]);
        Assert.Equal((NightlyReadKinds.NoRow, ambiguous ? HourlyDecisions.UnreadableHeld : HourlyDecisions.NotListed), (line.ReadOutcome, line.Outcome));
        Assert.Empty(await BatchJobsAsync(seed));
    }

    // B13-3: a read with far fewer listings than the last one (LISTINGS_DROP) is not trusted, so a linked size it did not show is
    // unread, not "ilanı yok"; one without a link is still the panel's own knowledge. The same rows in a trusted read are not listed.
    [PostgreSqlTheory]
    [InlineData(false, 2, 0)]
    [InlineData(true, 1, 1)]
    public async Task AReadThatLostListings_SaysNothingOfALinkedSizeItDidNotShow(bool dropped, int notListed, int unread)
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        if (dropped) Assert.Null((await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)])).Breaker);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteDeleteAsync();
        var cycle = await CycleAsync(seed);
        await ReadCycleAsync(seed, new Scripted().Port("TRENDYOL"), cycle!.Id, [new("A-S", 0, 0)]);
        await using (var db = fixture.CreateContext())
        {
            var readId = (await RunRowAsync(cycle.Id)).ReadComparisonRunId!.Value;
            db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, RunId = readId, Outcome = MarketplaceComparisonOutcomes.Missing, VariantId = seed.Variants["A-M"], Note = MarketplaceComparisonNotes.NotListed });
            await db.SaveChangesAsync();
        }
        await RunNextAsync(seed, new Scripted().Port("TRENDYOL"), MarketplaceJobTypes.StockReconciliation, "plan");

        Assert.Equal(dropped ? HourlyBreakers.ListingsDrop : null, (await RunRowAsync(cycle.Id)).Breaker);
        await using var check = fixture.CreateContext();
        var figures = Assert.Single((await Service(check).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).Run!.Nightly!;
        Assert.Equal((notListed, unread), (figures.NotListed, figures.UnreadableHeld));
        Assert.Empty(await BatchJobsAsync(seed));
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
            await FullStockReconcileIssues.CloseByHourlyAsync(db, refused, [], 0, Start, CancellationToken.None);
            Assert.Equal(IssueStatus.Open, (await OpenDiffIssueAsync(seed))!.Status);
        }
        await using (var db = fixture.CreateContext())
            await FullStockReconcileIssues.CloseByHourlyAsync(db, Run(), [], 0, Start, CancellationToken.None);
        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Resolved, NightlySummaryText.ClosedByHourly(9, TimeZoneInfo.ConvertTime(Start, TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul")))), (issue.Status, issue.Summary));
        Assert.Contains("Saatlik kontrolde (1 Ocak 2030 12:00)", issue.Summary, StringComparison.Ordinal);
    }
}
