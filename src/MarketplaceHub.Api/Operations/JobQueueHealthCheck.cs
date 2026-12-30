using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MarketplaceHub.Api.Operations;

// Reports a stuck job queue. It never returns Unhealthy, so /health/ready (which deploys and
// the proxy rely on) stays 200 and only shows "Degraded"; /health/queues turns Degraded into 503
// for monitoring.
public sealed class JobQueueHealthCheck(IServiceScopeFactory scopeFactory, IConfiguration configuration, TimeProvider timeProvider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var probes = scope.ServiceProvider.GetRequiredService<ApiHealthProbes>();
            var now = timeProvider.GetUtcNow();
            // Jobs held back by their connection's busy lock group or a quota backoff are not stuck
            // (the same "runnable" rule as the panel's queue depth, QueueHealthService.RunnableDepthAsync). Nor is one its
            // workspace's own limit keeps in the queue while that workspace's long jobs run one after the other (a new store's
            // first reads, 30 Dec 2026); it has a limit of its own, past which its turn should have come.
            var (oldest, staleLeases) = await probes.JobQueueAsync(now, cancellationToken);
            return Evaluate(now, oldest.Free, oldest.HeldByRule, staleLeases,
                TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Health:Queues:MaximumWaitMinutes", 10), 1, 240)),
                TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Health:Queues:MaximumOwnLimitWaitMinutes", 240), 10, 1440)));
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Degraded("Job queue health could not be read.", exception);
        }
    }

    internal static HealthCheckResult Evaluate(DateTimeOffset now, DateTimeOffset? oldestRunnableAvailableAt, DateTimeOffset? oldestHeldAvailableAt, int staleLeases, TimeSpan maximumWait, TimeSpan maximumHeldWait)
    {
        var (waitSeconds, heldSeconds) = (Seconds(oldestRunnableAvailableAt), Seconds(oldestHeldAvailableAt));
        var data = new Dictionary<string, object> { ["oldestRunnableWaitSeconds"] = waitSeconds, ["oldestOwnLimitWaitSeconds"] = heldSeconds, ["staleLeases"] = staleLeases };
        if (staleLeases > 0)
            return HealthCheckResult.Degraded($"{staleLeases} job lease(s) expired more than 5 minutes ago; the worker or its lease reaper is not running.", data: data);
        if (waitSeconds > maximumWait.TotalSeconds)
            return HealthCheckResult.Degraded($"A runnable job has been waiting {waitSeconds} s (limit {maximumWait.TotalSeconds} s).", data: data);
        if (heldSeconds > maximumHeldWait.TotalSeconds)
            return HealthCheckResult.Degraded($"A job has been waiting {heldSeconds} s for its workspace's own limit (limit {maximumHeldWait.TotalSeconds} s).", data: data);
        return HealthCheckResult.Healthy("Job queue is moving.", data);

        double Seconds(DateTimeOffset? since) => since is { } at ? Math.Max(0, Math.Round((now - at).TotalSeconds)) : 0;
    }
}
