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
            // The workspaces of the tests before this one may have something to say as well: a first sign-in, for one.
            Assert.InRange(await TellAsync(), 2, int.MaxValue);
            Assert.Equal(0, await TellAsync());

            var told = await InDb(db => db.PanelNotifications.AsNoTracking().Where(row => row.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix) && (row.Href == InstallationRoomPolicy.ServerHref || row.Href == InstallationRoomPolicy.FirmHref(other)))
                .OrderBy(row => row.ClientKey).ToListAsync());
            Assert.All(told, row => Assert.Equal(fixture.TenantId, row.TenantId));
            Assert.Equal([InstallationRoomPolicy.StalledTitle, InstallationRoomPolicy.Title, InstallationRoomPolicy.SetupTitle], told.Select(row => row.Title));
            // The hour of its first send passed and nothing went: the setup of the store stands still (NewStoreStalls).
            Assert.Equal(("Durgun Firma firmasının N11 mağazasında ilk stok ve fiyat gönderimi zamanı geçtiği hâlde başlamadı.", InstallationRoomPolicy.FirmHref(other)), (told[2].Message, told[2].Href));
            Assert.StartsWith("Durgun Firma firmasında yeni sipariş okuması durdu: N11.", told[0].Message, StringComparison.Ordinal);
            Assert.Equal((InstallationRoomPolicy.FirmHref(other), "Durgun Firma"), (told[0].Href, told[0].StoreName));
            // Only what has to be looked at now goes to the administrator's phone.
            Assert.Equal([true, false, false], told.Select(row => PushKinds.Qualifies(PushKinds.Of(row.ClientKey)!, row.Severity, row.ClientKey)));

            // The other people of the installation's own workspace do not read about somebody else's firm.
            var administrator = await UserAsync(MembershipRole.Owner);
            var colleague = await UserAsync(MembershipRole.Administrator);
            await InDb(async db =>
            {
                if (!await db.PlatformAdministrators.AnyAsync(row => row.UserId == administrator)) db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = administrator, CreatedAt = DateTimeOffset.UtcNow });
                await db.UserSecurities.Where(row => row.UserId == administrator).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Enabled));
                return await db.SaveChangesAsync();
            });
            Assert.Equal((3, 0), (await SeenAsync(administrator, [.. told.Select(row => row.ClientKey)]), await SeenAsync(colleague, [.. told.Select(row => row.ClientKey)])));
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

    // One workspace alone: the figures are only shown.
    [PostgreSqlFact]
    public async Task WithoutAnotherOpenWorkspaceNothingIsTold()
    {
        var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
        Directory.CreateDirectory(PrivateFileStorage.RootFrom(configuration));
        var others = await InDb(db => db.Tenants.Where(row => row.Id != fixture.TenantId && row.Status == RecordStatus.Active).Select(row => row.Id).ToArrayAsync());
        try
        {
            await InDb(async db => { await HostMarker.SetAsync(db, fixture.TenantId); return await db.Tenants.Where(row => others.Contains(row.Id)).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Disabled)); });
            configuration[DiskLimit] = "0";
            Assert.True((await RoomAsync()).Full);
            Assert.Equal(0, await TellAsync());
        }
        finally
        {
            configuration[DiskLimit] = null;
            await InDb(async db => { await HostMarker.ForgetAsync(db, fixture.TenantId); return await db.Tenants.Where(row => others.Contains(row.Id)).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Active)); });
        }
    }

    // A database that is away, a files' folder that is not there and a limit that is no number: unknown figures, no failure and nothing over.
    [Fact]
    public async Task AFigureThatCannotBeReadIsUnknownAndStopsNothing()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Root"] = Path.Combine(Path.GetTempPath(), $"none-{Guid.NewGuid():N}"),
            [DiskLimit] = "%70"
        }).Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging().AddSingleton(TimeProvider.System)
            .AddTestDb(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1").Options).AddSingleton<TenantHealthReader>();
        await using var provider = services.BuildServiceProvider();
        var room = await provider.GetRequiredService<TenantHealthReader>().RoomAsync(CancellationToken.None);
        Assert.False(room.Full);
        Assert.All(room.Measures, measure => Assert.Null(measure.Value));
        Assert.Equal(70, room.Measures[0].Limit);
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
        // 150 invoices approved at once wait in the bulk lane on purpose.
        Assert.Equal(0.1, TenantHealthReader.QueueSeconds([Lane("siparis-okuma", 0.1, null), Lane("toplu", null, 400)]));
        Assert.Equal(900, TenantHealthReader.QueueSeconds([Lane("siparis-okuma", 0.1, null), Lane("arka-plan", null, 900)]));
    }

    private async Task<int> TellAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().TellHostAsync(CancellationToken.None);
    }

    private async Task<InstallationRoom> RoomAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().RoomAsync(CancellationToken.None);
    }

    private async Task<int> SeenAsync(Guid userId, string[] keys)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        var notifications = ActivatorUtilities.GetServiceOrCreateInstance<PanelNotificationService>(scope.ServiceProvider);
        // The own panel's bell and İşlem Takibi › Bildirimler know none of them, for nobody.
        Assert.DoesNotContain(await notifications.NewOrdersAsync(fixture.TenantId, userId, CancellationToken.None), notice => keys.Contains(notice.ClientKey));
        Assert.Empty((await notifications.PageAsync(fixture.TenantId, userId, new(Search: "firmasında yeni sipariş okuması"), CancellationToken.None)).Value!.Items);
        Assert.Equal(0, await notifications.DismissAsync(fixture.TenantId, userId, new(ClientKeys: keys), CancellationToken.None));
        var shown = (await notifications.AdminNoticesAsync(fixture.TenantId, userId, CancellationToken.None)).Count(notice => keys.Contains(notice.Key));
        Assert.Equal(shown, await notifications.MarkAdminNoticesAsync(fixture.TenantId, userId, new(ClientKeys: keys), AdminNoticeMark.Read, CancellationToken.None));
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
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "Durgun n11", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = """{"ExternalWritesEnabled":true}""", Version = 1, ConnectedAt = now.AddHours(-25), FirstSendState = FirstSendStates.Scheduled, FirstSendAt = now.AddHours(-3) };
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
