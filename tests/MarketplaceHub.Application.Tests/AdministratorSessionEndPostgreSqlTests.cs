using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// An administrator ends another user's sessions (Ayarlar › Kullanıcılar, Paneli Tamamen Sıfırla, the host's break-glass command): the
// phones those sessions registered stop getting push notifications in the same transaction. The user's own paths: PushEndpointsPostgreSqlTests.
[Collection("postgres-integration")]
public sealed class AdministratorSessionEndPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string BreakGlassMfa = "break-glass-mfa-reset";
    private const string BreakGlassPassword = "break-glass-password-reset";

    // everyWorkspace: the account-wide resets end the sessions of every workspace; the others only this workspace's.
    // unknownToo: a phone registered before sessions were recorded goes too (a disabled membership, a new password).
    [PostgreSqlTheory]
    [InlineData("sessions", false, false)]
    [InlineData("role", false, false)]
    [InlineData("disable", false, true)]
    [InlineData("mfa-reset", true, false)]
    [InlineData("password-reset", true, true)]
    [InlineData(BreakGlassMfa, true, false)]
    [InlineData(BreakGlassPassword, true, true)]
    public async Task EndingAUsersSessionsRemovesThePhonesTheyRegistered(string path, bool everyWorkspace, bool unknownToo)
    {
        await using var world = await WorldAsync();
        var expiredPhone = NewToken();
        // Past its time but not ended by anyone: still the administrator's to end.
        var expired = await AddSessionAsync(world.Victim.Id, fixture.TenantId, expired: true);
        await RegisterAsync(fixture.TenantId, world.Victim.Id, expiredPhone, expired);
        // Signed in but no workspace chosen yet: no workspace's own, so every path ends it. (No phone can be registered from it.)
        var (unchosen, colleaguesUnchosen) = (await AddSessionAsync(world.Victim.Id, null), await AddSessionAsync(world.ColleagueId, null));

        await EndAsync(world, path, HttpStatusCode.OK);

        Assert.Equal(HttpStatusCode.Unauthorized, await MeAsync(world.Phone));
        Assert.False(await RegisteredAsync(world.Here));
        Assert.False(await RegisteredAsync(expiredPhone));
        Assert.Equal(!unknownToo, await RegisteredAsync(world.Unknown));
        Assert.Equal(!everyWorkspace, await RegisteredAsync(world.Elsewhere));
        Assert.Equal(everyWorkspace ? SessionState.Revoked : SessionState.Active, await StateAsync(world.ElsewhereSession));
        Assert.Equal((SessionState.Revoked, SessionState.Active), (await StateAsync(unchosen), await StateAsync(colleaguesUnchosen)));
        // Another user of the same workspace keeps the session and the phone.
        Assert.Equal(HttpStatusCode.OK, await MeAsync(world.Colleague));
        Assert.True(await RegisteredAsync(world.ColleaguePhone));

        if (IsBreakGlass(path)) return;
        var reason = Assert.Single(await AuditAsync(world.Victim.Id));
        var (sessions, phones) = (everyWorkspace ? 4 : 3, 2 + (everyWorkspace ? 1 : 0) + (unknownToo ? 1 : 0));
        Assert.Contains($"sessions-revoked={sessions}; phones-removed={phones}", reason, StringComparison.Ordinal);
        foreach (var token in new[] { world.Here, world.Unknown, world.Elsewhere, expiredPhone }) Assert.DoesNotContain(token, reason, StringComparison.OrdinalIgnoreCase);
    }

    // The database refuses to remove the phone: the sessions stay open too, and nothing says they ended.
    [PostgreSqlTheory]
    [InlineData("sessions")]
    [InlineData("role")]
    [InlineData("disable")]
    [InlineData("mfa-reset")]
    [InlineData("password-reset")]
    [InlineData(BreakGlassMfa)]
    [InlineData(BreakGlassPassword)]
    public async Task WhenThePhoneCannotBeRemovedTheSessionsStayToo(string path)
    {
        await using var world = await WorldAsync();
        await WithRefusedPhoneRemovalAsync(async () =>
        {
            if (IsBreakGlass(path)) await Assert.ThrowsAnyAsync<Exception>(() => BreakGlassAsync(path, world.Victim.Email));
            else await EndAsync(world, path, HttpStatusCode.InternalServerError);
        });
        Assert.Equal(HttpStatusCode.OK, await MeAsync(world.Phone));
        foreach (var token in new[] { world.Here, world.Unknown, world.Elsewhere }) Assert.True(await RegisteredAsync(token));
        Assert.Empty(await AuditAsync(world.Victim.Id));
        // Nor did the password change: the one before still signs in.
        var (again, _) = await SignInAsync(world.Victim);
        again.Dispose();
    }

    // A role change below the elevated ones ends no session, so it takes no phone; nor does Etkinleştir.
    [PostgreSqlFact]
    public async Task AChangeThatEndsNoSessionKeepsThePhones()
    {
        await using var world = await WorldAsync(MembershipRole.Operations);
        await EndAsync(world, "role", HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(world.Phone));
        await InScope(db => db.TenantMemberships.Where(x => x.UserId == world.Victim.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Disabled)));
        await EndAsync(world, "enable", HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, await MeAsync(world.Phone));
        foreach (var token in new[] { world.Here, world.Unknown, world.Elsewhere }) Assert.True(await RegisteredAsync(token));
    }

    // The registration came first and holds its session: the administrator's change waits for it and then removes the phone.
    [PostgreSqlFact]
    public async Task APhoneBeingRegisteredWhileItsSessionIsEndedGoesToo()
    {
        await using var world = await WorldAsync();
        var token = NewToken();
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var registering = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM iam.user_sessions WHERE "Id" = {world.HereSession} FOR SHARE""");
        await PushDeviceStore.RegisterAsync(db, fixture.TenantId, world.Victim.Id, world.HereSession, token, PushEnvironments.Production, DateTimeOffset.UtcNow, CancellationToken.None);
        var ending = EndAsync(world, "sessions", HttpStatusCode.OK);
        await UntilARequestWaitsForAsync(db);
        await registering.CommitAsync();
        await ending;
        Assert.False(await RegisteredAsync(token));
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFullPanelResetRemovesThePhonesOfTheSessionsItEnds(bool refused)
    {
        var (tenant, other, user, colleague) = (PushTestData.NewTenant(), PushTestData.NewTenant(), PushTestData.NewUser(), PushTestData.NewUser());
        await InScope(async db =>
        {
            db.Tenants.AddRange(tenant, other);
            db.Users.AddRange(user, colleague);
            await db.SaveChangesAsync();
        });
        var (kept, closed, colleagues, elsewhere) = (await AddSessionAsync(user.Id, tenant.Id), await AddSessionAsync(user.Id, tenant.Id), await AddSessionAsync(colleague.Id, tenant.Id), await AddSessionAsync(user.Id, other.Id));
        var (keptPhone, closedPhone, colleaguesPhone, elsewherePhone, unknown) = (NewToken(), NewToken(), NewToken(), NewToken(), NewToken());
        await RegisterAsync(tenant.Id, user.Id, keptPhone, kept);
        await RegisterAsync(tenant.Id, user.Id, closedPhone, closed);
        await RegisterAsync(tenant.Id, colleague.Id, colleaguesPhone, colleagues);
        await RegisterAsync(other.Id, user.Id, elsewherePhone, elsewhere);
        await RegisterAsync(tenant.Id, user.Id, unknown, null);

        if (refused) await WithRefusedPhoneRemovalAsync(() => Assert.ThrowsAnyAsync<Exception>(ResetAsync));
        else Assert.True((await ResetAsync()).Succeeded);

        foreach (var token in new[] { keptPhone, elsewherePhone, unknown }) Assert.True(await RegisteredAsync(token));
        foreach (var token in new[] { closedPhone, colleaguesPhone }) Assert.Equal(refused, await RegisteredAsync(token));
        await InScope(async db =>
        {
            var left = await db.UserSessions.Where(x => x.UserId == user.Id || x.UserId == colleague.Id).Select(x => x.Id).ToListAsync();
            Assert.Equal((refused ? new[] { kept, closed, colleagues, elsewhere } : [kept, elsewhere]).Order(), left.Order());
        });

        async Task<JobExecutionResult> ResetAsync()
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var service = Assert.IsType<PanelFactoryResetService>(scope.ServiceProvider.GetRequiredService<IPanelFactoryResetService>());
            return await service.RunAsync(tenant.Id, Guid.CreateVersion7(), JsonSerializer.Serialize(new { KeepSessionId = kept, ActorUserId = user.Id }), CancellationToken.None);
        }
    }

    // The victim: signed in here with a registered phone (Here), a phone of unknown session (Unknown), and a session with its phone in
    // another workspace (Elsewhere). Beside them a colleague with a phone, and the owner who acts.
    private sealed record World((Guid Id, string Email) Victim, HttpClient Phone, Guid HereSession, string Here, string Unknown, Guid ElsewhereSession, string Elsewhere,
        Guid ColleagueId, HttpClient Colleague, string ColleaguePhone, HttpClient Owner, string OwnerCsrf) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Phone.Dispose(); Colleague.Dispose(); Owner.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private async Task<World> WorldAsync(MembershipRole role = MembershipRole.Administrator)
    {
        var (victim, colleague, owner) = (await NewUserAsync(role), await NewUserAsync(MembershipRole.Operations), await NewUserAsync(MembershipRole.Owner));
        var (phone, phoneCsrf) = await SignInAsync(victim);
        var (colleaguePhone, colleagueCsrf) = await SignInAsync(colleague);
        var (acting, actingCsrf) = await SignInAsync(owner);
        var (here, colleagues, unknown, elsewhere) = (NewToken(), NewToken(), NewToken(), NewToken());
        await RegisterFromAsync(phone, phoneCsrf, here);
        await RegisterFromAsync(colleaguePhone, colleagueCsrf, colleagues);
        await RegisterAsync(fixture.TenantId, victim.Id, unknown, null);
        var other = PushTestData.NewTenant();
        var hereSession = Guid.Empty;
        await InScope(async db =>
        {
            hereSession = await db.UserSessions.Where(x => x.UserId == victim.Id).Select(x => x.Id).SingleAsync();
            db.Tenants.Add(other);
            await db.SaveChangesAsync();
        });
        var elsewhereSession = await AddSessionAsync(victim.Id, other.Id);
        await RegisterAsync(other.Id, victim.Id, elsewhere, elsewhereSession);
        return new World(victim, phone, hereSession, here, unknown, elsewhereSession, elsewhere, colleague.Id, colleaguePhone, colleagues, acting, actingCsrf);
    }

    // expected OK: any success (some answer 204).
    private async Task EndAsync(World world, string path, HttpStatusCode expected)
    {
        if (IsBreakGlass(path)) { await BreakGlassAsync(path, world.Victim.Email); return; }
        const string password = ApiEndToEndFixture.Password;
        var (method, tail, body) = path switch
        {
            "sessions" => (HttpMethod.Post, "sessions/revoke", (object)new { password }),
            "role" => (HttpMethod.Put, "role", new { role = "READONLY", password }),
            "disable" or "enable" => (HttpMethod.Put, "status", new { active = path == "enable", password }),
            _ => (HttpMethod.Post, path, new { password })
        };
        using var answer = await world.Owner.SendAsync(ApiTestHost.Json(method, $"/api/v1/settings/users/{world.Victim.Id}/{tail}", world.OwnerCsrf, body));
        Assert.True(expected == HttpStatusCode.OK ? answer.IsSuccessStatusCode : answer.StatusCode == expected, $"{(int)answer.StatusCode}: {await answer.Content.ReadAsStringAsync()}");
        if (path == "sessions" && answer.IsSuccessStatusCode) Assert.Equal(["revoked"], (await answer.Content.ReadFromJsonAsync<JsonElement>()).EnumerateObject().Select(x => x.Name));
    }

    private static bool IsBreakGlass(string path) => path is BreakGlassMfa or BreakGlassPassword;

    private async Task BreakGlassAsync(string path, string email)
    {
        const string authorization = "MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED";
        var before = Environment.GetEnvironmentVariable(authorization);
        Environment.SetEnvironmentVariable(authorization, "true");
        try
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<BreakGlassService>();
            if (path == BreakGlassMfa) await service.ResetMfaAsync(email, "session end test", CancellationToken.None);
            else await service.ResetPasswordAsync(email, "session end test", CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(authorization, before); }
    }

    private async Task WithRefusedPhoneRemovalAsync(Func<Task> work)
    {
        await InScope(db => db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION ops.test_refuse_phone_removal() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused by the test'; END $$;
            CREATE TRIGGER test_refuse_phone_removal BEFORE DELETE ON ops.push_devices FOR EACH ROW EXECUTE FUNCTION ops.test_refuse_phone_removal();
            """));
        try { await work(); }
        finally { await InScope(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER test_refuse_phone_removal ON ops.push_devices; DROP FUNCTION ops.test_refuse_phone_removal();")); }
    }

    // Until a statement waits for a row the holder's open transaction has locked.
    private async Task UntilARequestWaitsForAsync(AppDbContext holder)
    {
        var pid = (await holder.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).ToListAsync())[0];
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        for (var until = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < until; await Task.Delay(25))
            if ((await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))""").ToListAsync())[0] > 0) return;
        Assert.Fail("No request waited for the held row.");
    }

    private static string NewToken() => PushDevicePostgreSqlTests.NewToken();

    private static async Task<HttpStatusCode> MeAsync(HttpClient client)
    {
        using var me = await client.GetAsync("/api/v1/auth/me");
        return me.StatusCode;
    }

    private static async Task RegisterFromAsync(HttpClient client, string csrf, string token)
    {
        using var answer = await client.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/notifications/push/device", csrf, new { token, environment = PushEnvironments.Production }));
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
    }

    private async Task<(HttpClient Client, string Csrf)> SignInAsync((Guid Id, string Email) user)
    {
        var client = fixture.Host!.ClientFromOwnNetwork();
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = user.Email, password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private async Task<(Guid Id, string Email)> NewUserAsync(MembershipRole role)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = PushTestData.NewUser();
        user.ForcePasswordChange = false;
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(user, ApiEndToEndFixture.Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = user.Id, Role = role, CreatedAt = user.CreatedAt, UpdatedAt = user.CreatedAt });
        await db.SaveChangesAsync();
        return (user.Id, user.Email!);
    }

    private async Task<Guid> AddSessionAsync(Guid user, Guid? tenant, bool expired = false)
    {
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var end = now.AddDays(expired ? -1 : 1);
        await InScope(async db =>
        {
            db.UserSessions.Add(new UserSession { Id = id, UserId = user, TenantId = tenant, State = SessionState.Active, TokenHash = $"test-{id:N}", IssuedAt = now.AddDays(-2), LastSeenAt = now.AddDays(-2), ExpiresAt = end, AbsoluteExpiresAt = end });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task RegisterAsync(Guid tenant, Guid user, string token, Guid? session) => InScope(async db =>
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PushDeviceStore.RegisterAsync(db, tenant, user, session, token, PushEnvironments.Production, DateTimeOffset.UtcNow, CancellationToken.None);
        await transaction.CommitAsync();
    });

    private async Task<bool> RegisteredAsync(string token)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PushDevices.AnyAsync(x => x.DeviceToken == token);
    }

    private async Task<SessionState> StateAsync(Guid session)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserSessions.Where(x => x.Id == session).Select(x => x.State).SingleAsync();
    }

    // What the administrator's change on this user left in the audit log (the host's command writes its own row, without a workspace).
    private async Task<List<string>> AuditAsync(Guid user)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs
            .Where(x => x.TenantId == fixture.TenantId && x.TargetType == "User" && x.TargetId == user.ToString("D") && x.Action.StartsWith("USER_")).Select(x => x.Reason!).ToListAsync();
    }

    private async Task InScope(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
