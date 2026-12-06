using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Güncel" rests on the completion markers the flows keep, not only on the last successful job (scan 4 Dec 2026, B2):
// a flow whose complete pass is clearly older than its interval shows Gecikiyor, one whose last pass ended partial
// shows Kısmi Hata (both under the integration card's "Dikkat"); an unknown completion changes nothing.
public sealed class SyncCoverageHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Delayed = TimeSpan.FromSeconds(120), Degraded = TimeSpan.FromSeconds(300), Offline = TimeSpan.FromSeconds(900);
    private static readonly TimeSpan Hourly = TimeSpan.FromHours(1), Daily = TimeSpan.FromDays(1);

    private static MarketplaceSyncHealth Classify(DateTimeOffset? lastSuccess, TimeSpan cadence, MarketplaceSyncCoverage? coverage, int failures = 0, int failed = 0) =>
        MarketplaceSyncHealthPolicy.Classify(lastSuccess, Now, Delayed, Degraded, Offline, failures, failed, cadence, coverage);

    [Fact]
    public void A_recent_complete_pass_keeps_a_current_flow_current()
    {
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddMinutes(-10), Hourly, new(Now.AddMinutes(-10), Hourly)));
        // Up to twice the interval (and the allowance) is not "clearly" late.
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddMinutes(-10), Hourly, new(Now.AddMinutes(-124), Hourly)));
    }

    [Fact]
    public void Jobs_that_keep_succeeding_over_a_stale_complete_pass_show_late()
    {
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(Now.AddMinutes(-10), Hourly, new(Now.AddMinutes(-126), Hourly)));
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(Now.AddHours(-1), Daily, new(Now.AddDays(-3), Daily)));
    }

    [Fact]
    public void A_partial_pass_shows_a_partial_failure()
    {
        Assert.Equal(MarketplaceSyncHealth.Degraded, Classify(Now.AddHours(-1), Daily, new(Now.AddDays(-1), Daily, Partial: true)));
        Assert.Equal(MarketplaceSyncHealth.Degraded, Classify(Now.AddHours(-1), Daily, new(null, Daily, Partial: true)));
    }

    [Fact]
    public void An_unknown_completion_changes_nothing_and_coverage_never_improves_a_failing_flow()
    {
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddMinutes(-10), Hourly, new(null, Hourly)));
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddMinutes(-10), Hourly, null));
        Assert.Equal(MarketplaceSyncHealth.Degraded, Classify(Now.AddMinutes(-10), Hourly, new(Now, Hourly), failures: 2));
        Assert.Equal(MarketplaceSyncHealth.Offline, Classify(null, Hourly, new(Now, Hourly)));
        Assert.Equal(MarketplaceSyncHealth.Offline, Classify(Now.AddDays(-2), Hourly, new(Now.AddMinutes(-1), Hourly)));
    }

    // The flows and the markers they are judged by.
    private static readonly MarketplaceConnectionService.CoverageInputs NoInputs = new(null, new Dictionary<string, DateTimeOffset>());

    [Fact]
    public void A_reconciliation_tier_is_judged_by_its_own_coverage()
    {
        var daily = new SyncCursor { ResourceType = "ORDER_RECONCILE_DAILY", CoveredThrough = Now.AddDays(-4), LastSuccessAt = Now.AddMinutes(-5) };
        var shared = new SyncCursor { ResourceType = "ORDER_RECONCILIATION", LastSuccessAt = Now.AddMinutes(-5) };
        var coverage = MarketplaceConnectionService.Coverage("ORDER_RECONCILE_DAILY", "TRENDYOL", daily, [daily, shared], NoInputs, Daily);
        Assert.Equal(new MarketplaceSyncCoverage(Now.AddDays(-4), Daily), coverage);
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(daily.LastSuccessAt, Daily, coverage));
        // A tier still read from the shared cursor (its own not written yet) has no coverage to show.
        Assert.Null(MarketplaceConnectionService.Coverage("ORDER_RECONCILE_SHORT", "TRENDYOL", shared, [daily, shared], NoInputs, Hourly));
        // A tier whose first complete pass has not happened: unknown.
        var fresh = new SyncCursor { ResourceType = "RETURN_RECONCILE_SHORT", LastSuccessAt = Now };
        Assert.Equal(new MarketplaceSyncCoverage(null, Hourly), MarketplaceConnectionService.Coverage("RETURN_RECONCILE_SHORT", "TRENDYOL", fresh, [fresh], NoInputs, Hourly));
    }

    [Fact]
    public void Trendyol_finance_is_judged_by_the_coverage_of_its_last_finished_run()
    {
        var sixHours = TimeSpan.FromHours(6);
        // A run in progress has covered past the last finished one: the finished one counts.
        var running = new MarketplaceFinanceSyncState { CoveredThrough = Now.AddHours(-1), LastSyncedAt = Now.AddHours(-20) };
        var coverage = MarketplaceConnectionService.Coverage("FINANCE", "TRENDYOL", null, [], new(running, new Dictionary<string, DateTimeOffset>()), sixHours);
        Assert.Equal(new MarketplaceSyncCoverage(Now.AddHours(-20), sixHours), coverage);
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(Now.AddMinutes(-30), sixHours, coverage));
        // Transaction types the marketplace refused leave the records partial.
        var refused = new MarketplaceFinanceSyncState { CoveredThrough = Now.AddHours(-1), LastSyncedAt = Now.AddHours(-1), RejectedTypes = "DeductionInvoices" };
        Assert.True(MarketplaceConnectionService.Coverage("FINANCE", "TRENDYOL", null, [], new(refused, new Dictionary<string, DateTimeOffset>()), sixHours)!.Partial);
        // Nothing read yet, or another marketplace's finance: no marker.
        Assert.Equal(new MarketplaceSyncCoverage(null, sixHours), MarketplaceConnectionService.Coverage("FINANCE", "TRENDYOL", null, [], new(new MarketplaceFinanceSyncState(), new Dictionary<string, DateTimeOffset>()), sixHours));
        Assert.Null(MarketplaceConnectionService.Coverage("FINANCE", "HEPSIBURADA", null, [], new(running, new Dictionary<string, DateTimeOffset>()), sixHours));
    }

    [Fact]
    public void The_trendyol_invoice_check_is_judged_by_its_last_full_sweep()
    {
        var cadence = TimeSpan.FromMinutes(15);
        var sweep = new SyncCursor { ResourceType = TrendyolInvoiceReconciliationPolicy.SweepCursorResource, LastSuccessAt = Now.AddHours(-13) };
        var coverage = MarketplaceConnectionService.Coverage("ORDER_INVOICE_RECONCILIATION", "TRENDYOL", null, [sweep], NoInputs, cadence);
        Assert.Equal(new MarketplaceSyncCoverage(Now.AddHours(-13), TrendyolInvoiceReconciliationPolicy.SweepInterval + cadence), coverage);
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(Now.AddMinutes(-5), cadence, coverage));
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddMinutes(-5), cadence, coverage! with { CompletedAt = Now.AddHours(-7) }));
        Assert.Null(MarketplaceConnectionService.Coverage("ORDER_INVOICE_RECONCILIATION", "TRENDYOL", null, [], NoInputs, cadence));
        Assert.Null(MarketplaceConnectionService.Coverage("ORDER_INVOICE_RECONCILIATION", "HEPSIBURADA", null, [sweep], NoInputs, cadence));
    }

    [Fact]
    public void The_listing_verification_is_judged_by_its_last_full_scan_and_a_short_one_is_partial()
    {
        var full = new ListingVerificationState().Begin(Guid.NewGuid(), Now.AddDays(-1)).Complete(Now.AddDays(-1));
        var shortScan = full.Begin(Guid.NewGuid(), Now.AddHours(-2)).Complete(Now.AddHours(-2), full: false);
        Assert.Equal(new MarketplaceSyncCoverage(Now.AddDays(-1), Daily), Coverage(full));
        var coverage = Coverage(shortScan);
        Assert.Equal(new MarketplaceSyncCoverage(Now.AddDays(-1), Daily, Partial: true), coverage);
        Assert.Equal(MarketplaceSyncHealth.Degraded, Classify(Now.AddHours(-2), Daily, coverage));
        // A state saved before the full/short mark: unknown, nothing changes.
        var old = new ListingVerificationState(CompletedRuns: 20, LastCompletedAt: Now.AddDays(-5));
        Assert.Equal(new MarketplaceSyncCoverage(null, Daily), Coverage(old));

        static MarketplaceSyncCoverage? Coverage(ListingVerificationState state)
        {
            var cursor = new SyncCursor { ResourceType = ListingVerificationPolicy.StateCursorResource, OpaqueCursor = state.ToJson() };
            return MarketplaceConnectionService.Coverage(ListingVerificationPolicy.ResourceType, "PAZARAMA", null, [cursor], NoInputs, Daily);
        }
    }

    [Fact]
    public void A_short_scan_does_not_settle_the_day_for_the_scheduler()
    {
        var full = new ListingVerificationState().Complete(Now.AddDays(-1));
        Assert.Equal(Now.AddDays(-1), full.DayCompletedAt);
        var shortScan = full.Complete(Now, full: false);
        Assert.Equal(Now.AddDays(-1), shortScan.DayCompletedAt);
        // A second short scan in a row settles the day: a connection whose scans keep coming out short costs one scan a
        // night, not three; a full scan resets the count.
        var secondShort = shortScan.Complete(Now.AddHours(1), full: false);
        Assert.Equal(2, secondShort.ShortRunsInRow);
        Assert.Equal(Now.AddHours(1), secondShort.DayCompletedAt);
        Assert.Equal(Now.AddDays(1), secondShort.Complete(Now.AddDays(1), full: false).DayCompletedAt);
        Assert.Equal(0, secondShort.Complete(Now.AddDays(1)).ShortRunsInRow);
        Assert.Equal(Now, shortScan.LastCompletedAt);
        // The next cycle's run is due again after the short one (it is queued at most MaxRunsPerCycle times a cycle).
        Assert.True(ListingVerificationPolicy.IsDue(Now.AddHours(1).AddMinutes(1), shortScan.DayCompletedAt, Now, 0));
        Assert.False(ListingVerificationPolicy.IsDue(Now.AddHours(1).AddMinutes(1), full.Complete(Now).DayCompletedAt, Now, 0));
        // A state saved before the mark keeps its last completion for the scheduler.
        Assert.Equal(Now.AddDays(-5), new ListingVerificationState(LastCompletedAt: Now.AddDays(-5)).DayCompletedAt);
    }

    [Fact]
    public void Each_reference_list_is_judged_by_its_own_interval_and_the_first_to_go_stale_counts()
    {
        static MarketplaceSyncCoverage? Reference(string platform, TimeSpan categories, TimeSpan brands) =>
            MarketplaceConnectionService.Coverage("REFERENCE_DATA", platform, null, [],
                new(null, new Dictionary<string, DateTimeOffset> { ["CATEGORIES"] = Now - categories, ["BRANDS"] = Now - brands, ["ATTRIBUTES"] = Now.AddDays(-30) }), Daily, 86_400);
        // The brand list is read weekly: three days old, or a week less an hour, is not late (live 6 Dec 2026: it showed late).
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddHours(-3), Daily, Reference("TRENDYOL", TimeSpan.FromHours(3), TimeSpan.FromDays(3))));
        Assert.Equal(MarketplaceSyncHealth.Healthy, Classify(Now.AddHours(-3), Daily, Reference("PAZARAMA", TimeSpan.FromHours(3), TimeSpan.FromDays(7) - TimeSpan.FromHours(1))));
        // Past two of its weeks and the allowance it is late.
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(Now.AddHours(-3), Daily, Reference("TRENDYOL", TimeSpan.FromHours(3), TimeSpan.FromDays(14) + TimeSpan.FromMinutes(10))));
        // The category tree stays daily: three days old is late, also next to a fresh brand list.
        Assert.Equal(MarketplaceSyncHealth.Delayed, Classify(Now.AddHours(-3), Daily, Reference("TRENDYOL", TimeSpan.FromDays(3), TimeSpan.FromHours(1))));
        // Hepsiburada keeps the category tree alone.
        Assert.Equal(new MarketplaceSyncCoverage(Now.AddHours(-3), Daily), Reference("HEPSIBURADA", TimeSpan.FromHours(3), TimeSpan.FromDays(30)));
        // No list read yet: unknown.
        Assert.Null(MarketplaceConnectionService.Coverage("REFERENCE_DATA", "TRENDYOL", null, [], NoInputs, Daily));
        // Flows without a marker are left to their jobs.
        Assert.Null(MarketplaceConnectionService.Coverage("ORDERS", "TRENDYOL", null, [], NoInputs, Hourly));
    }
}
