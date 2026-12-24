using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The order and return reconciliation tiers keep a cursor each beside the flow's shared one (scan 4 Dec 2026, B1).
public sealed class ReconciliationTierTests
{
    [Theory]
    [InlineData("""{"connectionId":"00000000-0000-0000-0000-000000000001","tier":"SHORT","lookbackDays":1}""", "SHORT")]
    [InlineData("""{"tier":"daily","lookbackDays":90}""", "DAILY")]
    [InlineData("""{"tier":"MEDIUM","lookbackDays":3}""", "MEDIUM")]
    // Jobs queued before the tier was named are told by their window.
    [InlineData("""{"lookbackDays":1,"batchSize":25}""", "SHORT")]
    [InlineData("""{"lookbackDays":3}""", "MEDIUM")]
    [InlineData("""{"lookbackDays":90}""", "DAILY")]
    [InlineData("""{"tier":"WEEKLY","lookbackDays":1}""", null)]
    [InlineData("{}", null)]
    [InlineData("not json", null)]
    [InlineData(null, null)]
    public void The_tier_comes_from_the_payload_or_its_window(string? payload, string? tier) =>
        Assert.Equal(tier, ReconciliationTierPolicy.Tier(payload));

    [Theory]
    [InlineData(MarketplaceJobTypes.OrderReconciliation, """{"tier":"SHORT"}""", "ORDER_RECONCILE_SHORT")]
    [InlineData(MarketplaceJobTypes.ShopifyOrderReconciliation, """{"tier":"DAILY"}""", "ORDER_RECONCILE_DAILY")]
    [InlineData(MarketplaceJobTypes.ReturnReconciliation, """{"lookbackDays":90}""", "RETURN_RECONCILE_DAILY")]
    [InlineData(MarketplaceJobTypes.ReturnReconciliation, "{}", null)]
    [InlineData(MarketplaceJobTypes.StockReconciliation, """{"tier":"SHORT"}""", null)]
    [InlineData(MarketplaceJobTypes.OrderSync, """{"tier":"SHORT"}""", null)]
    public void Only_reconciliation_jobs_have_a_tier_cursor(string jobType, string payload, string? resource) =>
        Assert.Equal(resource, ReconciliationTierPolicy.TierResource(jobType, payload));

    [Fact]
    public void A_tier_run_writes_its_telemetry_to_the_shared_cursor_and_its_own()
    {
        Assert.Equal(["ORDER_RECONCILIATION", "ORDER_RECONCILE_DAILY"], MarketplaceJobProcessor.TelemetryCursors("ORDER_RECONCILIATION", "ORDER_RECONCILE_DAILY"));
        Assert.Equal(["ORDERS_HOT"], MarketplaceJobProcessor.TelemetryCursors("ORDERS_HOT", null));
    }

