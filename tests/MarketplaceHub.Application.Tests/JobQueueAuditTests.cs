using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Regression tests for the job queue, scheduler and database findings of the 19 October 2026 audit (Q1-Q19).
public sealed class JobQueueAuditTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AVersionConflictIsDeferredWithoutLosingAnAttempt()
    {
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateConcurrencyException("The database operation was expected to affect 1 row(s)."));

        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        Assert.True(result.RefundAttempt);
        Assert.Equal("CONCURRENT_UPDATE", result.ErrorCode);
        Assert.InRange(result.RetryAfter!.Value.TotalSeconds, 10, 30);
    }

    // A duplicate insert is retried first (BackgroundProcessingAuditTests.ADuplicateInsertIsRetriedTwiceBeforeItGoesToReview).
    [Theory]
    [InlineData(PostgresErrorCodes.CheckViolation)]
    [InlineData(PostgresErrorCodes.StringDataRightTruncation)]
    public void AConstraintViolationGoesToManualReviewInsteadOfSixRetries(string sqlState)
    {
        var violation = new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", sqlState);
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("An error occurred while saving the entity changes.", violation));

        Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
        Assert.Equal("DATABASE_CONSTRAINT_VIOLATION", result.ErrorCode);
        Assert.Contains(sqlState, result.ErrorSummary);
    }

    // KUYRUK-4: a foreign key, NOT NULL, range or format fault is not "transient"; it goes to review at once.
    [Theory]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation)]
    [InlineData(PostgresErrorCodes.RestrictViolation)]
    [InlineData(PostgresErrorCodes.NotNullViolation)]
    [InlineData(PostgresErrorCodes.NumericValueOutOfRange)]
    [InlineData(PostgresErrorCodes.InvalidTextRepresentation)]
    [InlineData(PostgresErrorCodes.DatetimeFieldOverflow)]
    public void APermanentDataFaultGoesToManualReview(string sqlState)
    {
        var violation = new PostgresException("data fault", "ERROR", "ERROR", sqlState);
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("An error occurred while saving the entity changes.", violation));

        Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
        Assert.Equal("DATABASE_CONSTRAINT_VIOLATION", result.ErrorCode);
        Assert.Contains(sqlState, result.ErrorSummary);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.SerializationFailure)]
    [InlineData(PostgresErrorCodes.DeadlockDetected)]
    [InlineData(PostgresErrorCodes.QueryCanceled)]
    [InlineData(PostgresErrorCodes.TooManyConnections)]
    public void ATransientDatabaseErrorIsRetriedAsTransient(string sqlState)
    {
        var error = new PostgresException("transient", "ERROR", "ERROR", sqlState);
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("save failed", error));

        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        Assert.Equal("TRANSIENT_EXECUTION_FAILURE", result.ErrorCode);
    }

    [Fact]
    public void AnyOtherDatabaseErrorIsRetriedButNotCalledTransient()
    {
        var error = new PostgresException("relation does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable);
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(error);

        Assert.Equal(JobCompletionKind.Retry, result.Kind);
        Assert.Equal("UNHANDLED_EXECUTION_FAILURE", result.ErrorCode);
        Assert.Contains(PostgresErrorCodes.UndefinedTable, result.ErrorSummary);
    }

    [Fact]
    public void FailureSummariesNameTheExceptionType()
    {
        var saving = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("save failed"));
        var unknown = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new NotImplementedException("missing branch"));
        var dataFault = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new InvalidOperationException("Sequence contains more than one element"));

        Assert.Equal(JobCompletionKind.Retry, saving.Kind);
        Assert.Contains(nameof(DbUpdateException), saving.ErrorSummary);
        Assert.Equal("UNHANDLED_EXECUTION_FAILURE", unknown.ErrorCode);
        Assert.Contains(nameof(NotImplementedException), unknown.ErrorSummary);
        Assert.Equal(JobCompletionKind.ManualReview, dataFault.Kind);
        Assert.Contains("Sequence contains more than one element", dataFault.ErrorSummary);
    }

    [Fact]
    public void ASliceOfALongJobKeepsItsAttemptEvenAfterADay()
    {
        var slice = JobExecutionResult.Continue("next window");
        var busy = JobExecutionResult.Deferred("CONNECTION_OPERATION_BUSY");

        Assert.True(JobLeaseService.RefundsAttempt(slice, TimeSpan.FromDays(3)));
        Assert.True(JobLeaseService.RefundsAttempt(busy, TimeSpan.FromHours(2)));
        Assert.False(JobLeaseService.RefundsAttempt(busy, TimeSpan.FromDays(2)));
        Assert.False(JobLeaseService.RefundsAttempt(JobExecutionResult.Retry("REMOTE_TIMEOUT"), TimeSpan.FromMinutes(1)));
    }

    // Q-4 (29 Oct): a manual retry gives an older job one attempt; a busy lock or quota wait right after it used that
    // attempt because the day of free deferrals counted from the job's creation, and the job died without running.
    [Fact]
    public void AManualRetryStartsTheDeferralAndWaitingAllowancesAgain()
    {
        var now = new DateTimeOffset(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);
        var job = new IntegrationJob { JobType = MarketplaceJobTypes.WebhookIngest, PayloadJson = "{}", PayloadHash = "h", JobDedupKey = "d", EffectIdempotencyKey = "e", CorrelationId = "c", CreatedAt = now.AddDays(-2) };
        var busy = JobExecutionResult.Deferred("CONNECTION_OPERATION_BUSY");

        Assert.False(JobLeaseService.RefundsAttempt(busy, JobLeaseService.AllowanceAge(job, now)));

        job.RetriedAt = now.AddMinutes(-1);
        Assert.Equal(TimeSpan.FromMinutes(1), JobLeaseService.AllowanceAge(job, now));
        Assert.True(JobLeaseService.RefundsAttempt(busy, JobLeaseService.AllowanceAge(job, now)));
        Assert.True(JobLeaseService.AllowanceAge(job, now) < JobWaitingPolicy.FreeWaitingWindow(job.JobType));

        // A retry stamped before the creation (clock skew) never makes a job older than it is.
        job.RetriedAt = now.AddDays(-3);
        Assert.Equal(TimeSpan.FromDays(2), JobLeaseService.AllowanceAge(job, now));
    }

    [Fact]
    public void AReturnDecisionReadBackSerializesWithReturnReadsAndPackageChecksWithOrderReads()
    {
        Assert.Equal("returns", MarketplaceSyncExecutionLock.EffectReconcileGroup("RETURN_APPROVE"));
        Assert.Equal("returns", MarketplaceSyncExecutionLock.EffectReconcileGroup("RETURN_REJECT"));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.EffectReconcileGroup("PICKING"));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.EffectReconcileGroup(null));
    }

    [Fact]
    public void AnEffectWhoseVerificationJobEndedGetsANewJobUntilTheCapThenCloses()
    {
        var effectId = Guid.CreateVersion7();
        var keys = ExternalEffectSweep.VerificationKeys(effectId);

        Assert.Equal(ExternalEffectSweep.MaximumVerificationJobs, keys.Count);
        Assert.Equal((false, keys[0]), ExternalEffectSweep.Decide(effectId, new Dictionary<string, JobStatus>()));
        Assert.Equal((false, (string?)null), ExternalEffectSweep.Decide(effectId, new Dictionary<string, JobStatus> { [keys[0]] = JobStatus.RetryScheduled }));
        Assert.Equal((false, keys[1]), ExternalEffectSweep.Decide(effectId, new Dictionary<string, JobStatus> { [keys[0]] = JobStatus.Dead }));
        Assert.Equal((false, keys[2]), ExternalEffectSweep.Decide(effectId, new Dictionary<string, JobStatus> { [keys[0]] = JobStatus.Blocked, [keys[1]] = JobStatus.Cancelled }));
        Assert.Equal((true, (string?)null), ExternalEffectSweep.Decide(effectId, keys.ToDictionary(key => key, _ => JobStatus.Dead)));
    }

    [Fact]
    public void APolicyAUserSavedIsNeverUpgradedToANewerDefault()
    {
        var historicalDefault = new ConnectionSyncPolicy { ResourceType = "ORDERS", IntervalSeconds = 180, OverlapSeconds = 600, JitterSeconds = 5 };
        var userChoice = new ConnectionSyncPolicy { ResourceType = "ORDERS", IntervalSeconds = 180, OverlapSeconds = 600, JitterSeconds = 5, UserDefined = true };
        var writeFlow = new ConnectionSyncPolicy { ResourceType = MarketplaceExternalWritePolicies.Stock, IntervalSeconds = 300, OverlapSeconds = 60, JitterSeconds = 15 };

        Assert.True(ScheduledJobProducer.ShouldUpgradeToDefault(historicalDefault, "TRENDYOL"));
        Assert.False(ScheduledJobProducer.ShouldUpgradeToDefault(userChoice, "TRENDYOL"));
        Assert.False(ScheduledJobProducer.IsKnownDefault(writeFlow, "TRENDYOL"));
    }

    [Fact]
    public void AHepsiburadaRunResumesItsSavedWindowsAfterAFailure()
    {
        var incremental = new OrderReadService.HepsiburadaOrderSyncState("hepsiburada-orders-v2", Now.AddMinutes(-5), Now.AddHours(-30), 1, 0);
        var baseline = incremental with { AnchorEnd = Now.AddHours(-3), StartAt = HepsiburadaOrderHistoryPolicy.InitialWindowStart(Now.AddHours(-3)), WindowIndex = 12 };
        var staleBaseline = baseline with { AnchorEnd = Now.AddDays(-2), StartAt = HepsiburadaOrderHistoryPolicy.InitialWindowStart(Now.AddDays(-2)) };

        Assert.Equal(incremental, OrderReadService.ReadHepsiburadaOrderSyncState(JsonSerializer.Serialize(incremental), Now, forceBaseline: false));
        // A baseline asked for again continues the one under way instead of reading its first windows forever.
        Assert.Equal(baseline, OrderReadService.ReadHepsiburadaOrderSyncState(JsonSerializer.Serialize(baseline), Now, forceBaseline: true));
        Assert.Null(OrderReadService.ReadHepsiburadaOrderSyncState(JsonSerializer.Serialize(incremental), Now, forceBaseline: true));
        Assert.Null(OrderReadService.ReadHepsiburadaOrderSyncState(JsonSerializer.Serialize(staleBaseline), Now, forceBaseline: true));
        Assert.Null(OrderReadService.ReadHepsiburadaOrderSyncState("{bozuk", Now, forceBaseline: false));
    }

    [Fact]
    public void AHepsiburadaWindowRemainsUntilTheReadReachesItsStart()
    {
        var state = new OrderReadService.HepsiburadaOrderSyncState("hepsiburada-orders-v2", Now, Now.AddDays(-2).AddHours(-1), 0, 0);

        Assert.True(OrderReadService.HepsiburadaWindowRemains(state with { WindowIndex = 1 }));
        Assert.True(OrderReadService.HepsiburadaWindowRemains(state with { WindowIndex = 2 }));
        Assert.False(OrderReadService.HepsiburadaWindowRemains(state with { WindowIndex = 3 }));
    }

    [Fact]
    public void TheHepsiburadaLifecycleScanPagesByTheLastOrderReadNotByOffset()
    {
        var cursor = OrderReadService.HepsiburadaLifecycleCursor("4730000001");

        Assert.Equal("4730000001", OrderReadService.HepsiburadaLifecycleLastSeen(cursor));
        // An offset saved by the previous version starts the scan from the first order.
        Assert.Null(OrderReadService.HepsiburadaLifecycleLastSeen("25"));
        Assert.Null(OrderReadService.HepsiburadaLifecycleLastSeen(null));
    }

    [Fact]
    public void OrdersPlacedWhileNothingWasDeliveredAreNotWebhookMisses()
    {
        // The server was off overnight: the last delivery was yesterday evening, so the night's orders are not misses.
        Assert.Equal(Now.AddHours(-11), WebhookPollingPolicy.MissedOrderCutoff(Now, Now.AddHours(-11)));
        // Deliveries are flowing: the usual ten-minute grace applies.
        Assert.Equal(Now.AddMinutes(-10), WebhookPollingPolicy.MissedOrderCutoff(Now, Now.AddMinutes(-1)));
        Assert.Null(WebhookPollingPolicy.MissedOrderCutoff(Now, null));
    }

    [Fact]
    public void TheLongTrendyolOpenPackageScanHasItsOwnLane()
    {
        Assert.Contains(MarketplaceJobTypes.OrderStatusSync, MarketplaceHub.Infrastructure.Jobs.WorkerLanes.HotLaneExcludedJobTypes);
        Assert.Contains(MarketplaceJobTypes.OrderStatusSync, MarketplaceHub.Worker.Worker.OrderStatusLaneJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.WebhookIngest, MarketplaceHub.Infrastructure.Jobs.WorkerLanes.HotLaneExcludedJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.OrderSync, MarketplaceHub.Infrastructure.Jobs.WorkerLanes.HotLaneExcludedJobTypes);
    }

    [Fact]
    public void RetentionKeepsTheJobsThatGuardAnEffect()
    {
        Assert.Contains(MarketplaceJobTypes.ProductCreate, JobRetentionService.EffectGuardJobTypes);
        Assert.Contains(MarketplaceJobTypes.ShipmentAction, JobRetentionService.EffectGuardJobTypes);
        Assert.Contains(InvoicingJobTypes.InvoiceSubmit, JobRetentionService.EffectGuardJobTypes);
        Assert.Contains(InvoicingJobTypes.MarketplaceDelivery, JobRetentionService.EffectGuardJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.WebhookIngest, JobRetentionService.EffectGuardJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.OrderSync, JobRetentionService.EffectGuardJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.ExternalEffectReconcile, JobRetentionService.EffectGuardJobTypes);
    }

    // KUYRUK-5: a pass that fails with a cancellation not caused by the shutdown is logged and the loop keeps running.
    [Fact]
    public async Task AMaintenanceLoopSurvivesACancellationThatIsNotTheShutdown()
    {
        using var shutdown = new CancellationTokenSource();
        var failures = new List<Exception>();
        var secondPass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passes = 0;
        var loop = MarketplaceHub.Worker.WorkerPeriodic.RunPeriodicAsync(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), _ =>
        {
            if (Interlocked.Increment(ref passes) == 1) throw new TaskCanceledException("a library timeout");
            secondPass.TrySetResult();
            return Task.CompletedTask;
        }, failures.Add, shutdown.Token);

        await secondPass.Task.WaitAsync(TimeSpan.FromSeconds(10));
        shutdown.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsType<TaskCanceledException>(Assert.Single(failures));
        Assert.True(loop.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AMaintenanceLoopEndsQuietlyOnShutdown()
    {
        using var shutdown = new CancellationTokenSource();
        var failures = new List<Exception>();
        var loop = MarketplaceHub.Worker.WorkerPeriodic.RunPeriodicAsync(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), async token =>
        {
            shutdown.Cancel();
            await Task.Delay(Timeout.Infinite, token);
        }, failures.Add, shutdown.Token);

        await loop.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(failures);
        Assert.True(loop.IsCompletedSuccessfully);
    }
}
