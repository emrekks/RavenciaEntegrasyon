using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class HepsiburadaReferencePolicyTests
{
    [Fact]
    public void Hepsiburada_categories_refresh_is_scheduled_with_reference_data()
    {
        Assert.True(ScheduledJobProducer.SupportsHepsiburadaScheduledPolicy("REFERENCE_DATA"));
        Assert.True(ScheduledJobProducer.SupportsHepsiburadaScheduledPolicy("ORDERS"));
        Assert.True(ScheduledJobProducer.SupportsHepsiburadaScheduledPolicy("RETURN_LIFECYCLE"));
        Assert.False(ScheduledJobProducer.SupportsHepsiburadaScheduledPolicy("PRODUCTS"));
    }

    [Theory]
    [InlineData("PRICE_WRITE")]
    [InlineData("STOCK_WRITE")]
    [InlineData("SHIPMENT_WRITE")]
    [InlineData("RETURN_WRITE")]
    public void Hepsiburada_external_write_policies_are_off_by_default(string resourceType)
    {
        Assert.False(ScheduledJobProducer.DefaultPolicyEnabled("HEPSIBURADA", resourceType));
        // Owner decision A (30 Oct 2026): the automatic price and stock writes start off on every marketplace,
        // Trendyol's too; Trendyol's shipment and return writes keep starting on.
        Assert.Equal(resourceType is "SHIPMENT_WRITE" or "RETURN_WRITE", ScheduledJobProducer.DefaultPolicyEnabled("TRENDYOL", resourceType));
    }

    [Fact]
    public void Trendyol_cargo_info_read_policy_is_enabled_only_for_Trendyol()
    {
        Assert.True(ScheduledJobProducer.DefaultPolicyEnabled("TRENDYOL", "ORDER_CARGO_INFO"));
        Assert.False(ScheduledJobProducer.DefaultPolicyEnabled("SHOPIFY", "ORDER_CARGO_INFO"));
        Assert.False(ScheduledJobProducer.DefaultPolicyEnabled("HEPSIBURADA", "ORDER_CARGO_INFO"));
    }

    [Fact]
    public void Trendyol_cargo_info_schedule_default_is_recognized()
    {
        var policy = new MarketplaceHub.Domain.ConnectionSyncPolicy
        {
            ResourceType = "ORDER_CARGO_INFO",
            IntervalSeconds = 300,
            OverlapSeconds = 0,
            JitterSeconds = 15
        };

        Assert.True(ScheduledJobProducer.IsKnownDefault(policy, "TRENDYOL"));
    }

    [Theory]
    [InlineData("HEPSIBURADA:ACTIVE", "HEPSIBURADA", "ACTIVE")]
    [InlineData("HEPSIBURADA:PARTIAL", "HEPSIBURADA", "PARTIAL")]
    [InlineData("HEPSIBURADA:PASSIVE", "HEPSIBURADA", "PASSIVE")]
    // Owner, 14 Nov 2026: Hatalı and Onay Bekliyor per marketplace and under Tüm Platformlar (on any marketplace).
    [InlineData("TRENDYOL:ERROR", "TRENDYOL", "ERROR")]
    [InlineData("TRENDYOL:APPROVAL", "TRENDYOL", "APPROVAL")]
    [InlineData("ALL:ERROR", "ALL", "ERROR")]
    [InlineData("all:off_sale", "ALL", "OFF_SALE")]
    public void Hepsiburada_product_status_filters_parse(string filter, string platformCode, string state)
    {
        Assert.True(CatalogProductQueryService.TryProductPlatformFilter(filter, out var parsedPlatform, out var parsedState));
        Assert.Equal(platformCode, parsedPlatform);
        Assert.Equal(state, parsedState);
    }
}
