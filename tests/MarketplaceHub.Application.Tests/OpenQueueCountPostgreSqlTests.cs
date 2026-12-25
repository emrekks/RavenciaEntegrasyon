using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Açık Kuyruk İşi" and "En Eski Açık İş" of the sync policy window count the waiting, running and retried jobs; a blocked
// job is not in the queue, whatever stopped it (ConnectionSyncPolicies.openJobStatuses). So the jobs that gave way to a newer
// one before that ended cancelled (07-3), still BLOCKED, are not counted either.
[Collection("postgres-integration")]
public sealed class OpenQueueCountPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ABlockedJobIsNotCountedAsOpenWhateverStoppedIt()
    {
        var now = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var tenantId = Guid.CreateVersion7();
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "TRENDYOL",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"open-queue-{Guid.NewGuid():N}", DisplayName = "open queue", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.Add(connection);
            seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 300, Enabled = true, Version = 1 });
            foreach (var code in JobLeaseService.SupersededStopCodes) seed.IntegrationJobs.Add(Job(connection, JobStatus.Blocked, now.AddDays(-23), code));
            await seed.SaveChangesAsync();
        }

        Assert.Equal((0, null), await OpenJobsAsync(tenantId, connection.Id, now));

        // A block with another reason and one without a code are not in the queue either; the waiting job is.
        await using (var seed = fixture.CreateContext())
        {
            seed.IntegrationJobs.AddRange(
                Job(connection, JobStatus.Blocked, now.AddDays(-9), "PRODUCT_PUBLICATION_SUPERSEDED"),
                Job(connection, JobStatus.Blocked, now.AddDays(-5), null),
                Job(connection, JobStatus.Pending, now.AddMinutes(-1), null));
            await seed.SaveChangesAsync();
        }
        Assert.Equal((1, now.AddMinutes(-1)), await OpenJobsAsync(tenantId, connection.Id, now));
    }

    // One list says which codes give way: the counters, the bell and the dashboard cell read the one the lease service cancels by.
    [Fact]
    public void EveryRuleReadsTheCodesTheLeaseServiceCancels()
    {
        Assert.Equal(JobLeaseService.SupersededStopCodes.Order(), OpenJobFailures.ReplacedCodes.Order());
        Assert.Empty(JobLeaseService.SupersededStopCodes.Except(DashboardIntegrationMatrix.PolicyBlockCodes));
    }

    private async Task<(int Count, DateTimeOffset? Oldest)> OpenJobsAsync(Guid tenantId, Guid connectionId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var dataProtection = new EphemeralDataProtectionProvider();
        var service = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, new FixedClock(now), new ConfigurationBuilder().Build());
        var result = await service.SyncPoliciesAsync(tenantId, connectionId, CancellationToken.None);
        Assert.True(result.Succeeded);
        var view = Assert.Single(result.Value!);
        return (view.ConnectionBacklogCount, view.ConnectionOldestBacklogAt);
    }

    private static IntegrationJob Job(PlatformConnection connection, JobStatus status, DateTimeOffset createdAt, string? code) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        JobType = MarketplaceJobTypes.ProductUpdate,
        PayloadJson = "{}",
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"open-queue:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"open-queue:{Guid.NewGuid():N}",
        Status = status,
        LastErrorCode = code,
        AvailableAt = createdAt,
        CorrelationId = "open-queue-test",
        CreatedAt = createdAt,
        CompletedAt = status == JobStatus.Blocked ? createdAt : null,
        Version = 1
    }.Stamped();

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
