using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Regression tests for the background-processing findings of the 20 October 2026 deep audit (G/Q items).
public sealed class BackgroundProcessingAuditTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void OnlyADeliveryJobOfTheWholeInvoiceOrOfThisPackageHoldsThisPackagesRecoveryBack()
    {
        var invoiceId = Guid.NewGuid();
        var packageId = Guid.NewGuid();

        Assert.True(InvoiceDeliveryRecoveryRules.DeliveryJobCoversPackage($$"""{"invoiceId":"{{invoiceId}}"}""", packageId));
        Assert.True(InvoiceDeliveryRecoveryRules.DeliveryJobCoversPackage($$"""{"invoiceId":"{{invoiceId}}","packageId":"{{packageId}}"}""", packageId));
        Assert.False(InvoiceDeliveryRecoveryRules.DeliveryJobCoversPackage($$"""{"invoiceId":"{{invoiceId}}","packageId":"{{Guid.NewGuid()}}"}""", packageId));
        // An unreadable payload is taken as covering the whole invoice.
        Assert.True(InvoiceDeliveryRecoveryRules.DeliveryJobCoversPackage("not json", packageId));
    }

    [Fact]
    public void OnlyTheFirstFewConsecutiveVersionConflictsGoWithoutAnAttempt()
    {
        var conflict = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateConcurrencyException("expected to affect 1 row"));
        var count = 0;
        for (var expected = 1; expected <= JobConflictPolicy.DeferredVersionConflicts; expected++)
        {
            (var deferred, count) = JobConflictPolicy.Apply(conflict, count);
            Assert.Equal(expected, count);
            Assert.True(deferred.RefundAttempt);
        }

        var (retried, afterLimit) = JobConflictPolicy.Apply(conflict, count);
        Assert.Equal(JobConflictPolicy.DeferredVersionConflicts + 1, afterLimit);
        Assert.Equal(JobCompletionKind.Retry, retried.Kind);
        Assert.False(retried.RefundAttempt);
        Assert.False(JobLeaseService.RefundsAttempt(retried, TimeSpan.FromMinutes(5)));

        // Any other outcome ends the run of conflicts, except a wait for a busy lock, which never ran the job.
        Assert.Equal(0, JobConflictPolicy.Apply(JobExecutionResult.Success(), afterLimit).ConflictCount);
        Assert.Equal(0, JobConflictPolicy.Apply(JobExecutionResult.Continue("slice"), afterLimit).ConflictCount);
        Assert.Equal(afterLimit, JobConflictPolicy.Apply(JobExecutionResult.Deferred("CONNECTION_OPERATION_BUSY"), afterLimit).ConflictCount);
    }

    [Fact]
    public void ALockBusyDeferralBetweenConflictsKeepsTheRun()
    {
        var conflict = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateConcurrencyException("expected to affect 1 row"));
        var busy = JobExecutionResult.Deferred("CONNECTION_OPERATION_BUSY");
        var count = 0;
        for (var round = 0; round < JobConflictPolicy.DeferredVersionConflicts; round++)
        {
            (_, count) = JobConflictPolicy.Apply(conflict, count);
            (var waited, count) = JobConflictPolicy.Apply(busy, count);
            Assert.Same(busy, waited);
        }

        // The deferrals in between did not start the run over: the next conflict spends an attempt.
        var (retried, afterLimit) = JobConflictPolicy.Apply(conflict, count);
        Assert.Equal(JobConflictPolicy.DeferredVersionConflicts + 1, afterLimit);
        Assert.False(retried.RefundAttempt);

        // A duplicate-insert run (negative count) is kept by a wait just the same.
        Assert.Equal(-2, JobConflictPolicy.Apply(busy, -2).ConflictCount);
    }

    // VERITABANI-DAGITIM-11: an invoice number or ETTN another invoice holds goes to review at once; no retry.
    [Theory]
    [InlineData(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.EttnIndex)]
    [InlineData(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.InvoiceNumberIndex)]
    public void AnInvoiceIdentityAnotherInvoiceHoldsGoesToReviewWithoutARetry(string index)
    {
        var violation = new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: index);
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("save failed", violation));

        Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
        Assert.Equal(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Code, result.ErrorCode);
        Assert.Equal(MarketplaceHub.Infrastructure.Persistence.InvoiceProviderIdentityConflict.Message, result.ErrorSummary);
        Assert.Equal(JobCompletionKind.ManualReview, JobConflictPolicy.Apply(result, 0).Result.Kind);
    }

    [Fact]
    public void ADuplicateInsertIsRetriedTwiceBeforeItGoesToReview()
    {
        var violation = new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);
        var duplicate = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("save failed", violation));

        Assert.Equal(JobCompletionKind.Retry, duplicate.Kind);
        Assert.Equal(JobConflictPolicy.DuplicateInsert, duplicate.ErrorCode);
        Assert.False(duplicate.RefundAttempt);
        Assert.InRange(duplicate.RetryAfter!.Value.TotalSeconds, 5, 15);

        var (first, one) = JobConflictPolicy.Apply(duplicate, 0);
        var (second, two) = JobConflictPolicy.Apply(duplicate, one);
        var (third, _) = JobConflictPolicy.Apply(duplicate, two);
        Assert.Equal(JobCompletionKind.Retry, first.Kind);
        Assert.Equal(JobCompletionKind.Retry, second.Kind);
        Assert.Equal(JobCompletionKind.ManualReview, third.Kind);
        Assert.Equal(JobConflictPolicy.DuplicateInsert, third.ErrorCode);
    }

    [Fact]
    public void VersionConflictsAndDuplicateInsertsKeepSeparateRuns()
    {
        var violation = new PostgresException("duplicate key value violates unique constraint", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);
        var duplicate = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("save failed", violation));
        var conflict = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateConcurrencyException("expected to affect 1 row"));

        // Two version conflicts, then a duplicate insert: it still gets its retries.
        var (_, one) = JobConflictPolicy.Apply(conflict, 0);
        var (_, two) = JobConflictPolicy.Apply(conflict, one);
        var (firstDuplicate, afterDuplicate) = JobConflictPolicy.Apply(duplicate, two);
        Assert.Equal(JobCompletionKind.Retry, firstDuplicate.Kind);
        var (secondDuplicate, afterSecond) = JobConflictPolicy.Apply(duplicate, afterDuplicate);
        Assert.Equal(JobCompletionKind.Retry, secondDuplicate.Kind);
        // And a version conflict after duplicates is deferred again from the start.
        var (deferred, _) = JobConflictPolicy.Apply(conflict, afterSecond);
        Assert.True(deferred.RefundAttempt);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.CheckViolation)]
    [InlineData(PostgresErrorCodes.StringDataRightTruncation)]
    public void ACheckOrTruncationViolationStillGoesToReview(string sqlState)
    {
        var violation = new PostgresException("violates check constraint", "ERROR", "ERROR", sqlState);
        var result = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateException("save failed", violation));

        Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
        Assert.Equal("DATABASE_CONSTRAINT_VIOLATION", result.ErrorCode);
    }

    [Fact]
    public void AnInvalidOperationFromTheConnectionOrShutdownIsRetried()
    {
        var broken = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", new NpgsqlException("Exception while reading from stream")));
        var closed = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new InvalidOperationException("Connection is not open"));
        var disposed = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new ObjectDisposedException("IServiceProvider"));
        var dataFault = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new InvalidOperationException("Sequence contains more than one element"));

        Assert.Equal(JobCompletionKind.Retry, broken.Kind);
        Assert.Equal("TRANSIENT_EXECUTION_FAILURE", broken.ErrorCode);
        Assert.Equal(JobCompletionKind.Retry, closed.Kind);
        Assert.Equal(JobCompletionKind.Retry, disposed.Kind);
        Assert.Equal(JobCompletionKind.ManualReview, dataFault.Kind);
    }

    [Fact]
    public void RetryJitterComesFromTheWholeJobId()
    {
        // UUIDv7 ids created together share their leading timestamp bytes.
        var ids = Enumerable.Range(0, 64).Select(_ => Guid.CreateVersion7(Now)).ToArray();
        var jitters = ids.Select(JobRetryPolicy.JitterPercent).ToArray();

        Assert.All(jitters, jitter => Assert.InRange(jitter, 0, 20));
        Assert.True(jitters.Distinct().Count() > 5);
        Assert.Equal(JobRetryPolicy.JitterPercent(ids[0]), JobRetryPolicy.JitterPercent(ids[0]));
    }

    [Fact]
    public void AReturnDecisionVerificationJobCarriesTheLockGroupItsLockTakes()
    {
        var returnEffect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), EffectType = "RETURN", IdempotencyKey = "k", ConnectionId = Guid.CreateVersion7(), Action = "RETURN_APPROVE" };
        var packageEffect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), EffectType = "SHIPMENT", IdempotencyKey = "p", ConnectionId = Guid.CreateVersion7(), Action = "PICKING" };
        var returnJob = ExternalEffectReconcilePolicy.NewJob(returnEffect, Now, Now);
        var packageJob = ExternalEffectReconcilePolicy.NewJob(packageEffect, Now, Now);

        Assert.Equal("returns", returnJob.LockGroup);
        Assert.Equal(MarketplaceSyncExecutionLock.EffectReconcileGroup("RETURN_APPROVE"), JobLeaseService.LockGroupOf(returnJob));
        Assert.Equal("orders", JobLeaseService.LockGroupOf(packageJob));
        Assert.Equal("orders", JobLeaseService.LockGroupOf(new IntegrationJob { JobType = MarketplaceJobTypes.ExternalEffectReconcile, PayloadJson = "{}", PayloadHash = "h", JobDedupKey = "d", EffectIdempotencyKey = "e", CorrelationId = "c" }));
    }

    [Fact]
    public void TheQueueWaitCountsFromWhenTheJobBecameRunnable()
    {
        var job = new IntegrationJob { JobType = "X", PayloadJson = "{}", PayloadHash = "h", JobDedupKey = "d", EffectIdempotencyKey = "e", CorrelationId = "c", CreatedAt = Now.AddMinutes(-5), AvailableAt = Now.AddSeconds(-32) };

        Assert.Equal(TimeSpan.FromSeconds(32), JobLeaseService.QueueWait(job, Now));
        job.AvailableAt = Now.AddMinutes(-10);
        Assert.Equal(TimeSpan.FromMinutes(5), JobLeaseService.QueueWait(job, Now));
        Assert.Equal(TimeSpan.Zero, JobLeaseService.QueueWait(job, Now.AddMinutes(-6)));
    }

    [Fact]
    public void JobOutcomeTagsTellDeferralsAndSlicesFromRetries()
    {
        Assert.Equal("succeeded", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.Success()));
        Assert.Equal("continued", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.Continue("next")));
        Assert.Equal("deferred", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.Deferred("CONNECTION_OPERATION_BUSY")));
        Assert.Equal("retry", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.Retry("REMOTE_TIMEOUT")));
        Assert.Equal("blocked", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.Blocked("X")));
        Assert.Equal("manual-review", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.ManualReview("X")));
        Assert.Equal("dead", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, JobExecutionResult.Dead("X")));
        Assert.Equal("lease-lost", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(false, JobExecutionResult.Success()));
        Assert.Equal("no-result", MarketplaceHub.Worker.LeasedJobRunner.OutcomeTag(true, null));
    }

    [Fact]
    public async Task AFailedCompletionWriteIsRetriedWhileTheLeaseIsHeld()
    {
        var calls = 0;
        var waits = new List<TimeSpan>();
        var failures = 0;
        var completed = await MarketplaceHub.Worker.LeasedJobRunner.CompleteWithRetryAsync(
            _ => ++calls < 3 ? throw new TimeoutException("database blip") : Task.FromResult(true),
            () => false,
            (_, _) => failures++,
            delay => { waits.Add(delay); return Task.CompletedTask; });

        Assert.True(completed);
        Assert.Equal(3, calls);
        Assert.Equal(2, failures);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], waits);
    }

    [Fact]
    public async Task ACompletionRetryStopsWhenTheLeaseIsLostOrTheWriteIsFenced()
    {
        var calls = 0;
        var lost = await MarketplaceHub.Worker.LeasedJobRunner.CompleteWithRetryAsync(_ => { calls++; throw new TimeoutException(); }, () => true, (_, _) => { }, _ => Task.CompletedTask);
        Assert.Null(lost);
        Assert.Equal(1, calls);

        var fenced = await MarketplaceHub.Worker.LeasedJobRunner.CompleteWithRetryAsync(_ => Task.FromResult(false), () => false, (_, _) => { }, _ => Task.CompletedTask);
        Assert.False(fenced);

        calls = 0;
        var exhausted = await MarketplaceHub.Worker.LeasedJobRunner.CompleteWithRetryAsync(_ => { calls++; throw new TimeoutException(); }, () => false, (_, _) => { }, _ => Task.CompletedTask);
        Assert.Null(exhausted);
        Assert.Equal(MarketplaceHub.Worker.LeasedJobRunner.CompletionRetryDelays.Length + 1, calls);
        Assert.True(MarketplaceHub.Worker.LeasedJobRunner.CompletionRetryDelays.Aggregate(TimeSpan.Zero, (sum, delay) => sum + delay) < JobRetryPolicy.DefaultLeaseDuration);
    }

    [Fact]
    public void StatusScansOfEveryMarketplaceStayOutOfTheHotLane()
    {
        Assert.Contains(MarketplaceJobTypes.HepsiburadaOrderStatusSync, MarketplaceHub.Infrastructure.Jobs.WorkerLanes.HotLaneExcludedJobTypes);
        Assert.Contains(MarketplaceJobTypes.ShopifyOrderStatusSync, MarketplaceHub.Infrastructure.Jobs.WorkerLanes.HotLaneExcludedJobTypes);
        Assert.Equal("order-status", WorkerLanes.LaneFor(MarketplaceJobTypes.ShopifyOrderStatusSync, JobPriorityPolicy.Realtime));
        Assert.Equal("order-status", WorkerLanes.LaneFor(MarketplaceJobTypes.OrderStatusSync, JobPriorityPolicy.Realtime));
        Assert.Equal("hepsiburada-status", WorkerLanes.LaneFor(MarketplaceJobTypes.HepsiburadaOrderStatusSync, JobPriorityPolicy.Realtime));
        Assert.Equal("hot", WorkerLanes.LaneFor(MarketplaceJobTypes.WebhookIngest, JobPriorityPolicy.Realtime));
    }

    [Fact]
    public void QueueMetricsUseTheWorkersRealLanes()
    {
        Assert.Equal("user", WorkerLanes.LaneFor(MarketplaceJobTypes.ShipmentAction, JobPriorityPolicy.UserAction));
        Assert.Equal("initial-data-sync", WorkerLanes.LaneFor(MarketplaceJobTypes.OrderSync, JobPriorityPolicy.InitialDataSync));
        Assert.Equal("returns-read", WorkerLanes.LaneFor(MarketplaceJobTypes.ReturnSync, JobPriorityPolicy.Interactive));
        Assert.Equal("product-catalog", WorkerLanes.LaneFor(MarketplaceJobTypes.ProductSync, JobPriorityPolicy.Catalog));
        Assert.Equal("pazarama-orders", WorkerLanes.LaneFor(MarketplaceJobTypes.PazaramaOrderSync, JobPriorityPolicy.Realtime));
        Assert.Equal("pttavm-orders", WorkerLanes.LaneFor(MarketplaceJobTypes.PttAvmOrderSync, JobPriorityPolicy.Realtime));
        Assert.Equal("background", WorkerLanes.LaneFor(MarketplaceJobTypes.OrderRecoverySync, JobPriorityPolicy.Recovery));
        Assert.Equal("hot", WorkerLanes.LaneFor(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Writes));
        Assert.Equal(11, WorkerLanes.All().Count);
    }

    [Fact]
    public void DailyPoliciesRunInTheIstanbulAfternoonWindow()
    {
        // 14:30 Istanbul is 11:30 UTC.
        var afternoon = new DateTimeOffset(2026, 10, 20, 11, 30, 0, TimeSpan.Zero);
        var morningCatchUp = new DateTimeOffset(2026, 10, 20, 6, 5, 0, TimeSpan.Zero);
        var yesterdayAfternoon = afternoon.AddDays(-1).AddMinutes(-20);

        Assert.True(DailyScheduleWindowPolicy.Applies(86_400));
        Assert.False(DailyScheduleWindowPolicy.Applies(21_600));
        // The 09:00 start-up catch-up no longer runs a daily job that ran yesterday afternoon.
        Assert.False(DailyScheduleWindowPolicy.IsDue(morningCatchUp, yesterdayAfternoon, 86_400, 0));
        Assert.True(DailyScheduleWindowPolicy.IsDue(afternoon, yesterdayAfternoon, 86_400, 0));
        // Once a day: a run earlier in today's window is not repeated.
        Assert.False(DailyScheduleWindowPolicy.IsDue(afternoon.AddHours(1), afternoon, 86_400, 0));
        // A job that drifted to the morning moves to the afternoon of the next day.
        Assert.False(DailyScheduleWindowPolicy.IsDue(afternoon, morningCatchUp, 86_400, 0));
        Assert.True(DailyScheduleWindowPolicy.IsDue(afternoon.AddDays(1), morningCatchUp, 86_400, 0));
        // The jitter shifts the start inside the window.
        Assert.False(DailyScheduleWindowPolicy.IsDue(afternoon, yesterdayAfternoon, 86_400, 3_600));
        // A policy that missed a whole window runs at once, even in the morning.
        Assert.True(DailyScheduleWindowPolicy.IsDue(morningCatchUp, morningCatchUp.AddDays(-2).AddHours(-1), 86_400, 0));
        Assert.True(DailyScheduleWindowPolicy.IsDue(afternoon, null, 86_400, 0));
        Assert.False(DailyScheduleWindowPolicy.IsDue(morningCatchUp, null, 86_400, 0));
    }

    [Fact]
    public void TheSchedulerChecksWhetherAPolicyIsDueBeforeAnyLookup()
    {
        Assert.False(ScheduledJobProducer.MayBeDue(Now.AddSeconds(-100), 180, 10, Now, isHotOrder: false));
        Assert.True(ScheduledJobProducer.MayBeDue(Now.AddSeconds(-200), 180, 10, Now, isHotOrder: false));
        Assert.True(ScheduledJobProducer.MayBeDue(null, 180, 10, Now, isHotOrder: false));
        // A hot order read may run at once for a connection without orders, so it always reaches the lookups.
        Assert.True(ScheduledJobProducer.MayBeDue(Now.AddSeconds(-5), 60, 5, Now, isHotOrder: true));
        Assert.False(ScheduledJobProducer.IsDue(Now.AddSeconds(-5), 60, 5, Now));
    }

    [Fact]
    public void OnlyACadenceChangeMakesAPolicyTheUsersOwn()
    {
        var defaults = ScheduledJobProducer.DefaultPolicyValues(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), "TRENDYOL", "RETURNS");

        Assert.Equal((600, 900, 10), defaults);
        Assert.False(ScheduledJobProducer.MarksUserDefined(false, (600, 900, 10), (600, 900, 10)));
        Assert.True(ScheduledJobProducer.MarksUserDefined(false, (600, 900, 10), (900, 900, 10)));
        Assert.True(ScheduledJobProducer.MarksUserDefined(true, (600, 900, 10), (600, 900, 10)));
        Assert.Null(ScheduledJobProducer.DefaultPolicyValues(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), "TRENDYOL", "UNKNOWN"));
    }

    [Fact]
    public void RetentionLetsGoOfGuardsThatGuardNothing()
    {
        Assert.Contains(MarketplaceJobTypes.StockProjectionDispatch, JobRetentionService.VersionedGuardJobTypes);
        Assert.Contains(MarketplaceJobTypes.PriceInventorySync, JobRetentionService.VersionedGuardJobTypes);
        Assert.DoesNotContain(MarketplaceJobTypes.ShipmentAction, JobRetentionService.VersionedGuardJobTypes);
        Assert.All(JobRetentionService.VersionedGuardJobTypes, type => Assert.Contains(type, JobRetentionService.EffectGuardJobTypes));
        Assert.StartsWith("stock-projection:", StockProjectionOutboxPolicy.DedupKey(Guid.CreateVersion7(), Guid.CreateVersion7(), 7));
        Assert.Contains("EXTERNAL_WRITES_DISABLED", JobRetentionService.PreSendBlockCodes);
        Assert.Contains("CONNECTION_INACTIVE", JobRetentionService.PreSendBlockCodes);
        Assert.DoesNotContain("F3_JOB_REJECTED", JobRetentionService.PreSendBlockCodes);
        // Scan 23 Nov 2026: a superseded product update is let go after the failed retention; a superseded product create
        // (it may already have opened the product at the marketplace) keeps its guard.
        Assert.Contains("PRODUCT_UPDATE_SUPERSEDED", JobRetentionService.PreSendBlockCodes);
        Assert.DoesNotContain("PRODUCT_PUBLICATION_SUPERSEDED", JobRetentionService.PreSendBlockCodes);
    }

    [Fact]
    public void AStockChangeQueuesNoDispatchForAConnectionWithWritesOff()
    {
        Assert.True(StockProjectionOutbox.StoredExternalWritesEnabled("{\"ExternalWritesEnabled\":true}"));
        Assert.False(StockProjectionOutbox.StoredExternalWritesEnabled("{\"ExternalWritesEnabled\":false}"));
        Assert.False(StockProjectionOutbox.StoredExternalWritesEnabled("{}"));
        Assert.False(StockProjectionOutbox.StoredExternalWritesEnabled("{bozuk"));
        Assert.False(StockProjectionOutbox.StoredExternalWritesEnabled(null));
    }

    [Fact]
    public void TheRealtimeDispatcherNoLongerScansForNewJobs()
    {
        var method = typeof(MarketplaceHub.Api.Realtime.OperationsRealtimeBroadcaster).GetMethod("AnnounceNewJobsAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        Assert.Null(method);
        Assert.Equal("jobs", JobLeaseService.JobEventResource);
    }

    [Fact]
    public void AVerificationBlockedOnlyByTheConnectionDoesNotCountTowardTheCap()
    {
        var effectId = Guid.CreateVersion7();
        var keys = ExternalEffectSweep.VerificationKeys(effectId);
        var blocked = new ExternalEffectSweep.VerificationJob(JobStatus.Blocked, "CONNECTION_INACTIVE", 1, 6);
        var dead = new ExternalEffectSweep.VerificationJob(JobStatus.Dead, "REMOTE_TIMEOUT", 6, 6);

        // The connection is back: the blocked job runs again under its own key instead of using up the next one.
        var revive = ExternalEffectSweep.Decide(effectId, new Dictionary<string, ExternalEffectSweep.VerificationJob> { [keys[0]] = blocked }, connectionOperational: true);
        Assert.Equal(keys[0], revive.ReviveKey);
        Assert.False(revive.Close);
        Assert.Null(revive.NextKey);
        // Still passive: the record waits.
        var wait = ExternalEffectSweep.Decide(effectId, new Dictionary<string, ExternalEffectSweep.VerificationJob> { [keys[0]] = blocked }, connectionOperational: false);
        Assert.True(wait.Wait);
        Assert.False(wait.Close);
        // Every key used by real failures: closed.
        var close = ExternalEffectSweep.Decide(effectId, keys.ToDictionary(key => key, _ => dead), connectionOperational: true);
        Assert.True(close.Close);
        // A writes-off block counts the same way; a blocked job without attempts left does not come back.
        Assert.Equal(keys[1], ExternalEffectSweep.Decide(effectId, new Dictionary<string, ExternalEffectSweep.VerificationJob> { [keys[0]] = dead, [keys[1]] = blocked with { ErrorCode = "EXTERNAL_WRITES_DISABLED" } }, true).ReviveKey);
        Assert.Equal(keys[1], ExternalEffectSweep.Decide(effectId, new Dictionary<string, ExternalEffectSweep.VerificationJob> { [keys[0]] = blocked with { AttemptCount = 6 } }, true).NextKey);
    }

    [Fact]
    public void TheOpenPackageScanResumesFromItsSavedPosition()
    {
        var recent = new OrderReadService.TrendyolOpenScanPosition(false, "3345");
        var older = new OrderReadService.TrendyolOpenScanPosition(true, "11600000006");

        Assert.Equal(recent, OrderReadService.ReadTrendyolOpenScanCursor(OrderReadService.TrendyolOpenScanCursor(recent)));
        Assert.Equal(older, OrderReadService.ReadTrendyolOpenScanCursor(OrderReadService.TrendyolOpenScanCursor(older)));
        Assert.Equal(new OrderReadService.TrendyolOpenScanPosition(true, null), OrderReadService.ReadTrendyolOpenScanCursor(OrderReadService.TrendyolOpenScanCursor(new(true, null))));
        // Another cursor (none, or the Hepsiburada lifecycle cursor) starts a new scan.
        Assert.Equal(new OrderReadService.TrendyolOpenScanPosition(false, null), OrderReadService.ReadTrendyolOpenScanCursor(null));
        Assert.Equal(new OrderReadService.TrendyolOpenScanPosition(false, null), OrderReadService.ReadTrendyolOpenScanCursor(OrderReadService.HepsiburadaLifecycleCursor("4730000001")));
        Assert.Equal(["3346", "3400"], OrderReadService.TrendyolOpenScanRemaining(["3400", "3345", "3100", "3346", "3346"], "3345"));
        Assert.Equal(["1", "2"], OrderReadService.TrendyolOpenScanRemaining(["2", "1"], null));
    }

    [Fact]
    public void TheTrendyolReturnReadHandsBackItsSlotBetweenStorefrontsAndEveryFewPages()
    {
        Assert.True(ReturnReadService.ReturnSyncSliceEnds(movedToNextStorefront: true, pagesThisSlice: 1));
        Assert.False(ReturnReadService.ReturnSyncSliceEnds(movedToNextStorefront: false, pagesThisSlice: ReturnReadService.ReturnSyncPagesPerSlice - 1));
        Assert.True(ReturnReadService.ReturnSyncSliceEnds(movedToNextStorefront: false, pagesThisSlice: ReturnReadService.ReturnSyncPagesPerSlice));
    }

    [Fact]
    public void AFailedReturnRunResumesItsSavedStateInsteadOfStartingOver()
    {
        var saved = new ReturnReadService.ReturnSyncState(ReturnReadService.ReturnSyncStateVersion, 0, 7, false, Now.AddHours(-3), Now.AddHours(-1));
        var cursor = new SyncCursor { ResourceType = "RETURNS", OpaqueCursor = ReturnReadService.SerializeReturnSyncState(saved), ConsecutiveFailureCount = 3, LastError = "TRENDYOL_RATE_LIMITED", LastModifiedWatermark = Now.AddHours(-4) };

        Assert.Equal(saved, ReturnReadService.ReadReturnSyncState(cursor, Now, TimeSpan.FromMinutes(15)));
    }

    [Fact]
    public void ASliceIsRecordedWithoutMovingTheLastSuccess()
    {
        var cursor = new SyncCursor { ResourceType = "RETURNS", LastSuccessAt = Now.AddHours(-2), ConsecutiveFailureCount = 2, LastError = "X" };

        MarketplaceJobProcessor.ApplySliceTelemetry(cursor, Now, TimeSpan.FromSeconds(12));

        Assert.Equal(Now, cursor.LastSliceAt);
        Assert.Equal(12_000, cursor.LastDurationMs);
        Assert.Equal(Now.AddHours(-2), cursor.LastSuccessAt);
        Assert.Equal(2, cursor.ConsecutiveFailureCount);
        Assert.Equal("X", cursor.LastError);
    }

    [Fact]
    public void ARecurringReadCoalescesOnlyIntoARunOfTheSameType()
    {
        Assert.True(MarketplaceSyncExecutionLock.ContentionResult(MarketplaceJobTypes.OrderRecoverySync, "{}", null, sameTypeRunning: true).Succeeded);
        var behindOther = MarketplaceSyncExecutionLock.ContentionResult(MarketplaceJobTypes.OrderRecoverySync, "{}", null, sameTypeRunning: false);
        Assert.False(behindOther.Succeeded);
        Assert.True(behindOther.RefundAttempt);
        Assert.Equal("CONNECTION_OPERATION_BUSY", behindOther.ErrorCode);
    }

    [Fact]
    public void TheTrendyolInvoiceCheckHasItsOwnLockAndWritesOnlyInvoiceColumns()
    {
        Assert.Equal("order-invoices", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.OrderInvoiceReconciliation));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation));
        Assert.True(InvoiceReconciliationService.OnlyChanges([nameof(ShipmentPackage.MarketplaceInvoiceStatus), nameof(ShipmentPackage.Version)], InvoiceReconciliationService.PackageInvoiceColumns));
        Assert.False(InvoiceReconciliationService.OnlyChanges([nameof(ShipmentPackage.MarketplaceInvoiceStatus), nameof(ShipmentPackage.Status)], InvoiceReconciliationService.PackageInvoiceColumns));
        Assert.True(InvoiceReconciliationService.OnlyChanges([nameof(Order.CustomerSnapshotJson), nameof(Order.Version)], InvoiceReconciliationService.OrderSnapshotColumns));
        Assert.False(InvoiceReconciliationService.OnlyChanges([nameof(Order.DerivedStatus)], InvoiceReconciliationService.OrderSnapshotColumns));
    }

    [Fact]
    public void TheRequiredPoolSizeFollowsTheLaneSlots()
    {
        var defaultSlots = WorkerLanes.All().Sum(lane => lane.DefaultSlots);

        Assert.Equal(20, defaultSlots);
        Assert.Equal(50, WorkerLanes.RequiredPoolSize(defaultSlots));
        Assert.True(WorkerLanes.RequiredPoolSize(defaultSlots) > 25);
    }

    // 18 Nov 2026 lane measurement: a "pull every store's products" request and the activation of several stores each
    // queue one job per store in a single lane. With one slot they ran one after another (the last catalog read waited
    // 6.5 minutes, a store's history import up to 27). Stores have their own lock groups and quotas, so the lanes run
    // three stores together while one store's jobs still never overlap.
    [Fact]
    public void CatalogAndInitialImportLanesRunSeveralStoresTogether()
    {
        var lanes = WorkerLanes.All().ToDictionary(lane => lane.Name);

        Assert.Equal(3, lanes["product-catalog"].DefaultSlots);
        Assert.Equal(3, lanes["initial-data-sync"].DefaultSlots);
        // One store's catalog read and link check share a lock group, so extra slots never run them together.
        Assert.Equal(MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.ProductSync), MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.ListingVerify));
        // The order lanes keep one slot each: the week's replay showed no wait there, so a shared pool would gain nothing.
        Assert.All(new[] { "hepsiburada-status", "hepsiburada-orders", "pazarama-orders", "pttavm-orders", "order-status" }, name => Assert.Equal(1, lanes[name].DefaultSlots));
    }
}
