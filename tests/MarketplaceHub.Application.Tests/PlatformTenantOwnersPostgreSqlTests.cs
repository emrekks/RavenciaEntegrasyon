using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Settings;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A workspace opened by the platform administrator and handed to its owner (tenant plan 2.3): a new account with a one-time password, or an
// invitation to an account that exists, which may have no other workspace to sign in to.
[Collection("postgres-integration")]
public sealed class PlatformTenantOwnersPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Tenants = "/api/v1/platform/tenants";
    private const string NewPassword = "Kuzey-Ruzgar-Kapi#2027";

    [PostgreSqlFact]
    public async Task OpeningIsOffUntilTheInstallationSaysOtherwise()
    {
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var shortName = ShortName();
            var refused = await SendAsync(client, csrf, Tenants, Opening(shortName, $"{shortName}@example.invalid", codes[0]));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_OPENING_OFF"), (refused.Status, refused.Body.GetProperty("code").GetString()));
            Assert.False(await InDb(db => db.Tenants.AnyAsync(tenant => tenant.Code == shortName)));
            foreach (var path in new[] { Tenants, $"{Tenants}/{Guid.NewGuid()}/owner" })
                Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await SendAsync(client, csrf, path, Owner("someone@example.invalid", codes[1]), key: "")).Body.GetProperty("code").GetString());
        }
    }

    // Past a limit of the room (tenant plan 5.3) no new workspace is opened; the list says which.
    [PostgreSqlFact]
    public async Task AFullServerOpensNoNewWorkspace()
    {
        using var opening = OpeningOn();
        var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
        Directory.CreateDirectory(PrivateFileStorage.RootFrom(configuration));
        const string disk = InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Disk;
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            async Task<JsonElement> RoomAsync() => (await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("room");
            Assert.False((await RoomAsync()).GetProperty("full").GetBoolean());
            configuration[disk] = "0";
            var room = await RoomAsync();
            Assert.True(room.GetProperty("full").GetBoolean());
            Assert.Equal([InstallationRoomPolicy.Disk], room.GetProperty("measures").EnumerateArray().Where(measure => measure.GetProperty("over").GetBoolean()).Select(measure => measure.GetProperty("code").GetString()!));
            var shortName = ShortName();
            var refused = await SendAsync(client, csrf, Tenants, Opening(shortName, $"{shortName}@example.invalid", codes[0]));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_NO_ROOM"), (refused.Status, refused.Body.GetProperty("code").GetString()));
            Assert.False(await InDb(db => db.Tenants.AnyAsync(tenant => tenant.Code == shortName)));
        }
    }

    [PostgreSqlFact]
    public async Task ANewOwnerGetsAOneTimePassword_AndARepeatOpensNoSecondWorkspace()
    {
        using var opening = OpeningOn();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var shortName = ShortName();
            var email = $"{shortName}@example.invalid";
            Assert.Equal("INVALID_REQUEST", (await SendAsync(client, csrf, Tenants, Opening("Büyük Harf", email, null))).Body.GetProperty("code").GetString());
            // The administrator's own password and code are asked again.
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, csrf, Tenants, Opening(shortName, email, null))).Status);

            var key = Guid.NewGuid().ToString("N");
            var body = Opening(shortName, email, codes[0]);
            var opened = await SendAsync(client, csrf, Tenants, body, key);
            Assert.Equal((HttpStatusCode.OK, false), (opened.Status, opened.Body.GetProperty("invited").GetBoolean()));
            var password = opened.Body.GetProperty("temporaryPassword").GetString()!;
            var tenant = opened.Body.GetProperty("tenantId").GetGuid();
            // The same request again, and the same short name with a new one.
            Assert.DoesNotContain(password, (await SendAsync(client, csrf, Tenants, body, key)).Body.GetRawText(), StringComparison.Ordinal);
            Assert.Equal("PLATFORM_TENANT_CODE_TAKEN", (await SendAsync(client, csrf, Tenants, Opening(shortName, $"other-{email}", codes[1]))).Body.GetProperty("code").GetString());
            Assert.Equal(1, await InDb(db => db.Tenants.CountAsync(row => row.Code == shortName)));
            Assert.False(await InDb(db => db.Users.AnyAsync(user => user.Email == $"other-{email}")));

            // It has an owner now, who signs in, changes the password and works in his own workspace; the administrator is no member of it.
            Assert.Equal("PLATFORM_TENANT_HAS_OWNER", (await SendAsync(client, csrf, $"{Tenants}/{tenant}/owner", Owner($"x-{email}", codes[2]))).Body.GetProperty("code").GetString());
            var detail = await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{tenant}");
            Assert.Equal((email, true), (detail.GetProperty("owners")[0].GetProperty("email").GetString(), detail.GetProperty("owners")[0].GetProperty("passwordChangePending").GetBoolean()));
            Assert.Equal(TenantLifecycleService.OpenedAction, detail.GetProperty("history")[0].GetProperty("action").GetString());
            Assert.Equal(1, await InDb(db => db.TenantMemberships.CountAsync(member => member.TenantId == tenant)));
        }
    }

    [PostgreSqlFact]
    public async Task ANewOwnerSignsInWithTheOneTimePassword_AndTheAdministratorCanGiveAnother()
    {
        using var opening = OpeningOn();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var shortName = ShortName();
            var email = $"{shortName}@example.invalid";
            var opened = await SendAsync(client, csrf, Tenants, Opening(shortName, email, codes[0]));
            var tenant = opened.Body.GetProperty("tenantId").GetGuid();

            var first = await SignInAsync(email, opened.Body.GetProperty("temporaryPassword").GetString()!);
            Assert.Equal("PASSWORD_CHANGE_REQUIRED", first.State);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(first.Client, first.Csrf, "/api/v1/auth/change-password", new { currentPassword = opened.Body.GetProperty("temporaryPassword").GetString(), newPassword = NewPassword })).Status);
            Assert.Equal((tenant, "OWNER"), await MeAsync(first.Client));

            // Reset: his open session ends, the old password is over, and he and the workspace's administrator each find a notice of it.
            var owner = await InDb(db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync());
            var second = await InDb(db => db.Users.Where(user => user.Email == fixture.Email(MembershipRole.Administrator)).Select(user => user.Id).SingleAsync());
            await InDb(db => { db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant, UserId = second, Role = MembershipRole.Administrator, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }); return db.SaveChangesAsync(); });
            var reset = await SendAsync(client, csrf, $"{Tenants}/{tenant}/owners/{owner}/password-reset", new { reason = "Parolasını unuttu", password = ApiEndToEndFixture.Password, recoveryCode = codes[1] });
            Assert.Equal(HttpStatusCode.OK, reset.Status);
            using (var ended = await first.Client.GetAsync("/api/v1/auth/me")) Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
            Assert.Equal("", (await SignInAsync(email, NewPassword)).State);
            Assert.Equal("PASSWORD_CHANGE_REQUIRED", (await SignInAsync(email, reset.Body.GetProperty("temporaryPassword").GetString()!)).State);
            Assert.Equal(new[] { owner, second }.Order(), (await InDb(db => db.PanelNotifications.Where(row => row.TenantId == tenant && row.Title == PlatformTenantOwnerService.NoticeTitle).Select(row => row.UserId!.Value).ToListAsync())).Order());
            // Each finds it in the bell, his own copy only.
            foreach (var person in new[] { owner, second })
                Assert.Single(await InDb(db => new PanelNotificationService(db, TimeProvider.System).NewOrdersAsync(tenant, person, default)), notice => notice.Title == PlatformTenantOwnerService.NoticeTitle);
            await InDb(db => db.TenantMemberships.Where(row => row.TenantId == tenant && row.UserId == second).ExecuteDeleteAsync());
            Assert.Equal([TenantLifecycleService.OwnerPasswordResetAction, TenantLifecycleService.OpenedAction],
                (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{tenant}")).GetProperty("history").EnumerateArray().Select(row => row.GetProperty("action").GetString()!));

            // Only an owner of that workspace, and never the administrator's own account.
            var self = await InDb(db => db.Users.Where(user => user.Email == fixture.Email(MembershipRole.Owner)).Select(user => user.Id).SingleAsync());
            Assert.Equal("USER_IS_PLATFORM_ADMINISTRATOR", (await SendAsync(client, csrf, $"{Tenants}/{fixture.TenantId}/owners/{self}/password-reset", new { reason = "x", password = ApiEndToEndFixture.Password, recoveryCode = codes[2] })).Body.GetProperty("code").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, csrf, $"{Tenants}/{fixture.TenantId}/owners/{owner}/password-reset", new { reason = "x", password = ApiEndToEndFixture.Password, recoveryCode = codes[3] })).Status);
        }
    }

    // The owner lost the authenticator and the recovery codes: the platform administrator takes the second factor off, under the rules of the
    // password reset, and the password alone signs in again.
    [PostgreSqlFact]
    public async Task ALostAuthenticatorIsTakenOff_UnderTheRulesOfThePasswordReset()
    {
        using var opening = OpeningOn();
        await fixture.AsHostAsync();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var shortName = ShortName();
            var email = $"{shortName}@example.invalid";
            var opened = await SendAsync(client, csrf, Tenants, Opening(shortName, email, codes[0]));
            var tenant = opened.Body.GetProperty("tenantId").GetGuid();
            var temporary = opened.Body.GetProperty("temporaryPassword").GetString()!;
            var first = await SignInAsync(email, temporary);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(first.Client, first.Csrf, "/api/v1/auth/change-password", new { currentPassword = temporary, newPassword = NewPassword })).Status);
            var owner = await InDb(db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync());
            var path = $"{Tenants}/{tenant}/owners/{owner}/mfa-reset";
            object Body(int code) => new { reason = "Telefonunu kaybetti", password = ApiEndToEndFixture.Password, recoveryCode = codes[code] };

            // Without a second factor there is nothing to take off, and nothing happens.
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_OWNER_MFA_OFF"), await CodeAsync(path, Body(1)));
            Assert.Equal((tenant, "OWNER"), await MeAsync(first.Client));

            var secret = await ApiSecurityEndToEndTests.StartSetupAsync(first.Client, first.Csrf, new { password = NewPassword });
            // A setup he began and did not confirm is none that is on: nothing is taken off, and he can finish it.
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_OWNER_MFA_OFF"), await CodeAsync(path, Body(3)));
            var owned = await ApiSecurityEndToEndTests.ConfirmAsync(first.Client, first.Csrf, secret);
            Assert.Equal("MFA_CHALLENGE", (await SignInAsync(email, NewPassword)).State);

            // The administrator's own password and his own code: without one of them nothing changes.
            Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(path, new { reason = "x", password = "yanlış", recoveryCode = codes[2] })).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(path, new { reason = "x", password = ApiEndToEndFixture.Password })).Status);
            Assert.Equal(HttpStatusCode.Unauthorized, (await CodeAsync(path, new { reason = "x", password = ApiEndToEndFixture.Password, recoveryCode = owned[0] })).Status);
            // Nor by the owner himself.
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), Code(await SendAsync(first.Client, first.Csrf, path, new { reason = "x", password = NewPassword, recoveryCode = owned[0] })));
            Assert.Equal((tenant, "OWNER"), await MeAsync(first.Client));
            Assert.Equal(TotpState.Enabled, await InDb(db => db.UserSecurities.Where(row => row.UserId == owner).Select(row => row.TotpState).SingleAsync()));

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, csrf, path, Body(8))).Status);
            using (var ended = await first.Client.GetAsync("/api/v1/auth/me")) Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
            var security = await InDb(db => db.UserSecurities.AsNoTracking().SingleAsync(row => row.UserId == owner));
            Assert.Equal((TotpState.Disabled, null, null), (security.TotpState, security.ProtectedTotpSecret, security.RecoveryBatchId));
            Assert.False(await InDb(db => db.RecoveryCodes.AnyAsync(row => row.UserId == owner && row.InvalidatedAt == null)));
            var again = await SignInAsync(email, NewPassword);
            Assert.Equal("ACTIVE", again.State);

            // Recorded in the workspace's history and on the account, and told on the panel.
            var self = await InDb(db => db.Users.Where(user => user.Email == fixture.Email(MembershipRole.Owner)).Select(user => user.Id).SingleAsync());
            var records = await InDb(db => db.AuditLogs.Where(row => row.TenantId == tenant && (row.Action == TenantLifecycleService.OwnerMfaResetAction || row.Action == "USER_MFA_RESET")).OrderBy(row => row.Action).ToListAsync());
            Assert.Equal([(TenantLifecycleService.OwnerMfaResetAction, self, tenant.ToString("D")), ("USER_MFA_RESET", self, owner.ToString("D"))], records.Select(row => (row.Action, row.ActorUserId!.Value, row.TargetId!)));
            Assert.Equal("Telefonunu kaybetti", records[0].Reason);
            Assert.StartsWith("platform; authenticator-and-recovery-codes-removed; sessions-revoked=", records[1].Reason, StringComparison.Ordinal);
            Assert.Equal(TenantLifecycleService.OwnerMfaResetAction, (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{tenant}")).GetProperty("history")[0].GetProperty("action").GetString());
            var notice = await InDb(db => db.PanelNotifications.SingleAsync(row => row.TenantId == tenant && row.Title == PlatformTenantOwnerService.MfaNoticeTitle));
            Assert.Equal(owner, notice.UserId);
            Assert.Contains("iki adımlı doğrulaması yazılımın yöneticisi tarafından sıfırlandı", notice.Message, StringComparison.Ordinal);

            // A repeat changes nothing: the new session stays.
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_OWNER_MFA_OFF"), await CodeAsync(path, Body(9)));
            Assert.Equal((tenant, "OWNER"), await MeAsync(again.Client));
        }

        async Task<(HttpStatusCode Status, string? Code)> CodeAsync(string path, object body) => Code(await SendAsync(client, csrf, path, body));
    }

    private static (HttpStatusCode Status, string? Code) Code((HttpStatusCode Status, JsonElement Body) answer) =>
        (answer.Status, answer.Body.ValueKind == JsonValueKind.Object && answer.Body.TryGetProperty("code", out var code) ? code.GetString() : null);

    [PostgreSqlFact]
    public async Task AnOwnerIsResetOnlyInHisOwnWorkspace_NeverTheAdministratorNorTheInstallationsOwn()
    {
        using var opening = OpeningOn();
        await fixture.AsHostAsync();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var shortName = ShortName();
            var email = $"{shortName}@example.invalid";
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, csrf, Tenants, Opening(shortName, email, codes[0]))).Status);
            var owner = await InDb(db => db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync());
            object Body(int code) => new { reason = "x", password = ApiEndToEndFixture.Password, recoveryCode = codes[code] };
            async Task<(HttpStatusCode, string?)> CodeAsync(string path, object body) => Code(await SendAsync(client, csrf, path, body));

            Assert.Equal(HttpStatusCode.NotFound, (await CodeAsync($"{Tenants}/{fixture.TenantId}/owners/{owner}/mfa-reset", Body(1))).Item1);
            var self = await InDb(db => db.Users.Where(user => user.Email == fixture.Email(MembershipRole.Owner)).Select(user => user.Id).SingleAsync());
            Assert.Equal((HttpStatusCode.Conflict, "USER_IS_PLATFORM_ADMINISTRATOR"), await CodeAsync($"{Tenants}/{fixture.TenantId}/owners/{self}/mfa-reset", Body(5)));
            // Whoever works in the installation's own workspace beside him, asked there or in another workspace of his: neither way, his account opens both.
            var firm = await InDb(db => db.Tenants.Where(tenant => tenant.Code == shortName).Select(tenant => tenant.Id).SingleAsync());
            var stamp = await InDb(db => db.Users.Where(user => user.Id == owner).Select(user => user.PasswordHash).SingleAsync());
            var beside = new TenantMembership { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = owner, Role = MembershipRole.Owner, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
            await InDb(db => { db.TenantMemberships.Add(beside); return db.SaveChangesAsync(); });
            foreach (var (tenant, way, code) in new[] { (fixture.TenantId, "mfa-reset", 6), (fixture.TenantId, "password-reset", 7), (firm, "mfa-reset", 2), (firm, "password-reset", 3) })
                Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_IS_OWN"), await CodeAsync($"{Tenants}/{tenant}/owners/{owner}/{way}", Body(code)));
            Assert.Equal(stamp, await InDb(db => db.Users.Where(user => user.Id == owner).Select(user => user.PasswordHash).SingleAsync()));
            // One who no longer works there is an owner like any other.
            await InDb(db => db.TenantMemberships.Where(row => row.Id == beside.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, RecordStatus.Disabled)));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_OWNER_MFA_OFF"), await CodeAsync($"{Tenants}/{firm}/owners/{owner}/mfa-reset", Body(4)));
            await InDb(db => db.TenantMemberships.Where(row => row.TenantId == fixture.TenantId && row.UserId == owner).ExecuteDeleteAsync());
        }
    }

    // The account's only workspace is closed: it signs in, reaches its invitation alone, and works in the workspace it accepts.
    [PostgreSqlFact]
    public async Task AnAccountWithoutAWorkspaceSeesItsInvitationAlone_AndGoesOnInTheWorkspaceItAccepts()
    {
        using var opening = OpeningOn();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var (closed, shortName) = (ShortName(), ShortName());
            var email = $"{closed}@example.invalid";
            var opened = await SendAsync(client, csrf, Tenants, Opening(closed, email, codes[0]));
            var first = await SignInAsync(email, opened.Body.GetProperty("temporaryPassword").GetString()!);
            await SendAsync(first.Client, first.Csrf, "/api/v1/auth/change-password", new { currentPassword = opened.Body.GetProperty("temporaryPassword").GetString(), newPassword = NewPassword });
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, csrf, $"{Tenants}/{opened.Body.GetProperty("tenantId").GetGuid()}/close", new { reason = "deneme", password = ApiEndToEndFixture.Password, recoveryCode = codes[1] })).Status);
            Assert.Equal("", (await SignInAsync(email, NewPassword)).State);

            var invited = await SendAsync(client, csrf, Tenants, Opening(shortName, email, codes[2]));
            Assert.Equal((true, JsonValueKind.Null), (invited.Body.GetProperty("invited").GetBoolean(), invited.Body.GetProperty("temporaryPassword").ValueKind));
            var tenant = invited.Body.GetProperty("tenantId").GetGuid();
            var code = invited.Body.GetProperty("invitationCode").GetString();
            var shown = (await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{tenant}")).GetProperty("invitedOwners")[0];
            Assert.Equal((email, code), (shown.GetProperty("email").GetString(), shown.GetProperty("code").GetString()));

            var waiting = await SignInAsync(email, NewPassword);
            Assert.Equal("ACTIVE", waiting.State);
            Assert.Equal((null, null), await MeAsync(waiting.Client));
            foreach (var path in new[] { "/api/v1/orders", "/api/v1/connections", "/api/v1/dashboard/bootstrap", "/api/v1/auth/sessions", "/api/v1/auth/security", "/api/v1/notifications", Tenants, "/hubs/operations/negotiate" })
                using (var refused = await waiting.Client.GetAsync(path)) Assert.Equal((path, HttpStatusCode.Forbidden), (path, refused.StatusCode));
            Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(waiting.Client, waiting.Csrf, "/api/v1/auth/invitations/x/accept", new { })).Status);

            var invitation = Assert.Single((await waiting.Client.GetFromJsonAsync<JsonElement>("/api/v1/auth/invitations")).EnumerateArray()).GetProperty("id").GetGuid();
            Assert.Equal("INVITATION_CODE_WRONG", (await SendAsync(waiting.Client, waiting.Csrf, $"/api/v1/auth/invitations/{invitation}/accept", new { code = "ABCD-EFGH" })).Body.GetProperty("code").GetString());
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(waiting.Client, waiting.Csrf, $"/api/v1/auth/invitations/{invitation}/accept", new { code })).Status);
            Assert.Equal((tenant, "OWNER"), await MeAsync(waiting.Client));
            using (var allowed = await waiting.Client.GetAsync("/api/v1/connections")) Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    // The administrator owns no workspace he opens, a closed one gets no owner, and where the administrator is a member the role there
    // decides: a disabled one gives nothing.
    [PostgreSqlFact]
    public async Task TheAdministratorBecomesNoOwner_AndGivesNothingWhereADisabledMember()
    {
        using var opening = OpeningOn();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var shortName = ShortName();
            var refused = await SendAsync(client, csrf, Tenants, Opening(shortName, fixture.Email(MembershipRole.Owner), codes[0]));
            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_OWNER_IS_ADMINISTRATOR"), (refused.Status, refused.Body.GetProperty("code").GetString()));
            Assert.False(await InDb(db => db.Tenants.AnyAsync(row => row.Code == shortName)));

            var tenant = (await SendAsync(client, csrf, Tenants, Opening(shortName, fixture.Email(MembershipRole.Accounting), codes[1]))).Body.GetProperty("tenantId").GetGuid();
            var administrator = await InDb(db => db.Users.Where(user => user.Email == fixture.Email(MembershipRole.Owner)).Select(user => user.Id).SingleAsync());
            var invitation = await InDb(db => db.TenantInvitations.SingleAsync(row => row.TenantId == tenant));
            Assert.True(await InDb(db => InviterMayAsync(db, invitation)));
            await InDb(db => { db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant, UserId = administrator, Role = MembershipRole.Owner, Status = RecordStatus.Disabled, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow }); return db.SaveChangesAsync(); });
            Assert.False(await InDb(db => InviterMayAsync(db, invitation)));
            await InDb(db => db.TenantMemberships.Where(row => row.TenantId == tenant).ExecuteDeleteAsync());

            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, csrf, $"{Tenants}/{tenant}/close", new { reason = "deneme", password = ApiEndToEndFixture.Password, recoveryCode = codes[2] })).Status);
            Assert.Equal("PLATFORM_TENANT_CLOSED", (await SendAsync(client, csrf, $"{Tenants}/{tenant}/owner", Owner($"x-{shortName}@example.invalid", codes[3]))).Body.GetProperty("code").GetString());
        }
    }

    private static async Task<bool> InviterMayAsync(AppDbContext db, TenantInvitation invitation)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        return await WorkspaceInvitationEndpoints.InviterMayStillGrantAsync(db, invitation, CancellationToken.None);
    }

    // Whoever lost the right gives nothing any more, and a workspace nobody joined can be given to somebody else.
    [PostgreSqlFact]
    public async Task AnInvitationEndsWithTheAdministratorsRight_AndAnotherOwnerCanBeNamed()
    {
        using var opening = OpeningOn();
        var (client, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            var invitedEmail = fixture.Email(MembershipRole.Accounting);
            var opened = await SendAsync(client, csrf, Tenants, Opening(ShortName(), invitedEmail, codes[0]));
            var tenant = opened.Body.GetProperty("tenantId").GetGuid();
            var member = await fixture.SignInAsync(MembershipRole.Accounting, ownNetwork: true);
            member.SignIn.Dispose();
            var invitation = Assert.Single((await member.Client.GetFromJsonAsync<JsonElement>("/api/v1/auth/invitations")).EnumerateArray()).GetProperty("id").GetGuid();

            await InDb(db => db.PlatformAdministrators.ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow)));
            Assert.Equal("INVITATION_REVOKED", (await SendAsync(member.Client, member.Csrf, $"/api/v1/auth/invitations/{invitation}/accept", new { code = opened.Body.GetProperty("invitationCode").GetString() })).Body.GetProperty("code").GetString());
            await InDb(db => db.PlatformAdministrators.ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, (DateTimeOffset?)null)));

            Assert.True((await SendAsync(client, csrf, $"{Tenants}/{tenant}/owner", Owner(invitedEmail, codes[1]))).Body.GetProperty("invited").GetBoolean());
            var shortName = ShortName();
            var other = await SendAsync(client, csrf, $"{Tenants}/{tenant}/owner", Owner($"{shortName}@example.invalid", codes[2]));
            Assert.Equal((HttpStatusCode.OK, false), (other.Status, other.Body.GetProperty("invited").GetBoolean()));
            Assert.False(await InDb(db => db.TenantInvitations.AnyAsync(row => row.TenantId == tenant)));
            Assert.Equal(1, await InDb(db => db.TenantMemberships.CountAsync(row => row.TenantId == tenant && row.Role == MembershipRole.Owner)));
            member.Client.Dispose();
        }
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("yeni-firma-2", true)]
    [InlineData("ab", false)]
    [InlineData("-abc", false)]
    [InlineData("a--b", false)]
    [InlineData("abc-", false)]
    [InlineData("Abc", false)]
    [InlineData("çanta", false)]
    [InlineData("a b", false)]
    [InlineData("abc\n", false)]
    public void AShortNameIsPlain(string code, bool taken) => Assert.Equal(taken, PlatformTenantOwnerService.IsCode(code));

    private static string ShortName() => $"yeni-{Guid.NewGuid():N}"[..20];
    private static object Opening(string shortName, string email, string? recoveryCode) =>
        new { displayName = "Yeni Firma", shortName, ownerName = "Yeni Sahip", ownerEmail = email, reason = "Yeni müşteri", password = ApiEndToEndFixture.Password, recoveryCode };
    private static object Owner(string email, string recoveryCode) => new { ownerName = "Başka Sahip", ownerEmail = email, reason = "Sahip değişti", password = ApiEndToEndFixture.Password, recoveryCode };

    // The switch as an installation sets it, for one test.
    private Switch OpeningOn() => new(fixture.Host!.Services.GetRequiredService<IConfiguration>());

    private sealed class Switch : IDisposable
    {
        private readonly IConfiguration configuration;
        // The machine the tests run on may be fuller than a server may be.
        private static readonly string[] Room = [InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Disk, InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Connections];

        public Switch(IConfiguration configuration)
        {
            this.configuration = configuration;
            configuration[PlatformTenantOwnerService.OpeningKey] = "true";
            foreach (var key in Room) configuration[key] = "1000";
        }

        public void Dispose()
        {
            configuration[PlatformTenantOwnerService.OpeningKey] = "false";
            foreach (var key in Room) configuration[key] = null;
        }
    }

    private async Task<T> InDb<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    // State: "" when the sign-in was refused.
    private async Task<(HttpClient Client, string Csrf, string State)> SignInAsync(string email, string password)
    {
        var client = fixture.Host!.ClientFromOwnNetwork();
        var csrf = await fixture.Host.CsrfAsync(client);
        var answer = await SendAsync(client, csrf, "/api/v1/auth/login", new { email, password });
        return (client, csrf, answer.Status == HttpStatusCode.OK ? answer.Body.GetProperty("state").GetString()! : "");
    }

    private static async Task<(Guid?, string?)> MeAsync(HttpClient client)
    {
        var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");
        return (me.GetProperty("tenantId").ValueKind == JsonValueKind.Null ? null : me.GetProperty("tenantId").GetGuid(), me.GetProperty("role").GetString());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, string csrf, string path, object body, string? key = null)
    {
        using var request = ApiTestHost.Json(HttpMethod.Post, path, csrf, body);
        if (key is not "") request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }
}
