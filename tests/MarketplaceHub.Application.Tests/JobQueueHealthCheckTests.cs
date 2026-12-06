using MarketplaceHub.Api.Operations;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class JobQueueHealthCheckTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-14T12:00:00Z");
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

    [Fact]
    public void MovingQueue_IsHealthy()
    {
        Assert.Equal(HealthStatus.Healthy, JobQueueHealthCheck.Evaluate(Now, null, 0, Limit).Status);
        Assert.Equal(HealthStatus.Healthy, JobQueueHealthCheck.Evaluate(Now, Now.AddMinutes(-3), 0, Limit).Status);
    }

    [Fact]
    public void LongWaitingJobOrDeadLease_IsDegradedButNeverUnhealthy()
    {
        var waiting = JobQueueHealthCheck.Evaluate(Now, Now.AddMinutes(-11), 0, Limit);
        var staleLease = JobQueueHealthCheck.Evaluate(Now, null, 2, Limit);

        Assert.Equal(HealthStatus.Degraded, waiting.Status);
        Assert.Equal(660d, waiting.Data["oldestRunnableWaitSeconds"]);
        Assert.Equal(HealthStatus.Degraded, staleLease.Status);
        Assert.Equal(2, staleLease.Data["staleLeases"]);
    }

    // OPS-010: an empty queue with an active connection whose new-order read stopped completing is no longer healthy.
    [Fact]
    public void AnEmptyQueueWithAStalledOrderRead_IsDegraded()
    {
        var stalled = JobQueueHealthCheck.Evaluate(Now, null, 0, Limit, ["N11"]);
        Assert.Equal(HealthStatus.Degraded, stalled.Status);
        Assert.Equal(1, stalled.Data["stalledOrderReads"]);
        Assert.Contains("N11", stalled.Description);
        Assert.Equal(HealthStatus.Healthy, JobQueueHealthCheck.Evaluate(Now, null, 0, Limit, []).Status);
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
    public void AStallIsCountedFromTheLaterOfTheLastReadAndTheReEnabling()
    {
        var limit = TimeSpan.FromMinutes(30);
        Assert.True(OrderReadStallPolicy.IsStalled(Now.AddMinutes(-31), null, Now, limit));
        Assert.False(OrderReadStallPolicy.IsStalled(Now.AddMinutes(-29), null, Now, limit));
        // Off for a week, back on 10 minutes ago: not stalled yet.
        Assert.False(OrderReadStallPolicy.IsStalled(Now.AddDays(-7), Now.AddMinutes(-10), Now, limit));
        // Never completed: its first import shows its own progress; not judged.
        Assert.False(OrderReadStallPolicy.IsStalled(null, null, Now, limit));
    }
}
