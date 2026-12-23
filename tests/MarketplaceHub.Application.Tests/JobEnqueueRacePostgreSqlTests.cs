using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Two workers that want the same job at the same time, a scheduler pass that finds a policy failed by an earlier pass, and
// the common-label request that goes through. The races are laid out step by step (both look, then both save), not timed.
[Collection("postgres-integration")]
public sealed class JobEnqueueRacePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData(JobDedupPolicy.ReuseAnyWithKey)]
    [InlineData(JobDedupPolicy.ReuseHeldElseRetire)]
    [InlineData(JobDedupPolicy.ReuseOpenElseRetire)]
    public async Task OfTwoWorkersThatBothFoundTheKeyFreeOneJobStays_AndTheOtherFindsItNextTime(JobDedupPolicy policy)
    {
        var tenant = await SeedTenantAsync();
        try
        {
            await using var one = fixture.CreateContext();
            await using var two = fixture.CreateContext();
            var first = await JobEnqueuer.EnqueueAsync(one, Request(tenant.Id), policy, CancellationToken.None);
            var second = await JobEnqueuer.EnqueueAsync(two, Request(tenant.Id), policy, CancellationToken.None);
            Assert.True(first.Created && second.Created);

            await one.SaveChangesAsync();
            var lost = await Assert.ThrowsAsync<DbUpdateException>(() => two.SaveChangesAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(lost.InnerException).SqlState);

            Assert.Equal((first.JobId, false), await NextTimeAsync(tenant.Id, policy));
            Assert.Equal(first.JobId, Assert.Single(await JobsAsync(tenant.Id)).Id);
        }
        finally { await DeleteTenantAsync(tenant.Id); }
    }

    // The key is held by a job that died. Both workers retire it for a job of their own: it is retired once, for one job.
    [PostgreSqlTheory]
    [InlineData(JobDedupPolicy.ReuseHeldElseRetire)]
    [InlineData(JobDedupPolicy.ReuseOpenElseRetire)]
    public async Task ADeadJobIsReplacedOnceWhenTwoWorkersRetireItTogether(JobDedupPolicy policy)
    {
        var tenant = await SeedTenantAsync();
        try
        {
            Guid deadId;
            await using (var db = fixture.CreateContext())
            {
                var dead = JobEnqueuer.Add(db, Request(tenant.Id));
                dead.Status = JobStatus.Dead;
                await db.SaveChangesAsync();
                deadId = dead.Id;
            }
            await using var one = fixture.CreateContext();
            await using var two = fixture.CreateContext();
            var first = await JobEnqueuer.EnqueueAsync(one, Request(tenant.Id), policy, CancellationToken.None);
            var second = await JobEnqueuer.EnqueueAsync(two, Request(tenant.Id), policy, CancellationToken.None);
            Assert.True(first.Created && second.Created);

            await one.SaveChangesAsync();
            await Assert.ThrowsAnyAsync<DbUpdateException>(() => two.SaveChangesAsync());

            Assert.Equal((first.JobId, false), await NextTimeAsync(tenant.Id, policy));
            var jobs = await JobsAsync(tenant.Id);
            Assert.Equal(2, jobs.Count);
            Assert.Equal(("race", JobStatus.Pending), (jobs[first.JobId].JobDedupKey, jobs[first.JobId].Status));
            Assert.Equal(($"race:retired:{deadId:N}", JobStatus.Dead, 2L), (jobs[deadId].JobDedupKey, jobs[deadId].Status, jobs[deadId].Version));
        }
        finally { await DeleteTenantAsync(tenant.Id); }
    }

    // Two stores are due for a retest and another worker queues one of them between the pass's look and its save: that row alone
    // is left out.
    [PostgreSqlFact]
    public async Task ASchedulerPassThatLosesOneKeyStillSavesItsOtherJobs()
    {
        var rival = new RivalJob();
        await InSchedulerWorldAsync(rival, async (db, scheduler, now, contested, other) =>
        {
            foreach (var connection in new[] { contested, other })
                db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = connection.TenantId, ConnectionId = connection.Id, CredentialType = "API_KEY", MaskedHint = "***", CreatedAt = now, Version = 1, ProtectedPayload = "unread" });
            await db.SaveChangesAsync();
            await db.PlatformConnections.Where(x => x.Id == contested.Id || x.Id == other.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastErrorCode, "TEST_FAULT").SetProperty(x => x.LastTestedAt, now.AddHours(-1)));
            db.ChangeTracker.Clear();

            rival.ConnectionId = contested.Id;
            await scheduler.RetestFailedOperationalConnectionsAsync(now, CancellationToken.None);

            Assert.NotNull(rival.JobId);
            var jobs = await JobsOfAsync(db, MarketplaceJobTypes.ConnectionTest, contested, other);
            Assert.Equal(rival.JobId, Assert.Single(jobs, x => x.ConnectionId == contested.Id).Id);
            Assert.Single(jobs, x => x.ConnectionId == other.Id);
        });
    }

    // A policy whose rows fail the pass is skipped and stays due: once the fault is gone the next pass queues it, and only it.
    [PostgreSqlFact]
    public async Task APolicyThatFailedOnePassIsQueuedByTheNext()
    {
        var fault = new FailingReferenceRead();
        await InSchedulerWorldAsync(fault, async (db, scheduler, _, broken, healthy) =>
        {
            async Task<List<IntegrationJob>> PassAsync()
            {
                await scheduler.EnqueueDueAsync(CancellationToken.None);
                db.ChangeTracker.Clear();
                return await JobsOfAsync(db, MarketplaceJobTypes.ReferenceSync, broken, healthy);
            }

            fault.ConnectionId = broken.Id;
            var queued = await PassAsync();
            Assert.True(fault.Thrown > 0);
            Assert.Equal(healthy.Id, Assert.Single(queued).ConnectionId);
            Assert.Null((await db.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.ConnectionId == broken.Id && x.ResourceType == "REFERENCE_DATA")).LastScheduledAt);

            fault.ConnectionId = null;
            var jobs = await PassAsync();
            Assert.Single(jobs, x => x.ConnectionId == broken.Id);
            Assert.Single(jobs, x => x.ConnectionId == healthy.Id);
        });
    }

    [PostgreSqlFact]
    public async Task ACommonLabelRequestQueuesOneJobWithItsAttempt_AndARepeatedClickGetsTheSameJob()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = await SeedTenantAsync();
        var connection = Connection(tenant.Id, """{"ExternalWritesEnabled":true}""");
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"LR{Guid.NewGuid():N}"[..14], OrderNumber = $"LR{Guid.NewGuid():N}"[..14], Currency = "TRY", OrderedAt = now, LastRemoteModifiedAt = now, CustomerSnapshotJson = """{"micro":false}""", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"P{Guid.NewGuid():N}"[..12], RawStatus = "Picking", Status = ShipmentPackageStatus.Processing, StatusOccurredAt = now, CargoProviderExternalId = "ARASMP", CargoTrackingNumber = "7330000000001", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.PlatformConnections.Add(connection);
            seed.ConnectionSyncPolicies.Add(Policy(connection, MarketplaceExternalWritePolicies.Shipment));
            seed.Orders.Add(order);
            seed.ShipmentPackages.Add(package);
            await seed.SaveChangesAsync();
        }

        async Task<Guid> RequestAsync(string key)
        {
            await using var db = fixture.CreateContext();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
            var sales = new MarketplaceSalesService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), configuration, null!, null!, null!, null!, TimeProvider.System);
            var result = await sales.EnqueueCommonLabelAsync(tenant.Id, package.Id, package.Version, 2, 1.5m, key, "label-request", CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
            return result.Value;
        }

        var key = $"label-{Guid.NewGuid():N}";
        var jobId = await RequestAsync(key);
        Assert.Equal(jobId, await RequestAsync($" {key} "));

        var job = Assert.Single(await JobsAsync(tenant.Id));
        Assert.Equal((jobId, MarketplaceJobTypes.CommonLabel, (Guid?)connection.Id, JobStatus.Pending, key), (job.Id, job.JobType, job.ConnectionId, job.Status, job.EffectIdempotencyKey));
        using (var payload = System.Text.Json.JsonDocument.Parse(job.PayloadJson))
        {
            var values = payload.RootElement.EnumerateObject().ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
            Assert.Equal((jobId, package.Id, 2, 1.5m), (values["JobId"].GetGuid(), values["PackageId"].GetGuid(), values["BoxQuantity"].GetInt32(), values["VolumetricHeight"].GetDecimal()));
        }
        await using (var check = fixture.CreateContext())
        {
            var attempt = Assert.Single(await check.ShipmentDocumentAttempts.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync());
            Assert.Equal((package.Id, key, "PENDING"), (attempt.PackageId, attempt.IdempotencyKey, attempt.Status));
        }

        // Asked again on purpose (a new key): a second label job.
        Assert.NotEqual(jobId, await RequestAsync($"label-{Guid.NewGuid():N}"));
        Assert.Equal(2, (await JobsAsync(tenant.Id)).Count);
    }

    private static IntegrationJobRequest Request(Guid tenantId) => new(tenantId, null, "TEST_RACE", "{}", "race", "corr", DateTimeOffset.UtcNow);

    private async Task<(Guid JobId, bool Created)> NextTimeAsync(Guid tenantId, JobDedupPolicy policy)
    {
        await using var db = fixture.CreateContext();
        var again = await JobEnqueuer.EnqueueAsync(db, Request(tenantId), policy, CancellationToken.None);
        await db.SaveChangesAsync();
        return (again.JobId, again.Created);
    }

    private async Task<JobRows> JobsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return new(await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync());
    }

    private sealed class JobRows(IEnumerable<IntegrationJob> rows) : List<IntegrationJob>(rows)
    {
        public IntegrationJob this[Guid id] => this.Single(x => x.Id == id);
    }

    private static Task<List<IntegrationJob>> JobsOfAsync(AppDbContext db, string jobType, params PlatformConnection[] connections)
    {
        var ids = connections.Select(x => x.Id).ToArray();
        return db.IntegrationJobs.AsNoTracking().Where(x => x.JobType == jobType && x.ConnectionId != null && ids.Contains(x.ConnectionId.Value)).ToListAsync();
    }

    // Two stores of two tenants (a tenant reads its reference lists one at a time), each with a due daily reference read, in a
    // transaction that is rolled back: the pass covers every tenant of the database.
    private async Task InSchedulerWorldAsync(IInterceptor interceptor, Func<AppDbContext, ScheduledJobProducer, DateTimeOffset, PlatformConnection, PlatformConnection, Task> story)
    {
        var istanbul = TimeSpan.FromHours(3);
        var today = fixture.Now.ToOffset(istanbul);
        var clock = new FixedClock(new DateTimeOffset(today.Year, today.Month, today.Day, 15, 0, 0, istanbul).ToUniversalTime());
        await using var db = fixture.CreateContextWith(interceptor);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var tenants = new[] { NewTenant(), NewTenant() };
        var connections = tenants.Select(tenant => Connection(tenant.Id, "{}")).ToArray();
        db.Tenants.AddRange(tenants);
        db.PlatformConnections.AddRange(connections);
        db.ConnectionSyncPolicies.AddRange(connections.Select(connection => Policy(connection, "REFERENCE_DATA")));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await story(db, new ScheduledJobProducer(db, clock, new ConfigurationBuilder().Build()), clock.GetUtcNow(), connections[0], connections[1]);
        await transaction.RollbackAsync();
    }

    private static ConnectionSyncPolicy Policy(PlatformConnection connection, string resourceType) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        ResourceType = resourceType,
        IntervalSeconds = 86_400,
        OverlapSeconds = 0,
        JitterSeconds = 60,
        Enabled = true,
        Version = 1
    };

    private static PlatformConnection Connection(Guid tenantId, string settings) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = "TRENDYOL",
        Environment = "PRODUCTION",
        DisplayName = "race",
        ExternalStoreId = $"race-{Guid.NewGuid():N}"[..20],
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = settings
    };

    private Tenant NewTenant() => new() { Id = Guid.CreateVersion7(), Code = $"race-{Guid.NewGuid():N}", DisplayName = "race", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private async Task<Tenant> SeedTenantAsync()
    {
        var tenant = NewTenant();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant;
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Queues the same key for one connection right before the pass saves its own job (in the pass's transaction, which the
    // test rolls back).
    private sealed class RivalJob : SaveChangesInterceptor
    {
        public Guid? ConnectionId { get; set; }
        public Guid? JobId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var mine = db.ChangeTracker.Entries<IntegrationJob>().Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity)
                .FirstOrDefault(job => JobId is null && ConnectionId is not null && job.ConnectionId == ConnectionId);
            if (mine is null) return result;
            await using var other = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(db.Database.GetDbConnection()).Options);
            await other.Database.UseTransactionAsync(db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken);
            JobId = JobEnqueuer.Add(other, new IntegrationJobRequest(mine.TenantId, mine.ConnectionId, mine.JobType, mine.PayloadJson, mine.JobDedupKey, "rival", mine.AvailableAt)).Id;
            await other.SaveChangesAsync(cancellationToken);
            return result;
        }
    }

    // Fails the reference list read of one connection before it reaches the database (the transaction stays usable).
    private sealed class FailingReferenceRead : DbCommandInterceptor
    {
        public Guid? ConnectionId { get; set; }
        public int Thrown { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (ConnectionId is { } connectionId && command.CommandText.Contains("reference_snapshots", StringComparison.Ordinal)
                && command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is Guid id && id == connectionId))
            {
                Thrown++;
                throw new InvalidOperationException("Injected failure of one policy's reference read.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
