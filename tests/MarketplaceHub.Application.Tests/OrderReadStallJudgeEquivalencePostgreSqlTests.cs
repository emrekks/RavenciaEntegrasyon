using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// OrderReadStalls.JudgeAsync reads the activation import jobs of all judged connections at once, by their job types as well
// as the key prefix (so the jobs index can serve it), instead of two scans of the jobs table per connection. The judgement
// must not change: this keeps the earlier query (correlated, the prefix alone) as the reference and compares both over a
// mix of job types, statuses, keys, connections and times.
[Collection("postgres-integration")]
public sealed class OrderReadStallJudgeEquivalencePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly string[] Platforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify];
    private static readonly JobStatus[] Statuses = Enum.GetValues<JobStatus>();
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    [PostgreSqlTheory]
    [InlineData(11)]
    [InlineData(23)]
    [InlineData(47)]
    [InlineData(101)]
    public async Task The_judgement_is_the_same_as_the_prefix_only_query_over_a_mix_of_job_types_statuses_keys_and_times(int seed)
    {
        var random = new Random(seed);
        var now = DateTimeOffset.UtcNow;
        var tenant = NewTenant();
        var connections = Platforms.SelectMany(platform => new[] { Connection(tenant, platform), Connection(tenant, platform) }).ToArray();
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.AddRange(connections);
            foreach (var connection in connections)
            {
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 120, OverlapSeconds = 600, Enabled = true, IdleBackoffEnabled = false, EnabledAt = random.Next(3) == 0 ? now.AddMinutes(-random.Next(1, 400)) : null });
                db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = OrderReadStallPolicy.Resource, LastSuccessAt = random.Next(4) == 0 ? null : now.AddMinutes(-random.Next(1, 600)), Version = 1 });
            }
            await db.SaveChangesAsync();
            db.IntegrationJobs.AddRange(Jobs(tenant, connections, random));
            await db.SaveChangesAsync();
        }

        await using var read = fixture.CreateContext();
        foreach (var at in new[] { now, now.AddMinutes(25), now.AddHours(9) })
        {
            var expected = (await Earlier(read, tenant.Id, at)).OrderBy(x => x.ConnectionId).ToList();
            var actual = (await OrderReadStalls.JudgeAsync(read, tenant.Id, at, CancellationToken.None)).OrderBy(x => x.ConnectionId).ToList();
            Assert.Equal(expected, actual);
            // The same through the call without a tenant (the health probe), narrowed to this tenant.
            var everyone = (await OrderReadStalls.JudgeAsync(read, null, at, CancellationToken.None)).Where(x => x.TenantId == tenant.Id).OrderBy(x => x.ConnectionId).ToList();
            Assert.Equal(expected, everyone);
            if (at == now)
            {
                // The mix really exercises both outcomes: some connections wait on an open activation import, some are judged.
                Assert.NotEmpty(actual);
                Assert.True(actual.Count < connections.Length, "No connection was held back by an open activation import job.");
            }
        }
    }

    // The query before the change: the activation import jobs by the key prefix alone, whatever their type.
    private static async Task<List<OrderReadStalls.Judged>> Earlier(AppDbContext db, Guid tenantId, DateTimeOffset now)
    {
        var bootstrapPrefix = MarketplaceJobTypes.ActivationBootstrapPrefix;
        var rows = await (
                from connection in db.PlatformConnections.AsNoTracking()
                join policy in db.ConnectionSyncPolicies.AsNoTracking() on new { connection.TenantId, ConnectionId = connection.Id } equals new { policy.TenantId, policy.ConnectionId }
                join cursor in db.SyncCursors.AsNoTracking().Where(x => x.ResourceType == OrderReadStallPolicy.Resource)
                    on new { connection.TenantId, ConnectionId = connection.Id } equals new { cursor.TenantId, cursor.ConnectionId }
                where connection.TenantId == tenantId
                    && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                    && OrderReadStallPolicy.MarketplacePlatforms.Contains(connection.PlatformCode)
                    && policy.ResourceType == "ORDERS" && policy.Enabled
                    && !db.IntegrationJobs.Any(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id
                        && job.JobDedupKey.StartsWith(bootstrapPrefix) && job.JobDedupKey.EndsWith(":orders")
                        && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
                select new
                {
                    connection.TenantId,
                    ConnectionId = connection.Id,
                    connection.PlatformCode,
                    policy.IntervalSeconds,
                    policy.IdleBackoffEnabled,
                    policy.IdleIntervalSeconds,
                    policy.EnabledAt,
                    ActivatedAt = db.IntegrationJobs
                        .Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobDedupKey.StartsWith(bootstrapPrefix) && job.JobDedupKey.EndsWith(":orders"))
                        .Max(job => (DateTimeOffset?)job.CreatedAt),
                    EndedAt = db.IntegrationJobs
                        .Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobDedupKey.StartsWith(bootstrapPrefix) && job.JobDedupKey.EndsWith(":orders"))
                        .Max(job => job.CompletedAt ?? (DateTimeOffset?)job.CreatedAt),
                    cursor.LastSuccessAt
                })
            .ToListAsync();
        return rows.Select(row =>
        {
            var threshold = OrderReadStallPolicy.Threshold(row.PlatformCode, row.IntervalSeconds, row.IdleBackoffEnabled, row.IdleIntervalSeconds);
            var activeSince = OrderReadStallPolicy.Later(row.ActivatedAt, row.EnabledAt);
            return new OrderReadStalls.Judged(row.TenantId, row.ConnectionId, row.PlatformCode, row.LastSuccessAt,
                (row.LastSuccessAt ?? row.EndedAt) is { } success ? OrderReadStallPolicy.Since(success, activeSince) : activeSince ?? now, threshold,
                OrderReadStallPolicy.IsStalled(row.LastSuccessAt ?? row.EndedAt, activeSince, now, threshold));
        }).ToList();
    }

    // Per connection: activation import jobs of the types the plan queues (every status, prefix key), look-alike keys of the
    // same types, the connection's other jobs of every processor type under ordinary keys, and a neighbour's import jobs.
    private static List<IntegrationJob> Jobs(Tenant tenant, PlatformConnection[] connections, Random random)
    {
        var jobs = new List<IntegrationJob>();
        var counter = 0;
        IntegrationJob Add(PlatformConnection owner, string type, string key, JobStatus status, DateTimeOffset createdAt)
        {
            var id = Guid.CreateVersion7();
            var job = new IntegrationJob
            {
                Id = id,
                TenantId = tenant.Id,
                ConnectionId = owner.Id,
                JobType = type,
                PayloadJson = "{}",
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = key.EndsWith(":orders", StringComparison.Ordinal) ? $"{key[..^":orders".Length]}:{++counter}:orders" : $"{key}:{++counter}",
                EffectIdempotencyKey = $"equivalence:{id:N}",
                Status = status,
                AvailableAt = createdAt,
                CorrelationId = "equivalence",
                CreatedAt = createdAt,
                StartedAt = createdAt.AddSeconds(5),
                CompletedAt = createdAt.AddSeconds(9),
                AttemptCount = 1,
                Version = 1
            }.Stamped();
            if (status is JobStatus.Pending or JobStatus.RetryScheduled or JobStatus.Blocked or JobStatus.ManualReview) { job.StartedAt = null; job.CompletedAt = null; job.AttemptCount = 0; }
            if (status is JobStatus.Leased) { job.CompletedAt = null; job.LeaseExpiresAt = createdAt.AddHours(4); }
            jobs.Add(job);
            return job;
        }

        DateTimeOffset Moment() => DateTimeOffset.UtcNow.AddMinutes(-random.Next(1, 3000));
        foreach (var connection in connections)
        {
            var planTypes = MarketplaceConnectionService.CreateInitialDataSyncPlan(connection.PlatformCode, connection.Id, true).Select(x => x.JobType).ToArray();
            var neighbour = connections.First(x => x.Id != connection.Id && x.PlatformCode == connection.PlatformCode);
            var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}";
            // A connection either has no import (about a third), only finished ones, or an open one among them.
            var scenario = random.Next(3);
            if (scenario > 0)
                for (var i = random.Next(1, 4); i > 0; i--)
                {
                    var status = scenario == 1 ? new[] { JobStatus.Succeeded, JobStatus.Dead, JobStatus.Cancelled }[random.Next(3)] : Statuses[random.Next(Statuses.Length)];
                    Add(connection, planTypes[random.Next(planTypes.Length)], $"{prefix}:{random.Next(1, 9)}:{i}:orders", status, Moment());
                }
            // A list of the import, still open: its orders job alone decides.
            Add(connection, planTypes[^1], $"{prefix}:3:categories", JobStatus.Pending, Moment());
            // Look-alikes that are no import job: another prefix, the prefix not at the start, no colon, another connection's key.
            Add(connection, planTypes[0], $"reactivation-reads:{connection.Id:N}", JobStatus.Pending, Moment());
            Add(connection, planTypes[0], $"x-{prefix}", JobStatus.Leased, Moment());
            Add(connection, planTypes[0], "activation-bootstrap-no-colon", JobStatus.Pending, Moment());
            Add(connection, planTypes[0], $"scheduled:{connection.Id:N}", JobStatus.RetryScheduled, Moment());
            // The same keys under the connection's other (non-import) processor types: not import jobs of the connection.
            foreach (var type in MarketplaceJobTypes.ProcessorJobTypes.Where(x => random.Next(5) == 0))
                Add(connection, type, $"scheduled:{type}:{connection.Id:N}", Statuses[random.Next(Statuses.Length)], Moment());
            // A neighbour's import job (same platform) belongs to the neighbour, not to this connection.
            Add(neighbour, planTypes[random.Next(planTypes.Length)], $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{neighbour.Id:N}:{random.Next(1, 9)}:orders", Statuses[random.Next(Statuses.Length)], Moment());
        }
        return jobs;
    }

    private static Tenant NewTenant()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"stall-judge-{Guid.NewGuid():N}", DisplayName = "stall judge", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static PlatformConnection Connection(Tenant tenant, string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} stall judge",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };
}
