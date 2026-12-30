using MarketplaceHub.Api.Operations;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// OPS-010 ("ilerleme yok") and its review of 7 Dec 2026 (B1, B3).
public sealed class OrderReadStallTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-11T12:00:00Z");
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(30);

    // B3: the stalled read has its own endpoint (/health/order-reads); /health/queues stays a pure queue signal.
    [Fact]
    public void AStalledOrderRead_DegradesItsOwnCheckOnly()
    {
        var stalled = OrderReadHealthCheck.Evaluate(["N11"]);
        Assert.Equal(HealthStatus.Degraded, stalled.Status);
        Assert.Equal(1, stalled.Data["stalledOrderReads"]);
        Assert.Contains("N11", stalled.Description);
        Assert.Equal(HealthStatus.Healthy, OrderReadHealthCheck.Evaluate([]).Status);
        Assert.Equal(HealthStatus.Healthy, JobQueueHealthCheck.Evaluate(Now, null, null, 0, TimeSpan.FromMinutes(10), TimeSpan.FromHours(4)).Status);
    }

    [Theory]
    // n11/Pazarama/PttAVM read every 2 min: the 30-minute floor holds.
    [InlineData("N11", 120, false, null, 30)]
    // Trendyol/Hepsiburada/Shopify thin out while their webhooks are healthy: three of the thinned interval, floor 30 min.
    [InlineData("TRENDYOL", 120, true, 480, 30)]
    [InlineData("SHOPIFY", 120, true, 1200, 60)]
    // A connection the owner set to read hourly: three hours.
    [InlineData("PTTAVM", 3600, false, null, 180)]
    public void TheStallLimitFollowsTheConnectionsCadence(string platform, int interval, bool idle, int? idleInterval, int expectedMinutes) =>
        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), OrderReadStallPolicy.Threshold(platform, interval, idle, idleInterval));

    [Fact]
    public void AStallIsCountedFromTheLaterOfTheLastReadAndTheLastSwitchOn()
    {
        Assert.True(OrderReadStallPolicy.IsStalled(Now.AddMinutes(-31), null, Now, Limit));
        Assert.False(OrderReadStallPolicy.IsStalled(Now.AddMinutes(-29), null, Now, Limit));
        // Never completed and no activation import that ended (OrderReadStalls gives its end otherwise): not judged.
        Assert.False(OrderReadStallPolicy.IsStalled(null, null, Now, Limit));
    }

    // B1: n11 switched off on Monday and on again on Friday at 11:50. Its last read is Monday's; the switch-on (its activation
    // import, created by Aktifleştir) is the reference, so it is not stalled ten minutes later; it is 40 minutes later.
    [Fact]
    public void AConnectionSwitchedOffOnMondayAndOnOnFridayIsCountedFromFriday()
    {
        var mondayRead = Now.AddDays(-4);
        var fridayOn = Now.AddMinutes(-10);
        Assert.False(OrderReadStallPolicy.IsStalled(mondayRead, fridayOn, Now, Limit));
        Assert.True(OrderReadStallPolicy.IsStalled(mondayRead, fridayOn, Now.AddMinutes(31), Limit));
        Assert.Equal(fridayOn, OrderReadStallPolicy.Since(mondayRead, fridayOn));
        // A switch-on older than the last read changes nothing.
        Assert.Equal(Now.AddMinutes(-5), OrderReadStallPolicy.Since(Now.AddMinutes(-5), Now.AddDays(-30)));
        Assert.Equal(fridayOn, OrderReadStallPolicy.Later(Now.AddDays(-30), fridayOn));
        Assert.Equal(fridayOn, OrderReadStallPolicy.Later(null, fridayOn));
        Assert.Null(OrderReadStallPolicy.Later(null, null));
    }
}
