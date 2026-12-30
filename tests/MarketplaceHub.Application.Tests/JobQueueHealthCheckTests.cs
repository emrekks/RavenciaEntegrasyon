using MarketplaceHub.Api.Operations;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class JobQueueHealthCheckTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-14T12:00:00Z");
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan HeldLimit = TimeSpan.FromHours(4);

    [Fact]
    public void MovingQueue_IsHealthy()
    {
        Assert.Equal(HealthStatus.Healthy, JobQueueHealthCheck.Evaluate(Now, null, null, 0, Limit, HeldLimit).Status);
        Assert.Equal(HealthStatus.Healthy, JobQueueHealthCheck.Evaluate(Now, Now.AddMinutes(-3), null, 0, Limit, HeldLimit).Status);
    }

    [Fact]
    public void LongWaitingJobOrDeadLease_IsDegradedButNeverUnhealthy()
    {
        var waiting = JobQueueHealthCheck.Evaluate(Now, Now.AddMinutes(-11), null, 0, Limit, HeldLimit);
        var staleLease = JobQueueHealthCheck.Evaluate(Now, null, null, 2, Limit, HeldLimit);

        Assert.Equal(HealthStatus.Degraded, waiting.Status);
        Assert.Equal(660d, waiting.Data["oldestRunnableWaitSeconds"]);
        Assert.Equal(HealthStatus.Degraded, staleLease.Status);
        Assert.Equal(2, staleLease.Data["staleLeases"]);
    }

    // A new store's first reads run one after the other in its workspace's own limit: 35 minutes of it is no stuck queue (30 Dec
    // 2026: three alerts to the owner in one afternoon), a turn that never comes still is. A free job beside it is judged as ever.
    [Fact]
    public void AJobItsWorkspacesOwnLimitHolds_IsJudgedByItsOwnLongerLimit()
    {
        var held = JobQueueHealthCheck.Evaluate(Now, null, Now.AddMinutes(-35), 0, Limit, HeldLimit);
        Assert.Equal((HealthStatus.Healthy, 2100d), (held.Status, held.Data["oldestOwnLimitWaitSeconds"]));
        Assert.Equal(HealthStatus.Degraded, JobQueueHealthCheck.Evaluate(Now, null, Now.AddMinutes(-241), 0, Limit, HeldLimit).Status);
        Assert.Equal(HealthStatus.Degraded, JobQueueHealthCheck.Evaluate(Now, Now.AddMinutes(-11), Now.AddMinutes(-35), 0, Limit, HeldLimit).Status);
    }
}
