using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The medium order and return reconciliation is retired (owner decision, 3 Dec 2026): it queues nothing while the short or
// the daily row of the same flow is on, its saved rows are neither removed nor changed, and a new connection gets none. A
// connection that left only the medium row on keeps it, so no connection is left without a reconciliation.
[Collection("postgres-integration")]
public sealed class MediumReconcileRetirementPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task TheMediumRowQueuesOnlyWhereItIsTheOnlyReconciliationLeft_AndItsRowsDoNotChange()
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant("medium-retired");
        var allOn = NewConnection(tenant.Id, "all-on");
        var withDaily = NewConnection(tenant.Id, "with-daily");
        var onlyMedium = NewConnection(tenant.Id, "only-medium");

        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(allOn, withDaily, onlyMedium);
        await db.SaveChangesAsync();
        // Every other default flow is there and off: the defaults pass (which other tenants' connections in the shared
        // database can start) adds nothing that would take the order or return lane first.
        var otherDefaults = ScheduledJobProducer.DefaultPolicies(new ConfigurationBuilder().Build()).Select(x => x.ResourceType)
            .Where(x => !x.StartsWith("ORDER_RECONCILE_", StringComparison.Ordinal) && !x.StartsWith("RETURN_RECONCILE_", StringComparison.Ordinal)).ToList();
        foreach (var connection in new[] { allOn, withDaily, onlyMedium })
            foreach (var resourceType in otherDefaults) db.ConnectionSyncPolicies.Add(Policy(connection, resourceType, false, 180));
        foreach (var flow in new[] { "ORDER", "RETURN" })
        {
            db.ConnectionSyncPolicies.AddRange(
                Policy(allOn, $"{flow}_RECONCILE_SHORT", true, 3600), Policy(allOn, $"{flow}_RECONCILE_MEDIUM", true, 21_600), Policy(allOn, $"{flow}_RECONCILE_DAILY", true, 86_400),
                Policy(withDaily, $"{flow}_RECONCILE_SHORT", false, 3600), Policy(withDaily, $"{flow}_RECONCILE_MEDIUM", true, 21_600), Policy(withDaily, $"{flow}_RECONCILE_DAILY", true, 86_400),
                Policy(onlyMedium, $"{flow}_RECONCILE_SHORT", false, 3600), Policy(onlyMedium, $"{flow}_RECONCILE_MEDIUM", true, 21_600), Policy(onlyMedium, $"{flow}_RECONCILE_DAILY", false, 86_400));
        }
        await db.SaveChangesAsync();
        var rowsBefore = await ReconcileRowsAsync(db, tenant.Id);
        db.ChangeTracker.Clear();

        await new ScheduledJobProducer(db, new FixedTimeProvider(Now), new ConfigurationBuilder().Build()).EnqueueDueAsync(CancellationToken.None);
        var keys = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && (x.JobDedupKey.StartsWith("scheduled:order-reconcile-") || x.JobDedupKey.StartsWith("scheduled:return-reconcile-")))
            .Select(x => x.JobDedupKey).ToListAsync();
        var rowsAfter = await ReconcileRowsAsync(db, tenant.Id);
        await transaction.RollbackAsync();

        // A key is the policy's prefix and the time slot it was queued for.
        var prefixes = keys.Select(key => key[..key.LastIndexOf(':')]).ToList();
        Assert.Equal(new[] { $"scheduled:order-reconcile-medium:{onlyMedium.Id:N}", $"scheduled:return-reconcile-medium:{onlyMedium.Id:N}" },
            prefixes.Where(prefix => prefix.Contains("-reconcile-medium:", StringComparison.Ordinal)).Order().ToArray());
        Assert.Contains($"scheduled:order-reconcile-short:{allOn.Id:N}", prefixes);
        Assert.Contains($"scheduled:return-reconcile-short:{allOn.Id:N}", prefixes);
        // The medium rows stay as they were (the defaults pass may move a short or daily row to its current default; a new
        // connection gets no medium row: NewConnectionsGetNoMediumRow).
        Assert.Equal(rowsBefore.Where(row => row.ResourceType.EndsWith("_MEDIUM", StringComparison.Ordinal)).ToList(), rowsAfter.Where(row => row.ResourceType.EndsWith("_MEDIUM", StringComparison.Ordinal)).ToList());
        Assert.Equal(6, rowsAfter.Count(row => row.ResourceType.EndsWith("_MEDIUM", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void TheMediumRowRunsOnlyWhenShortAndDailyAreOff(bool shortOn, bool dailyOn, bool expected) =>
        Assert.Equal(expected, ScheduledJobProducer.RetiredMediumReconcileRuns(shortOn, dailyOn));

    [Fact]
    public void NewConnectionsGetNoMediumRow()
    {
        var defaults = ScheduledJobProducer.DefaultPolicies(new ConfigurationBuilder().Build()).Select(x => x.ResourceType).ToList();
        Assert.DoesNotContain("ORDER_RECONCILE_MEDIUM", defaults);
        Assert.DoesNotContain("RETURN_RECONCILE_MEDIUM", defaults);
        Assert.Contains("ORDER_RECONCILE_SHORT", defaults);
        Assert.Contains("ORDER_RECONCILE_DAILY", defaults);
        Assert.True(ScheduledJobProducer.IsRetiredMediumReconcilePolicy("ORDER_RECONCILE_MEDIUM") && ScheduledJobProducer.IsRetiredMediumReconcilePolicy("RETURN_RECONCILE_MEDIUM"));
        Assert.False(ScheduledJobProducer.IsRetiredMediumReconcilePolicy("ORDER_RECONCILE_DAILY"));
    }

    private static async Task<List<(Guid ConnectionId, string ResourceType, bool Enabled, bool UserDefined, int IntervalSeconds, long Version)>> ReconcileRowsAsync(AppDbContext db, Guid tenantId) =>
        (await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId && (x.ResourceType.StartsWith("ORDER_RECONCILE_") || x.ResourceType.StartsWith("RETURN_RECONCILE_")))
            .OrderBy(x => x.ConnectionId).ThenBy(x => x.ResourceType)
            .Select(x => new { x.ConnectionId, x.ResourceType, x.Enabled, x.UserDefined, x.IntervalSeconds, x.Version }).ToListAsync())
        .Select(x => (x.ConnectionId, x.ResourceType, x.Enabled, x.UserDefined, x.IntervalSeconds, x.Version)).ToList();

    private static ConnectionSyncPolicy Policy(PlatformConnection connection, string resourceType, bool enabled, int intervalSeconds) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        ResourceType = resourceType,
        IntervalSeconds = intervalSeconds,
        JitterSeconds = 0,
        Enabled = enabled,
        Version = 1
    };

    private static PlatformConnection NewConnection(Guid tenantId, string store) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = "TRENDYOL",
        Environment = "PRODUCTION",
        DisplayName = store,
        ExternalStoreId = $"{store}-{Guid.NewGuid():N}"[..30],
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}"
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
