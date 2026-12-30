using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Backups;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The two bells (AdminNoticePolicy): the person who manages the installation reads the firms', the server's and the backup's notices in the
// Admin Paneli and none of them in the own bell; a colleague without that right keeps the server's in the own bell.
[Collection("postgres-integration")]
public sealed class AdminNoticesPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Admin = "/api/v1/platform/notifications";
    private const string Own = "/api/v1/notifications";
    private static readonly string Marker = Guid.NewGuid().ToString("N");

    [PostgreSqlFact]
    public async Task EachBellHoldsItsOwnNotices_AndAMarkInOneNeverReachesTheOther()
    {
        var firm = Guid.CreateVersion7();
        var (now, backupSince) = (DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(-5));
        var (order, ownBlock) = (NewOrderNoticePolicy.ClientKey(Guid.NewGuid(), Guid.NewGuid()), PlatformBlockPolicy.ClientKey("N11", shared: false, now));
        var (stalled, everybody, backup) = (InstallationRoomPolicy.StalledClientKey(firm, now), PlatformBlockPolicy.ClientKey("N11", shared: true, now), AttentionNoticePolicy.OffsiteBackupClientKey(backupSince));
        await BackupStoppedAsync(backupSince);
        await InDb(async db =>
        {
            foreach (var (key, severity, href) in new[] { (order, "INFO", "/orders"), (ownBlock, "ERROR", "/integrations"), (stalled, "ERROR", InstallationRoomPolicy.FirmHref(firm)), (everybody, "ERROR", "/integrations") })
                await ServerNotices.WriteAsync(db, new(fixture.TenantId, key, severity, "JOB", "Başlık", $"Bildirim {Marker}", href, "Aç", StoreName: "Deniz Tekstil", At: now), ServerNotices.Repeat.Keep, CancellationToken.None);
            return 0;
        });
        var (administrator, csrf) = await AdministratorAsync(MembershipRole.Accounting);
        var (colleague, _, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using var _ = administrator;
        using var __ = colleague;
        using var ___ = signIn;

        // The backup's own words are recorded by whoever asks for the attention notices; the Admin Paneli's person is not answered with them.
        Assert.Empty((await JsonAsync(administrator, "/api/v1/jobs/attention")).EnumerateArray());
        Assert.Single((await JsonAsync(colleague, "/api/v1/jobs/attention")).EnumerateArray());

        Assert.Equal(new[] { order, ownBlock }.Order(), await OwnKeysAsync(administrator));
        Assert.Equal(new[] { order, ownBlock, everybody, backup }.Order(), await OwnKeysAsync(colleague));
        using (var refused = await colleague.GetAsync(Admin)) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

        var told = (await JsonAsync(administrator, Admin)).EnumerateArray().ToDictionary(notice => notice.GetProperty("key").GetString()!);
        Assert.Equal(new[] { stalled, everybody, backup }.Order(), told.Keys.Order());
        Assert.Equal(("FIRM", firm, "Deniz Tekstil"), (Text(told[stalled], "group"), told[stalled].GetProperty("firmId").GetGuid(), Text(told[stalled], "firmName")));
        Assert.Equal(("SERVER", "SERVER"), (Text(told[everybody], "group"), Text(told[backup], "group")));
        // The own stores' page says nothing about a block that every firm meets.
        Assert.Equal((null, JsonValueKind.Null), (Text(told[everybody], "href"), told[everybody].GetProperty("firmName").ValueKind));
        Assert.All(told.Values, notice => Assert.True(notice.GetProperty("inBell").GetBoolean()));

        // "Tümünü Okundu İşaretle" of one bell leaves the other as it was, and one person's mark leaves the colleague's.
        await PostAsync(administrator, csrf, Own + "/read", new { all = true });
        Assert.All(await AdminAsync(), notice => Assert.Equal(JsonValueKind.Null, notice.GetProperty("readAt").ValueKind));
        await PostAsync(administrator, csrf, Own + "/dismiss", new { clientKeys = new[] { stalled, everybody, backup } });
        Assert.All(await AdminAsync(), notice => Assert.True(notice.GetProperty("inBell").GetBoolean()));
        Assert.Equal(3, await PostAsync(administrator, csrf, Admin + "/read", new { all = true }));
        Assert.All(await AdminAsync(), notice => Assert.Equal(JsonValueKind.String, notice.GetProperty("readAt").ValueKind));
        Assert.Equal(1, await PostAsync(administrator, csrf, Admin + "/unread", new { clientKeys = new[] { stalled } }));
        Assert.Equal(0, await PostAsync(administrator, csrf, Admin + "/read", new { clientKeys = new[] { order } }));
        Assert.Equal(1, await PostAsync(administrator, csrf, Admin + "/dismiss", new { clientKeys = new[] { everybody } }));
        Assert.Equal([everybody], (await AdminAsync()).Where(notice => !notice.GetProperty("inBell").GetBoolean()).Select(notice => Text(notice, "key")));
        Assert.Equal(4, (await JsonAsync(colleague, Own + "/summary")).GetProperty("unread").GetInt32());

        // The backup runs again: its notice leaves the bell by itself and stays in the week's list.
        await BackupStoppedAsync(null);
        var over = Assert.Single(await AdminAsync(), notice => notice.GetProperty("over").GetBoolean());
        Assert.Equal((backup, false), (Text(over, "key"), over.GetProperty("inBell").GetBoolean()));

        async Task<JsonElement[]> AdminAsync() => [.. (await JsonAsync(administrator, Admin)).EnumerateArray()];
        async Task<IEnumerable<string?>> OwnKeysAsync(HttpClient client) =>
            (await JsonAsync(client, Own + "?limit=200")).GetProperty("items").EnumerateArray().Select(notice => Text(notice, "clientKey")).Where(key => !key!.StartsWith(PanelNotificationPolicy.SecurityKeyPrefix, StringComparison.Ordinal)).Order();
    }

    // The Google Drive copy keeps failing: its notice, read once, is not unread again with every further failed run. While the authenticator is
    // off there is no Admin Paneli, so the notice waits in the own bell, and the phone's number counts it once in either.
    [PostgreSqlFact]
    public async Task ABackupThatKeepsFailingStaysRead_AndIsToldInTheOwnBellWithoutAnAuthenticator()
    {
        await fixture.AsHostAsync();
        var since = DateTimeOffset.UtcNow.AddHours(-9);
        var key = AttentionNoticePolicy.OffsiteBackupClientKey(since);
        await BackupFailingAsync(since, 3);
        var (administrator, csrf) = await AdministratorAsync(MembershipRole.ReadOnly);
        using var _ = administrator;
        await TellAsync();
        Assert.Equal(JsonValueKind.Null, (await AdminRowAsync()).GetProperty("readAt").ValueKind);
        Assert.Equal((false, 1), (await InOwnBellAsync(), await BadgeAsync()));
        Assert.Equal(1, await PostAsync(administrator, csrf, Admin + "/read", new { clientKeys = new[] { key } }));
        await BackupFailingAsync(since, 4);
        await TellAsync();
        using (var attention = await administrator.GetAsync("/api/v1/jobs/attention")) Assert.True(attention.IsSuccessStatusCode);
        var row = await AdminRowAsync();
        Assert.Equal(JsonValueKind.String, row.GetProperty("readAt").ValueKind);
        Assert.Contains("4 denemedir", Text(row, "message"), StringComparison.Ordinal);

        Assert.Equal(1, await PostAsync(administrator, csrf, Admin + "/unread", new { clientKeys = new[] { key } }));
        await AuthenticatorAsync(TotpState.Disabled);
        using (var refused = await administrator.GetAsync(Admin)) Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal((true, 1), (await InOwnBellAsync(), await BadgeAsync()));
        Assert.Single((await JsonAsync(administrator, "/api/v1/jobs/attention")).EnumerateArray());
        await InDb(db => db.PanelNotifications.Where(notice => notice.TenantId == fixture.TenantId && notice.ClientKey == key).ExecuteDeleteAsync());

        async Task<JsonElement> AdminRowAsync() => Assert.Single((await JsonAsync(administrator, Admin)).EnumerateArray(), notice => Text(notice, "key") == key);
        async Task<bool> InOwnBellAsync() => (await JsonAsync(administrator, Own + "?limit=200")).GetProperty("items").EnumerateArray().Any(notice => Text(notice, "clientKey") == key);
        async Task<Guid> UserAsync() { var email = fixture.Email(MembershipRole.ReadOnly); return await InDb(db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync()); }
        async Task AuthenticatorAsync(TotpState state) { var user = await UserAsync(); await InDb(db => db.UserSecurities.Where(security => security.UserId == user).ExecuteUpdateAsync(set => set.SetProperty(security => security.TotpState, state))); }
        // Of this notice alone: the other tests of the class leave theirs.
        async Task<int> BadgeAsync()
        {
            var user = await UserAsync();
            return await InDb(async db =>
            {
                await db.PanelNotifications.Where(notice => notice.TenantId == fixture.TenantId && notice.ClientKey != key).ExecuteDeleteAsync();
                return await PanelNotificationService.UnreadInBellAsync(db, fixture.TenantId, user, elevated: false, DateTimeOffset.UtcNow, CancellationToken.None);
            });
        }
    }

    // What the panel tells of a firm: its package is full (only while the limits refuse something) and its owner has come in for the first time.
    [PostgreSqlTheory]
    [InlineData("enforce")]
    [InlineData("shadow")]
    public async Task TheInstallationHearsOfAFullPackageAndOfAFirstSignIn(string mode)
    {
        await fixture.AsHostAsync();
        var (firm, quiet) = (await FirmAsync("Deniz Tekstil", DateTimeOffset.UtcNow.AddHours(-1)), await FirmAsync("Eski Firma", DateTimeOffset.UtcNow.AddDays(-4)));
        // Its owner has deleted the closed sessions of the past year; the audit log still knows them.
        var known = await FirmAsync("Bilinen Firma", DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(-300));
        try
        {
            await using var app = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting(TenantQuotas.SwitchKey, mode));
            await using (var scope = app.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().TellHostAsync(CancellationToken.None);
                await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().TellHostAsync(CancellationToken.None);
            }
            var told = await InDb(db => db.PanelNotifications.AsNoTracking().Where(row => row.TenantId == fixture.TenantId && (row.Href == InstallationRoomPolicy.FirmHref(firm) || row.Href == InstallationRoomPolicy.FirmHref(quiet) || row.Href == InstallationRoomPolicy.FirmHref(known))).OrderBy(row => row.Title).ToListAsync());
            var full = told.Where(row => row.Title != InstallationRoomPolicy.FirstSignInTitle).ToList();
            Assert.Equal(mode == "enforce" ? ["Dosya Alanı Doldu", "Ürün Sınırı Doldu"] : [], full.Where(row => row.StoreName == "Deniz Tekstil").Select(row => row.Title).Order(StringComparer.Ordinal));
            Assert.All(full, row => Assert.Equal(PanelNotificationSeverities.Warning, row.Severity));
            var first = Assert.Single(told, row => row.Title == InstallationRoomPolicy.FirstSignInTitle);
            Assert.Equal(("Deniz Tekstil", "Ayşe Deniz, Deniz Tekstil firmasına ilk kez giriş yaptı.", PanelNotificationSeverities.Info), (first.StoreName, first.Message, first.Severity));
        }
        finally
        {
            await InDb(async db =>
            {
                await db.PanelNotifications.Where(row => row.TenantId == fixture.TenantId && row.ClientKey.StartsWith(InstallationRoomPolicy.KeyPrefix)).ExecuteDeleteAsync();
                return await db.Tenants.Where(row => row.Id == firm || row.Id == quiet || row.Id == known).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Disabled));
            });
        }
    }

    // A workspace whose package allows nothing, with its owner, their first session and, once deleted, what the audit log says of an older one.
    private async Task<Guid> FirmAsync(string name, DateTimeOffset signedInAt, DateTimeOffset? deletedSignIn = null)
    {
        var (now, id, user) = (DateTimeOffset.UtcNow, Guid.CreateVersion7(), PushTestData.NewUser());
        user.DisplayName = "Ayşe Deniz";
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(id);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Tenants.Add(new Tenant { Id = id, Code = $"firma-{id:N}"[..24], DisplayName = name, CreatedAt = now, UpdatedAt = now });
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.TenantQuotas.Add(new TenantQuota { TenantId = id, Overrides = WorkspaceLimitOverrides.None with { Products = 0, StorageGb = 0 }, UpdatedAt = now });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = id, UserId = user.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
        foreach (var at in new[] { signedInAt, now })
            db.UserSessions.Add(new UserSession { Id = Guid.CreateVersion7(), TenantId = id, UserId = user.Id, State = SessionState.Active, TokenHash = Guid.NewGuid().ToString("N"), SessionVersion = 1, IssuedAt = at, ExpiresAt = now.AddDays(1), AbsoluteExpiresAt = now.AddDays(1) });
        if (deletedSignIn is { } earlier)
            db.AuditLogs.Add(new AuditLog { TenantId = id, ActorUserId = user.Id, Action = "AUTH_LOGIN_SUCCEEDED", TargetType = "UserSession", Reason = "state=ACTIVE", CorrelationId = "test", CreatedAt = earlier });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task TellAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().TellHostAsync(CancellationToken.None);
    }


    // The Google Drive copy as the worker leaves it when Google refuses the authorization; null: it runs.
    private Task BackupStoppedAsync(DateTimeOffset? since) => BackupAsync(new() { ConnectionId = Guid.NewGuid(), AuthInvalidAt = since });

    private Task BackupFailingAsync(DateTimeOffset since, int runs) =>
        BackupAsync(new() { ConnectionId = Guid.NewGuid(), ConsecutiveFailures = runs, FailingSince = since, AlertSentAt = since.AddMinutes(30), LastError = "Drive yanıt vermedi" });

    private Task BackupAsync(OffsiteBackupSettingsService.State state) => InDb(async db =>
    {
        await db.TenantSettings.Where(row => row.TenantId == fixture.TenantId && row.Key.StartsWith(OffsiteBackupSettingsService.SettingKey)).ExecuteDeleteAsync();
        db.TenantSettings.AddRange(
            new TenantSetting { TenantId = fixture.TenantId, Key = OffsiteBackupSettingsService.SettingKey, ValueJson = JsonSerializer.Serialize(new OffsiteBackupSettingsService.Settings { Enabled = true }), UpdatedAt = DateTimeOffset.UtcNow, Version = 1 },
            new TenantSetting { TenantId = fixture.TenantId, Key = OffsiteBackupSettingsService.StateKey, ValueJson = JsonSerializer.Serialize(state), UpdatedAt = DateTimeOffset.UtcNow, Version = 1 });
        return await db.SaveChangesAsync();
    });

    private async Task<(HttpClient Client, string Csrf)> AdministratorAsync(MembershipRole role)
    {
        var email = fixture.Email(role);
        var userId = await InDb(db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync());
        var (client, csrf, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
        signIn.Dispose();
        await InDb(async db =>
        {
            db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = userId, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return await db.UserSecurities.Where(row => row.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Enabled));
        });
        return (client, csrf);
    }

    private static string? Text(JsonElement notice, string name) => notice.GetProperty(name).GetString();

    private static async Task<JsonElement> JsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.True(response.IsSuccessStatusCode, $"{path} {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<int> PostAsync(HttpClient client, string csrf, string path, object body)
    {
        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, path, csrf, body));
        Assert.True(response.IsSuccessStatusCode, $"{path} {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("updated").GetInt32();
    }

    private async Task<T> InDb<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
