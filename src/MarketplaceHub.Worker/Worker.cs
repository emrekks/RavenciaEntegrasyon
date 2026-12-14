using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Worker;

internal sealed partial class Worker(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration, IHostApplicationLifetime applicationLifetime,
    WorkerHeartbeat heartbeat, WorkerUpkeepLoops upkeep, SchedulerLeaderLoops leaderLoops, LaneRuntime lanes, LaneWakeLoops wakes, LeasedJobRunner runner) : BackgroundService
{
    // The lanes (and the job types each takes) are defined in WorkerLanes, shared with the queue metrics.
    internal static readonly string[] OrderStatusLaneJobTypes = [.. MarketplaceHub.Infrastructure.Jobs.WorkerLanes.OrderStatusJobTypes];

    private readonly WorkerHeartbeat heartbeat = heartbeat;
    private readonly WorkerUpkeepLoops upkeep = upkeep;
    private readonly SchedulerLeaderLoops leaderLoops = leaderLoops;
    private readonly LaneRuntime lanes = lanes;
    private readonly LaneWakeLoops wakes = wakes;
    private readonly LeasedJobRunner runner = runner;

    private readonly bool schedulerEnabled = configuration.GetValue("Worker:EnableScheduler", true);

    private readonly string? singleJobIdText = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobId"]) ? null : configuration["Worker:SingleJobId"]!.Trim();

    private readonly Guid? singleJobId = Guid.TryParse(configuration["Worker:SingleJobId"], out var parsedJobId) ? parsedJobId : null;

    private readonly string? singleJobType = string.IsNullOrWhiteSpace(configuration["Worker:SingleJobType"]) ? null : configuration["Worker:SingleJobType"]!.Trim();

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
        await lanes.StartLanesAsync(loops, runner.ExecuteLeasedJobAsync, stoppingToken);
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
            await runner.ExecuteLeasedJobAsync(job, stoppingToken);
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
