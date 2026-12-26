using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Api.Settings;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// IND-002 (7 Dec 2026), without a database: the device a sign-in names and the workspace's MFA switch as stored.
public sealed class SignInHardeningRuleTests
{
    private const string ChromeWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string EdgeWindows = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0";
    private const string SafariIphone = "Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1";
    private const string ChromeAndroid = "Mozilla/5.0 (Linux; Android 14; SM-S911B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";
    private const string FirefoxLinux = "Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0";
    private const string SafariMac = "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_7_1) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Safari/605.1.15";

    [Theory]
    [InlineData(ChromeWindows, "chrome", "windows")]
    [InlineData(EdgeWindows, "edge", "windows")]
    [InlineData(SafariIphone, "safari", "ios")]
    [InlineData(ChromeAndroid, "chrome", "android")]
    [InlineData(FirefoxLinux, "firefox", "linux")]
    [InlineData(SafariMac, "safari", "macos")]
    [InlineData("", "other", "other")]
    [InlineData("curl/8.5.0", "other", "other")]
    public void TheBrowserAndSystemFamilyAreReadFromTheUserAgent(string agent, string browser, string system)
    {
        var device = SignInDevice.Of(agent, IPAddress.Parse("203.0.113.77"));
        Assert.Equal(browser, device.Browser);
        Assert.Equal(system, device.System);
        Assert.DoesNotContain(';', device.Key);
        Assert.DoesNotContain(' ', device.Key);
    }

    // The network is coarse: an address change inside an IPv4 /24 or an IPv6 /48 is the same device.
    [Theory]
    [InlineData("203.0.113.77", "203.0.113.0/24")]
    [InlineData("::ffff:203.0.113.5", "203.0.113.0/24")]
    [InlineData("2001:db8:1234:5678::1", "2001:db8:1234::/48")]
    public void TheNetworkIsTheAddressPrefix(string address, string network) =>
        Assert.Equal(network, SignInDevice.NetworkOf(IPAddress.Parse(address)));

    [Fact]
    public void AnUnknownAddressIsItsOwnNetwork() => Assert.Equal("unknown", SignInDevice.NetworkOf(null));

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("not json", false)]
    [InlineData("[]", false)]
    [InlineData("{}", false)]
    [InlineData("{\"requireMfaForElevatedRoles\":false}", false)]
    [InlineData("{\"requireMfaForElevatedRoles\":\"true\"}", false)]
    [InlineData("{\"requireMfaForElevatedRoles\":true}", true)]
    public void TheWorkspaceSwitchIsOnOnlyWhenStoredAsTrue(string? json, bool on) => Assert.Equal(on, TenantSecurityPolicy.Parse(json));

    [Fact]
    public void TheWorkspaceSwitchIsStoredInTheShapeItIsReadIn()
    {
        Assert.True(TenantSecurityPolicy.Parse(TenantSecurityPolicy.Serialize(true)));
        Assert.False(TenantSecurityPolicy.Parse(TenantSecurityPolicy.Serialize(false)));
    }
}

