using System.Collections.Concurrent;
using System.Data.Common;
using MarketplaceHub.Api.Realtime;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Background-processing behaviour of the 20 October 2026 deep audit that needs the real schema. Tests that act on
// every tenant (retention, sweep) run inside a transaction that is rolled back.
[Collection("postgres-integration")]
public sealed class BackgroundProcessingPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task OnlyTheFirstLeaseOfAJobTellsThePanelAndVersionConflictsSpendAttemptsAfterThree()
    {
        var tenant = NewTenant("bg-lease");
        var job = NewJob(tenant.Id, "TEST_LEASE");
        job.MaxAttempts = 6;
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.Add(job);
            await setup.SaveChangesAsync();
        }

        try
        {
            var conflict = MarketplaceHub.Worker.WorkerJobDispatch.ExceptionResult(new DbUpdateConcurrencyException("conflict"));
            for (var round = 1; round <= JobConflictPolicy.DeferredVersionConflicts + 1; round++)
            {
                await using var db = fixture.CreateContext();
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
                var lease = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id);
                Assert.NotNull(lease);
                Assert.True(await leases.CompleteAsync(job.Id, lease.LeaseToken, conflict, CancellationToken.None));
            }

            await using var verification = fixture.CreateContext();
            var stored = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            // Three conflicts went without an attempt; the fourth spent one.
            Assert.Equal(1, stored.AttemptCount);
            Assert.Equal(JobConflictPolicy.DeferredVersionConflicts + 1, stored.ConflictCount);
            Assert.Equal(JobStatus.RetryScheduled, stored.Status);
            var events = await verification.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.AggregateId == job.Id).ToListAsync();
            Assert.All(events, item => Assert.Equal("jobs", item.ResourceType));
            // One lease event (the first) and one event per completion.
            Assert.Single(events, item => item.PayloadJson.Contains("LEASED", StringComparison.Ordinal));
            Assert.Equal(JobConflictPolicy.DeferredVersionConflicts + 2, events.Count);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Scan 23 Nov 2026: a product update stopped by a newer update of the same product ends cancelled with its code, not
    // blocked; a first publish stopped the same way stays blocked for the owner.
    [PostgreSqlFact]
    public async Task ASupersededProductUpdateEndsCancelled_ASupersededPublishStaysBlocked()
    {
        var tenant = NewTenant("bg-superseded");
        var update = NewJob(tenant.Id, "TEST_SUPERSEDED_UPDATE");
        var publish = NewJob(tenant.Id, "TEST_SUPERSEDED_PUBLISH");
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(update, publish);
            await setup.SaveChangesAsync();
        }

        try
        {
            foreach (var (job, code) in new[] { (update, "PRODUCT_UPDATE_SUPERSEDED"), (publish, "PRODUCT_PUBLICATION_SUPERSEDED") })
            {
                await using var db = fixture.CreateContext();
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                var lease = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id);
                Assert.NotNull(lease);
                Assert.True(await leases.CompleteAsync(job.Id, lease.LeaseToken, JobExecutionResult.Blocked(code, "yenisi var"), CancellationToken.None));
            }

            await using var verification = fixture.CreateContext();
            var storedUpdate = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == update.Id);
            Assert.Equal(JobStatus.Cancelled, storedUpdate.Status);
            Assert.Equal("PRODUCT_UPDATE_SUPERSEDED", storedUpdate.LastErrorCode);
            Assert.NotNull(storedUpdate.CompletedAt);
            Assert.Equal(JobStatus.Blocked, (await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == publish.Id)).Status);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Review 24 Nov 2026: a recovery sweep started by hand that went to review on a refused Pazarama token is run again with
    // its own window once a later run of the same read succeeded; it is never closed unread.
    [PostgreSqlFact]
    public async Task AHandStartedRecoveryReadInReviewOnARefusedToken_RunsAgainWithItsWindow_NotClosed()
    {
        var tenant = NewTenant("bg-token");
        var connection = NewConnection(tenant);
        var now = DateTimeOffset.UtcNow;
        var failed = NewJob(tenant.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync);
        failed.ConnectionId = connection.Id;
        failed.PayloadJson = """{"from":"2026-09-01","to":"2026-10-01"}""";
        failed.Status = JobStatus.ManualReview;
        failed.LastErrorCode = "PAZARAMA_TOKEN_INVALID";
        failed.CompletedAt = now.AddHours(-2);
        var later = NewJob(tenant.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync);
        later.ConnectionId = connection.Id;
        later.Status = JobStatus.Succeeded;
        later.CreatedAt = now.AddHours(-1);
        later.CompletedAt = now.AddHours(-1);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(connection);
            setup.IntegrationJobs.AddRange(failed, later);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True(await ScheduledReadSupersession.RetryCredentialReviewsAsync(db, now, CancellationToken.None) >= 1);

            await using var verification = fixture.CreateContext();
            var stored = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == failed.Id);
            Assert.Equal(JobStatus.RetryScheduled, stored.Status);
            Assert.Equal(failed.PayloadJson, stored.PayloadJson);
            Assert.Null(stored.LastErrorCode);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task TheLeaseChecksTheLockGroupStoredOnTheJob()
    {
        var tenant = NewTenant("bg-lockgroup");
        var connectionId = Guid.CreateVersion7();
        var runningReturns = NewJob(tenant.Id, MarketplaceJobTypes.ReturnSync);
        runningReturns.ConnectionId = connectionId;
        runningReturns.Status = JobStatus.Leased;
        runningReturns.AttemptCount = 1;
        runningReturns.LeaseTokenHash = "running";
        runningReturns.LeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var returnCheck = NewJob(tenant.Id, MarketplaceJobTypes.ExternalEffectReconcile);
        returnCheck.ConnectionId = connectionId;
        returnCheck.LockGroup = "returns";
        var packageCheck = NewJob(tenant.Id, MarketplaceJobTypes.ExternalEffectReconcile);
        packageCheck.ConnectionId = connectionId;
        packageCheck.LockGroup = "orders";
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(runningReturns, returnCheck, packageCheck);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);

            Assert.Null(await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: returnCheck.Id));
            var lease = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: packageCheck.Id);
            Assert.Equal(packageCheck.Id, lease?.Id);
            Assert.NotNull(lease!.QueueWait);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // A clock whose timers fire at once, after onPoll(n) for the n-th one: a polling wait runs without waiting and its polls
    // are counted.
    private sealed class PollCountingClock(Func<int, Task> onPoll) : TimeProvider
    {
        private int polls;

        public int Polls => Volatile.Read(ref polls);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var poll = Interlocked.Increment(ref polls);
            _ = Task.Run(async () => { await onPoll(poll); callback(state); });
            return new FiredTimer();
        }

        private sealed class FiredTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // The dispatcher announces what the outbox holds and never looks for new jobs itself (a scan of the jobs table every second).
    [PostgreSqlFact]
    public async Task TheRealtimeDispatcherReadsTheOutboxAndNeverTheJobsTable()
    {
        var statements = new DispatcherStatements();
        await using var services = new ServiceCollection().AddLogging().AddSignalR().Services
            .AddScoped(_ => fixture.CreateContextWith(statements))
            .AddScoped<OperationsRealtimeOutbox>()
            .BuildServiceProvider();
        using var dispatcher = new OperationsRealtimeBroadcaster(services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<IHubContext<OperationsHub>>(), fixture.TimeProvider, NullLogger<OperationsRealtimeBroadcaster>.Instance);
        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            // The second read of the outbox: one whole pass is behind it.
            await statements.SecondRead.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
        Assert.DoesNotContain(statements.Texts, sql => sql.Contains("integration.jobs", StringComparison.Ordinal));
    }

    private sealed class DispatcherStatements : DbCommandInterceptor
    {
        private int reads;

        public ConcurrentQueue<string> Texts { get; } = new();
        public TaskCompletionSource SecondRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            if (command.CommandText.Contains("FROM integration.outbox_events", StringComparison.Ordinal) && Interlocked.Increment(ref reads) == 2) SecondRead.TrySetResult();
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    [PostgreSqlFact]
    public async Task AWebhookWaitsAMomentForTheOrderLockWhileALongerJobTriesOnce()
    {
        // Audit 2026-10-24 Q1: a notice arriving in the same millisecond as its sibling waits for the sibling's lock
        // instead of being deferred 30 s.
        var connectionId = Guid.CreateVersion7();
        await using var holderDb = fixture.CreateContext();
        var holder = await MarketplaceSyncExecutionLock.TryAcquireAsync(holderDb, connectionId, MarketplaceJobTypes.WebhookIngest, CancellationToken.None, "{}");
        Assert.NotNull(holder);
        try
        {
            await using var waiterDb = fixture.CreateContext();
            Assert.Null(await MarketplaceSyncExecutionLock.AcquireForJobAsync(waiterDb, connectionId, MarketplaceJobTypes.OrderSync, "{}", fixture.TimeProvider, CancellationToken.None));

            // 28 Nov 2026 (no timing assertion outside the Load lane): the wait is counted in polls on a clock whose every
            // poll fires at once; the sibling lets go during the third poll, so the notice takes the lock on the try after it,
            // well inside its poll budget, instead of being deferred.
            var clock = new PollCountingClock(async poll => { if (poll == 3) await holder.DisposeAsync(); });
            await using var waited = await MarketplaceSyncExecutionLock.AcquireForJobAsync(waiterDb, connectionId, MarketplaceJobTypes.WebhookIngest, "{}", clock, CancellationToken.None);
            Assert.NotNull(waited);
            Assert.Equal(3, clock.Polls);
            Assert.True(clock.Polls < MarketplaceSyncExecutionLock.ShortJobLockWait / TimeSpan.FromMilliseconds(200));
        }
        finally
        {
            await holder.DisposeAsync();
        }
    }

    [PostgreSqlFact]
    public async Task ADeferredJobComesBackSpreadAndWithoutSpendingAnAttempt()
    {
        var tenant = NewTenant("bg-deferral");
        var job = NewJob(tenant.Id, MarketplaceJobTypes.WebhookIngest);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.Add(job);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var lease = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id);
            Assert.NotNull(lease);
            var before = DateTimeOffset.UtcNow;
            var busy = MarketplaceSyncExecutionLock.ContentionResult(MarketplaceJobTypes.WebhookIngest, "{}", "webhook", sameTypeRunning: false);
            Assert.True(await leases.CompleteAsync(job.Id, lease.LeaseToken, busy, CancellationToken.None));
            var after = DateTimeOffset.UtcNow;

            await using var verification = fixture.CreateContext();
            var stored = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            Assert.Equal(JobStatus.RetryScheduled, stored.Status);
            Assert.Equal(0, stored.AttemptCount);
            // One second asked, spread over 1-4 s: never the old 30 s, never sooner than asked.
            Assert.InRange(stored.AvailableAt, before.AddSeconds(1), after.AddSeconds(4));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task RetentionRemovesGuardsThatGuardNothingAndRetiredRows()
    {
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-100);
        var tenant = NewTenant("bg-retention");
        IntegrationJob Guard(string jobType, string dedup, JobStatus status, int attempts = 1, string? error = null)
        {
            var job = NewJob(tenant.Id, jobType);
            job.JobDedupKey = dedup;
            job.Status = status;
            job.AttemptCount = attempts;
            job.LastErrorCode = error;
            job.CreatedAt = old;
            job.CompletedAt = old;
            return job;
        }
        var versionedDispatch = Guard(MarketplaceJobTypes.StockProjectionDispatch, $"stock-projection:{Guid.NewGuid():N}:{Guid.NewGuid():N}:v7", JobStatus.Succeeded);
        var versionedPush = Guard(MarketplaceJobTypes.PriceInventorySync, $"price-inventory:{Guid.NewGuid():N}:revision:ABC", JobStatus.Succeeded);
        // L16-3: every other key of a price/stock job names something that never comes back (a price version, a polled job, one
        // click, one run's batch); a key of an unknown shape is kept.
        IntegrationJob[] otherVersioned =
        [
            Guard(MarketplaceJobTypes.StockProjectionDispatch, StockProjectionOutboxPolicy.PriceChangeDedupKey(Guid.NewGuid(), Guid.NewGuid(), 3), JobStatus.Succeeded),
            Guard(MarketplaceJobTypes.StockProjectionDispatch, StockProjectionOutboxPolicy.PriceChangeDedupKey(Guid.NewGuid(), Guid.NewGuid(), 3, 9), JobStatus.Succeeded),
            Guard(MarketplaceJobTypes.StockProjectionDispatch, StockProjectionOutboxPolicy.SupersededDedupKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), JobStatus.Succeeded),
            Guard(MarketplaceJobTypes.PriceInventorySync, StockResendPolicy.DedupKey($"{Guid.NewGuid():N}", Guid.NewGuid()), JobStatus.Succeeded),
            Guard(MarketplaceJobTypes.PriceInventorySync, StockResendPolicy.DedupKey($"{Guid.NewGuid():N}", Guid.NewGuid(), StockResendKinds.StockAndPrice), JobStatus.Succeeded),
            Guard(MarketplaceJobTypes.PriceInventorySync, FullStockReconcilePolicy.BatchDedupKey(Guid.NewGuid(), 500), JobStatus.Succeeded)
        ];
        var unknownShape = Guard(MarketplaceJobTypes.PriceInventorySync, $"unknown-shape:{Guid.NewGuid():N}", JobStatus.Succeeded);
        var cancelledBeforeRun = Guard(MarketplaceJobTypes.ShipmentAction, $"shipment:{Guid.NewGuid():N}", JobStatus.Cancelled, attempts: 0);
        var blockedBeforeSend = Guard(MarketplaceJobTypes.ShipmentAction, $"shipment:{Guid.NewGuid():N}", JobStatus.Blocked, error: "CONNECTION_INACTIVE");
        var sentShipment = Guard(MarketplaceJobTypes.ShipmentAction, $"shipment:{Guid.NewGuid():N}", JobStatus.Succeeded);
        // Scan 23 Nov 2026: a product update a newer payload superseded guards nothing; a superseded create keeps its guard.
        var supersededUpdate = Guard(MarketplaceJobTypes.ProductUpdate, $"product-update:{Guid.NewGuid():N}:{Guid.NewGuid():N}:old", JobStatus.Blocked, attempts: 3, error: "PRODUCT_UPDATE_SUPERSEDED");
        var supersededCreate = Guard(MarketplaceJobTypes.ProductCreate, $"product-create:{Guid.NewGuid():N}:{Guid.NewGuid():N}:old", JobStatus.Blocked, error: "PRODUCT_PUBLICATION_SUPERSEDED");
        var inboxKey = $"bg-{Guid.NewGuid():N}";
        var usageKey = $"bg-retired:{Guid.NewGuid():N}";
        var settledEffect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "SHIPMENT", IdempotencyKey = $"bg-{Guid.NewGuid():N}", CreatedAt = old, CompletedAt = old, Outcome = "APPLIED" };
        var openEffect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "SHIPMENT", IdempotencyKey = $"bg-{Guid.NewGuid():N}", CreatedAt = old };

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.IntegrationJobs.AddRange(versionedDispatch, versionedPush, cancelledBeforeRun, blockedBeforeSend, sentShipment, supersededUpdate, supersededCreate, unknownShape);
        db.IntegrationJobs.AddRange(otherVersioned);
        db.InboxMessages.Add(new InboxMessage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Source = "TRENDYOL_WEBHOOK", ExternalMessageId = inboxKey, PayloadHash = "h", ReceivedAt = old });
        db.ExternalEffectRecords.AddRange(settledEffect, openEffect);
        await db.SaveChangesAsync();
        // Queue phase 0: the quota usage keeps 30 days (a 3-day-old minute stays, a 31-day-old one goes).
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO integration.rate_limit_usage (\"Key\", \"Minute\", \"Requests\") VALUES ({usageKey}, {now.AddDays(-31)}, 4), ({usageKey}, {now.AddDays(-3)}, 2)");
        db.ChangeTracker.Clear();

        var retention = new JobRetentionService(db, fixture.TimeProvider);
        await retention.PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);
        await retention.PurgeInboxAsync(TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);
        await retention.PurgeRateLimitUsageAsync(maximumBatches: 1_000, CancellationToken.None);
        await retention.PurgeCompletedEffectRecordsAsync(TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);

        var remaining = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync();
        Assert.Equal(new[] { sentShipment.Id, supersededCreate.Id, unknownShape.Id }.Order(), remaining.Order());
        Assert.False(await db.InboxMessages.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));
        Assert.Equal(2, await db.Database.SqlQuery<int>($"SELECT coalesce(sum(\"Requests\"), 0)::int AS \"Value\" FROM integration.rate_limit_usage WHERE \"Key\" = {usageKey}").SingleAsync());
        Assert.Equal([openEffect.Id], await db.ExternalEffectRecords.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync());
        await transaction.RollbackAsync();
    }

    // Q-1/K-1: a failed price/stock write that gave up its key guards nothing and goes after the failed retention;
    // one still holding its key is kept for the guard retention. Review of WA-1: an unseen retired write is recovered
    // from when a later job of the same values (its base key) succeeded; with no replacement, or a failed one, it stays a
    // problem and is kept.
    [PostgreSqlFact]
    public async Task ARetiredPriceStockJobGoesAfterTheFailedRetention()
    {
        var aged = DateTimeOffset.UtcNow.AddDays(-40);
        var tenant = NewTenant("bg-retired-push");
        IntegrationJob Push(string dedup, JobStatus status = JobStatus.Dead, int laterDays = 0)
        {
            var job = NewJob(tenant.Id, MarketplaceJobTypes.PriceInventorySync);
            job.JobDedupKey = dedup;
            job.Status = status;
            job.AttemptCount = job.MaxAttempts;
            job.LastErrorCode = status == JobStatus.Succeeded ? null : "REMOTE_5XX";
            job.CreatedAt = aged.AddDays(laterDays);
            job.CompletedAt = aged.AddDays(laterDays);
            return job;
        }
        IntegrationJob Retired(string dedup)
        {
            var job = Push(dedup);
            job.JobDedupKey = PriceInventoryOutboxPolicy.RetiredDedupKey(dedup, job.Id);
            return job;
        }
        string Key() => $"price-inventory:{Guid.NewGuid():N}:revision:{Guid.NewGuid():N}";
        var holding = Push(Key());
        var (keyA, keyB, keyC) = (Key(), Key(), Key());
        var replacedBySuccess = Retired(keyA);
        var success = Push(keyA, JobStatus.Succeeded, laterDays: 1);
        var notReplaced = Retired(keyB);
        var replacedByFailure = Retired(keyC);
        var failure = Push(keyC, laterDays: 1);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.IntegrationJobs.AddRange(holding, replacedBySuccess, success, notReplaced, replacedByFailure, failure);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(new[] { holding.Id, notReplaced.Id, replacedByFailure.Id, failure.Id }.Order(), (await OpenJobFailures.Query(db, tenant.Id).Select(x => x.Id).ToListAsync()).Order());
        await new JobRetentionService(db, fixture.TimeProvider).PurgeAsync(TimeSpan.FromDays(14), TimeSpan.FromDays(30), TimeSpan.FromDays(90), maximumBatches: 1_000, CancellationToken.None);

        Assert.Equal(new[] { holding.Id, success.Id, notReplaced.Id, replacedByFailure.Id, failure.Id }.Order(), (await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync()).Order());
        await transaction.RollbackAsync();
    }

    // An old list snapshot nothing uses goes with its items; the current one and a fresh one still being built stay.
    [PostgreSqlFact]
    public async Task OldReferenceSnapshotsGoWithTheirItemsWhileTheCurrentAndAFreshOneStay()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-reference");
        var connection = NewConnection(tenant);
        ReferenceSnapshot Snapshot(bool current, DateTimeOffset fetchedAt) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "BRANDS", SourceVersion = "v1", ContentHash = Guid.NewGuid().ToString("N"), FetchedAt = fetchedAt, IsCurrent = current, ItemCount = 3 };
        IEnumerable<ReferenceItem> Items(ReferenceSnapshot snapshot) => Enumerable.Range(1, 3).Select(index => new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, SnapshotId = snapshot.Id, ResourceType = "BRANDS", ExternalId = index.ToString(), Name = $"Marka {index}", NormalizedName = $"MARKA {index}", Path = $"Marka {index}", PayloadHash = "h" });
        var old = Snapshot(current: false, now.AddDays(-3));
        var current = Snapshot(current: true, now.AddDays(-2));
        var staging = Snapshot(current: false, now.AddHours(-1));
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ReferenceSnapshots.AddRange(old, current, staging);
        db.ReferenceItems.AddRange(Items(old).Concat(Items(current)).Concat(Items(staging)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var deleted = await new JobRetentionService(db, fixture.TimeProvider).PurgeStaleReferenceSnapshotsAsync(maximumBatches: 10, CancellationToken.None);

        Assert.Equal(3, deleted);
        Assert.Equal(new[] { current.Id, staging.Id }.Order(), (await db.ReferenceSnapshots.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync()).Order());
        Assert.Equal(6, await db.ReferenceItems.AsNoTracking().CountAsync(x => x.TenantId == tenant.Id));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AnIssueResolvedForStalenessIsNotDeletedInTheSamePass()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-issues");
        var stale = new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = $"bg-stale-{Guid.NewGuid():N}", Code = "X", Summary = "x", Status = IssueStatus.Open, FirstSeenAt = now.AddDays(-60), LastSeenAt = now.AddDays(-40), OccurrenceCount = 1 };
        var oldResolved = new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = $"bg-old-{Guid.NewGuid():N}", Code = "X", Summary = "x", Status = IssueStatus.Resolved, FirstSeenAt = now.AddDays(-60), LastSeenAt = now.AddDays(-40), OccurrenceCount = 1 };
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.OperationalIssues.AddRange(stale, oldResolved);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var issues = new OperationalIssueRetentionService(db, fixture.TimeProvider);
        await issues.ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        await issues.DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);

        var kept = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal(stale.Id, kept.Id);
        Assert.Equal(IssueStatus.Resolved, kept.Status);
        Assert.NotNull(kept.ResolvedAt);
        await transaction.RollbackAsync();
    }

    // The own-id warning is what the panel knows of an E-Faturam connection: forgotten, "not found" would be proof again.
    [PostgreSqlTheory]
    [InlineData(IssueStatus.Open)]
    [InlineData(IssueStatus.Resolved)]
    public async Task TheProvidersOwnIdWarningIsNeitherClosedNorDeletedByAge(IssueStatus status)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-own-ids");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(Guid.CreateVersion7()),
            Code = InvoiceProviderIdentityPolicy.UuidMismatchIssueCode,
            Summary = "x",
            Status = status,
            FirstSeenAt = now.AddDays(-400),
            LastSeenAt = now.AddDays(-400),
            OccurrenceCount = 1
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var issues = new OperationalIssueRetentionService(db, fixture.TimeProvider);
        await issues.ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        await issues.DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
        Assert.Equal(status, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Status);
        await transaction.RollbackAsync();
    }

    // Owner, 24 and 25 Dec 2026: work that waits for him (two invoice jobs, an unmatched product, an empty Web Color, an order not taken
    // from the stock) stays open however old it is; one he closed is deleted as any other.
    [PostgreSqlTheory]
    [InlineData("INVOICE_ADJUSTMENT_REQUIRED")]
    [InlineData("INVOICE_RETURN_DOCUMENT_REQUIRED")]
    [InlineData("PRODUCT_MAPPING_UNMATCHED")]
    [InlineData("PRODUCT_WEBCOLOR_MAPPING_REQUIRED")]
    [InlineData("PRODUCT_WEBCOLOR_VALUE_UNMAPPED")]
    [InlineData("STOCK_ORDER_CONSUMPTION_BLOCKED")]
    public async Task WorkThatWaitsForTheOwnerIsNotClosedByAge(string code)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-owner-work");
        OperationalIssue Issue(IssueStatus status) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = $"bg-owner-{Guid.NewGuid():N}", Code = code, Summary = "x", Status = status, FirstSeenAt = now.AddDays(-60), LastSeenAt = now.AddDays(-40), OccurrenceCount = 1 };
        var waiting = Issue(IssueStatus.Open);
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.OperationalIssues.AddRange(waiting, Issue(IssueStatus.Resolved));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var issues = new OperationalIssueRetentionService(db, fixture.TimeProvider);
        await issues.ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        await issues.DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
        var kept = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal((waiting.Id, IssueStatus.Open), (kept.Id, kept.Status));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task TheSweepRevivesAVerificationBlockedByThePassiveConnectionAndSettlesAClosedReturnDecision()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-sweep");
        var connection = NewConnection(tenant);
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "bg-order",
            OrderNumber = "bg-order",
            Currency = "TRY",
            GrossAmount = 100m,
            NetAmount = 100m,
            OrderedAt = now.AddDays(-1),
            LastRemoteModifiedAt = now.AddDays(-1),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "bg-claim", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = now, CreatedAt = now, UpdatedAt = now };
        // Blocked once while the connection was passive; the connection is active again.
        var blockedEffect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "SHIPMENT", IdempotencyKey = $"bg-{Guid.NewGuid():N}", CreatedAt = now.AddMinutes(-20), ConnectionId = connection.Id, Action = "PICKING", TargetId = Guid.CreateVersion7() };
        var blockedJob = ExternalEffectReconcilePolicy.NewJob(blockedEffect, now.AddMinutes(-19), now.AddMinutes(-19));
        blockedJob.Status = JobStatus.Blocked;
        blockedJob.AttemptCount = 1;
        blockedJob.LastErrorCode = "CONNECTION_INACTIVE";
        blockedJob.CompletedAt = now.AddMinutes(-19);
        // Every verification ended without an answer: the record closes and its decision is settled.
        var returnEffect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = "RETURN", IdempotencyKey = $"bg-{Guid.NewGuid():N}", CreatedAt = now.AddHours(-2), ConnectionId = connection.Id, Action = "RETURN_APPROVE", TargetId = claim.Id };
        var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, Action = "APPROVE", IdempotencyKey = returnEffect.IdempotencyKey, Status = "SUBMITTING", ActorUserId = Guid.CreateVersion7(), CreatedAt = now.AddHours(-2) };
        var deadJobs = ExternalEffectSweep.VerificationKeys(returnEffect.Id).Select(key =>
        {
            var job = ExternalEffectReconcilePolicy.NewJob(returnEffect, now.AddHours(-2), now.AddHours(-2));
            job.JobDedupKey = key;
            job.EffectIdempotencyKey = key;
            job.Status = JobStatus.Dead;
            job.AttemptCount = job.MaxAttempts;
            job.CompletedAt = now.AddHours(-1);
            return job;
        }).ToList();

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        db.ReturnClaims.Add(claim);
        db.ReturnDecisions.Add(decision);
        db.ExternalEffectRecords.AddRange(blockedEffect, returnEffect);
        db.IntegrationJobs.Add(blockedJob);
        db.IntegrationJobs.AddRange(deadJobs);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new ExternalEffectSweep(db, fixture.TimeProvider).SweepAsync(CancellationToken.None);

        var revived = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == blockedJob.Id);
        Assert.Equal(JobStatus.Pending, revived.Status);
        // K2: the job screens hear that the verification runs again.
        Assert.Equal(1, await db.IntegrationOutboxEvents.AsNoTracking().CountAsync(x => x.ResourceType == "jobs" && x.AggregateId == blockedJob.Id));
        Assert.Equal(1, await db.IntegrationJobs.AsNoTracking().CountAsync(x => x.TenantId == tenant.Id && x.JobDedupKey.StartsWith(ExternalEffectReconcilePolicy.JobDedupKey(blockedEffect.Id))));
        Assert.Null((await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == blockedEffect.Id)).CompletedAt);
        var closed = await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.Id == returnEffect.Id);
        Assert.Equal("UNRESOLVED", closed.Outcome);
        var settled = await db.ReturnDecisions.AsNoTracking().SingleAsync(x => x.Id == decision.Id);
        Assert.Equal("FAILED", settled.Status);
        Assert.Equal("EXTERNAL_EFFECT_UNRESOLVED", settled.ErrorCode);
        Assert.NotNull(settled.CompletedAt);
        await transaction.RollbackAsync();
    }

    // KUYRUK-2: a shipment action that wrote its record and still waits (for its quota) is not verified behind its back;
    // once the job has ended, the record gets its verification job.
    [PostgreSqlFact]
    public async Task TheSweepLeavesARecordAloneWhileItsOwnJobIsStillRunning()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-owner");
        var connection = NewConnection(tenant);
        var key = $"bg-{Guid.NewGuid():N}";
        var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = MarketplaceJobTypes.ShipmentAction, IdempotencyKey = key, CreatedAt = now.AddMinutes(-5), ConnectionId = connection.Id, Action = "PICKING", TargetId = Guid.CreateVersion7() };
        var owner = NewJob(tenant.Id, MarketplaceJobTypes.ShipmentAction);
        owner.ConnectionId = connection.Id;
        owner.EffectIdempotencyKey = key;
        owner.Status = JobStatus.Leased;
        owner.AttemptCount = 1;

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ExternalEffectRecords.Add(effect);
        db.IntegrationJobs.Add(owner);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new ExternalEffectSweep(db, fixture.TimeProvider).SweepAsync(CancellationToken.None);
        var verificationKey = ExternalEffectReconcilePolicy.JobDedupKey(effect.Id);
        Assert.False(await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.JobDedupKey.StartsWith(verificationKey)));

        await db.IntegrationJobs.Where(x => x.Id == owner.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Status, JobStatus.ManualReview).SetProperty(x => x.CompletedAt, now));
        await new ExternalEffectSweep(db, fixture.TimeProvider).SweepAsync(CancellationToken.None);
        Assert.True(await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.JobDedupKey == verificationKey));
        await transaction.RollbackAsync();
    }

    // KUYRUK-2: an open record is verified two minutes after its request was answered (SentAt), not after it was created
    // (before a quota wait); a record without SentAt keeps the old measure.
    [PostgreSqlFact]
    public async Task TheSweepWaitsFromTheSendNotFromTheRecordsCreation()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant("bg-sent-at");
        var connection = NewConnection(tenant);
        ExternalEffectRecord Record(DateTimeOffset? sentAt) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, EffectType = MarketplaceJobTypes.ShipmentAction, IdempotencyKey = $"bg-{Guid.NewGuid():N}", CreatedAt = now.AddMinutes(-10), SentAt = sentAt, ConnectionId = connection.Id, Action = "PICKING", TargetId = Guid.CreateVersion7() };
        var justSent = Record(now.AddSeconds(-30));
        var sentLongAgo = Record(now.AddMinutes(-5));
        var neverMarked = Record(null);

        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ExternalEffectRecords.AddRange(justSent, sentLongAgo, neverMarked);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await new ExternalEffectSweep(db, fixture.TimeProvider).SweepAsync(CancellationToken.None);
        async Task<bool> Verified(ExternalEffectRecord effect)
        {
            var key = ExternalEffectReconcilePolicy.JobDedupKey(effect.Id);
            return await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.JobDedupKey == key);
        }
        Assert.False(await Verified(justSent));
        Assert.True(await Verified(sentLongAgo));
        Assert.True(await Verified(neverMarked));
        await transaction.RollbackAsync();
    }

    // KUYRUK-2: an unclear answer leaves the record open with the moment of the answer stored, even when the caller does
    // not save afterwards; an accepted one completes it with the same moment.
    [PostgreSqlFact]
    public async Task TheEffectGuardStoresWhenAWriteWasAnswered()
    {
        var tenant = NewTenant("bg-guard-sent");
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        var guard = new ExternalEffectGuard(db, fixture.TimeProvider);
        var unclear = guard.New(tenant.Id, MarketplaceJobTypes.ShipmentAction, $"bg-{Guid.NewGuid():N}");
        var accepted = guard.New(tenant.Id, MarketplaceJobTypes.ShipmentAction, $"bg-{Guid.NewGuid():N}");

        var timedOut = await guard.SendAsync(unclear, () => Task.FromResult(AdapterResult<string>.Failure(new AdapterError(AdapterErrorClass.TransientNetwork, "REMOTE_TIMEOUT", "x", null, null, null))), CancellationToken.None);
        var ok = await guard.SendAsync(accepted, () => Task.FromResult(AdapterResult<string>.Success("ok")), CancellationToken.None);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(ExternalEffectSendOutcome.Uncertain, timedOut.Outcome);
        Assert.True(ok.Accepted);
        var stored = await db.ExternalEffectRecords.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
        Assert.NotNull(stored[unclear.Id].SentAt);
        Assert.Null(stored[unclear.Id].CompletedAt);
        Assert.NotNull(stored[accepted.Id].SentAt);
        Assert.Equal(stored[accepted.Id].SentAt, stored[accepted.Id].CompletedAt);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AnIncrementalReadWaitingForTheFirstImportKeepsItsAttempts()
    {
        var tenant = NewTenant("bg-bootstrap");
        var connection = NewConnection(tenant);
        var bootstrap = NewJob(tenant.Id, MarketplaceJobTypes.OrderRecoverySync);
        bootstrap.ConnectionId = connection.Id;
        bootstrap.JobDedupKey = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:orders";
        bootstrap.AvailableAt = DateTimeOffset.UtcNow.AddHours(1);
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.PlatformConnections.Add(connection);
            setup.IntegrationJobs.Add(bootstrap);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderSync, "{}", "bg-bootstrap", CancellationToken.None);

            Assert.Equal(JobCompletionKind.Retry, result.Kind);
            Assert.Equal("INITIAL_SYNC_PENDING", result.ErrorCode);
            Assert.True(result.RefundAttempt);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // A marketplace still processing an accepted batch is not a failed try: the checks keep their attempt rows but
    // give the attempt back, run again when the processor asked, and real failures still use up the budget.
    [PostgreSqlFact]
    public async Task WaitingChecksKeepTheirRowsButDoNotUseUpTheAttempts()
    {
        var tenant = NewTenant("bg-wait");
        var job = NewJob(tenant.Id, "TEST_WAITING_CHECK");
        job.MaxAttempts = 2;
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.Add(job);
            await setup.SaveChangesAsync();
        }

        try
        {
            async Task RunAsync(JobExecutionResult result)
            {
                await using var db = fixture.CreateContext();
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
                var lease = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id);
                Assert.NotNull(lease);
                Assert.True(await leases.CompleteAsync(job.Id, lease.LeaseToken, result, CancellationToken.None));
            }

            for (var check = 0; check < 3; check++)
                await RunAsync(JobExecutionResult.Retry("PRODUCT_BATCH_PENDING", "N11 ürün açma görevi işleniyor.", TimeSpan.FromSeconds(15), "task-1"));

            await using (var afterChecks = fixture.CreateContext())
            {
                var stored = await afterChecks.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
                Assert.Equal(JobStatus.RetryScheduled, stored.Status);
                Assert.Equal(3, stored.AttemptCount);
                Assert.Equal(3, stored.WaitingChecks);
                Assert.Equal(5, stored.MaxAttempts);
                // The processor's 15 seconds, not the failure backoff that grew to minutes after the third check.
                Assert.True(stored.AvailableAt - DateTimeOffset.UtcNow < TimeSpan.FromSeconds(30));
                var rows = await afterChecks.JobAttempts.AsNoTracking().Where(x => x.JobId == job.Id).ToListAsync();
                Assert.Equal(3, rows.Count);
                Assert.All(rows, row => Assert.Equal("PRODUCT_BATCH_PENDING", row.ErrorCode));
            }

            await RunAsync(JobExecutionResult.Retry("REMOTE_TIMEOUT", "Zaman aşımı."));
            await RunAsync(JobExecutionResult.Retry("REMOTE_TIMEOUT", "Zaman aşımı."));

            await using var verification = fixture.CreateContext();
            var final = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            // Two real failures use up the job's own budget of two.
            Assert.Equal(JobStatus.Dead, final.Status);
            Assert.Equal(5, final.AttemptCount);
            Assert.Equal(2, final.MaxAttempts - final.WaitingChecks);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Q-4 (29 Oct): a two-day-old dead job retried by hand gets one attempt. A busy lock right after the retry, and a
    // waiting check after that, keep it; the retry's attempt is still there for the run itself.
    [PostgreSqlFact]
    public async Task AManuallyRetriedOldJobIsNotKilledByAWaitOrACheck()
    {
        var tenant = NewTenant("bg-manual-retry");
        var job = NewJob(tenant.Id, MarketplaceJobTypes.WebhookIngest);
        job.CreatedAt = DateTimeOffset.UtcNow.AddDays(-2);
        job.Status = JobStatus.Dead;
        job.AttemptCount = 3;
        job.MaxAttempts = 3;
        job.CompletedAt = DateTimeOffset.UtcNow.AddDays(-1);
        job.LastErrorCode = "REMOTE_TIMEOUT";
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.Add(job);
            await setup.SaveChangesAsync();
        }

        try
        {
            await using (var db = fixture.CreateContext())
                Assert.True((await new JobOperationsService(db, fixture.TimeProvider).RetryAsync(tenant.Id, job.Id, CancellationToken.None)).Succeeded);

            var busy = MarketplaceSyncExecutionLock.ContentionResult(MarketplaceJobTypes.WebhookIngest, "{}", "webhook", sameTypeRunning: false);
            var waiting = JobExecutionResult.Retry("PRODUCT_BATCH_PENDING", "sürüyor", TimeSpan.FromSeconds(15));
            foreach (var result in new[] { busy, waiting })
            {
                await using var db = fixture.CreateContext();
                var leases = JobLeases.For(db, fixture.TokenHasher, fixture.TimeProvider);
                await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
                var lease = await leases.TryLeaseAsync(TimeSpan.FromMinutes(2), null, null, CancellationToken.None, onlyJobId: job.Id);
                Assert.NotNull(lease);
                Assert.True(await leases.CompleteAsync(job.Id, lease.LeaseToken, result, CancellationToken.None));
            }

            await using var verification = fixture.CreateContext();
            var stored = await verification.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id);
            Assert.Equal(JobStatus.RetryScheduled, stored.Status);
            Assert.NotNull(stored.RetriedAt);
            // The deferral gave its attempt back and the check raised the limit: one attempt is still left.
            Assert.Equal(4, stored.AttemptCount);
            Assert.Equal(5, stored.MaxAttempts);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // A retry of a Shopify create only publishes when an earlier attempt of that job proves the product was written: the
    // publish codes, or the old ambiguous outcome that carried the adapter's SHOPIFY_PRODUCT_CREATED_BUT_PUBLISH_FAILED.
    [PostgreSqlFact]
    public async Task OnlyAnAttemptThatProvesTheShopifyProductWasWrittenAllowsAPublishOnlyResend()
    {
        var tenant = NewTenant("bg-publish-only");
        var legacy = NewJob(tenant.Id, MarketplaceJobTypes.ProductCreate);
        var unproven = NewJob(tenant.Id, MarketplaceJobTypes.ProductCreate);
        var refused = NewJob(tenant.Id, MarketplaceJobTypes.ProductCreate);
        var fresh = NewJob(tenant.Id, MarketplaceJobTypes.ProductCreate);
        JobAttempt Attempt(IntegrationJob job, string code, string summary) => new() { Id = Guid.NewGuid(), TenantId = tenant.Id, JobId = job.Id, AttemptNumber = 1, StartedAt = DateTimeOffset.UtcNow.AddDays(-4), CompletedAt = DateTimeOffset.UtcNow.AddDays(-4), Succeeded = false, ErrorCode = code, ErrorSummary = summary };
        await using (var setup = fixture.CreateContext())
        {
            setup.Tenants.Add(tenant);
            setup.IntegrationJobs.AddRange(legacy, unproven, refused, fresh);
            await setup.SaveChangesAsync();
            setup.JobAttempts.AddRange(
                Attempt(legacy, "EXTERNAL_EFFECT_AMBIGUOUS", "Create çağrısının uzak tarafta uygulanıp uygulanmadığı kesinleştirilemedi. Pazaryeri yanıtı: SHOPIFY_PRODUCT_CREATED_BUT_PUBLISH_FAILED: Shopify ürünü oluşturdu ancak Online Store yayını doğrulanamadı."),
                Attempt(unproven, "EXTERNAL_EFFECT_AMBIGUOUS", "Create çağrısının uzak tarafta uygulanıp uygulanmadığı kesinleştirilemedi."),
                Attempt(refused, MarketplaceHub.Infrastructure.Adapters.Shopify.ShopifyHttpClient.PublishFailedCode, "Yayına alınamadı: ..."));
            await setup.SaveChangesAsync();
        }

        try
        {
            await using var db = fixture.CreateContext();
            Assert.True(await ShopifyPublishOnlyFailure.EarlierAttemptWroteProductAsync(db, tenant.Id, legacy.Id, CancellationToken.None));
            Assert.True(await ShopifyPublishOnlyFailure.EarlierAttemptWroteProductAsync(db, tenant.Id, refused.Id, CancellationToken.None));
            Assert.False(await ShopifyPublishOnlyFailure.EarlierAttemptWroteProductAsync(db, tenant.Id, unproven.Id, CancellationToken.None));
            Assert.False(await ShopifyPublishOnlyFailure.EarlierAttemptWroteProductAsync(db, tenant.Id, fresh.Id, CancellationToken.None));
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var cleanup = fixture.CreateContext();
        await cleanup.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.SyncCursors.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await cleanup.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    // Tenant codes are varchar(64): a short prefix and a 32-character suffix.
    private static Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private static PlatformConnection NewConnection(Tenant tenant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = "TRENDYOL",
        Environment = "PRODUCTION",
        DisplayName = "Arka plan testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}"
    };

    private static IntegrationJob NewJob(Guid tenantId, string jobType)
    {
        var now = DateTimeOffset.UtcNow;
        var suffix = Guid.NewGuid().ToString("N");
        return new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            JobType = jobType,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "bg-payload-hash",
            JobDedupKey = $"bg-{suffix}",
            EffectIdempotencyKey = $"bg-{suffix}",
            Priority = 1,
            Status = JobStatus.Pending,
            AvailableAt = now.AddMinutes(-1),
            MaxAttempts = 3,
            CorrelationId = $"bg-{suffix}",
            CreatedAt = now,
            Version = 1
        }.Stamped();
    }
}
