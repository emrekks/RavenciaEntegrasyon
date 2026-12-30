using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan 5.2 (PlatformBlocks): a marketplace that blocks the server's one address holds every workspace's stores, one account's own
// refusal holds only that store, and nobody holds the installation's own.
[Collection("postgres-integration")]
public sealed class PlatformBlocksPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Blocked = "PAZARAMA_GATEWAY_BLOCKED";
    private const string Group = "orders";
    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);

    // Its own time, years ahead: a wait another test left behind is over by then.
    private readonly PushClock clock = new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddYears(6).ToUnixTimeSeconds()));
    private readonly string jobType = $"BLOCK_{Guid.NewGuid():N}"[..20].ToUpperInvariant();

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondWorkspacesRefusalHoldsTheOthers_NeverTheInstallation_OnlyOnceEnforced(bool enforced)
    {
        var (host, one, two, three) = (await SeedAsync(), await SeedAsync(), await SeedAsync(), await SeedAsync("PTTAVM"));
        var third = await AddStoreAsync(three.Tenant, "PAZARAMA");
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforced, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter);
            Assert.Null(await WaitAsync(third));
            // The same work of another kind proves nothing.
            await RefuseAsync(quotas, two, Blocked, Quarter, "products");
            Assert.Null(await WaitAsync(third, "products"));

            clock.Now += TimeSpan.FromMinutes(3);
            await RefuseAsync(quotas, two, Blocked, Quarter);
            Assert.Equal(enforced ? (clock.Now + Quarter + PlatformBlockPolicy.OthersLater, "SHARED:" + Blocked) : null, await WaitAsync(third));
            // Both that were refused keep their own waits.
            Assert.Equal((clock.Now + Quarter - TimeSpan.FromMinutes(3), Blocked), await WaitAsync(one.Store));
            Assert.Equal((clock.Now + Quarter, Blocked), await WaitAsync(two.Store));
            Assert.Null(await WaitAsync(host.Store));
            Assert.Null(await WaitAsync(three.Store));
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant, three.Tenant); }
    }

    // Two accounts refused for reasons of their own: while the marketplace goes on giving another store what it asks, nobody else waits and the bell
    // speaks of no address. An answer from before the refusals, one of other work and a run that received nothing do not speak against a block.
    [PostgreSqlTheory]
    [InlineData("PAZARAMA_ORDER_SYNC", 4, 0, true)]
    [InlineData("PAZARAMA_ORDER_SYNC", 4, 2, true)]
    [InlineData("PAZARAMA_ORDER_SYNC", 0, 2, false)]
    [InlineData("RETURN_SYNC", 4, 2, false)]
    [InlineData("PAZARAMA_ORDER_SYNC", 4, 4, false)]
    public async Task WhileOthersAreAnswered_TwoRefusedStoresHoldNobody(string answeredWork, int received, int minutesAgo, bool answered)
    {
        var (host, one, two, three) = (await SeedAsync(), await SeedAsync(), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter);
            clock.Now += TimeSpan.FromMinutes(3);
            await using (var db = fixture.CreateContext())
            {
                var id = Guid.CreateVersion7();
                JobEnqueuer.Add(db, new IntegrationJobRequest(three.Tenant, three.Store, answeredWork, "{}", $"answer:{id:N}", "block-test", clock.Now.AddMinutes(-minutesAgo)) { Id = id, Priority = 1 });
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.jobs SET "Status" = 'SUCCEEDED', "CompletedAt" = {clock.Now.AddMinutes(-minutesAgo).AddSeconds(-1)}, "ProgressReceived" = {received} WHERE "Id" = {id}""");
            }
            await RefuseAsync(quotas, two, Blocked, Quarter);
            Assert.Equal(answered ? null : (clock.Now + Quarter + PlatformBlockPolicy.OthersLater, "SHARED:" + Blocked), await WaitAsync(three.Store));
            Assert.Equal((clock.Now + Quarter, Blocked), await WaitAsync(two.Store));
            Assert.Equal(answered ? 0 : 1, await TellAsync());
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant, three.Tenant); }
    }

    // Work whose jobs count nothing they receive: one that succeeded meanwhile is the answer; one from before the refusals is not, nor is one
    // that only queues a send.
    [PostgreSqlTheory]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, 2, true)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, 4, false)]
    [InlineData(MarketplaceJobTypes.StockProjectionDispatch, 2, false)]
    [InlineData(MarketplaceJobTypes.StockReconciliation, 2, false)]
    [InlineData(MarketplaceJobTypes.ProductUpdate, 2, true)]
    public async Task WorkThatCountsNothingIsAnsweredByAJobThatSucceeded(string answeredWork, int minutesAgo, bool answered)
    {
        var (host, one, two, three) = (await SeedAsync(), await SeedAsync(), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            var group = MarketplaceSyncExecutionLock.GroupFor(answeredWork);
            await RefuseAsync(quotas, one, Blocked, Quarter, group);
            clock.Now += TimeSpan.FromMinutes(3);
            await using (var db = fixture.CreateContext())
            {
                var id = Guid.CreateVersion7();
                JobEnqueuer.Add(db, new IntegrationJobRequest(three.Tenant, three.Store, answeredWork, "{}", $"answer:{id:N}", "block-test", clock.Now.AddMinutes(-minutesAgo)) { Id = id, Priority = 1 });
                await db.SaveChangesAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.jobs SET "Status" = 'SUCCEEDED', "CompletedAt" = {clock.Now.AddMinutes(-minutesAgo).AddSeconds(-1)} WHERE "Id" = {id}""");
            }
            await RefuseAsync(quotas, two, Blocked, Quarter, group);
            Assert.Equal(answered ? null : (clock.Now + Quarter + PlatformBlockPolicy.OthersLater, "SHARED:" + Blocked), await WaitAsync(three.Store, group));
            Assert.Equal(answered ? 0 : 1, await TellAsync());
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant, three.Tenant); }
    }

    // One workspace's private refusal that goes on for hours needs another refusal each time: a wait taken over from others is no evidence, nor is
    // one whose store has not been refused again.
    [PostgreSqlFact]
    public async Task OnePassingRefusalDoesNotHoldTheOthersForAsLongAsAnothersGoesOn()
    {
        var (host, one, two, three) = (await SeedAsync(), await SeedAsync(), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter);
            clock.Now += TimeSpan.FromMinutes(3);
            await RefuseAsync(quotas, two, Blocked, Quarter);
            var shared = await WaitAsync(three.Store);
            Assert.Equal((clock.Now + Quarter + PlatformBlockPolicy.OthersLater, "SHARED:" + Blocked), shared);
            for (var round = 0; round < 3; round++)
            {
                clock.Now += Quarter + TimeSpan.FromMinutes(1);
                await RefuseAsync(quotas, two, Blocked, Quarter);
                Assert.Equal(shared, await WaitAsync(three.Store));
                Assert.True((await WaitAsync(one.Store))!.Value.Until < clock.Now);
            }
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant, three.Tenant); }
    }

    // A request under way when its store was held: its own gateway page takes the shared wait's place with its own time, a short quota wait does not.
    [PostgreSqlTheory]
    [InlineData(Blocked, 15, Blocked)]
    [InlineData("PAZARAMA_RATE_LIMITED", 1, "SHARED:" + Blocked)]
    public async Task ARefusalMetWhileHeldIsTheStoresOwnOnlyWhenItIsABlock(string code, int minutes, string reason)
    {
        var (host, one) = (await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var held = clock.Now.AddMinutes(20);
            await RefuseAsync(new TenantQuotas(enforces: true, clock), one, code, TimeSpan.FromMinutes(minutes), meanwhile: async () =>
            {
                await using var db = fixture.CreateContext();
                await db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO integration.connection_backoffs ("ConnectionId", "LockGroup", "Until", "Reason") VALUES ({one.Store}, {Group}, {held}, {"SHARED:" + Blocked})""");
            });
            Assert.Equal((code == Blocked ? clock.Now + Quarter : held, reason), await WaitAsync(one.Store));
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant); }
    }

    // The shared wait stands beside the job: while another transaction keeps a store's row, the refused job is still completed.
    [PostgreSqlFact]
    public async Task AStoreRowThatIsLockedCostsTheWaitNotTheJob()
    {
        var (host, one, two, three) = (await SeedAsync(), await SeedAsync(), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter);
            await RefuseAsync(quotas, three, "PAZARAMA_RATE_LIMITED", TimeSpan.FromSeconds(1));
            clock.Now += TimeSpan.FromMinutes(1);
            await using var other = fixture.CreateContext();
            await using var locked = await other.Database.BeginTransactionAsync();
            await other.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM integration.connection_backoffs WHERE "ConnectionId" = {three.Store} FOR UPDATE""");
            await RefuseAsync(quotas, two, Blocked, Quarter);
            await locked.RollbackAsync();
            Assert.Equal((clock.Now + Quarter, Blocked), await WaitAsync(two.Store));
            Assert.Equal("PAZARAMA_RATE_LIMITED", (await WaitAsync(three.Store))!.Value.Reason);
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant, three.Tenant); }
    }

    // The installation's own refusal counts like any other; once the wait of everybody is over, a single refusal holds nobody.
    [PostgreSqlFact]
    public async Task TheInstallationsRefusalCounts_AndASingleOneAfterwardsHoldsNobody()
    {
        var (host, one, two) = (await SeedAsync(), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter);
            await RefuseAsync(quotas, host, Blocked, Quarter);
            var first = clock.Now;
            Assert.Equal((first + Quarter, Blocked), await WaitAsync(host.Store));
            Assert.Equal((first + Quarter + PlatformBlockPolicy.OthersLater, "SHARED:" + Blocked), await WaitAsync(two.Store));

            clock.Now += TimeSpan.FromMinutes(30);
            await RefuseAsync(quotas, two, Blocked, Quarter);
            Assert.True((await WaitAsync(one.Store))!.Value.Until < clock.Now);
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant); }
    }

    [PostgreSqlFact]
    public async Task AQuotaCountedPerAddressHoldsEverybodyForItsOwnTime()
    {
        var (host, one) = (await SeedAsync("HEPSIBURADA"), await SeedAsync("HEPSIBURADA"));
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            await RefuseAsync(quotas, one, "HEPSIBURADA_RATE_LIMITED", TimeSpan.FromSeconds(40));
            Assert.Null(await WaitAsync(host.Store));
            await RefuseAsync(quotas, one, "HEPSIBURADA_IP_RATE_LIMITED", TimeSpan.FromSeconds(50));
            Assert.Equal((clock.Now.AddSeconds(50), "SHARED:HEPSIBURADA_IP_RATE_LIMITED"), await WaitAsync(host.Store));
            // A quota's wait is no block: the bell stays silent.
            Assert.Equal(0, await TellAsync());
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant); }
    }

    // Alone, the installation's stores wait as they always did and the bell says it once a day; a block of everybody is said once more.
    [PostgreSqlFact]
    public async Task TheInstallationHearsOfABlockOncePerDayAndKind()
    {
        var (host, one, two) = (await SeedAsync(), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: true, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter, "stock");
            Assert.Equal(0, await TellAsync());
            await RefuseAsync(quotas, host, "PAZARAMA_RATE_LIMITED", Quarter, "products");
            Assert.Equal(0, await TellAsync());
            await RefuseAsync(new TenantQuotas(enforces: false, clock), host, Blocked, Quarter);
            Assert.Equal(1, await TellAsync());
            Assert.Equal(0, await TellAsync());
            await RefuseAsync(quotas, one, Blocked, Quarter);
            Assert.Equal(1, await TellAsync());
            await using var db = fixture.CreateContext();
            var told = await db.PanelNotifications.AsNoTracking().Where(row => row.TenantId == host.Tenant).OrderBy(row => row.ClientKey).ToListAsync();
            Assert.Equal(["all", "own"], told.Select(row => row.ClientKey.Split(':')[^1]));
            Assert.All(told, row => Assert.Contains("Pazarama destek ekibine", row.Message, StringComparison.Ordinal));
            // A block of everybody is the Admin Paneli's; the installation's own stores' one stays in the own bell.
            Assert.Equal([PushKinds.PlatformAlerts, PushKinds.JobErrors], told.Select(row => PushKinds.Of(row.ClientKey)));
            Assert.False(await db.PanelNotifications.AnyAsync(row => row.TenantId == one.Tenant || row.TenantId == two.Tenant));
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant); }
    }

    // Two customers refused and no third store to hold: said all the same, also while the limits are only counted.
    [PostgreSqlFact]
    public async Task TwoWorkspacesRefusedAreSaidWithNobodyLeftToHold()
    {
        var (host, one, two) = (await SeedAsync("PTTAVM"), await SeedAsync(), await SeedAsync());
        try
        {
            await MarkAsync(host.Tenant);
            var quotas = new TenantQuotas(enforces: false, clock);
            await RefuseAsync(quotas, one, Blocked, Quarter);
            Assert.Equal(0, await TellAsync());
            await RefuseAsync(quotas, two, Blocked, Quarter);
            Assert.Equal(1, await TellAsync());
        }
        finally { await CleanupAsync(host.Tenant, one.Tenant, two.Tenant); }
    }

    private async Task<int> TellAsync()
    {
        await using var db = Context(new TenantQuotas(enforces: true, clock));
        return await PlatformBlocks.TellHostAsync(db, clock.Now, CancellationToken.None);
    }

    // A job of the store's, leased and ended with the marketplace's refusal, as the worker does it.
    private async Task RefuseAsync(TenantQuotas quotas, (Guid Tenant, Guid Store) who, string code, TimeSpan wait, string group = Group, Func<Task>? meanwhile = null)
    {
        await using (var seed = fixture.CreateContext())
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.connection_backoffs WHERE "ConnectionId" = {who.Store} AND "Reason" LIKE 'SHARED:%'""");
            var id = Guid.CreateVersion7();
            JobEnqueuer.Add(seed, new IntegrationJobRequest(who.Tenant, who.Store, jobType, "{}", $"block:{id:N}", "block-test", clock.Now.AddMinutes(-1)) { Id = id, Priority = 1, LockGroup = group });
            await seed.SaveChangesAsync();
        }
        await using var db = Context(quotas);
        var leases = JobLeases.For(db, fixture.TokenHasher, clock);
        var leased = await leases.TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobType: jobType);
        if (leased is null)
        {
            // Its own earlier wait still runs: the same refusal met by a request that was under way.
            await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.connection_backoffs WHERE "ConnectionId" = {who.Store} AND "LockGroup" = {group}""");
            leased = await leases.TryLeaseAsync(TimeSpan.FromMinutes(5), null, null, CancellationToken.None, onlyJobType: jobType);
        }
        Assert.Equal(who.Tenant, leased!.TenantId);
        if (meanwhile is not null) await meanwhile();
        // Ended as the worker ends it, over the lease writes' own pool: a context that carries no tenant scope.
        await using var control = new LeaseControlDatabase(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options, fixture.TokenHasher, clock, JobLeases.Mask(), quotas).Open();
        Assert.True(await control.Jobs.CompleteAsync(leased.Id, leased.LeaseToken, new JobExecutionResult(JobCompletionKind.Retry, code, "Engellendi.", wait, null, RefundAttempt: true, BackOffConnection: true), CancellationToken.None));
        await using var clean = fixture.CreateContext();
        await clean.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"JobType\" = {jobType}");
    }

    private sealed record WaitRow(DateTimeOffset Until, string? Reason);

    private async Task<(DateTimeOffset Until, string? Reason)?> WaitAsync(Guid store, string group = Group)
    {
        await using var db = fixture.CreateContext();
        var row = (await db.Database.SqlQuery<WaitRow>($"""SELECT "Until", "Reason" FROM integration.connection_backoffs WHERE "ConnectionId" = {store} AND "LockGroup" = {group}""").ToListAsync()).SingleOrDefault();
        return row is null ? null : (row.Until, row.Reason);
    }

    private AppDbContext Context(TenantQuotas quotas) => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options,
        clock, new TenantQueryScope(TestDb.TenantFilterOn, checks: new TenantIsolationChecks(enforceWrites: true, enforceScope: true), quotas: quotas));

    private async Task<(Guid Tenant, Guid Store)> SeedAsync(string platform = "PAZARAMA")
    {
        await using var db = fixture.CreateContext();
        var tenant = ScheduledPolicyIsolationTests.NewTenant($"block-{Guid.NewGuid():N}"[..20]);
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return (tenant.Id, await AddStoreAsync(tenant.Id, platform));
    }

    private async Task<Guid> AddStoreAsync(Guid tenantId, string platform)
    {
        await using var db = fixture.CreateContext();
        var id = Guid.CreateVersion7();
        db.PlatformConnections.Add(new PlatformConnection { Id = id, TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = "Engel", ExternalStoreId = id.ToString("N"), Status = "ACTIVE", ApiVersion = "V1" });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task MarkAsync(Guid host)
    {
        await using var db = fixture.CreateContext();
        await HostMarker.SetAsync(db, host);
    }

    private async Task CleanupAsync(params Guid[] tenants)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM integration.connection_backoffs WHERE "ConnectionId" IN (SELECT "Id" FROM integration.platform_connections WHERE "TenantId" = ANY({tenants})) OR "Reason" LIKE 'SHARED:%'""");
        foreach (var tenant in tenants)
        {
            await HostMarker.ForgetAsync(db, tenant);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.job_attempts WHERE \"TenantId\" = {tenant}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {tenant}");
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {tenant}");
            await db.PanelNotifications.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(row => row.TenantId == tenant).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == tenant).ExecuteDeleteAsync();
        }
    }
}
