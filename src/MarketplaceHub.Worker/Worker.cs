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

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (lanes.SingleJobIdText is not null && lanes.SingleJobId is null)
            throw new InvalidOperationException("Worker:SingleJobId must be a valid job identifier.");
        if (lanes.SingleJobId.HasValue)
        {
            if (schedulerEnabled || lanes.SingleJobType != MarketplaceJobTypes.ProductApprovalReconcile)
                throw new InvalidOperationException("Single-job mode requires the scheduler disabled and the product approval reconciliation job type.");
            await ExecuteSingleJobAsync(stoppingToken);
            return;
        }
        if (lanes.SingleJobType is not null)
            throw new InvalidOperationException("Worker:SingleJobType can only be used together with Worker:SingleJobId.");

        if (WorkerReplicas.Count(configuration) is var replicas and > 1)
            logger.LogInformation("This worker is one of {Replicas} copies (Worker:Replicas): it runs its share of the database pool ({Pool}) and of the dispatcher slots ({Slots})",
                replicas, configuration["Database:MaxPoolSize"], MarketplaceHub.Infrastructure.Jobs.DispatcherSettings.From(configuration).Total);
        if (schedulerEnabled) await leaderLoops.RecoverAtStartupAsLeaderAsync(stoppingToken);
        else heartbeat.Touch();
        await AlignProductModelsAtStartupAsync(stoppingToken);
        var loops = new List<Task>();
        await lanes.StartLanesAsync(loops, runner.ExecuteLeasedJobAsync, stoppingToken);
        AddSupportLoops(loops, stoppingToken);
        await Task.WhenAll(loops);
    }

    // The loops every lane model runs beside its lease loops (watchdog, notifications, due-time wake, scheduler, upkeep).
    // The lease reaper is a leader loop (Worker.SchedulerLoops): with several worker copies one process reaps, so the count of a
    // row it cannot reap (JobLeaseService.SkippedReaps, retired after MaximumSkippedReaps passes) is never split between
    // processes. A worker without the scheduler (Worker:EnableScheduler=false) reaps on its own, as before.
    private void AddSupportLoops(List<Task> loops, CancellationToken stoppingToken)
    {
        loops.Add(lanes.RunHealthWatchdogAsync(stoppingToken));
        if (!schedulerEnabled) loops.Add(lanes.RunLeaseReaperAsync(stoppingToken));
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
                logger.LogWarning("Single approval reconciliation job {JobId} was not available to lease", lanes.SingleJobId);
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
            // Second worker (A1): one copy aligns; another that starts meanwhile leaves it to that one.
            if (await SingleCopyWork.TryRunAsync(db, SingleCopyWork.ProductModelAlign, token => ProductModelValues.AlignStaleAsync(db, DateTimeOffset.UtcNow, token), cancellationToken))
                logger.LogInformation("Product models checked at startup (nothing of the model fields written)");
            else
                logger.LogInformation("Product models at startup: another worker copy is checking them");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogError(exception, "Product models were not aligned at startup; the nightly model scan repairs them");
        }
    }
}
