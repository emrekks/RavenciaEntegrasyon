using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 31 Dec 2026: the store card said "1 akış gecikti" while the 15-minute stock retry only waited for a stock send whose
// answer Trendyol had not given yet (ScheduledJobProducer queues one job of a lane at a time). Waiting for its turn is not
// late; a failed run, a lane that never frees and a retry nothing holds back still are.
[Collection("postgres-integration")]
public sealed class StockRetryWaitingHealthPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 21, 23, 44, TimeSpan.Zero);

    [PostgreSqlTheory]
    // 900 s interval + 120 s: late from 17 minutes, partly failing from 20, offline from 30.
    [InlineData(19, MarketplaceJobTypes.PriceInventorySync, JobStatus.RetryScheduled, 0, 0, "HEALTHY")]
    [InlineData(25, MarketplaceJobTypes.PriceInventorySync, JobStatus.RetryScheduled, 0, 0, "HEALTHY")]
    [InlineData(25, MarketplaceJobTypes.StockReconciliation, JobStatus.RetryScheduled, 0, 0, "HEALTHY")]
    // Nothing of its lane open: a silent retry is late.
    [InlineData(19, null, JobStatus.Pending, 0, 0, "DELAYED")]
    [InlineData(25, null, JobStatus.Pending, 0, 0, "DEGRADED")]
    [InlineData(19, MarketplaceJobTypes.OrderSync, JobStatus.Leased, 0, 0, "DELAYED")]
    [InlineData(19, MarketplaceJobTypes.PriceInventorySync, JobStatus.Blocked, 0, 0, "DELAYED")]
    // A failure and a lane that never frees are not excused.
    [InlineData(5, MarketplaceJobTypes.PriceInventorySync, JobStatus.RetryScheduled, 1, 0, "DEGRADED")]
    [InlineData(5, MarketplaceJobTypes.PriceInventorySync, JobStatus.RetryScheduled, 0, 1, "DEGRADED")]
    [InlineData(31, MarketplaceJobTypes.PriceInventorySync, JobStatus.RetryScheduled, 0, 0, "OFFLINE")]
    public async Task The_stock_retry_waiting_behind_its_lane_is_not_late(int minutesSinceSuccess, string? openJob, JobStatus status, int failures, int failedLines, string expected)
    {
        var tenantId = Guid.CreateVersion7();
        var connectionId = Guid.CreateVersion7();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"stock-wait-{Guid.NewGuid():N}", DisplayName = "stock-wait", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 });
            seed.PlatformConnections.Add(new PlatformConnection { Id = connectionId, TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "TRENDYOL", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":true}""", Version = 1 });
            // The retry is held while the automatic writes are closed: both are open here.
            foreach (var resource in new[] { "STOCK_RECONCILE_SHORT", MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, "ORDER_RECONCILE_SHORT" })
                seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = resource, IntervalSeconds = 900, JitterSeconds = 0, Enabled = true, Version = 1 });
            foreach (var cursor in new[] { "STOCK_RECONCILIATION", "ORDER_RECONCILE_SHORT" })
                seed.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = cursor, LastSuccessAt = Now.AddMinutes(-minutesSinceSuccess), LastAttemptAt = Now.AddMinutes(-minutesSinceSuccess), ConsecutiveFailureCount = failures, LastFailedCount = failedLines });
            if (openJob is not null)
                seed.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, JobType = openJob, ResourceType = "inventory", OperationType = "test", TriggerType = "scheduled", PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "hash", JobDedupKey = $"open:{Guid.NewGuid():N}", EffectIdempotencyKey = $"open:{Guid.NewGuid():N}", Status = status, AvailableAt = Now, CreatedAt = Now.AddMinutes(-5), CompletedAt = status == JobStatus.Blocked ? Now : null, CorrelationId = "stock-wait", Version = 1 });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var dataProtection = new EphemeralDataProtectionProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var service = new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, new FixedTimeProvider(Now), configuration);
        var result = await service.SyncPoliciesAsync(tenantId, connectionId, CancellationToken.None);
        Assert.True(result.Succeeded);
        Assert.Equal(expected, result.Value!.Single(x => x.ResourceType == "STOCK_RECONCILE_SHORT").HealthStatus);
        // Every other flow keeps its own judgement: the order check of the same age is late whatever the stock lane does.
        if (minutesSinceSuccess == 19) Assert.Equal("DELAYED", result.Value!.Single(x => x.ResourceType == "ORDER_RECONCILE_SHORT").HealthStatus);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