    [Fact]
    public void A_tier_row_is_judged_by_its_own_cursor_once_it_has_one()
    {
        var shared = Cursor("ORDER_RECONCILIATION");
        var daily = Cursor("ORDER_RECONCILE_DAILY");
        // Before the tier's first run after the split, the row keeps reading the shared cursor (nothing breaks).
        Assert.Same(shared, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_DAILY", [shared]));
        // A tier cursor only attempted (no run ended on it yet, as right after a release) still leaves the shared one.
        Assert.Same(shared, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_DAILY", [shared, daily]));
        daily.ConsecutiveFailureCount = 1;
        Assert.Same(daily, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_DAILY", [shared, daily]));
        daily.ConsecutiveFailureCount = 0;
        daily.LastSuccessAt = Now;
        Assert.Same(daily, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_DAILY", [shared, daily]));
        Assert.Same(shared, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_SHORT", [shared, daily]));
        // Other flows are unchanged.
        var hot = Cursor("ORDERS_HOT");
        Assert.Same(hot, MarketplaceConnectionService.PolicyCursor("ORDERS", [hot, daily]));
        Assert.True(ReconciliationTierPolicy.IsTierPolicy("return_reconcile_short"));
        Assert.False(ReconciliationTierPolicy.IsTierPolicy("STOCK_RECONCILE_SHORT"));
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_first_pass_reads_the_usual_window()
    {
        Assert.Equal(Now.AddDays(-1), ReconciliationTierPolicy.WindowStart(Now, TimeSpan.FromDays(1), null, TimeSpan.FromDays(90)));
    }

    [Fact]
    public void A_pass_after_a_recent_complete_one_keeps_the_usual_window()
    {
        Assert.Equal(Now.AddDays(-1), ReconciliationTierPolicy.WindowStart(Now, TimeSpan.FromDays(1), Now.AddHours(-1), TimeSpan.FromDays(90)));
    }

    [Fact]
    public void A_pass_after_a_long_stop_resumes_where_the_last_complete_pass_ended()
    {
        var covered = Now.AddDays(-4);
        Assert.Equal(covered - ReconciliationTierPolicy.Overlap, ReconciliationTierPolicy.WindowStart(Now, TimeSpan.FromDays(1), covered, TimeSpan.FromDays(90)));
    }

    [Fact]
    public void A_resumed_window_never_reaches_past_the_daily_tiers_window()
    {
        Assert.Equal(Now.AddDays(-90), ReconciliationTierPolicy.WindowStart(Now, TimeSpan.FromDays(1), Now.AddDays(-200), TimeSpan.FromDays(90)));
        Assert.Equal(Now.AddDays(-30), ReconciliationTierPolicy.WindowStart(Now, TimeSpan.FromDays(1), Now.AddDays(-200), ReconciliationTierPolicy.MaxLookback("""{"maxLookbackDays":30}""", TimeSpan.FromDays(1))));
    }

    [Fact]
    public void A_short_tier_resumes_a_week_at_most_and_not_at_all_during_a_failure_streak()
    {
        var day = TimeSpan.FromDays(1);
        Assert.Equal(Now.AddDays(-3) - ReconciliationTierPolicy.Overlap, ReconciliationTierPolicy.ResumeWindowStart(Now, day, Now.AddDays(-3), 0, """{"maxLookbackDays":90}"""));
        Assert.Equal(Now.AddDays(-7), ReconciliationTierPolicy.ResumeWindowStart(Now, day, Now.AddDays(-40), 0, """{"maxLookbackDays":90}"""));
        Assert.Equal(Now.AddDays(-1), ReconciliationTierPolicy.ResumeWindowStart(Now, day, Now.AddDays(-3), 2, """{"maxLookbackDays":90}"""));
        // A daily tier keeps its own 90 days.
        Assert.Equal(Now.AddDays(-90), ReconciliationTierPolicy.ResumeWindowStart(Now, TimeSpan.FromDays(90), Now.AddDays(-200), 0, """{"maxLookbackDays":90}"""));
    }

    [Fact]
    public void A_tier_cursor_raises_no_failing_read_notice_of_its_own_and_never_shows_its_raw_code()
    {
        foreach (var tier in new[] { "ORDER_RECONCILE_SHORT", "ORDER_RECONCILE_MEDIUM", "ORDER_RECONCILE_DAILY", "RETURN_RECONCILE_SHORT", "RETURN_RECONCILE_MEDIUM", "RETURN_RECONCILE_DAILY" })
        {
            Assert.False(AttentionNoticePolicy.IsReadResource(tier));
            Assert.NotEqual(tier, AttentionNoticePolicy.ResourceLabel(tier));
        }
        // The shared cursor keeps raising it, once.
        Assert.True(AttentionNoticePolicy.IsReadResource("ORDER_RECONCILIATION"));
        Assert.True(AttentionNoticePolicy.IsReadResource("RETURN_RECONCILIATION"));
        Assert.Equal("Geniş Sipariş Kontrolü", AttentionNoticePolicy.ResourceLabel("ORDER_RECONCILE_DAILY"));
    }

    [Theory]
    [InlineData("""{"maxLookbackDays":30}""", 1, 30)]
    [InlineData("""{"maxLookbackDays":500}""", 1, 90)]
    [InlineData("{}", 1, 90)]
    [InlineData("broken", 1, 90)]
    // The cap is never narrower than the tier's own window.
    [InlineData("""{"maxLookbackDays":2}""", 7, 7)]
    public void The_cap_is_the_daily_window_named_in_the_payload(string payload, int lookbackDays, int capDays) =>
        Assert.Equal(TimeSpan.FromDays(capDays), ReconciliationTierPolicy.MaxLookback(payload, TimeSpan.FromDays(lookbackDays)));

    // L91-2: a pass that read only its usual window after a failure leaves the days before it unread; they are not covered
    // until a pass reads them. A gap over a week is the daily tier's, so it does not hold the short tier back.
    [Fact]
    public void Coverage_does_not_jump_over_days_a_pass_did_not_read()
    {
        var cursor = Cursor("RETURN_RECONCILE_SHORT");
        cursor.CoveredThrough = Now.AddDays(-3);
        ReconciliationCoverage.MarkCovered(cursor, Now, Now.AddDays(-1));
        Assert.Equal(Now.AddDays(-3), cursor.CoveredThrough);
        ReconciliationCoverage.MarkCovered(cursor, Now, Now.AddDays(-3) - ReconciliationTierPolicy.Overlap);
        Assert.Equal(Now, cursor.CoveredThrough);
        cursor.CoveredThrough = Now.AddDays(-8);
        ReconciliationCoverage.MarkCovered(cursor, Now, Now.AddDays(-1));
        Assert.Equal(Now, cursor.CoveredThrough);
    }

    [Fact]
    public void Coverage_only_moves_forward_and_is_kept_in_utc()
    {
        var cursor = Cursor("ORDER_RECONCILE_SHORT");
        ReconciliationCoverage.MarkCovered(cursor, new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.FromHours(3)), Now.AddDays(-1));
        Assert.Equal(TimeSpan.Zero, cursor.CoveredThrough!.Value.Offset);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero), cursor.CoveredThrough);
        ReconciliationCoverage.MarkCovered(cursor, Now.AddHours(-2), Now.AddDays(-2));
        Assert.Equal(Now, cursor.CoveredThrough);
    }

    [Theory]
    [InlineData(MarketplaceJobTypes.OrderReconciliation, """{"tier":"SHORT"}""", "ORDER", "ORDER_RECONCILE_SHORT")]
    [InlineData(MarketplaceJobTypes.ShopifyOrderReconciliation, """{"tier":"DAILY"}""", "ORDER", "ORDER_RECONCILE_DAILY")]
    [InlineData(MarketplaceJobTypes.ReturnReconciliation, """{"lookbackDays":1}""", "RETURN", "RETURN_RECONCILE_SHORT")]
    // A reconciliation that names no tier is logged under its job type.
    [InlineData(MarketplaceJobTypes.ReturnReconciliation, "{}", "RETURN", MarketplaceJobTypes.ReturnReconciliation)]
    public void A_reconciliations_adds_are_logged_by_kind_and_tier(string jobType, string payload, string kind, string source) =>
        Assert.Equal((kind, source), ReconciliationCatchPolicy.Source(jobType, payload));

    [Theory]
    [InlineData(MarketplaceJobTypes.OrderSync)]
    [InlineData(MarketplaceJobTypes.ReturnSync)]
    [InlineData(MarketplaceJobTypes.WebhookIngest)]
    [InlineData(MarketplaceJobTypes.OrderRecoverySync)]
    public void The_main_reads_and_webhooks_log_nothing(string jobType) =>
        Assert.Null(ReconciliationCatchPolicy.Source(jobType, """{"tier":"SHORT"}"""));

    [Fact]
    public void The_delay_runs_from_the_marketplace_time_to_the_panels_and_unknown_stays_unknown()
    {
        Assert.Equal(5400, ReconciliationCatchPolicy.DelaySeconds(Now.AddMinutes(-90), Now));
        Assert.Null(ReconciliationCatchPolicy.DelaySeconds(null, Now));
        Assert.Null(ReconciliationCatchPolicy.DelaySeconds(default(DateTimeOffset), Now));
        Assert.Equal(0, ReconciliationCatchPolicy.DelaySeconds(Now.AddMinutes(2), Now));
        var row = ReconciliationCatchPolicy.Create("ORDER", MarketplaceJobTypes.OrderReconciliation, "ORDER_RECONCILE_SHORT", null, Guid.NewGuid(), Guid.NewGuid(), new string('9', 200), Guid.NewGuid(),
            new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.FromHours(3)), Now);
        Assert.Equal(128, row.ExternalId.Length);
        Assert.Equal(TimeSpan.Zero, row.MarketplaceCreatedAt!.Value.Offset);
        Assert.Equal(TimeSpan.Zero, row.InsertedAt.Offset);
        Assert.Equal(7200, row.DelaySeconds);
    }

    private static SyncCursor Cursor(string resource) => new() { Id = Guid.CreateVersion7(), ResourceType = resource };
}
