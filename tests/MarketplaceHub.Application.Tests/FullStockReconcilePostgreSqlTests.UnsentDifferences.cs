using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan of 22 Dec 2026, VG2-1 and B13-1: a difference the check sees but cannot send is a problem (the offer's own record at once,
// the night's count on the second night), and a night that could not read a difference never closes it. Made-up codes.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // The send refuses an offer that is not in TRY, so the plan leaves it out.
    private async Task CurrencyAsync(Seed seed, string key, string currency)
    {
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants[key]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Currency, currency));
    }

    private async Task<List<OperationalIssue>> OfferIssuesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix)).ToListAsync();
    }

    [PostgreSqlFact]
    public async Task ADifferenceTheNightCannotSend_NamesItsOfferAtOnce_AndCountsAsOpen_UntilASendCarriesIt()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await CurrencyAsync(seed, "A-M", "EUR");
        var port = new Scripted().Port("TRENDYOL");

        var first = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);

        Assert.Equal(NightlyReconcileOutcomes.NotSentExcluded, Assert.Single(await LinesAsync(first)).Outcome);
        Assert.Equal(1, FullStockReconcileNightly.Tally((await RunRowAsync(first)).OutcomeJson)[NightlyReconcileOutcomes.ProblemCountKey]);
        var offer = Assert.Single(await OfferIssuesAsync(seed));
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.OfferUnsendable, PriceInventoryOfferIssues.Key(seed.Run.Connection.Id, seed.Variants["A-M"]), 1), (offer.Status, offer.Kind, offer.DedupeKey, offer.OpenCount));
        Assert.Contains($"{Model}-AM", offer.Summary, StringComparison.Ordinal);
        Assert.Null(await OpenDiffIssueAsync(seed));

        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        Assert.Equal((IssueStatus.Open, 1), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.OccurrenceCount));
        // The same record, opened once.
        Assert.Equal((IssueStatus.Open, 1), (Assert.Single(await OfferIssuesAsync(seed)).Status, Assert.Single(await OfferIssuesAsync(seed)).OpenCount));

        await CurrencyAsync(seed, "A-M", "TRY");
        await NightAsync(seed, port, ReadWithAmDifferent, ProofAllClosed);
        Assert.Equal(IssueStatus.Resolved, Assert.Single(await OfferIssuesAsync(seed)).Status);
        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }

    [PostgreSqlFact]
    public async Task ADifferenceTheHourlyCheckCannotSend_NamesItsOffer_AndLeavesTheNightsRecordAlone()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await CurrencyAsync(seed, "A-M", "EUR");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var cycle = (await CycleAsync(seed))!;
        var read = await ReadCycleAsync(seed, port, cycle.Id, ReadWithAmDifferent);
        await OrdersReadAsync(seed, read.AddSeconds(30));

        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");

        Assert.Equal(NightlyReconcileOutcomes.NotSentExcluded, Assert.Single(await LinesAsync(cycle.Id)).Outcome);
        var offer = Assert.Single(await OfferIssuesAsync(seed));
        Assert.Equal((IssueStatus.Open, PriceInventoryOfferIssues.Key(seed.Run.Connection.Id, seed.Variants["A-M"])), (offer.Status, offer.DedupeKey));
        Assert.Null(await OpenDiffIssueAsync(seed));
    }

    // PTT AVM takes a product whole: one refused size holds back its siblings, and the one record names the refused size.
    [PostgreSqlFact]
    public async Task APttAvmProductHeldBackByOneSize_HasOneRecord_OnThatSize()
    {
        var seed = await SeedAsync("PTTAVM");
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        await CurrencyAsync(seed, "A-M", "EUR");
        ReadLine[] siblingDifferent = [new("A-S", 0, 1), new("A-M", 5, 5), new("B-S", 3, 3)];

        await NightAsync(seed, new Scripted().Port("PTTAVM"), siblingDifferent, siblingDifferent, mode: FullStockReconcileModes.Shadow);

        var offer = Assert.Single(await OfferIssuesAsync(seed));
        Assert.Equal(PriceInventoryOfferIssues.Key(seed.Run.Connection.Id, seed.Variants["A-M"]), offer.DedupeKey);
    }

    [PostgreSqlFact]
    public async Task ANightThatCouldNotReadAnOpenDifference_KeepsItsRecord_AndTheNightThatReadsItClosedClosesIt()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, FullStockReconcileModes.Diff);
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        await NightAsync(seed, port, ReadTwoDifferent, ReadTwoDifferent);
        Assert.Equal(2, (await OpenDiffIssueAsync(seed))!.OccurrenceCount);

        // B-S is read closed, A-M is not read: one difference stays, two nights running.
        for (var night = 0; night < 2; night++)
        {
            await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
            var issue = (await OpenDiffIssueAsync(seed))!;
            Assert.Equal((IssueStatus.Open, 1, 1), (issue.Status, issue.OccurrenceCount, issue.OpenCount));
            Assert.Equal("Son gece kontrolünde önceki gecelerden kalan 1 fark okunamadı, kapandığı bilinmiyor.", issue.Summary);
        }

        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.ResolutionKind));
        // Read closed since: a later night that cannot read it reopens nothing.
        await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }

    [PostgreSqlFact]
    public async Task ElevenNightsThatCouldNotReadAnOpenDifference_KeepItsRecord()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);

        for (var night = 0; night < 11; night++) await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);

        var issue = (await OpenDiffIssueAsync(seed))!;
        Assert.Equal((IssueStatus.Open, 1, 1), (issue.Status, issue.OccurrenceCount, issue.OpenCount));
        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }

    // The record and the given nights as they are after the lines' 30 days: older, their lines deleted.
    private async Task PastTheLinesRetentionAsync(Seed seed, params Guid[] nights)
    {
        await using var db = fixture.CreateContext();
        var age = TimeSpan.FromDays(MarketplaceComparisonRetention.ReconcileLinesKeptDays + 1);
        await db.FullStockReconcileRuns.Where(x => nights.Contains(x.Id)).ExecuteUpdateAsync(set => set.SetProperty(x => x.CreatedAt, x => x.CreatedAt - age).SetProperty(x => x.CompletedAt, x => x.CompletedAt - age));
        await db.FullStockReconcileLines.Where(x => nights.Contains(x.RunId)).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == FullStockReconcileIssues.Key(seed.Run.Connection.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.FirstSeenAt, x => x.FirstSeenAt - age));
    }

    [PostgreSqlFact]
    public async Task AnUnreadDifferenceWhoseLinesAreGone_KeepsItsRecord_UntilANightReadsItClosed()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var second = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
        await PastTheLinesRetentionAsync(seed, first, second);

        for (var night = 0; night < 2; night++)
        {
            await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
            Assert.Equal((IssueStatus.Open, 1), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.OccurrenceCount));
        }

        await NightAsync(seed, port, ProofAllClosed, ProofAllClosed);
        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }

    // PTT AVM's usual case, B-S never read: A-M's lines still stand, so the night that reads it closed closes the old record.
    [PostgreSqlFact]
    public async Task ADifferenceReadClosed_IsNotCarriedOnToAVariantNeverRead_InAnOldRecord()
    {
        ReadLine[] different = [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, null)], unread = [new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, null)],
            closed = [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, null)];
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, different, different);
        var second = await NightAsync(seed, port, different, different);
        await PastTheLinesRetentionAsync(seed, first, second);
        await NightAsync(seed, port, different, different);
        await NightAsync(seed, port, unread, unread);
        Assert.Equal((IssueStatus.Open, 1), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.OccurrenceCount));

        await NightAsync(seed, port, closed, closed);

        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }

    // A-M's lines are gone and B-S's stand: neither is read tonight, both count.
    [PostgreSqlFact]
    public async Task AnUnreadDifferenceWithoutLines_AndOneWithLines_BothCount()
    {
        ReadLine[] other = [new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, 4)], unread = [new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, null)];
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        var second = await NightAsync(seed, port, ReadWithAmDifferent, ReadWithAmDifferent);
        await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);
        await PastTheLinesRetentionAsync(seed, first, second);
        await NightAsync(seed, port, other, other);
        Assert.Equal(2, (await OpenDiffIssueAsync(seed))!.OccurrenceCount);

        for (var night = 0; night < 2; night++)
        {
            await NightAsync(seed, port, unread, unread);
            Assert.Equal((IssueStatus.Open, 2), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.OccurrenceCount));
        }
    }

    // A variant no night could ever read is no open difference, however old the record is.
    [PostgreSqlFact]
    public async Task AVariantNeverRead_DoesNotHoldAnOldRecordOpen()
    {
        ReadLine[] different = [new("A-S", 0, 0), new("A-M", 5, null), new("B-S", 3, 4)];
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var first = await NightAsync(seed, port, different, different);
        var second = await NightAsync(seed, port, different, different);
        await NightAsync(seed, port, different, different);
        await PastTheLinesRetentionAsync(seed, first, second);
        Assert.Equal((IssueStatus.Open, 1), ((await OpenDiffIssueAsync(seed))!.Status, (await OpenDiffIssueAsync(seed))!.OccurrenceCount));

        await NightAsync(seed, port, ReadAmUnknown, ReadAmUnknown);

        Assert.Equal(IssueStatus.Resolved, (await OpenDiffIssueAsync(seed))!.Status);
    }
}
