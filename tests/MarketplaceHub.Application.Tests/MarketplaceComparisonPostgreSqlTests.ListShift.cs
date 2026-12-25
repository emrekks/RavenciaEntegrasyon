using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A list read by position that moves under the read (live, Hepsiburada, 8 Dec 2026: HBCV00007J4128 read twice in one read
// while its neighbour was never read, so a linked variant showed "Pazaryerinde Yok"). The listing read again is dropped,
// the run notes the move, and a linked variant it did not see is unknown, never missing; what the plans decide for it does
// not change (the deep run sends it as it sent the missing one, the hourly cycle holds it).
public sealed partial class MarketplaceComparisonPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task A_hepsiburada_list_that_moves_under_the_read_drops_the_listing_read_again_and_leaves_what_it_skipped_unknown()
    {
        foreach (var hourly in new[] { false, true })
        {
            var (seed, runId) = await ReadHepsiburadaAsync(hourly, moving: true);
            var (_, steadyRunId) = await ReadHepsiburadaAsync(hourly, moving: false, seed);

            await using var check = fixture.CreateContext();
            var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
            // Safety came again on the second page (after a cut: the next slice knows it from its row or its kept "same"
            // result): dropped, not counted, never its own second listing. NoStock beside it was never read.
            Assert.Equal((MarketplaceComparisonStatuses.Completed, 1, 0, 4, (int?)0, (string?)null), (comparison.Status, comparison.ListShifts, comparison.SecondListing, comparison.ListingsRead, comparison.Missing, comparison.Error));
            var rows = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
            Assert.DoesNotContain(rows, x => x.Outcome == MarketplaceComparisonOutcomes.Missing);
            Assert.DoesNotContain(rows, x => x.Outcome == MarketplaceComparisonOutcomes.SecondListing);
            foreach (var variant in new[] { seed.NoStock.Id, seed.Missing.Id })
            {
                var row = Assert.Single(rows, x => x.VariantId == variant);
                Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.ListShifted), (row.Outcome, row.Note));
            }
            // The steady read: the variants it did not list are "Pazaryerinde Yok" as before.
            var steady = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == steadyRunId);
            Assert.Equal((0, (int?)2, 4), (steady.ListShifts, steady.Missing, steady.ListingsRead));

            // The deep run sends what the moved list skipped (unknown) and not what the steady list does not hold (owner, 25 Dec
            // 2026); the hourly cycle holds the same variants of both reads.
            var candidates = await check.ChannelOffers.AsNoTracking().Where(x => x.ConnectionId == seed.Connection.Id).Select(x => x.VariantId).ToListAsync();
            var moved = NightlyDiffPolicy.Select(await FullStockReconcileNightly.ReadRowsAsync(check, seed.Tenant.Id, runId, CancellationToken.None), candidates);
            var still = NightlyDiffPolicy.Select(await FullStockReconcileNightly.ReadRowsAsync(check, seed.Tenant.Id, steadyRunId, CancellationToken.None), candidates);
            Assert.Equal(new[] { seed.NoStock.Id, seed.Missing.Id }.Order(), still.NotListed.Order());
            Assert.Empty(moved.NotListed);
            Assert.Equal(still.Send.Concat(still.NotListed).Order().ToArray(), moved.Send.Order().ToArray());
            Assert.Contains(seed.NoStock.Id, moved.Send);
            Assert.Contains(seed.Missing.Id, moved.Send);
            Assert.Equal(still.Count(NightlyReadKinds.Missing), moved.Count(NightlyReadKinds.UnreadableSent));
            var facts = new HourlyFacts(InFlight: false, NotReflectedStreak: 0, OrderSyncFresh: true, OrderActivity: false, SeenBefore: true);
            string Decisions(NightlyDiffSelection selection) => string.Join(",", selection.Choices.OrderBy(choice => choice.VariantId).Select(choice => HourlyReconcilePolicy.Decide(choice, null, null, facts)));
            Assert.Equal(Decisions(still), Decisions(moved));
            Assert.Equal(2, moved.Choices.Count(choice => HourlyReconcilePolicy.Decide(choice, null, null, facts) == HourlyDecisions.UnreadableHeld));
            // Nothing a marketplace or the panel's stock would see.
            Assert.Equal(0, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.Tenant.Id && x.JobType != MarketplaceJobTypes.MarketplaceComparison));
            Assert.False(await check.StockLedgerEntries.AnyAsync(x => x.TenantId == seed.Tenant.Id));
        }
    }

    // A read of Hepsiburada's listings over three pages with a cut after the first, as the owner's own comparison or as an
    // hourly check's read (its "same" results kept beside the rows). Moving: Safety comes again on the second page where
    // NoStock should have been (live: one listing read twice, its neighbour never). Steady: the same answer without the
    // repeat, the way the read was taken before (NoStock and Missing not listed: "Pazaryerinde Yok").
    private async Task<(Seeded Seed, Guid RunId)> ReadHepsiburadaAsync(bool hourly, bool moving, Seeded? existing = null)
    {
        var seed = existing ?? await Seed("HEPSIBURADA");
        var clock = new MovableClock(Start.AddMinutes(moving ? 0 : 30));
        var runId = (await StartAsync(seed, clock, moving ? "moving" : "steady")).Runs[0].Id;
        if (hourly)
        {
            var reconcileId = Guid.CreateVersion7();
            await using var db = fixture.CreateContext();
            // One open check per connection: the earlier cycle's ended.
            await db.FullStockReconcileRuns.Where(x => x.ConnectionId == seed.Connection.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, FullStockReconcilePolicy.Completed));
            db.FullStockReconcileRuns.Add(new FullStockReconcileRun { Id = reconcileId, TenantId = seed.Tenant.Id, ConnectionId = seed.Connection.Id, Status = FullStockReconcilePolicy.Running, Trigger = FullStockReconcilePolicy.ScheduledTrigger, RequestKey = $"hourly-{reconcileId:N}", PlannedJson = "[]", Cycle = FullStockReconcileCycles.Hourly, Phase = FullStockReconcilePhases.Read, CreatedAt = Start });
            await db.SaveChangesAsync();
            await db.MarketplaceComparisonRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Purpose, MarketplaceComparisonPurposes.NightlyRead).SetProperty(x => x.ReconcileRunId, reconcileId));
        }
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>>
        {
            new List<RemoteCatalogProduct> { Remote(seed.Higher.Barcode!, 2m), Remote(seed.Safety.Barcode!, 4m) },
            moving ? new List<RemoteCatalogProduct> { Remote(seed.Safety.Barcode!, 4m), Remote(seed.Lower.Barcode!, 3m) } : new List<RemoteCatalogProduct> { Remote(seed.Lower.Barcode!, 3m) },
            new List<RemoteCatalogProduct> { Remote("869199999999", 9m) }
        };
        var settings = new Dictionary<string, string?> { ["MarketplaceSync:FullStockReconcile:Hourly:KeepSameRows"] = "false" };
        var cut = await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, Totals = [5, 5, 5], FailAtPage1 = new AdapterError(AdapterErrorClass.TransientNetwork, "NET", "ağ", null, null, null) }, clock, markJob: false, settings);
        Assert.Equal(JobCompletionKind.Retry, cut.Kind);
        var done = await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, Totals = [5, 5, 5] }, clock, settings: settings);
        Assert.True(done.Succeeded, done.ErrorSummary);
        if (moving) Assert.Contains("okuma sırasında kaydı (1 kez)", done.ErrorSummary);
        if (hourly && moving)
        {
            await using var db = fixture.CreateContext();
            // Safety's first read was kept beside the rows: the second one was recognised from there.
            Assert.Equal(1, await MarketplaceComparisonSameLedger.CountAsync(db, seed.Tenant.Id, runId, CancellationToken.None));
        }
        return (seed, runId);
    }

    [PostgreSqlFact]
    public async Task A_paged_list_whose_total_moves_between_pages_leaves_what_it_did_not_see_unknown_and_keeps_its_second_listings()
    {
        // n11 pages by page number: a total that changes between two pages means the list moved. Its stock codes are not
        // proven unique, so a code read twice stays a second listing there.
        var seed = await Seed("N11");
        var clock = new MovableClock(Start);
        var runId = (await StartAsync(seed, clock)).Runs[0].Id;
        var pages = new List<IReadOnlyList<RemoteCatalogProduct>>
        {
            new List<RemoteCatalogProduct> { Remote(seed.Higher.Barcode!, 2m), Remote(seed.Safety.Barcode!, 4m) },
            new List<RemoteCatalogProduct> { Remote(seed.Safety.Barcode!, 9m), Remote(seed.Lower.Barcode!, 3m), Remote(seed.NoStock.Barcode!, null) }
        };
        Assert.True((await RunJob(seed, runId, new ScriptedProductPort { Pages = pages, Totals = [5, 6] }, clock)).Succeeded);
        await using var check = fixture.CreateContext();
        var comparison = await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId);
        Assert.Equal((1, 1, (int?)0, 6), (comparison.ListShifts, comparison.SecondListing, comparison.Missing, comparison.TotalListings));
        var missing = await check.MarketplaceComparisonRows.AsNoTracking().SingleAsync(x => x.RunId == runId && x.VariantId == seed.Missing.Id);
        Assert.Equal((MarketplaceComparisonOutcomes.Unreadable, MarketplaceComparisonNotes.ListShifted), (missing.Outcome, missing.Note));

        // Closed as not complete (its job died): what it did not see is neither "Yok" nor unknown, it is not computed.
        await check.MarketplaceComparisonRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, MarketplaceComparisonStatuses.Running));
        await check.IntegrationJobs.Where(x => x.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Dead));
        await new MarketplaceComparisonService(check, clock).CloseEndedRunsAsync(seed.Tenant.Id, CancellationToken.None);
        Assert.False(await check.MarketplaceComparisonRows.AnyAsync(x => x.RunId == runId && x.Note == MarketplaceComparisonNotes.ListShifted));
        Assert.Equal(1, (await check.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == runId)).Unreadable);
    }
}
