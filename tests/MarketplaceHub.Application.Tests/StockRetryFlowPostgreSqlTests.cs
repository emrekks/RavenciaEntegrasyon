using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Gönderimi (Bekleyenler)" (plan of 2 Dec 2026, §9.3 and §9.5): the short stock reconcile row is the one retry flow;
// the medium and daily rows queue nothing any more, but their saved rows are neither removed nor changed. A connection
// that kept only a retired row on keeps its retry (short || medium || daily) until someone saves the retry row.
[Collection("postgres-integration")]
public sealed class StockRetryFlowPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task OnlyTheRetryRowQueues_ARetiredRowStandsInUntilTheRetryRowIsSaved_AndNoRowChanges()
    {
        var tenant = ScheduledPolicyIsolationTests.NewTenant("stock-retry");
        var allOn = NewConnection(tenant.Id, "all-on");
        var onlyDaily = NewConnection(tenant.Id, "only-daily");
        var savedOff = NewConnection(tenant.Id, "saved-off");
        var fresh = NewConnection(tenant.Id, "fresh");

        await using var db = fixture.CreateStrictContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(allOn, onlyDaily, savedOff, fresh);
        await db.SaveChangesAsync();
        foreach (var connection in new[] { allOn, onlyDaily, savedOff, fresh })
            foreach (var write in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
                db.ConnectionSyncPolicies.Add(Policy(connection, write, true, true, 0));
        db.ConnectionSyncPolicies.AddRange(
            Policy(allOn, "STOCK_RECONCILE_SHORT", true, false, 900), Policy(allOn, "STOCK_RECONCILE_MEDIUM", true, false, 3600), Policy(allOn, "STOCK_RECONCILE_DAILY", true, false, 86_400),
            Policy(onlyDaily, "STOCK_RECONCILE_SHORT", false, false, 900), Policy(onlyDaily, "STOCK_RECONCILE_MEDIUM", false, false, 3600), Policy(onlyDaily, "STOCK_RECONCILE_DAILY", true, false, 86_400),
            // Saved off by someone after the merge (every save of the retry row marks it the user's own).
            Policy(savedOff, "STOCK_RECONCILE_SHORT", false, true, 900), Policy(savedOff, "STOCK_RECONCILE_DAILY", true, false, 86_400));
        await db.SaveChangesAsync();
        var stockRowsBefore = await StockRowsAsync(db, tenant.Id);
        db.ChangeTracker.Clear();

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        await new ScheduledJobProducer(db, new FixedTimeProvider(Now), configuration).EnqueueDueAsync(CancellationToken.None);
        var keys = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.StockReconciliation)
            .Select(x => new { x.ConnectionId, x.JobDedupKey }).ToListAsync();
        var stockRowsAfter = await StockRowsAsync(db, tenant.Id);
        await transaction.RollbackAsync();

        Assert.All(keys, key => Assert.StartsWith("scheduled:stock-reconcile-short:", key.JobDedupKey, StringComparison.Ordinal));
        Assert.Equal(new[] { allOn.Id, onlyDaily.Id, fresh.Id }.Order(), keys.Select(x => x.ConnectionId!.Value).Order());
        // The retired rows are as they were (no default reaches them any more); a new connection gets the retry row only.
        Assert.Equal(stockRowsBefore.Where(row => row.ResourceType != "STOCK_RECONCILE_SHORT").ToList(), stockRowsAfter.Where(row => row.ResourceType != "STOCK_RECONCILE_SHORT").ToList());
        Assert.Equal(5, stockRowsBefore.Count(row => row.ResourceType != "STOCK_RECONCILE_SHORT"));
        Assert.Equal(["STOCK_RECONCILE_SHORT"], stockRowsAfter.Where(row => row.ConnectionId == fresh.Id).Select(row => row.ResourceType));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, false, false)]
    public void TheRetryFlowRuns_WhenItsRowIsOn_OrAnUnsavedRowHasARetiredOneOn(bool retryEnabled, bool retryUserDefined, bool retiredRowOn, bool expected) =>
        Assert.Equal(expected, ScheduledJobProducer.StockRetryEnabled(retryEnabled, retryUserDefined, retiredRowOn));

    [Fact]
    public void NewConnectionsGetOnlyTheRetryRow_AndTheRetiredRowsCannotStart()
    {
        var defaults = ScheduledJobProducer.DefaultPolicies(new ConfigurationBuilder().Build()).Select(x => x.ResourceType).Where(x => x.StartsWith("STOCK_RECONCILE", StringComparison.Ordinal));
        Assert.Equal(["STOCK_RECONCILE_SHORT"], defaults);
        Assert.True(ScheduledJobProducer.IsRetiredStockPolicy("STOCK_RECONCILE_MEDIUM") && ScheduledJobProducer.IsRetiredStockPolicy("STOCK_RECONCILE_DAILY"));
        Assert.False(ScheduledJobProducer.IsRetiredStockPolicy("STOCK_RECONCILE_SHORT"));
    }

    [Fact]
    public void TheBellNamesTheRetryPassAndAFullRoundApart()
    {
        Assert.Equal("Stok ve Fiyat Gönderimi (Bekleyenler)", JobFailureAlertPolicy.JobName(MarketplaceJobTypes.StockReconciliation, "scheduled:stock-reconcile-short:abc"));
        Assert.Equal("Stok ve Fiyat Kontrolü Turu", JobFailureAlertPolicy.JobName(MarketplaceJobTypes.StockReconciliation, FullStockReconcilePolicy.RoundDedupKey(Guid.CreateVersion7())));
        Assert.StartsWith("Mağaza: Stok ve Fiyat Kontrolü Turu işi", JobFailureAlertPolicy.Message(JobFailureAlertPolicy.Kind.Dead, "Mağaza", "Trendyol", MarketplaceJobTypes.StockReconciliation, "x", FullStockReconcilePolicy.RoundDedupKey(Guid.CreateVersion7())), StringComparison.Ordinal);
    }

    private static async Task<List<(Guid ConnectionId, string ResourceType, bool Enabled, bool UserDefined, int IntervalSeconds, long Version)>> StockRowsAsync(AppDbContext db, Guid tenantId) =>
        (await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId && x.ResourceType.StartsWith("STOCK_RECONCILE"))
            .OrderBy(x => x.ConnectionId).ThenBy(x => x.ResourceType)
            .Select(x => new { x.ConnectionId, x.ResourceType, x.Enabled, x.UserDefined, x.IntervalSeconds, x.Version }).ToListAsync())
        .Select(x => (x.ConnectionId, x.ResourceType, x.Enabled, x.UserDefined, x.IntervalSeconds, x.Version)).ToList();

    private static ConnectionSyncPolicy Policy(PlatformConnection connection, string resourceType, bool enabled, bool userDefined, int intervalSeconds) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        ResourceType = resourceType,
        IntervalSeconds = intervalSeconds,
        JitterSeconds = 0,
        Enabled = enabled,
        UserDefined = userDefined,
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
        SettingsJson = "{\"ExternalWritesEnabled\":true}"
    };

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
