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
        Assert.Same(daily, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_DAILY", [shared, daily]));
        Assert.Same(shared, MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_SHORT", [shared, daily]));
        // Other flows are unchanged.
        var hot = Cursor("ORDERS_HOT");
        Assert.Same(hot, MarketplaceConnectionService.PolicyCursor("ORDERS", [hot, daily]));
        Assert.True(ReconciliationTierPolicy.IsTierPolicy("return_reconcile_short"));
        Assert.False(ReconciliationTierPolicy.IsTierPolicy("STOCK_RECONCILE_SHORT"));
    }

    private static SyncCursor Cursor(string resource) => new() { Id = Guid.CreateVersion7(), ResourceType = resource };
}
