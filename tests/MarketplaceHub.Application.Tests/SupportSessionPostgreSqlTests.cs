using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Paneline Gir" (SupportSessionService): the platform administrator looks at a firm's panel in place of his own, changes only its settings
// (SupportSessionPostgreSqlTests.Settings.cs), and gets his own session back. TwoTenantRouteSweepPostgreSqlTests.Support calls every address in such a session.
[Collection("postgres-integration")]
public sealed partial class SupportSessionPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Orders = "/api/v1/orders?page=1&pageSize=20";
    private const string End = "/api/v1/auth/support/end";
    private const string Ended = SupportSessionMiddleware.EndedCode;

    [PostgreSqlFact]
    public async Task HeLooksAtTheFirm_ChangesNothing_AndGetsHisOwnSessionBack()
    {
        var (firm, _) = await SeedFirmAsync();
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_IS_OWN"), await EnterAsync(client, csrf, fixture.TenantId, codes[1]));
            Assert.Equal((HttpStatusCode.NotFound, "PLATFORM_TENANT_NOT_FOUND"), await EnterAsync(client, csrf, Guid.CreateVersion7(), codes[2]));
            Assert.False((await MeAsync(client)).GetProperty("support").ValueKind == JsonValueKind.Object);

            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, firm, codes[3])).Status);
            var me = await MeAsync(client);
            Assert.Equal((firm, "ADMINISTRATOR", "Öteki Firma", false, false), (me.GetProperty("tenantId").GetGuid(), me.GetProperty("role").GetString(), me.GetProperty("workspaceName").GetString(),
                me.GetProperty("platformAdministrator").GetBoolean(), me.GetProperty("hostWorkspace").GetBoolean()));
            Assert.Equal("Öteki Firma", me.GetProperty("support").GetProperty("tenantName").GetString());
            Assert.InRange(me.GetProperty("support").GetProperty("endsAt").GetDateTimeOffset(), DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));

            Assert.Equal((HttpStatusCode.OK, null), await SendAsync(client, HttpMethod.Get, Orders));
            foreach (var (method, path) in new[]
                     {
                         (HttpMethod.Get, "/api/v1/platform/tenants"), (HttpMethod.Get, "/api/v1/auth/sessions"), (HttpMethod.Put, "/api/v1/settings/alert-email"),
                         (HttpMethod.Post, $"/api/v1/platform/tenants/{firm}/support-session"), (HttpMethod.Post, "/api/v1/auth/sessions/revoke-others"), (HttpMethod.Post, "/api/v1/orders/no-such-address")
                     })
                Assert.Equal((HttpStatusCode.Forbidden, SupportSessionMiddleware.RefusedCode), await SendAsync(client, method, path, csrf));

            // The firm is told nothing (only the Admin Paneli's history has it), and he is no member of it.
            await using (var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm))
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.False(await db.PanelNotifications.AnyAsync(row => row.TenantId == firm));
                Assert.Equal(1, await db.TenantMemberships.CountAsync(row => row.TenantId == firm));
            }

            var token = Cookie(client);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, End, csrf)).Status);
            me = await MeAsync(client);
            Assert.Equal((fixture.TenantId, "OWNER", true), (me.GetProperty("tenantId").GetGuid(), me.GetProperty("role").GetString(), me.GetProperty("platformAdministrator").GetBoolean()));
            Assert.Equal(JsonValueKind.Null, me.GetProperty("support").ValueKind);
            // Another tab that also goes back finds it given back.
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, End, csrf)).Status);
            // The spent token opens nothing.
            Assert.Equal((HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED"), await WithTokenAsync(client, token, HttpMethod.Post, End, csrf));
            Assert.Equal(HttpStatusCode.Unauthorized, (await WithTokenAsync(client, token, HttpMethod.Get, Orders)).Status);

            await using (var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm))
            {
                var history = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.AsNoTracking().Where(row => row.TenantId == firm).OrderBy(row => row.CreatedAt).Select(row => new { row.Action, row.Reason }).ToListAsync();
                Assert.Equal([(TenantLifecycleService.SupportEnteredAction, SupportSessionService.EnteredText), (TenantLifecycleService.SupportLeftAction, "Yalnız baktı, 1 dakika kaldı.")], history.Select(row => (row.Action, row.Reason!)));
            }
            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/platform/tenants/{firm}");
            Assert.Equal([TenantLifecycleService.SupportLeftAction, TenantLifecycleService.SupportEnteredAction], detail.GetProperty("history").EnumerateArray().Select(row => row.GetProperty("action").GetString()));
        }
    }

    // He is asked for the code alone, and nothing opens without one: not for the password, not for a code that was used, not on an account whose
    // authenticator is off. The fifth wrong one ends his session.
    [PostgreSqlFact]
    public async Task TheCodeAloneOpensIt_OnceEach_AndNothingElseDoes()
    {
        var (firm, _) = await SeedFirmAsync();
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            var enter = $"/api/v1/platform/tenants/{firm}/support-session";
            Task<(HttpStatusCode Status, string? Code)> TryAsync(object body) => SendAsync(client, ApiTestHost.Json(HttpMethod.Post, enter, csrf, body));
            var refused = (HttpStatusCode.Unauthorized, "SECOND_FACTOR_FAILED");
            Assert.Equal(refused, await TryAsync(new { password = ApiEndToEndFixture.Password }));
            Assert.Equal(refused, await TryAsync(new { code = "", recoveryCode = " " }));

            // The authenticator's own code (the setup used this step's, so the next one is typed), and the same one again.
            var secret = await SecretAsync();
            var code = TotpService.Generate(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / TotpService.StepSeconds + 1);
            Assert.Equal((HttpStatusCode.NoContent, null), await TryAsync(new { code }));
            Assert.Equal((HttpStatusCode.NoContent, null), await SendAsync(client, HttpMethod.Post, End, csrf));
            // A right code cleared the two wrong ones in his session.
            await InDb(async db => Assert.Equal(0, await Sessions(db).Where(row => row.State == SessionState.Active).Select(row => row.MfaFailedAttempts).SingleAsync()));
            Assert.Equal(refused, await TryAsync(new { code }));
            Assert.Equal((HttpStatusCode.NoContent, null), await TryAsync(new { recoveryCode = codes[0] }));
            Assert.Equal((HttpStatusCode.NoContent, null), await SendAsync(client, HttpMethod.Post, End, csrf));
            Assert.Equal(refused, await TryAsync(new { recoveryCode = codes[0] }));
            Assert.Equal([TenantLifecycleService.SupportEnteredAction, TenantLifecycleService.SupportLeftAction, TenantLifecycleService.SupportEnteredAction, TenantLifecycleService.SupportLeftAction], await HistoryAsync(firm));

            // Without an authenticator there is no way in, whatever is sent.
            await SetAuthenticatorAsync(TotpState.Disabled);
            foreach (var body in new object[] { new { password = ApiEndToEndFixture.Password }, new { recoveryCode = codes[1] } })
                Assert.Equal((HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED"), await TryAsync(body));
            await SetAuthenticatorAsync(TotpState.Enabled);
        }

        (client, csrf, _) = await StartAsync();
        using (client)
        {
            for (var wrong = 1; wrong <= 4; wrong++) Assert.Equal((HttpStatusCode.Unauthorized, "SECOND_FACTOR_FAILED"), await EnterAsync(client, csrf, firm, "AAAA-AAAA-AAAA"));
            using var last = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/platform/tenants/{firm}/support-session", csrf, new { recoveryCode = "AAAA-AAAA-AAAA" }));
            Assert.Equal((HttpStatusCode.Unauthorized, "MFA_ATTEMPTS_EXCEEDED"), (last.StatusCode, (await ApiTestHost.ProblemAsync(last)).GetProperty("code").GetString()));
            await InDb(async db => Assert.False(await Sessions(db).AnyAsync(row => row.State == SessionState.Active)));
        }
    }

    // Wrong tries from a network that brought it a block (the step-ups that ask for the password count towards it too): not even a right code is
    // looked at, and the try is written down. A right code before that cleared only the session's own count, never the network's.
    [PostgreSqlFact]
    public async Task ABlockedNetworkMayNotTryACode_AndARightCodeClearsNoWrongPassword()
    {
        var (firm, _) = await SeedFirmAsync();
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            async Task WrongPasswordsAsync(int count)
            {
                for (var index = 0; index < count; index++)
                    Assert.Equal((HttpStatusCode.Unauthorized, "REAUTHENTICATION_FAILED"),
                        await SendAsync(client, ApiTestHost.Json(HttpMethod.Post, $"/api/v1/platform/tenants/{firm}/close", csrf, new { reason = "deneme", password = "yanlis-parola", recoveryCode = codes[1] })));
            }
            await WrongPasswordsAsync(SignInThrottle.FailuresPerBlock - 1);
            Assert.Equal((HttpStatusCode.NoContent, null), await EnterAsync(client, csrf, firm, codes[0]));
            Assert.Equal((HttpStatusCode.NoContent, null), await SendAsync(client, HttpMethod.Post, End, csrf));
            await WrongPasswordsAsync(1);
            Assert.Equal((HttpStatusCode.TooManyRequests, "RATE_LIMITED"), await EnterAsync(client, csrf, firm, codes[1]));
            await InDb(async db =>
            {
                var session = (await Sessions(db).Where(row => row.State == SessionState.Active).Select(row => row.Id).SingleAsync()).ToString("D");
                Assert.Equal(1, await db.AuditLogs.AcrossTenants("AuditLog@SupportSessionPostgreSqlTests").CountAsync(row => row.TargetId == session && row.Action == AuthAudit.MfaFailed && row.Reason!.StartsWith("recovery-code; network-blocked;")));
            });
        }
    }

    private async Task<byte[]> SecretAsync()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var email = fixture.Email(MembershipRole.Owner);
        var user = await db.Users.Where(row => row.Email == email).Select(row => row.Id).SingleAsync();
        var stored = await db.UserSecurities.Where(row => row.UserId == user).Select(row => row.ProtectedTotpSecret).SingleAsync();
        return AuthEndpoints.UnprotectTotp(scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>(), user, stored!);
    }

    private Task SetAuthenticatorAsync(TotpState state) => InDb(db =>
        db.UserSecurities.Where(row => db.Users.Any(user => user.Id == row.UserId && user.Email == fixture.Email(MembershipRole.Owner))).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, state)));

    // His own panel left open in another tab names his own workspace (X-Screen-Account): it reads and writes nothing in the firm's, and the
    // firm's panel left open names the firm and reaches nothing of his own.
    [PostgreSqlFact]
    public async Task ATabOfTheOtherPanelIsRefused()
    {
        var (firm, _) = await SeedFirmAsync();
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            var user = (await MeAsync(client)).GetProperty("id").GetGuid();
            var (own, theirs) = ($"{fixture.TenantId}:{user}", $"{firm}:{user}");
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, Orders, screen: own)).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, firm, codes[0])).Status);

            foreach (var (method, path) in new[] { (HttpMethod.Get, Orders), (HttpMethod.Put, "/api/v1/settings/shipping-label") })
                Assert.Equal((HttpStatusCode.Unauthorized, ScreenAccount.RefusalCode), await SendAsync(client, method, path, csrf, own));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, Orders, screen: theirs)).Status);
            // It did not end the look either.
            Assert.Equal(firm, (await MeAsync(client)).GetProperty("tenantId").GetGuid());

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, End, csrf, theirs)).Status);
            foreach (var (method, path) in new[] { (HttpMethod.Get, Orders), (HttpMethod.Put, "/api/v1/settings/shipping-label") })
                Assert.Equal((HttpStatusCode.Unauthorized, ScreenAccount.RefusalCode), await SendAsync(client, method, path, csrf, theirs));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, Orders, screen: own)).Status);
        }
    }

    // Whatever ends the look, the browser hears that it is over: it is never his own session instead.
    [PostgreSqlFact]
    public async Task AnEndedLookIsRefused_AndGivesHisOwnSessionBackOnlyWhenAsked()
    {
        var (firm, _) = await SeedFirmAsync();
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            var used = 0;
            foreach (var (name, end, undo, given) in new (string, Func<AppDbContext, Task>, Func<AppDbContext, Task>, bool)[]
                     {
                         ("the hour is over", db => Looks(db).ExecuteUpdateAsync(set => set.SetProperty(row => row.AbsoluteExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))), _ => Task.CompletedTask, true),
                         ("unused for fifteen minutes", db => Looks(db).ExecuteUpdateAsync(set => set.SetProperty(row => row.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))), _ => Task.CompletedTask, true),
                         ("ended from elsewhere", db => Looks(db).ExecuteUpdateAsync(set => set.SetProperty(row => row.State, SessionState.Revoked)), _ => Task.CompletedTask, true),
                         ("the firm was closed", db => db.Tenants.Where(row => row.Id == firm).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Disabled)),
                             db => db.Tenants.Where(row => row.Id == firm).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Active)), true),
                         ("no platform administrator any more", db => db.PlatformAdministrators.ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow)),
                             db => db.PlatformAdministrators.ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, (DateTimeOffset?)null)), true),
                         // Last: he has to sign in again.
                         ("his own session was ended", db => Sessions(db).Where(row => row.SupportOfSessionId == null && row.TenantId == fixture.TenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.State, SessionState.Revoked)), _ => Task.CompletedTask, false)
                     })
            {
                Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, firm, codes[used++])).Status);
                Assert.True(await HubKeepsAsync(firm), name);
                await InDb(end);
                Assert.False(await HubKeepsAsync(firm), name);
                foreach (var (method, path) in new[] { (HttpMethod.Get, "/api/v1/auth/me"), (HttpMethod.Get, Orders), (HttpMethod.Put, "/api/v1/settings/shipping-label"), (HttpMethod.Post, "/hubs/operations/negotiate?negotiateVersion=1") })
                    Assert.Equal((HttpStatusCode.Unauthorized, Ended, name), await SendAsync(client, method, path, csrf) is var (status, code) ? (status, code, name) : default);
                csrf = await fixture.Host!.CsrfAsync(client);
                await InDb(undo);
                Assert.Equal((given ? HttpStatusCode.NoContent : HttpStatusCode.Unauthorized, name), ((await SendAsync(client, HttpMethod.Post, End, csrf)).Status, name));
                if (given) Assert.Equal(fixture.TenantId, (await MeAsync(client)).GetProperty("tenantId").GetGuid());
            }
        }
    }

    [PostgreSqlFact]
    public async Task ItIsOneFirmAtATime_NotAClosedOne_AndOnlyWhereItIsOn()
    {
        var ((first, _), (second, _)) = (await SeedFirmAsync(), await SeedFirmAsync());
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            await InDb(db => db.Tenants.Where(row => row.Id == second).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Disabled)));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_CLOSED"), await EnterAsync(client, csrf, second, codes[0]));
            await InDb(db => db.Tenants.Where(row => row.Id == second).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Active)));
            var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
            configuration[SupportSessionService.EnabledKey] = "false";
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_SUPPORT_OFF"), await EnterAsync(client, csrf, first, codes[1]));
            configuration[SupportSessionService.EnabledKey] = "true";

            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, first, codes[2])).Status);
            var earlier = Cookie(client);
            // Looking at the firm keeps his own session alive, and his own idle time is not the look's.
            await InDb(db => Sessions(db).Where(row => row.State == SessionState.Active).ExecuteUpdateAsync(set => set.SetProperty(row => row.LastSeenAt, DateTimeOffset.UtcNow.AddMinutes(-10)).SetProperty(row => row.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(2))));
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, Orders)).Status);
            await InDb(async db =>
            {
                var now = DateTimeOffset.UtcNow;
                Assert.InRange((await Looks(db).AsNoTracking().SingleAsync(row => row.State == SessionState.Active)).ExpiresAt, now.AddMinutes(13), now.AddMinutes(16));
                Assert.True((await Sessions(db).AsNoTracking().Where(row => row.SupportOfSessionId == null && row.State == SessionState.Active).MaxAsync(row => row.ExpiresAt)) > now.AddMinutes(20));
            });
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, End, csrf)).Status);
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, second, codes[3])).Status);
            Assert.Equal(second, (await MeAsync(client)).GetProperty("tenantId").GetGuid());
            Assert.Equal(HttpStatusCode.Unauthorized, (await WithTokenAsync(client, earlier, HttpMethod.Get, Orders)).Status);

            // Signing out there signs him out altogether.
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout", csrf)).Status);
            await InDb(async db => Assert.False(await Sessions(db).AnyAsync(row => row.State == SessionState.Active)));
            Assert.Equal([TenantLifecycleService.SupportEnteredAction, TenantLifecycleService.SupportLeftAction], await HistoryAsync(second));

            // Ended by a password change or another device, never gone back from: the next look records it.
            var (again, _) = await SeedFirmAsync();
            var support = fixture.Host!.Services.GetRequiredService<SupportSessionService>();
            await InDb(async db =>
            {
                var look = await Looks(db).AsNoTracking().FirstAsync();
                foreach (var next in new[] { again, first })
                {
                    Assert.Equal(PlatformSupportEntry.Done, (await support.EnterAsync(next, look.UserId, look.SupportOfSessionId!.Value, 0, TimeSpan.FromMinutes(15), "x", CancellationToken.None)).Outcome);
                    await Looks(db).Where(row => row.TenantId == again).ExecuteUpdateAsync(set => set.SetProperty(row => row.State, SessionState.Revoked).SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow));
                }
            });
            Assert.Equal([TenantLifecycleService.SupportEnteredAction, TenantLifecycleService.SupportLeftAction], await HistoryAsync(again));
        }
    }

    // However the look ends, the firm's history says so once; and "Çıkış Yap" never leaves his own session open behind a look that is over.
    [PostgreSqlFact]
    public async Task EveryLeavingIsRecordedOnce_AndSigningOutAfterTheHourEndsHisOwnSessionToo()
    {
        var ((first, _), (second, _)) = (await SeedFirmAsync(), await SeedFirmAsync());
        var (client, csrf, codes) = await StartAsync();
        string[] once = [TenantLifecycleService.SupportEnteredAction, TenantLifecycleService.SupportLeftAction];
        using (client)
        {
            // Another browser of his enters the second firm while this one looks at the first.
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, first, codes[0])).Status);
            var (user, own) = (Guid.Empty, Guid.Empty);
            await InDb(async db => { var look = await Looks(db).AsNoTracking().SingleAsync(row => row.State == SessionState.Active); (user, own) = (look.UserId, look.SupportOfSessionId!.Value); });
            var support = fixture.Host!.Services.GetRequiredService<SupportSessionService>();
            Assert.Equal(PlatformSupportEntry.Done, (await support.EnterAsync(second, user, own, 0, TimeSpan.FromMinutes(15), "x", CancellationToken.None)).Outcome);
            Assert.Equal(once, await HistoryAsync(first));
            Assert.Equal((HttpStatusCode.Unauthorized, Ended), await SendAsync(client, HttpMethod.Get, Orders));
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, End, await fixture.Host!.CsrfAsync(client))).Status);
            Assert.Equal(once, await HistoryAsync(first));

            // The look at the second firm was left without going back. The next one, at the same firm, records it before itself.
            csrf = await fixture.Host!.CsrfAsync(client);
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, second, codes[1])).Status);
            Assert.Equal(once.Append(TenantLifecycleService.SupportEnteredAction), await HistoryAsync(second));
            await InDb(db => Looks(db).ExecuteUpdateAsync(set => set.SetProperty(row => row.AbsoluteExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))));
            csrf = await fixture.Host!.CsrfAsync(client);
            var over = Cookie(client);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout", csrf)).Status);
            Assert.Equal(once.Concat(once), await HistoryAsync(second));
            await InDb(async db => Assert.False(await Sessions(db).AnyAsync(row => row.State == SessionState.Active && row.SupportOfSessionId == null)));
            Assert.Equal(HttpStatusCode.Unauthorized, (await WithTokenAsync(client, over, HttpMethod.Post, End)).Status);
        }
    }

    // The third barrier: a read that would ask with the firm's keys sends nothing.
    [PostgreSqlFact]
    public async Task InALookNoRequestGoesOut()
    {
        using var client = fixture.Host!.Services.GetRequiredService<IHttpClientFactory>().CreateClient("TrendyolEFaturamDocument");
        using (SupportView.Begin())
            Assert.True(SupportView.Refused(await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("https://example.invalid/"))));
        Assert.False(SupportView.Refused(await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("https://example.invalid/"))));
    }

    // The second barrier: whatever gets past the middleware is refused by the database, and the connection is an ordinary one afterwards.
    [PostgreSqlFact]
    public async Task InALookTheDatabaseTakesNoWrite_HoweverItIsSent()
    {
        var (firm, _) = await SeedFirmAsync();
        var writes = new Func<AppDbContext, Task>[]
        {
            db => { db.AuditLogs.Add(new AuditLog { TenantId = firm, Action = "X", TargetType = "X", TargetId = "X", Reason = "x", CorrelationId = "x", CreatedAt = DateTimeOffset.UtcNow }); return db.SaveChangesAsync(); },
            db => db.Tenants.Where(row => row.Id == firm).ExecuteUpdateAsync(set => set.SetProperty(row => row.DisplayName, "X")),
            db => db.Database.ExecuteSqlAsync($"UPDATE iam.tenants SET \"DisplayName\" = 'X' WHERE \"Id\" = {firm}"),
            async db => { await using var transaction = await db.Database.BeginTransactionAsync(); await db.Database.ExecuteSqlAsync($"UPDATE iam.tenants SET \"DisplayName\" = 'X' WHERE \"Id\" = {firm}"); await transaction.CommitAsync(); }
        };
        foreach (var write in writes)
        {
            using (SupportView.Begin())
            {
                var refused = await Assert.ThrowsAnyAsync<Exception>(() => InFirmAsync(firm, write));
                Assert.True(SupportView.Refused(refused), refused.ToString());
                await InFirmAsync(firm, async db => Assert.Equal("Öteki Firma", await db.Tenants.Where(row => row.Id == firm).Select(row => row.DisplayName).SingleAsync()));
            }
            Assert.False(SupportView.IsOpen);
        }
        // More than the pool gave out above.
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => InFirmAsync(firm, db => db.Tenants.Where(row => row.Id == firm).ExecuteUpdateAsync(set => set.SetProperty(row => row.DisplayName, "Yeni Ad")))));
    }

    private async Task<(HttpClient Client, string Csrf, string[] Codes)> StartAsync()
    {
        var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
        // Each test starts without the writes another one allowed.
        (configuration[SupportSessionService.EnabledKey], configuration["FeatureFlags:ExternalWrites"]) = ("true", "false");
        await InDb(db => Sessions(db).ExecuteUpdateAsync(set => set.SetProperty(row => row.State, SessionState.Revoked)));
        return await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
    }

    private IQueryable<UserSession> Sessions(AppDbContext db) =>
        db.UserSessions.AcrossTenants("UserSession@SupportSessionPostgreSqlTests.Sessions").Where(row => db.Users.Any(user => user.Id == row.UserId && user.Email == fixture.Email(MembershipRole.Owner)));

    private IQueryable<UserSession> Looks(AppDbContext db) => Sessions(db).Where(row => row.SupportOfSessionId != null);

    private async Task<string[]> HistoryAsync(Guid firm)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm);
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.AsNoTracking().Where(row => row.TenantId == firm && row.Action.StartsWith("TENANT_SUPPORT_")).OrderBy(row => row.CreatedAt).Select(row => row.Action).ToArrayAsync();
    }

    private async Task<bool> HubKeepsAsync(Guid firm)
    {
        var kept = false;
        await InDb(async db =>
        {
            var look = await Looks(db).AsNoTracking().OrderByDescending(row => row.IssuedAt).FirstAsync();
            kept = (await OperationsSessionCheck.ValidSessions(db, [look.Id], DateTimeOffset.UtcNow).ToListAsync()).Count == 1;
            Assert.Equal(firm, look.TenantId);
        });
        return kept;
    }

    private async Task<(Guid Firm, Guid Owner)> SeedFirmAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var (firm, owner) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await InDb(async db =>
        {
            db.Tenants.Add(new Tenant { Id = firm, Code = $"look-{firm:N}"[..20], DisplayName = "Öteki Firma", CreatedAt = now, UpdatedAt = now });
            db.Users.Add(new() { Id = owner, UserName = $"{owner:N}@example.invalid", NormalizedUserName = $"{owner:N}@EXAMPLE.INVALID", Email = $"{owner:N}@example.invalid", NormalizedEmail = $"{owner:N}@EXAMPLE.INVALID", DisplayName = "Ayşe Örnek", SecurityStamp = "x", CreatedAt = now, UpdatedAt = now });
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = firm, UserId = owner, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        });
        return (firm, owner);
    }

    private async Task InDb(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private async Task InFirmAsync(Guid firm, Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(firm);
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    // The client keeps its cookies itself, as a browser does; each answer's Set-Cookie is remembered for the replays.
    private readonly Dictionary<HttpClient, string> tokens = [];

    private string Cookie(HttpClient client) => tokens[client];

    private static Task<JsonElement> MeAsync(HttpClient client) => client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");

    private Task<(HttpStatusCode Status, string? Code)> EnterAsync(HttpClient client, string csrf, Guid firm, string? recoveryCode) =>
        SendAsync(client, ApiTestHost.Json(HttpMethod.Post, $"/api/v1/platform/tenants/{firm}/support-session", csrf, new { recoveryCode }));

    private Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, HttpMethod method, string path, string? csrf = null, string? screen = null)
    {
        var request = ApiTestHost.Json(method, path, method == HttpMethod.Get ? null : csrf, method == HttpMethod.Get ? null : new { });
        if (screen is not null) request.Headers.Add(ScreenAccount.HeaderName, screen);
        return SendAsync(client, request);
    }

    private async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        using (request)
        using (var response = await client.SendAsync(request))
        {
            var set = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(value => value.StartsWith($"{SessionAuthMiddleware.PilotLocalCookieName}=", StringComparison.Ordinal)) : null;
            if (set is not null) tokens[client] = set.Split(';')[0];
            // A refusal must not take the cookie away: without it his own session could not be given back.
            if (response.StatusCode == HttpStatusCode.Unauthorized) Assert.Null(set);
            return (response.StatusCode, response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
        }
    }

    // The same browser with an earlier session cookie.
    private async Task<(HttpStatusCode Status, string? Code)> WithTokenAsync(HttpClient client, string cookie, HttpMethod method, string path, string? csrf = null)
    {
        using var other = fixture.Host!.CreateClient(new() { HandleCookies = false });
        using var start = await other.GetAsync("/api/v1/auth/csrf");
        var token = (await start.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        var request = ApiTestHost.Json(method, path, method == HttpMethod.Get ? null : token, method == HttpMethod.Get ? null : new { });
        request.Headers.Add("Cookie", $"{start.Headers.GetValues("Set-Cookie").First().Split(';')[0]}; {cookie}");
        return await SendAsync(other, request);
    }
}
