using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What Aktifleştir queues (ActivationBootstrap): never two sets waiting side by side, outside the installation's own workspace at most a few
// full reads an hour, and the first opening of a store that was only tested reads what was there before.
[Collection("postgres-integration")]
public sealed class ActivationReadsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private readonly List<Guid> _tenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    // The reads it queued would make other classes' background work wait (the picture archive gives way to waiting catalogue jobs).
    public async Task DisposeAsync()
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(job => _tenants.Contains(job.TenantId)).ExecuteDeleteAsync();
        foreach (var tenant in _tenants) await HostMarker.ForgetAsync(db, tenant);
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoreOpenedAgainAndAgain_QueuesOneSet_AndWaitsOutsideTheInstallationsOwnWorkspace(bool host)
    {
        var (tenant, store) = await SeedAsync(host, ConnectionStatus.Disabled);
        for (var round = 1; round <= ActivationBootstrap.FullReadsAnHour; round++)
        {
            Assert.True((await OpenAsync(tenant, store)).Succeeded);
            Assert.Equal([JobStatus.Pending], (await OrderReadsAsync(tenant)).Where(status => status != JobStatus.Cancelled));
            await CloseAsync(tenant, store);
        }
        var next = await OpenAsync(tenant, store);
        Assert.Equal(host, next.Succeeded);
        await using var db = fixture.CreateContext();
        if (!host)
        {
            Assert.Equal(ManualReadWait.Code, next.Error?.Code);
            Assert.Contains("60 dakika sonra yeniden açılabilir", next.Error!.Message, StringComparison.Ordinal);
            Assert.Equal(ConnectionStatus.Disabled, await db.PlatformConnections.Where(row => row.Id == store).Select(row => row.Status).SingleAsync());
            // The oldest opening of the hour falls out of it: the next one goes on.
            var oldest = await db.IntegrationJobs.Where(job => job.TenantId == tenant).MinAsync(job => job.CreatedAt);
            await db.IntegrationJobs.Where(job => job.TenantId == tenant && job.CreatedAt < oldest.AddMilliseconds(1)).ExecuteUpdateAsync(set => set.SetProperty(job => job.CreatedAt, oldest.AddHours(-1)));
            var orders = await db.IntegrationJobs.Where(job => job.TenantId == tenant && job.JobDedupKey.EndsWith(":orders")).OrderBy(job => job.CreatedAt).Select(job => job.Id).FirstAsync();
            await db.IntegrationJobs.Where(job => job.Id == orders).ExecuteUpdateAsync(set => set.SetProperty(job => job.CreatedAt, oldest.AddHours(-1)));
            Assert.True((await OpenAsync(tenant, store)).Succeeded);
        }
        // Every kind of read waits once, the questions and the payouts as well.
        var waiting = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == tenant && job.Status == JobStatus.Pending).Select(job => job.JobDedupKey).ToListAsync();
        var kinds = waiting.Select(key => key[(key.IndexOf(':', key.IndexOf($"{store:N}:", StringComparison.Ordinal) + 33) + 1)..]).ToList();
        Assert.Contains("orders", kinds);
        Assert.Equal(kinds.Distinct().Count(), kinds.Count);
    }

    // The stores of a closed workspace are opened again without a wait, however often they were opened in the hour.
    [PostgreSqlFact]
    public async Task AStoreOfAReopenedWorkspace_NeverWaits()
    {
        var (tenant, store) = await SeedAsync(host: false, ConnectionStatus.Disabled);
        for (var round = 1; round <= ActivationBootstrap.FullReadsAnHour; round++)
        {
            Assert.True((await OpenAsync(tenant, store)).Succeeded);
            await CloseAsync(tenant, store);
        }
        await using var db = fixture.CreateContext();
        await db.Tenants.Where(row => row.Id == tenant).ExecuteUpdateAsync(set => set.SetProperty(row => row.SendHeldSince, DateTimeOffset.UtcNow));
        Assert.True((await OpenAsync(tenant, store)).Succeeded);
        Assert.Equal(ReopenStates.Reading, await db.PlatformConnections.Where(row => row.Id == store).Select(row => row.ReopenState).SingleAsync());
    }

    // A test makes a store VERIFIED: it reads what is new from then on. Opened, it reads what was there before, once; a store whose
    // Verileri Çek did it, and the installation's own workspace, are left as they are.
    [PostgreSqlTheory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public async Task ATestedStoreOpenedForTheFirstTime_ReadsWhatWasThereBefore(bool host, bool readByHand, bool reads)
    {
        var (tenant, store) = await SeedAsync(host, ConnectionStatus.Verified);
        await using var db = fixture.CreateContext();
        if (readByHand)
        {
            db.IntegrationJobs.Add(IntegrationJobFactory.New(new(tenant, store, MarketplaceJobTypes.OrderRecoverySync, "{}", $"{ManualReadWait.InitialSyncPrefix(store)}bir:orders", "test", DateTimeOffset.UtcNow)));
            await db.SaveChangesAsync();
        }
        Assert.True((await OpenAsync(tenant, store)).Succeeded);
        Assert.Equal(reads ? 1 : 0, await db.IntegrationJobs.CountAsync(job => job.TenantId == tenant && job.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix) && job.JobDedupKey.EndsWith(":orders")));
        // Pressed on an open store nothing is queued again.
        var before = await db.IntegrationJobs.CountAsync(job => job.TenantId == tenant);
        Assert.True((await OpenAsync(tenant, store)).Succeeded);
        Assert.Equal(before, await db.IntegrationJobs.CountAsync(job => job.TenantId == tenant));
    }

    private async Task<List<JobStatus>> OrderReadsAsync(Guid tenant)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.Where(job => job.TenantId == tenant && job.JobDedupKey.EndsWith(":orders")).Select(job => job.Status).ToListAsync();
    }

    private async Task<ServiceResult<ConnectionView>> OpenAsync(Guid tenant, Guid store)
    {
        // The outcome a passed Bağlantıyı Test Et leaves.
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(row => row.Id == store).ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSuccessAt, DateTimeOffset.UtcNow));
        return await SetAsync(tenant, store, active: true);
    }

    private async Task CloseAsync(Guid tenant, Guid store) => Assert.True((await SetAsync(tenant, store, active: false)).Succeeded);

    private async Task<ServiceResult<ConnectionView>> SetAsync(Guid tenant, Guid store, bool active)
    {
        await using var db = fixture.CreateContext();
        var protection = new EphemeralDataProtectionProvider();
        var version = await db.PlatformConnections.AsNoTracking().Where(row => row.Id == store).Select(row => row.Version).SingleAsync();
        return await new MarketplaceConnectionService(db, new CursorCodec(protection, TimeProvider.System), protection, fixture.TokenHasher, TimeProvider.System, new ConfigurationBuilder().Build())
            .SetActiveAsync(tenant, store, version, active, CancellationToken.None);
    }

    private async Task<(Guid Tenant, Guid Store)> SeedAsync(bool host, string status)
    {
        await using var db = fixture.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"acilis-{Guid.NewGuid():N}"[..20], DisplayName = "Açılış", CreatedAt = now, UpdatedAt = now };
        var store = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            PublicId = Guid.NewGuid(),
            TenantId = tenant.Id,
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "Mağaza",
            ExternalStoreId = $"ar-{tenant.Id:N}",
            ApiVersion = "V2",
            Status = status,
            LastSuccessAt = now.AddMinutes(-1),
            Version = 1
        };
        _tenants.Add(tenant.Id);
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(store);
        db.PlatformCapabilities.Add(new PlatformCapability
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = store.Id,
            Code = MarketplaceCapabilities.ConnectionTest,
            SupportLevel = CapabilitySupportLevel.Supported,
            ApiVersion = "V2",
            Environment = "PRODUCTION",
            StoreScope = store.ExternalStoreId,
            Version = 1
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (host) await HostMarker.SetAsync(db, tenant.Id);
        return (tenant.Id, store.Id);
    }
}
