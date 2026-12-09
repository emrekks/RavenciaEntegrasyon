using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace MarketplaceHub.Api.Operations;

// "İlerleme yok" (audit OPS-010): an active connection whose new-order read has not completed within its limit
// (OrderReadStallPolicy). Its own endpoint, /health/order-reads (503 while any read is stalled), apart from /health/queues
// (review B3, 7 Dec 2026): one store's long outage must not keep the queue monitor red and hide a real queue jam behind
// it. The healthwatch alerts on it once per incident and once when it clears. Never Unhealthy; not part of /health/ready.
public sealed class OrderReadHealthCheck(IServiceScopeFactory scopeFactory, TimeProvider timeProvider) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stalled = await OrderReadStalls.FindAsync(db, null, timeProvider.GetUtcNow(), cancellationToken);
            return Evaluate(stalled.Select(stall => stall.PlatformCode).ToList());
        }
        catch (Exception exception)
        {
            return HealthCheckResult.Degraded("Order read progress could not be read.", exception);
        }
    }

    internal static HealthCheckResult Evaluate(IReadOnlyList<string> stalledOrderReads)
    {
        var data = new Dictionary<string, object> { ["stalledOrderReads"] = stalledOrderReads.Count };
        return stalledOrderReads.Count > 0
            ? HealthCheckResult.Degraded($"No new-order read completed within its limit on {stalledOrderReads.Count} active connection(s): {string.Join(", ", stalledOrderReads.Order(StringComparer.Ordinal))}; the scheduler or the order reads have stopped.",
                data: data)
            : HealthCheckResult.Healthy("New-order reads are completing.", data);
    }
}
