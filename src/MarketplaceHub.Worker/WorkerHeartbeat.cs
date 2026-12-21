namespace MarketplaceHub.Worker;

// The worker's health signal: the heartbeat file the container health check reads, the in-process record of the last
// database contact, and the watchdog that stops the host when either the database contact or the dispatcher goes stale.
// A singleton in DI (WorkerRegistration), like the Worker that holds it.
internal sealed class WorkerHeartbeat(IConfiguration configuration, ILogger<Worker> logger, IHostApplicationLifetime applicationLifetime)
{
    private readonly string healthFile = configuration["Worker:HealthFile"] ?? "/tmp/marketplacehub-worker-heartbeat";

    private readonly TimeSpan healthStaleAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:HealthStaleAfterSeconds", 120), 30, 900));

    private long lastDatabaseContactUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal TimeSpan StaleAfter => healthStaleAfter;

    internal DateTimeOffset LastDatabaseContact => DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref lastDatabaseContactUnixMilliseconds));

    internal async Task RunWatchdogAsync(Func<DateTimeOffset?> dispatcherLastTurn, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(healthStaleAfter.TotalSeconds / 3, 10, 30));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            var lastContact = DateTimeOffset.FromUnixTimeMilliseconds(Interlocked.Read(ref lastDatabaseContactUnixMilliseconds));
            var age = DateTimeOffset.UtcNow - lastContact;
            // Queue phase 2: the dispatcher turns at least every safety tick; a loop that stopped turning (the scheduler may still
            // touch the health file) stops the worker the same way.
            var dispatcherAge = dispatcherLastTurn() is { } lastTurn ? DateTimeOffset.UtcNow - lastTurn : TimeSpan.Zero;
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

    internal void Touch()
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
        // Every exception the two file calls document: a bad path (ArgumentException, NotSupportedException), the disk or its rights.
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            logger.LogWarning(exception, "Worker health heartbeat file could not be updated");
        }
    }
}
