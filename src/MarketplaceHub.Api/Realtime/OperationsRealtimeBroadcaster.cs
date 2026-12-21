using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Realtime;

/// <summary>
/// Dispatches durable integration outbox events. A completed job is therefore
/// visible after the API restarts too; no moving watermark or full jobs scan is
/// needed. Messages go out on their own: the dashboard snapshot is rebuilt by the
/// worker (DashboardSnapshotRefresher), debounced per tenant, so a slow or failing
/// rebuild never holds back or repeats a change announcement. Old published rows are
/// removed by the worker's job retention pass (OperationsRealtimeOutboxRetention).
/// </summary>
public sealed class OperationsRealtimeBroadcaster(IServiceScopeFactory scopes, IHubContext<OperationsHub> hub, TimeProvider timeProvider, ILogger<OperationsRealtimeBroadcaster> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var outbox = scope.ServiceProvider.GetRequiredService<OperationsRealtimeOutbox>();
                await outbox.OpenConnectionAsync(stoppingToken);
                var ownsDispatchLease = false;
                try
                {
                    ownsDispatchLease = await outbox.TryAcquireDispatchLeaseAsync(stoppingToken);
                    if (!ownsDispatchLease) continue;

                    var now = timeProvider.GetUtcNow();
                    var events = await outbox.ReadDueEventsAsync(now, stoppingToken);

                    foreach (var tenantEvents in events.GroupBy(x => x.TenantId))
                    {
                        try
                        {
                            var resourceEvents = tenantEvents.Select(x => new
                            {
                                eventId = x.Id,
                                resource = x.ResourceType,
                                operation = x.OperationType,
                                aggregateType = x.AggregateType,
                                aggregateId = x.AggregateId,
                                // A job's new status lets the panel refresh the job screens at once only for what needs
                                // the user's eye (failed, manual review...) and throttle the rest.
                                status = JobEventStatus(x),
                                version = x.AggregateVersion,
                                occurredAt = x.CreatedAt
                            }).ToArray();
                            var resources = tenantEvents.Select(x => x.ResourceType).Distinct(StringComparer.Ordinal).ToArray();
                            await hub.Clients.Group(OperationsHub.TenantGroup(tenantEvents.Key.ToString("D")))
                                .SendAsync("operationsChanged", new { resources, events = resourceEvents, occurredAt = now }, stoppingToken);

                            var ids = tenantEvents.Select(x => x.Id).ToArray();
                            await outbox.MarkPublishedAsync(tenantEvents.Key, ids, now, stoppingToken);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                        catch (Exception exception)
                        {
                            // Nothing half-written for this tenant may ride along with the next save (the context is cleared first).
                            await outbox.RecordFailureAsync(tenantEvents.Key, tenantEvents.Select(x => x.Id).ToArray(), now, exception, stoppingToken);
                            logger.LogWarning(exception, "Realtime outbox olayı yayınlanamadı; tekrar denenecek. TenantId: {TenantId}", tenantEvents.Key);
                        }
                    }
                }
                finally
                {
                    if (ownsDispatchLease)
                    {
                        try
                        {
                            await outbox.ReleaseDispatchLeaseAsync();
                        }
                        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
                        {
                            logger.LogWarning(exception, "Realtime outbox advisory lease bırakılamadı; bağlantı kapanınca serbest kalacak");
                        }
                    }
                    await outbox.CloseConnectionAsync();
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Realtime outbox dispatcher döngüsü başarısız oldu");
            }
        }
    }

    // The status a job event's payload names (JobLeaseService.NewJobEvent, JobOperationsService); null for other events.
    internal static string? JobEventStatus(MarketplaceHub.Domain.IntegrationOutboxEvent outboxEvent)
    {
        if (outboxEvent.AggregateType != "IntegrationJob" || string.IsNullOrEmpty(outboxEvent.PayloadJson)) return null;
        try
        {
            using var payload = System.Text.Json.JsonDocument.Parse(outboxEvent.PayloadJson);
            return payload.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && payload.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == System.Text.Json.JsonValueKind.String ? status.GetString() : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
