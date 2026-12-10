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

    private async Task RunHealthWatchdogAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(healthStaleAfter.TotalSeconds / 3, 10, 30));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var lastContact = DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref lastDatabaseContactUnixMilliseconds));
            var age = DateTimeOffset.UtcNow - lastContact;
            // Queue phase 2: the dispatcher turns at least every safety tick; a loop that stopped turning (the scheduler may still
            // touch the health file) stops the worker the same way.
            var dispatcherAge = dispatcher is { } running ? DateTimeOffset.UtcNow - running.LastTurnAt : TimeSpan.Zero;
            if (age <= healthStaleAfter && dispatcherAge <= healthStaleAfter) continue;

            if (dispatcherAge > healthStaleAfter)
                logger.LogCritical("The dispatcher has not turned for {AgeSeconds} seconds; stopping so the container can restart", Math.Round(dispatcherAge.TotalSeconds));
            else
                logger.LogCritical("Worker database heartbeat is stale for {AgeSeconds} seconds; stopping so the container can restart", Math.Round(age.TotalSeconds));
            // Throwing here would not stop anything: ExecuteAsync awaits Task.WhenAll, which keeps
            // waiting for the other endless loops. Stop the host instead so the container restarts.
            Environment.ExitCode = 1;
            applicationLifetime.StopApplication();
            return;
        }
    }

    private void TouchHealthFile()
    {
        // The database was reached: the in-process watchdog learns it first, so a health file that cannot be
        // written (a full or read-only disk) does not make the watchdog restart a worker that is working.
        Interlocked.Exchange(ref lastDatabaseContactUnixMilliseconds, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        try
        {
            var directory = Path.GetDirectoryName(healthFile);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(healthFile, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Worker health heartbeat file could not be updated");
        }
    }
}
