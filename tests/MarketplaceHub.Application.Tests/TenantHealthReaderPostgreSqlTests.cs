using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan 5.3 (TenantHealthReader): what the installation's own bell says of the room for a new workspace and of the others' order reads,
// and who may see it.
[Collection("postgres-integration")]
public sealed class TenantHealthReaderPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string DiskLimit = InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Disk;
    private const string ConnectionsLimit = InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Connections;

    [PostgreSqlFact]
    public async Task TheInstallationHearsOnceADayOfAFullServerAndOfAnothersStoppedOrderRead_AndOnlyItsAdministratorSeesIt()
    {
        var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
        var other = await SeedOtherAsync();
        // The files' folder is made with the first file.
        Directory.CreateDirectory(PrivateFileStorage.RootFrom(configuration));
        try
        {
            await InDb(async db => { await HostMarker.SetAsync(db, fixture.TenantId); return 0; });
            (configuration[DiskLimit], configuration[ConnectionsLimit]) = ("0", "1000");
            Assert.Equal(2, await TellAsync());
            Assert.Equal(0, await TellAsync());

            var told = await InDb(db => db.PanelNotifications.AsNoTracking().Where(row => row.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix)).OrderBy(row => row.ClientKey).ToListAsync());
            Assert.All(told, row => Assert.Equal(fixture.TenantId, row.TenantId));
            Assert.Equal([InstallationRoomPolicy.StalledTitle, InstallationRoomPolicy.Title], told.Select(row => row.Title));
            Assert.StartsWith("Durgun Firma firmasında yeni sipariş okuması durdu: N11.", told[0].Message, StringComparison.Ordinal);
            // Neither goes to a phone: the workspace's own people get theirs.
            Assert.All(told, row => Assert.Null(PushKinds.Of(row.ClientKey)));

            // The other people of the installation's own workspace do not read about somebody else's firm.
            var administrator = await UserAsync(MembershipRole.Owner);
            var colleague = await UserAsync(MembershipRole.Administrator);
            await InDb(async db =>
            {
                if (!await db.PlatformAdministrators.AnyAsync(row => row.UserId == administrator)) db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = administrator, CreatedAt = DateTimeOffset.UtcNow });
                return await db.SaveChangesAsync();
            });
            Assert.Equal((2, 0), (await SeenAsync(administrator), await SeenAsync(colleague)));
        }
        finally
        {
            (configuration[DiskLimit], configuration[ConnectionsLimit]) = (null, null);
            await InDb(async db =>
            {
                await HostMarker.ForgetAsync(db, fixture.TenantId);
                await db.PanelNotifications.Where(row => row.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix)).ExecuteDeleteAsync();
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.outbox_events WHERE \"TenantId\" = {other}");
                await db.SyncCursors.Where(row => row.TenantId == other).ExecuteDeleteAsync();
                await db.ConnectionSyncPolicies.Where(row => row.TenantId == other).ExecuteDeleteAsync();
                await db.PlatformConnections.Where(row => row.TenantId == other).ExecuteDeleteAsync();
                return await db.Tenants.Where(row => row.Id == other).ExecuteDeleteAsync();
            });
        }
    }

    // Unknown stays unknown: no Drive read, or one too old, is no figure; unlimited storage is never full.
    [Fact]
    public void TheBackupFigureIsOnlyWhatDriveSaidLately()
    {
        var now = new DateTimeOffset(2026, 12, 28, 20, 0, 0, TimeSpan.Zero);
        Assert.Null(TenantHealthReader.BackupPercent(null, now));
        var state = new OffsiteBackupSettingsService.State { DriveQuotaLimit = 200, DriveQuotaUsage = 130 };
        Assert.Null(TenantHealthReader.BackupPercent(state, now));
        state.DriveQuotaCheckedAt = now.AddDays(-1);
        Assert.Equal(65, TenantHealthReader.BackupPercent(state, now));
        Assert.Null(TenantHealthReader.BackupPercent(state, now.AddDays(3)));
        state.DriveQuotaLimit = null;
        Assert.Equal(0, TenantHealthReader.BackupPercent(state, now));
    }

    [Fact]
    public void TheQueueFigureIsTheWorstOfTheJudgedLanes_AndALaneThatStandsStillIsToldByItsLongestWait()
    {
        static LaneWaitMonitor.LaneWait Lane(string lane, double? p95, double? oldest) => new(Guid.Empty, lane, TimeSpan.FromSeconds(60), p95 is null ? 0 : 9, p95, oldest);
        Assert.Null(TenantHealthReader.QueueSeconds([]));
        Assert.Equal(0, TenantHealthReader.QueueSeconds([Lane("toplu", null, null), Lane("webhook", 26.5, null)]));
        Assert.Equal(2.1, TenantHealthReader.QueueSeconds([Lane("siparis-okuma", 0.1, 40), Lane("iade", 2.1, null), Lane("katalog", 257.9, 300)]));
        Assert.Equal(900, TenantHealthReader.QueueSeconds([Lane("siparis-okuma", 0.1, null), Lane("arka-plan", null, 900)]));
    }

    private async Task<int> TellAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().TellHostAsync(CancellationToken.None);
    }

    private async Task<int> SeenAsync(Guid userId)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var bell = await ActivatorUtilities.GetServiceOrCreateInstance<PanelNotificationService>(scope.ServiceProvider).NewOrdersAsync(fixture.TenantId, userId, CancellationToken.None);
        var list = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var unread = await PanelNotificationService.UnreadInBellAsync(list, fixture.TenantId, userId, elevated: true, DateTimeOffset.UtcNow, CancellationToken.None);
        var shown = bell.Count(notice => notice.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix, StringComparison.Ordinal));
        Assert.True(unread >= shown);
        return shown;
    }

    private Task<Guid> UserAsync(MembershipRole role)
    {
        var email = fixture.Email(role);
        return InDb(db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync());
    }

    private async Task<Guid> SeedOtherAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"other-{Guid.NewGuid():N}"[..20], DisplayName = "Durgun Firma", CreatedAt = now, UpdatedAt = now };
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "Durgun n11", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await InDb(async db =>
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(store);
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, ResourceType = "ORDERS", IntervalSeconds = 180, Enabled = true, Version = 1 });
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, ResourceType = "ORDERS_HOT", LastSuccessAt = now.AddHours(-3), Version = 1 });
            return await db.SaveChangesAsync();
        });
        return tenant.Id;
    }

    private async Task<T> InDb<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
