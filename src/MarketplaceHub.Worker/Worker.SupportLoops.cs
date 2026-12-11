using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Worker;

public sealed partial class Worker
{
    // The hot lane only reaps between its own jobs; a long hot job would otherwise leave
    // expired leases (e.g. from a crashed run) stuck until it finishes.
    private Task RunLeaseReaperAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(null, TimeSpan.FromSeconds(30), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var reaped = await scope.ServiceProvider.GetRequiredService<IJobLeaseService>().ReapExpiredAsync(token);
            if (reaped > 0) logger.LogWarning("Lease reaper recovered {Count} expired job leases", reaped);
        }, exception => logger.LogError(exception, "Lease reaper pass failed"), stoppingToken, "lease-reaper");

    // Holds one dedicated connection that LISTENs for runnable jobs and wakes the idle lanes.
    // Any failure only costs latency: the lanes keep polling while the listener reconnects.
    private async Task RunJobNotificationListenerAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                string connectionString;
                await using (var scope = scopeFactory.CreateAsyncScope())
                    connectionString = scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetConnectionString()
                        ?? throw new InvalidOperationException("The database connection string is not configured.");
                var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, KeepAlive = 30 };
                await using var connection = new NpgsqlConnection(builder.ConnectionString);
                await connection.OpenAsync(stoppingToken);
                // KUYRUK-6: the payload names the job, so only the lanes that can lease it wake (one slot each).
                connection.Notification += (_, notification) =>
                {
                    wakeSignal.Pulse();
                    if (dispatcher is { } running) running.Route(notification.Payload);
                    else wakeRouter.Route(notification.Payload);
                };
                await using (var listen = new NpgsqlCommand($"LISTEN {IntegrationJobNotifications.Channel}", connection))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                logger.LogInformation("Listening for runnable job notifications on {Channel}", IntegrationJobNotifications.Channel);
                // Jobs queued while the listener was down are picked up right away.
                wakeSignal.Pulse();
                wakeRouter.WakeAll();
                dispatcher?.CensusSoon();
                while (!stoppingToken.IsCancellationRequested)
                    await connection.WaitAsync(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Job notification listener failed; lanes keep polling while it reconnects");
                try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private Task RunHealthWatchdogAsync(CancellationToken cancellationToken) => heartbeat.RunWatchdogAsync(() => dispatcher?.LastTurnAt, cancellationToken);

    private void TouchHealthFile() => heartbeat.Touch();
}