// Through the real pipeline and PostgreSQL. Its own host and tenant (fixture per class).
[Collection("postgres-integration")]
public sealed class SignInHardeningEndToEndTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Policy = "/api/v1/settings/security-policy";

    // IND-002 (b): off by default; an administrator cannot change it; the owner turns it on only with his own
    // authenticator, and then an administrator without one is held to reads until it is set up (as the server switch does).
    [PostgreSqlFact]
    public async Task TheOwnersSwitchNeedsHisAuthenticator_AndThenHoldsAnAdministratorWithoutOne()
    {
        var (admin, adminCsrf, adminSignIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (owner, ownerCsrf, ownerSignIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (admin)
        using (adminSignIn)
        using (owner)
        using (ownerSignIn)
        {
            using (var me = await admin.GetAsync("/api/v1/auth/me"))
            {
                var body = await me.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(body.GetProperty("twoFactorEnabled").GetBoolean());
                Assert.False(body.GetProperty("mfaRequired").GetBoolean());
            }
            using (var read = await admin.GetAsync(Policy))
            {
                var body = await read.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(body.GetProperty("requireMfaForElevatedRoles").GetBoolean());
                Assert.False(body.GetProperty("enforcedByServer").GetBoolean());
            }
            using (var refused = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, Policy, adminCsrf, new { requireMfaForElevatedRoles = true, password = ApiEndToEndFixture.Password })))
            {
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            }
            using (var withoutAuthenticator = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Put, Policy, ownerCsrf, new { requireMfaForElevatedRoles = true, password = ApiEndToEndFixture.Password })))
            {
                Assert.Equal(HttpStatusCode.Conflict, withoutAuthenticator.StatusCode);
                Assert.Equal("MFA_REQUIRED_TO_ENFORCE", (await ApiTestHost.ProblemAsync(withoutAuthenticator)).GetProperty("code").GetString());
            }

            var secret = await EnableAuthenticatorAsync(fixture.Email(MembershipRole.Owner));
            // Each code is made right before its request, on the host's clock: a slow machine never sends one of a step gone by.
            var clock = fixture.Host!.Services.GetRequiredService<TimeProvider>();
            long Step() => clock.GetUtcNow().ToUnixTimeSeconds() / TotpService.StepSeconds;
            using (var wrongPassword = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Put, Policy, ownerCsrf, new { requireMfaForElevatedRoles = true, password = "wrong-password-0000", code = TotpService.Generate(secret, Step()) })))
                Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
            var accepted = Step();
            using (var on = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Put, Policy, ownerCsrf, new { requireMfaForElevatedRoles = true, password = ApiEndToEndFixture.Password, code = TotpService.Generate(secret, accepted) })))
            {
                Assert.Equal(HttpStatusCode.OK, on.StatusCode);
                Assert.True((await on.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requireMfaForElevatedRoles").GetBoolean());
            }

            // The administrator without an authenticator reads, sets one up, and changes nothing else.
            using (var me = await admin.GetAsync("/api/v1/auth/me"))
                Assert.True((await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaRequired").GetBoolean());
            using (var held = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/settings/resend-reminder", adminCsrf, new { count = 0 })))
            {
                Assert.Equal(HttpStatusCode.Forbidden, held.StatusCode);
                Assert.Equal("MFA_ENROLLMENT_REQUIRED", (await ApiTestHost.ProblemAsync(held)).GetProperty("code").GetString());
            }
            using (var setup = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/mfa/setup", adminCsrf, new { password = ApiEndToEndFixture.Password })))
                Assert.Equal(HttpStatusCode.OK, setup.StatusCode);
            // The owner, with his authenticator, still changes things.
            using (var ownerWrite = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/settings/resend-reminder", ownerCsrf, new { count = 0 })))
                Assert.NotEqual(HttpStatusCode.Forbidden, ownerWrite.StatusCode);

            // Off again (a stale version is refused; the current one with a fresh code passes): the administrator is free.
            var off = ApiTestHost.Json(HttpMethod.Put, Policy, ownerCsrf, new { requireMfaForElevatedRoles = false, password = ApiEndToEndFixture.Password, code = TotpService.Generate(secret, Math.Max(Step(), accepted + 1)) });
            off.Headers.TryAddWithoutValidation("If-Match", "\"v1\"");
            using (var offResponse = await owner.SendAsync(off))
                Assert.Equal(HttpStatusCode.OK, offResponse.StatusCode);
            using (var free = await admin.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/settings/resend-reminder", adminCsrf, new { count = 0 })))
                Assert.NotEqual(HttpStatusCode.Forbidden, free.StatusCode);

            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var changes = await db.AuditLogs.Where(entry => entry.TenantId == fixture.TenantId && entry.Action == SecurityPolicyEndpoints.Changed).OrderBy(entry => entry.Id).Select(entry => entry.Reason).ToListAsync();
            Assert.Equal(2, changes.Count);
            Assert.StartsWith("require-mfa-for-elevated-roles=on", changes[0], StringComparison.Ordinal);
            Assert.StartsWith("require-mfa-for-elevated-roles=off", changes[1], StringComparison.Ordinal);
        }
    }

    // IND-002 (c): the first keyed sign-in only starts the history; a sign-in from another browser family or network is
    // announced in the person's notification center once; the same device again is not.
    [PostgreSqlFact]
    public async Task ASignInFromANewDeviceIsAnnounced_AKnownDeviceIsNot()
    {
        var email = $"device-{fixture.Run}@example.invalid";
        var userId = await CreateUserAsync(email, MembershipRole.Operations);
        const string chrome = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        const string firefox = "Mozilla/5.0 (X11; Linux x86_64; rv:133.0) Gecko/20100101 Firefox/133.0";

        await SignInFromAsync(email, chrome, "203.0.113.10");
        Assert.Equal(0, await NoticesAsync(userId));
        await SignInFromAsync(email, chrome, "203.0.113.99");
        Assert.Equal(0, await NoticesAsync(userId));
        await SignInFromAsync(email, firefox, "203.0.113.10");
        Assert.Equal(1, await NoticesAsync(userId));
        await SignInFromAsync(email, firefox, "203.0.113.11");
        Assert.Equal(1, await NoticesAsync(userId));
        await SignInFromAsync(email, chrome, "198.51.100.10");
        Assert.Equal(2, await NoticesAsync(userId));

        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var notice = await db.PanelNotifications.AsNoTracking().Where(x => x.UserId == userId && x.ClientKey.StartsWith(NewSignInNotice.KeyPrefix)).OrderBy(x => x.CreatedAt).FirstAsync();
        Assert.Equal(NewSignInNotice.Title, notice.Title);
        Assert.Contains("Firefox (Linux), 203.0.113.0/24", notice.Message, StringComparison.Ordinal);
        Assert.Equal(NewSignInNotice.Href, notice.Href);
    }

    private async Task SignInFromAsync(string email, string agent, string address)
    {
        using var client = fixture.Host!.CreateClient();
        client.DefaultRequestHeaders.Add(ApiTestHost.ClientAddressHeader, address);
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", agent);
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email, password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
    }

    private async Task<int> NoticesAsync(Guid userId)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().PanelNotifications.CountAsync(x => x.UserId == userId && x.ClientKey.StartsWith(NewSignInNotice.KeyPrefix));
    }

    // Turns the account's authenticator on with a known secret, as a confirmed setup leaves it.
    private async Task<byte[]> EnableAuthenticatorAsync(string email)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
        var userId = await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
        var secret = RandomNumberGenerator.GetBytes(20);
        var security = await db.UserSecurities.SingleAsync(x => x.UserId == userId);
        security.TotpState = TotpState.Enabled;
        security.ProtectedTotpSecret = AuthEndpoints.ProtectTotp(protection, userId, secret);
        security.LastAcceptedTimeStep = null;
        await db.SaveChangesAsync();
        return secret;
    }

    private async Task<Guid> CreateUserAsync(string email, MembershipRole role)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var now = DateTimeOffset.UtcNow;
        var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, DisplayName = "E2E Cihaz", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now };
        var created = await users.CreateAsync(user, ApiEndToEndFixture.Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = user.Id, Role = role, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return user.Id;
    }
}
