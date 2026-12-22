using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Phone notifications through the real pipeline: the kind switches, registering and removing a phone, the owner's APNs key, and
// what removes a phone by itself (signing out, a disabled membership, a changed password).
[Collection("postgres-integration")]
public sealed class PushEndpointsPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Push = "/api/v1/notifications/push";
    private const string NewPassword = "Kx9#vTq2!mZr7Lw4";

    [PostgreSqlFact]
    public async Task AReadOnlyUserSeesTheDefaultsAndChangesTheSwitches()
    {
        var (client, csrf) = await SignIn(await NewUser(MembershipRole.ReadOnly));
        using var _ = client;
        var start = await Json(await client.GetAsync(Push), HttpStatusCode.OK);
        Assert.Equal(0, start.GetProperty("deviceCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, start.GetProperty("apnsKeyId").ValueKind);
        Assert.Equal([("NEW_ORDERS", true), ("CANCELLED_ORDERS", true), ("JOB_ERRORS", true), ("INVOICE_ERRORS", true)], Kinds(start));

        await Json(await Send(client, HttpMethod.Put, "/kinds", csrf, new { kinds = new Dictionary<string, bool> { ["NEW_ORDERS"] = false } }), HttpStatusCode.OK);
        var changed = await Json(await Send(client, HttpMethod.Put, "/kinds", csrf, new { kinds = new Dictionary<string, bool> { ["JOB_ERRORS"] = false, ["NEW_ORDERS"] = false } }), HttpStatusCode.OK);
        Assert.Equal([("NEW_ORDERS", false), ("CANCELLED_ORDERS", true), ("JOB_ERRORS", false), ("INVOICE_ERRORS", true)], Kinds(changed));
        Assert.Equal(Kinds(changed), Kinds(await Json(await client.GetAsync(Push), HttpStatusCode.OK)));
    }

    [PostgreSqlFact]
    public async Task QuarantineIsOfferedToElevatedRolesOnlyAndAnUnknownKindChangesNothing()
    {
        var (viewer, viewerCsrf) = await SignIn(await NewUser(MembershipRole.Operations));
        var (admin, adminCsrf) = await SignIn(await NewUser(MembershipRole.Administrator));
        using var _ = viewer;
        using var __ = admin;
        foreach (var body in new object[] { new { kinds = new Dictionary<string, bool> { ["NEW_ORDERS"] = false, ["ORDER_QUARANTINE"] = true } }, new { kinds = new Dictionary<string, bool> { ["NEW_ORDERS"] = false, ["NOPE"] = true } }, new { } })
        {
            using var refused = await Send(viewer, HttpMethod.Put, "/kinds", viewerCsrf, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        }
        Assert.Contains(("NEW_ORDERS", true), Kinds(await Json(await viewer.GetAsync(Push), HttpStatusCode.OK)));

        Assert.Contains(("ORDER_QUARANTINE", false), Kinds(await Json(await admin.GetAsync(Push), HttpStatusCode.OK)));
        var on = await Json(await Send(admin, HttpMethod.Put, "/kinds", adminCsrf, new { kinds = new Dictionary<string, bool> { ["ORDER_QUARANTINE"] = true } }), HttpStatusCode.OK);
        Assert.Contains(("ORDER_QUARANTINE", true), Kinds(on));
    }

    [PostgreSqlFact]
    public async Task APhoneIsRegisteredAndRemovedByItsOwnUserOnly()
    {
        var (user, other) = (await NewUser(MembershipRole.ReadOnly), await NewUser(MembershipRole.Operations));
        var (client, csrf) = await SignIn(user);
        var (stranger, strangerCsrf) = await SignIn(other);
        using var _ = client;
        using var __ = stranger;
        var token = PushDevicePostgreSqlTests.NewToken();
        for (var repeat = 0; repeat < 2; repeat++) await NoContent(await Send(client, HttpMethod.Put, "/device", csrf, Device(token.ToUpperInvariant())));

        var view = await client.GetAsync(Push);
        Assert.DoesNotContain(token, await view.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, (await Json(view, HttpStatusCode.OK)).GetProperty("deviceCount").GetInt32());

        await NoContent(await Send(stranger, HttpMethod.Post, "/device/remove", strangerCsrf, Device(token)));
        Assert.True(await Registered(token));
        for (var repeat = 0; repeat < 2; repeat++) await NoContent(await Send(client, HttpMethod.Post, "/device/remove", csrf, Device(token)));
        Assert.False(await Registered(token));
    }

    [PostgreSqlFact]
    public async Task ABadDeviceARequestWithoutCsrfAndOneWithoutASessionAreRefused()
    {
        var (client, csrf) = await SignIn(await NewUser(MembershipRole.ReadOnly));
        using var _ = client;
        var token = PushDevicePostgreSqlTests.NewToken();
        foreach (var body in new object[] { new { }, Device(token[..63]), Device(new string('a', 201)), Device("z" + token[1..]), new { token, environment = "TEST" }, new { token } })
        {
            using var refused = await Send(client, HttpMethod.Put, "/device", csrf, body);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.DoesNotContain(token[..60], await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var neighbour = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/logout", null)))
        using (var noCsrf = await Send(client, HttpMethod.Put, "/device", null, Device(token)))
        {
            Assert.Equal(neighbour.StatusCode, noCsrf.StatusCode);
            Assert.Equal((await ApiTestHost.ProblemAsync(neighbour)).GetProperty("code").GetString(), (await ApiTestHost.ProblemAsync(noCsrf)).GetProperty("code").GetString());
        }
        using var anonymous = fixture.Host!.ClientFromOwnNetwork();
        var anonymousCsrf = await fixture.Host.CsrfAsync(anonymous);
        foreach (var (method, path, body) in new (HttpMethod, string, object)[] { (HttpMethod.Put, "/device", Device(token)), (HttpMethod.Post, "/device/remove", Device(token)), (HttpMethod.Put, "/kinds", new { kinds = new { } }) })
        {
            using var refused = await Send(anonymous, method, path, anonymousCsrf, body);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
        Assert.False(await Registered(token));
    }

    [PostgreSqlFact]
    public async Task OnlyTheOwnerStoresTheApnsKeyAndNobodyGetsItBack()
    {
        var (owner, ownerCsrf) = await SignIn(await NewUser(MembershipRole.Owner));
        var (admin, adminCsrf) = await SignIn(await NewUser(MembershipRole.Administrator));
        using var _ = owner;
        using var __ = admin;
        var pem = PushApnsStorePostgreSqlTests.NewKey();
        var body = new { keyId = "ABCDE12345", teamId = "TEAM567890", privateKey = pem };
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete })
        {
            using var refused = await Send(admin, method, "/apns", adminCsrf, body);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
        using (var invalid = await Send(owner, HttpMethod.Put, "/apns", ownerCsrf, new { keyId = "ABCDE12345", teamId = "TEAM567890", privateKey = "x" }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.False((await Json(await owner.GetAsync(Push), HttpStatusCode.OK)).GetProperty("configured").GetBoolean());

        var saved = await Send(owner, HttpMethod.Put, "/apns", ownerCsrf, body);
        Assert.DoesNotContain(pem.Split('\n')[1].Trim(), await saved.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", await saved.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var view = await Json(saved, HttpStatusCode.OK);
        Assert.Equal((true, "ABCDE12345"), (view.GetProperty("configured").GetBoolean(), view.GetProperty("apnsKeyId").GetString()));
        var forAdmin = await Json(await admin.GetAsync(Push), HttpStatusCode.OK);
        Assert.Equal((true, JsonValueKind.Null), (forAdmin.GetProperty("configured").GetBoolean(), forAdmin.GetProperty("apnsKeyId").ValueKind));
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            Assert.Equal(new ApnsCredentials("ABCDE12345", "TEAM567890", pem), await scope.ServiceProvider.GetRequiredService<PushApnsStore>()
                .ReadAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), fixture.TenantId, CancellationToken.None));

        for (var repeat = 0; repeat < 2; repeat++) await NoContent(await Send(owner, HttpMethod.Delete, "/apns", ownerCsrf));
        Assert.False((await Json(await owner.GetAsync(Push), HttpStatusCode.OK)).GetProperty("configured").GetBoolean());
    }

    [PostgreSqlFact]
    public async Task SigningOutRemovesThePhoneItNamesWithOrWithoutALiveSession()
    {
        var user = await NewUser(MembershipRole.ReadOnly);
        var (live, expired) = (PushDevicePostgreSqlTests.NewToken(), PushDevicePostgreSqlTests.NewToken());
        await Register(fixture.TenantId, user.Id, live);
        await Register(fixture.TenantId, user.Id, expired);

        var (without, withoutCsrf) = await SignIn(user);
        using (without)
        {
            await NoContent(await without.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/logout", withoutCsrf)));
            using var me = await without.GetAsync("/api/v1/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        }
        Assert.True(await Registered(live));

        var (malformed, malformedCsrf) = await SignIn(user);
        using (malformed)
        {
            await NoContent(await malformed.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/logout", malformedCsrf, new { deviceToken = "not a token" })));
            using var me = await malformed.GetAsync("/api/v1/auth/me");
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        }

        var (named, namedCsrf) = await SignIn(user);
        using (named) await NoContent(await named.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/logout", namedCsrf, new { deviceToken = live.ToUpperInvariant() })));
        Assert.False(await Registered(live));
        Assert.True(await Registered(expired));

        var (late, lateCsrf) = await SignIn(user);
        using (late)
        {
            var past = DateTimeOffset.UtcNow.AddDays(-1);
            await InScope(db => db.UserSessions.Where(x => x.UserId == user.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExpiresAt, past).SetProperty(x => x.AbsoluteExpiresAt, past)));
            using (var me = await late.GetAsync("/api/v1/auth/me")) Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            await NoContent(await late.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/logout", lateCsrf, new { deviceToken = expired })));
        }
        Assert.False(await Registered(expired));
    }

    [PostgreSqlFact]
    public async Task DisablingAMembershipRemovesThisTenantsPhonesOnly()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (admin, csrf) = await SignIn(await NewUser(MembershipRole.Administrator));
        using (admin)
            await NoContent(await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, $"/api/v1/settings/users/{user.Id}/status", csrf, new { active = false, password = ApiEndToEndFixture.Password })));
        Assert.False(await Registered(here));
        Assert.True(await Registered(there));
    }

    [PostgreSqlFact]
    public async Task ChangingOnesOwnPasswordRemovesThePhonesOfEveryTenant()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (client, csrf) = await SignIn(user);
        using var _ = client;
        using (var refused = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/change-password", csrf, new { currentPassword = "Wrong-Password#2026", newPassword = NewPassword })))
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.True(await Registered(here));
        using (var changed = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/change-password", csrf, new { currentPassword = ApiEndToEndFixture.Password, newPassword = NewPassword })))
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.False(await Registered(here));
        Assert.False(await Registered(there));
    }

    [PostgreSqlFact]
    public async Task AnAdministratorsPasswordResetRemovesThePhonesOfEveryTenant()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (admin, csrf) = await SignIn(await NewUser(MembershipRole.Administrator));
        using (admin)
        using (var reset = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/settings/users/{user.Id}/password-reset", csrf, new { password = ApiEndToEndFixture.Password })))
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.False(await Registered(here));
        Assert.False(await Registered(there));
    }

    [PostgreSqlFact]
    public async Task TheBreakGlassPasswordResetRemovesThePhonesOfEveryTenant()
    {
        const string authorization = "MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED";
        var (user, here, there) = await UserWithTwoPhones();
        var before = Environment.GetEnvironmentVariable(authorization);
        Environment.SetEnvironmentVariable(authorization, "true");
        try
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<BreakGlassService>().ResetPasswordAsync(user.Email, "push test", CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(authorization, before); }
        Assert.False(await Registered(here));
        Assert.False(await Registered(there));
        using var client = fixture.Host.ClientFromOwnNetwork();
        using var old = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", await fixture.Host.CsrfAsync(client), new { email = user.Email, password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
    }

    [PostgreSqlFact]
    public async Task EndingOtherSessionsAndAuthenticatorChangesKeepThePhones()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (client, csrf) = await SignIn(user);
        using var _ = client;
        await NoContent(await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/sessions/revoke-others", csrf)));
        var secret = await ApiSecurityEndToEndTests.StartSetupAsync(client, csrf, new { password = ApiEndToEndFixture.Password });
        var codes = await ApiSecurityEndToEndTests.ConfirmAsync(client, csrf, secret);
        await NoContent(await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/mfa/disable", csrf, new { password = ApiEndToEndFixture.Password, recoveryCode = codes[0] })));
        Assert.True(await Registered(here));
        Assert.True(await Registered(there));
    }

    [PostgreSqlFact]
    public async Task AfterAPasswordChangeTheOtherSessionCannotRegisterItsPhoneAgain()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (client, csrf) = await SignIn(user);
        var (lost, lostCsrf) = await SignIn(user);
        using var _ = client;
        using var __ = lost;
        await NoContent(await Send(lost, HttpMethod.Put, "/device", lostCsrf, Device(here)));
        using (var changed = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/change-password", csrf, new { currentPassword = ApiEndToEndFixture.Password, newPassword = NewPassword })))
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        await AssertRefused(lost, lostCsrf, here);
        Assert.False(await Registered(here));
        Assert.False(await Registered(there));
    }

    // The session has no workspace yet and its user no longer belongs to one: the password is changed, the answer is the refusal.
    [PostgreSqlFact]
    public async Task APasswordChangeWithoutAnAvailableWorkspaceStillRemovesThePhones()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (client, csrf) = await SignIn(user);
        using var _ = client;
        await InScope(async db =>
        {
            await db.UserSessions.Where(x => x.UserId == user.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.TenantId, (Guid?)null));
            await db.TenantMemberships.Where(x => x.UserId == user.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, RecordStatus.Disabled));
        });
        using (var refused = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/change-password", csrf, new { currentPassword = ApiEndToEndFixture.Password, newPassword = NewPassword })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("TENANT_NOT_AVAILABLE", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
        }
        Assert.False(await Registered(here));
        Assert.False(await Registered(there));
    }

    // The client goes away while the other sessions are being ended (held here by a lock): the rest still happens, so the lost phone
    // neither keeps its registration nor a session to make a new one with.
    [PostgreSqlFact]
    public async Task APasswordChangeWhoseClientDisconnectsStillEndsTheSessionsAndRemovesThePhones()
    {
        var (user, here, there) = await UserWithTwoPhones();
        var (client, csrf) = await SignIn(user);
        var (lost, lostCsrf) = await SignIn(user);
        using var _ = client;
        using var __ = lost;
        var kept = await FirstSessionOf(user.Id);
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using var held = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT 1 FROM iam.user_sessions WHERE "UserId" = {user.Id} AND "Id" <> {kept} FOR UPDATE""");
            using var gone = new CancellationTokenSource();
            var change = client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/change-password", csrf, new { currentPassword = ApiEndToEndFixture.Password, newPassword = NewPassword }), gone.Token);
            await UntilARequestWaitsFor(db);
            await gone.CancelAsync();
            await Task.Delay(300);
            // The test server returns the abandoned call only when the request is over, so the row is released first.
            await held.RollbackAsync();
            await change.ContinueWith(_ => { }, TaskScheduler.Default);
        }
        for (var until = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < until && (await Registered(here) || await Registered(there));) await Task.Delay(50);
        Assert.False(await Registered(here));
        Assert.False(await Registered(there));
        await AssertRefused(lost, lostCsrf, here);
        Assert.False(await Registered(here));
    }

    // The registration passed the sign-in check while its session was still live; the session ends before it is stored.
    [PostgreSqlFact]
    public async Task ARegistrationInFlightWhenItsSessionIsRevokedIsRefused()
    {
        var user = await NewUser(MembershipRole.ReadOnly);
        var (client, csrf) = await SignIn(user);
        using var _ = client;
        // The session's last-seen time is written here, not by the request under test.
        await Json(await client.GetAsync(Push), HttpStatusCode.OK);
        var token = PushDevicePostgreSqlTests.NewToken();
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var revoking = await db.Database.BeginTransactionAsync();
        await db.UserSessions.Where(x => x.UserId == user.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.State, SessionState.Revoked));
        var registration = Send(client, HttpMethod.Put, "/device", csrf, Device(token));
        await UntilARequestWaitsFor(db);
        await revoking.CommitAsync();
        using var refused = await registration;
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.False(await Registered(token));
    }

    [PostgreSqlFact]
    public async Task TwoRemovalsOfTheApnsKeyAtOnceBothSucceedAndLeaveOneAuditRow()
    {
        var owner = await NewUser(MembershipRole.Owner);
        var (client, csrf) = await SignIn(owner);
        using var _ = client;
        for (var round = 1; round <= 10; round++)
        {
            await Json(await Send(client, HttpMethod.Put, "/apns", csrf, new { keyId = "ABCDE12345", teamId = "TEAM567890", privateKey = PushApnsStorePostgreSqlTests.NewKey() }), HttpStatusCode.OK);
            foreach (var answer in await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(client, HttpMethod.Delete, "/apns", csrf)))) await NoContent(answer);
            await InScope(async db => Assert.Equal(round, await db.AuditLogs.CountAsync(x => x.ActorUserId == owner.Id && x.Action == "PUSH_APNS_KEY_REMOVED")));
        }
    }

    [PostgreSqlFact]
    public async Task TheBadgeIsTheNumberThePushCarries()
    {
        var (viewerUser, ownerUser) = (await NewUser(MembershipRole.ReadOnly), await NewUser(MembershipRole.Owner));
        var (viewer, _) = await SignIn(viewerUser);
        var (owner, _) = await SignIn(ownerUser);
        using var __ = viewer;
        using var ___ = owner;
        var (viewerPhone, ownerPhone) = (PushDevicePostgreSqlTests.NewToken(), PushDevicePostgreSqlTests.NewToken());
        await Register(fixture.TenantId, viewerUser.Id, viewerPhone);
        await Register(fixture.TenantId, ownerUser.Id, ownerPhone);
        var (viewerBefore, ownerBefore) = (await Badge(viewer), await Badge(owner));

        var other = PushTestData.NewTenant();
        await InScope(async db =>
        {
            db.Tenants.Add(other);
            await db.SaveChangesAsync();
            await Notice(db, other.Id, NewOrder());
            await Notice(db, fixture.TenantId, NewOrder());
            await Notice(db, fixture.TenantId, OrderQuarantinePolicy.NoticeKey(Guid.NewGuid()));
            var (read, cleared, now) = (await Notice(db, fixture.TenantId, NewOrder()), await Notice(db, fixture.TenantId, NewOrder()), DateTimeOffset.UtcNow);
            foreach (var user in new[] { viewerUser.Id, ownerUser.Id })
            {
                await PanelNotificationService.MarkSharedAsync(db, fixture.TenantId, user, [read], now, null, CancellationToken.None);
                await PanelNotificationService.MarkSharedAsync(db, fixture.TenantId, user, [cleared], null, now, CancellationToken.None);
            }
        });
        // The viewer does not see the unreadable order.
        Assert.Equal((viewerBefore + 1, ownerBefore + 2), (await Badge(viewer), await Badge(owner)));

        using var apns = new FakeApns();
        using var clients = new ApnsClients(Options.Create(new ApnsOptions()), TimeProvider.System, () => apns);
        var store = new PushApnsStore(new EphemeralDataProtectionProvider(), TimeProvider.System);
        await InScope(async db =>
        {
            Assert.Null(await store.SaveAsync(db, fixture.TenantId, ownerUser.Id, "push-test", new("ABCDE12345", "TEAM567890", PushApnsStorePostgreSqlTests.NewKey()), CancellationToken.None));
            await new PushSender(db, store, clients, TimeProvider.System, NullLogger<PushSender>.Instance).RunPassAsync(CancellationToken.None);
            await store.RemoveAsync(db, fixture.TenantId, ownerUser.Id, "push-test", CancellationToken.None);
        });
        Assert.Equal([await Badge(viewer)], Sent(viewerPhone));
        Assert.Equal([await Badge(owner)], Sent(ownerPhone));

        IEnumerable<int> Sent(string token) => apns.Calls.Where(x => x.DeviceToken == token).Select(x => x.Payload.GetProperty("aps").GetProperty("badge").GetInt32()).Distinct();
        static async Task<int> Badge(HttpClient client) => (await Json(await client.GetAsync(Push + "/badge"), HttpStatusCode.OK)).GetProperty("count").GetInt32();
        static string NewOrder() => NewOrderNoticePolicy.ClientKey(Guid.NewGuid(), Guid.NewGuid());
        static async Task<Guid> Notice(AppDbContext db, Guid tenant, string key)
        {
            await ServerNotices.WriteAsync(db, new(tenant, key, PanelNotificationSeverities.Info, "ORDER", "Bildirim", "Bildirim", PlatformCode: "TRENDYOL", StoreName: "Ravencia", At: DateTimeOffset.UtcNow), ServerNotices.Repeat.Refresh, CancellationToken.None);
            return await db.PanelNotifications.Where(x => x.TenantId == tenant && x.ClientKey == key).Select(x => x.Id).SingleAsync();
        }
    }

    private static async Task AssertRefused(HttpClient client, string csrf, string token)
    {
        using var refused = await Send(client, HttpMethod.Put, "/device", csrf, Device(token));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    // Until a statement waits for a row the holder's open transaction has locked (its own backend, not any lock in the cluster).
    private async Task UntilARequestWaitsFor(AppDbContext holder)
    {
        var pid = (await holder.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).ToListAsync())[0];
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        for (var until = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < until; await Task.Delay(25))
            if ((await db.Database.SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))""").ToListAsync())[0] > 0) return;
        Assert.Fail("No request waited for the held row.");
    }

    private async Task<Guid> FirstSessionOf(Guid user)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserSessions.Where(x => x.UserId == user).OrderBy(x => x.IssuedAt).Select(x => x.Id).FirstAsync();
    }

    private static object Device(string token) => new { token, environment = "PRODUCTION" };

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? csrf, object? body = null) =>
        client.SendAsync(ApiTestHost.Json(method, Push + path, csrf, body));

    private static async Task NoContent(HttpResponseMessage response)
    {
        using (response) Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        using (response)
        {
            Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private static (string, bool)[] Kinds(JsonElement view) =>
        [.. view.GetProperty("kinds").EnumerateArray().Select(kind => (kind.GetProperty("kind").GetString()!, kind.GetProperty("enabled").GetBoolean()))];

    private async Task<(HttpClient Client, string Csrf)> SignIn((Guid Id, string Email) user)
    {
        var client = fixture.Host!.ClientFromOwnNetwork();
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = user.Email, password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private async Task<(Guid Id, string Email)> NewUser(MembershipRole role)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var email = $"push-{id:N}@example.invalid";
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(
            new ApplicationUser { Id = id, UserName = email, Email = email, DisplayName = "Push", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now }, ApiEndToEndFixture.Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        db.UserSecurities.Add(new UserSecurity { UserId = id, TotpState = TotpState.Disabled });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = id, Role = role, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return (id, email);
    }

    // A user of the fixture's tenant with a phone there and one registered in another tenant.
    private async Task<((Guid Id, string Email) User, string Here, string There)> UserWithTwoPhones()
    {
        var user = await NewUser(MembershipRole.Operations);
        var other = PushTestData.NewTenant();
        await InScope(async db =>
        {
            db.Tenants.Add(other);
            await db.SaveChangesAsync();
        });
        var (here, there) = (PushDevicePostgreSqlTests.NewToken(), PushDevicePostgreSqlTests.NewToken());
        await Register(fixture.TenantId, user.Id, here);
        await Register(other.Id, user.Id, there);
        return (user, here, there);
    }

    private Task Register(Guid tenant, Guid user, string token) => InScope(async db =>
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await PushDeviceStore.RegisterAsync(db, tenant, user, token, PushEnvironments.Production, DateTimeOffset.UtcNow, CancellationToken.None);
        await transaction.CommitAsync();
    });

    private async Task<bool> Registered(string token)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PushDevices.AnyAsync(x => x.DeviceToken == token);
    }

    private async Task InScope(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
