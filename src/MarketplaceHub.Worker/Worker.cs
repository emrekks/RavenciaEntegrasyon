using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

internal sealed partial class Worker(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime,
    WorkerHeartbeat heartbeat, WorkerUpkeepLoops upkeep, SchedulerLeaderLoops leaderLoops, LaneRuntime lanes, LaneWakeLoops wakes) : BackgroundService
{
    // The lanes (and the job types each takes) are defined in WorkerLanes, shared with the queue metrics.
    internal static readonly string[] OrderStatusLaneJobTypes = [.. MarketplaceHub.Infrastructure.Jobs.WorkerLanes.OrderStatusJobTypes];

    private readonly WorkerHeartbeat heartbeat = heartbeat;
    private readonly WorkerUpkeepLoops upkeep = upkeep;
    private readonly SchedulerLeaderLoops leaderLoops = leaderLoops;
    private readonly LaneRuntime lanes = lanes;
    private readonly LaneWakeLoops wakes = wakes;

    private readonly bool schedulerEnabled = configuration.GetValue("Worker:EnableScheduler", true);

    private readonly string? singleJobIdText = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobId"]) ? null : configuration["Worker:SingleJobId"]!.Trim();

    private readonly Guid? singleJobId = Guid.TryParse(configuration["Worker:SingleJobId"], out var parsedJobId) ? parsedJobId : null;

    private readonly string? singleJobType = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobType"]) ? null : configuration["Worker:SingleJobType"]!.Trim();

    // The wait before the hand-over (a test steps it instead of the clock).
    internal Func<TimeSpan, CancellationToken, Task> ShutdownHandoverDelay { get; set; } = (delay, token) => Task.Delay(delay, token);

    // Queue phase 0: which connection used which quota bucket (the quota card's tenant scope), written only for a pair not
    // written in the last few hours. The write runs beside the slot, never in it: the slot is released at once whatever the
    // database does (review of 27 Nov 2026). One write at a time; a pair whose write is skipped (another is running, or the
    // worker is stopping) stays due and goes with a later job. A failure is logged once and never touches the job.
    private readonly SemaphoreSlim bucketOwnerWrites = new(1, 1);

    // Waits between completion attempts: about one and a half minutes in all, inside the two-minute lease
    // the heartbeat keeps renewing.
    internal static readonly TimeSpan[] CompletionRetryDelays =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (singleJobIdText is not null && singleJobId is null)
            throw new InvalidOperationException("Worker:SingleJobId must be a valid job identifier.");
        if (singleJobId.HasValue)
        {
            if (schedulerEnabled || singleJobType != MarketplaceJobTypes.ProductApprovalReconcile)
                throw new InvalidOperationException("Single-job mode requires the scheduler disabled and the product approval reconciliation job type.");
            await ExecuteSingleJobAsync(stoppingToken);
            return;
        }
        if (singleJobType is not null)
            throw new InvalidOperationException("Worker:SingleJobType can only be used together with Worker:SingleJobId.");

        if (schedulerEnabled) await leaderLoops.RecoverAtStartupAsLeaderAsync(stoppingToken);
        else heartbeat.Touch();
        await AlignProductModelsAtStartupAsync(stoppingToken);
        var loops = new List<Task>();
        await lanes.StartLanesAsync(loops, ExecuteLeasedJobAsync, stoppingToken);
        AddSupportLoops(loops, stoppingToken);
        await Task.WhenAll(loops);
    }

    // The loops every lane model runs beside its lease loops (watchdog, reaper, notifications, due-time wake, scheduler, upkeep).
    private void AddSupportLoops(List<Task> loops, CancellationToken stoppingToken)
    {
        loops.Add(lanes.RunHealthWatchdogAsync(stoppingToken));
        loops.Add(lanes.RunLeaseReaperAsync(stoppingToken));
        loops.Add(wakes.RunJobNotificationListenerAsync(stoppingToken));
        loops.Add(wakes.RunDueJobWakeAsync(stoppingToken));
        AddSchedulerLoops(loops, stoppingToken);
    }

    private async Task ExecuteSingleJobAsync(CancellationToken stoppingToken)
    {
        try
        {
            heartbeat.Touch();
            var job = await lanes.LeaseNextAsync(null, null, stoppingToken);
            if (job is null)
            {
                logger.LogWarning("Single approval reconciliation job {JobId} was not available to lease", singleJobId);
                return;
            }

            logger.LogInformation("Single approval reconciliation job {JobId} leased", job.Id);
            await ExecuteLeasedJobAsync(job, stoppingToken);
        }
        finally
        {
            applicationLifetime.StopApplication();
        }
    }

    // KATALOG-14 phase D5b: before any job is taken, the cards the previous release linked during the deploy are linked to
    // their code's model, nothing of the model fields written (ProductModelValues.AlignStaleAsync). A failure is logged and
    // the nightly model scan repeats it.
    private async Task AlignProductModelsAtStartupAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await ProductModelValues.AlignStaleAsync(db, DateTimeOffset.UtcNow, cancellationToken);
            logger.LogInformation("Product models checked at startup (nothing of the model fields written)");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Product models were not aligned at startup; the nightly model scan repairs them");
        }
    }
}
