using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Catalog;
using MarketplaceHub.Api.Realtime;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The real API pipeline (middleware order, cookies, CSRF, role gate, idempotency) in memory. The worker
// project also exposes a top-level Program to this assembly, so the factory is anchored on a type of the
// API assembly instead of Program.
public class ApiTestHost(string connectionString) : WebApplicationFactory<SessionAuthMiddleware>
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "marketplacehub-api-tests", Guid.NewGuid().ToString("N"));

    // The API's background loops a test host does not start (TenantFilterShadowHostPostgreSqlTests runs their reads by hand).
    internal static readonly Type?[] BackgroundLoopsLeftOut = [typeof(OperationsRealtimeBroadcaster), typeof(ApiIdempotencyRetentionService), typeof(MarketplaceHub.Api.Operations.PurgedFileRetentionService)];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:AppDb", connectionString);
        builder.UseSetting("Security:CredentialKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        // Plain-HTTP cookie names and no key-encryption certificate, as on a developer machine.
        builder.UseSetting("MARKETPLACEHUB_ENVIRONMENT", "PILOT_LOCAL");
        builder.UseSetting("Storage:Root", Path.Combine(root, "files"));
        builder.UseSetting("DataProtection:KeysRoot", Path.Combine(root, "keys"));
        builder.UseSetting("FeatureFlags:ExternalWrites", "false");
        // A save that writes another tenant's row is refused in every test, before live counts it (ARC-011 F5, TenantIsolationChecks).
        builder.UseSetting(MarketplaceHub.Infrastructure.Persistence.TenantIsolationChecks.WriteGuardKey, "enforce");
        builder.ConfigureTestServices(services =>
        {
            // Background loops are not part of the request pipeline under test.
            foreach (var hosted in services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService) && BackgroundLoopsLeftOut.Contains(descriptor.ImplementationType)).ToList())
                services.Remove(hosted);
            services.AddTransient<IStartupFilter, ClientAddressStartupFilter>();
            // Every host observes with the one process-wide tenant filter shadow, so EF keeps one internal service provider for them (ARC-011 F1).
            // (A host that switched the shadow off keeps none.)
            if (services.Any(descriptor => descriptor.ServiceType == typeof(MarketplaceHub.Infrastructure.Persistence.TenantFilterShadow)))
            {
                services.RemoveAll<MarketplaceHub.Infrastructure.Persistence.TenantFilterShadow>();
                services.AddSingleton(TenantFilterShadowTestSupport.Shared);
            }
        });
    }

    // The in-memory server has no client address, so every request of a host counts in one network for the rate
    // limits (sign-in: 10 a minute). A client made by ClientFromOwnNetwork carries its own address in this header,
    // read before any other middleware, so a class that signs in many times does not run into the sign-in limit.
    public const string ClientAddressHeader = "X-Test-Client-Address";

    private int clientNetworks;

    public HttpClient ClientFromOwnNetwork()
    {
        var number = Interlocked.Increment(ref clientNetworks);
        var client = CreateClient();
        client.DefaultRequestHeaders.Add(ClientAddressHeader, $"198.18.{number / 250 % 256}.{number % 250 + 1}");
        return client;
    }

    private sealed class ClientAddressStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                if (context.Request.Headers.TryGetValue(ClientAddressHeader, out var value) && IPAddress.TryParse(value.ToString(), out var address))
                    context.Connection.RemoteIpAddress = address;
                await call();
            });
            next(app);
        };
    }

    public async Task<string> CsrfAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/auth/csrf");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
    }

    public static HttpRequestMessage Json(HttpMethod method, string path, string? csrf, object? body = null, string? rawBody = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (csrf is not null) request.Headers.Add("X-CSRF-TOKEN", csrf);
        if (rawBody is not null) request.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        return request;
    }

    public static async Task<JsonElement> ProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(ApiProblems.ContentType, response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

// Needs no database: every request here is answered before the first query.
public sealed class ApiPipelineHost() : IDisposable
{
    public ApiTestHost Host { get; } = new("Host=127.0.0.1;Port=1;Database=unreachable;Username=none;Password=none;Timeout=1");
    public void Dispose() => Host.Dispose();
}

public sealed class ApiPipelineTests(ApiPipelineHost fixture) : IClassFixture<ApiPipelineHost>
{
    [Fact]
    public async Task CsrfToken_IsIssuedInAnHttpOnlyLaxCookieWithSecurityHeaders()
    {
        using var client = fixture.Host.CreateClient();

        using var response = await client.GetAsync("/api/v1/auth/csrf");

        response.EnsureSuccessStatusCode();
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith(RequestSecurityMiddleware.PilotLocalCsrfCookie + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.True(response.Headers.Contains("X-Correlation-ID"));
    }

    [Fact]
    public async Task MutationWithoutCsrf_IsRefusedBeforeAnythingElse()
    {
        using var client = fixture.Host.CreateClient();

        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf: null, new { email = "a@example.invalid", password = "x" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("REQUEST_VERIFICATION_FAILED", (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task SignInWithoutFields_IsABadRequestNotAServerError()
    {
        using var client = fixture.Host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);

        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, rawBody: "{}"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("INVALID_REQUEST", (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task MalformedJson_IsABadRequestInTheSharedShape()
    {
        using var client = fixture.Host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);

        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, rawBody: "{\"email\":"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ApiTestHost.ProblemAsync(response);
        Assert.Equal("INVALID_REQUEST_BODY", problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrEmpty(problem.GetProperty("correlationId").GetString()));
    }

    [Fact]
    public async Task MutationWithoutASession_IsStoppedByTheRoleGate()
    {
        using var client = fixture.Host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);
        var request = ApiTestHost.Json(HttpMethod.Post, $"/api/v1/orders/{Guid.NewGuid():D}/instant-process", csrf);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        using var response = await client.SendAsync(request);

        // Signed out, not forbidden (scan 25 Nov 2026, D-7): the panel asks to sign in again.
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("AUTHENTICATION_REQUIRED", (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    // Without a session an auth read is "signed out" (the panel shows the sign-in screen), not "forbidden".
    [Fact]
    public async Task AuthReadsWithoutASession_AnswerAuthenticationRequired()
    {
        using var client = fixture.Host.CreateClient();

        using var response = await client.GetAsync("/api/v1/auth/security-status");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("AUTHENTICATION_REQUIRED", (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task SecondFactorAttempts_HaveTheirOwnLimit()
    {
        using var client = fixture.Host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);
        var statuses = new List<HttpStatusCode>();
        for (var attempt = 0; attempt <= RateLimitPolicies.StepsPerMinute; attempt++)
        {
            using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/mfa/challenge", csrf, new { code = "000000" }));
            statuses.Add(response.StatusCode);
        }

        Assert.All(statuses.Take(RateLimitPolicies.StepsPerMinute), status => Assert.Equal(HttpStatusCode.Unauthorized, status));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }

    [Theory]
    [InlineData("client-op-123", true)]
    [InlineData("bad value with spaces", false)]
    public async Task ACorrelationIdIsKeptOnlyWhenItIsAPlainToken(string sent, bool kept)
    {
        using var client = fixture.Host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        request.Headers.TryAddWithoutValidation("X-Correlation-ID", sent);

        using var response = await client.SendAsync(request);

        Assert.Equal(kept, response.Headers.GetValues("X-Correlation-ID").Single() == sent);
    }

    [Fact]
    public async Task Liveness_NeedsNoDatabase()
    {
        using var client = fixture.Host.CreateClient();

        using var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

// Sign-in, CSRF, a keyed mutation and its replay, and the role matrix against a real PostgreSQL
// database. Runs where MARKETPLACEHUB_TEST_CONNECTION points at a dedicated test database (CI does).
public sealed class ApiEndToEndFixture : IAsyncLifetime
{
    public const string Password = "Ravencia-Test-Pass#2026";
    private readonly string? connectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION");

    public ApiTestHost? Host { get; private set; }
    public string Run { get; } = Guid.NewGuid().ToString("N")[..12];
    public Guid TenantId { get; } = Guid.CreateVersion7();

    public string Email(MembershipRole role) => $"{role.ToString().ToLowerInvariant()}-{Run}@example.invalid";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return;
        await using (var migrate = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options))
            await migrate.Database.MigrateAsync();

        Host = new ApiTestHost(connectionString);
        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var now = DateTimeOffset.UtcNow;
        db.Tenants.Add(new Tenant { Id = TenantId, Code = $"e2e-{Run}", DisplayName = $"E2E {Run}", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        foreach (var role in new[] { MembershipRole.Owner, MembershipRole.Administrator, MembershipRole.Operations, MembershipRole.Accounting, MembershipRole.ReadOnly })
        {
            var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = Email(role), Email = Email(role), DisplayName = $"E2E {role}", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now };
            var created = await users.CreateAsync(user, Password);
            Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
            db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = TenantId, UserId = user.Id, Role = role, CreatedAt = now, UpdatedAt = now });
        }
        await db.SaveChangesAsync();
    }

    // The tenant as the installation's own workspace: Yapay Zeka, Yedekleme and the size chart's writing are its alone (HostWorkspace).
    public async Task AsHostAsync()
    {
        await using var scope = Host!.Services.CreateAsyncScope();
        await HostMarker.SetAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), TenantId);
    }

    // The owner as InitializeAsync left them: no administrator of the installation, the password alone at sign-in. Another test of the class may
    // have made them one (PlatformTenantsPostgreSqlTests.AdministratorAsync).
    public async Task AsPlainOwnerAsync()
    {
        await using var scope = Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var email = Email(MembershipRole.Owner);
        var owner = await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
        await db.PlatformAdministrators.Where(row => row.UserId == owner).ExecuteDeleteAsync();
        await db.UserSecurities.Where(row => row.UserId == owner).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Disabled).SetProperty(row => row.ProtectedTotpSecret, (string?)null));
    }

    public async Task<(HttpClient Client, string Csrf, HttpResponseMessage SignIn)> SignInAsync(MembershipRole role, bool ownNetwork = false)
    {
        var client = ownNetwork ? Host!.ClientFromOwnNetwork() : Host!.CreateClient();
        var csrf = await Host.CsrfAsync(client);
        var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = Email(role), password = Password }));
        return (client, csrf, signIn);
    }

    public Task DisposeAsync()
    {
        // ARC-011 F1: the hosts run with the process-wide tenant filter shadow; no query of our own production code may have lost its TenantId
        // condition unless a TenantFilterShadowKnownPaths entry names it.
        Host?.Dispose();
        TenantFilterShadowTestSupport.AssertNoUnknownPaths();
        return Task.CompletedTask;
    }
}

[Collection("postgres-integration")]
public sealed class ApiEndToEndTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlFact]
    public async Task SignIn_SetsAnHttpOnlyLaxSessionCookieAndOpensAnActiveSession()
    {
        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.Administrator);
        using (client)
        using (signIn)
        {
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            Assert.Equal("ACTIVE", (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("state").GetString());
            var cookie = Assert.Single(signIn.Headers.GetValues("Set-Cookie"), value => value.StartsWith(SessionAuthMiddleware.PilotLocalCookieName + "=", StringComparison.Ordinal));
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);

            using var me = await client.GetAsync("/api/v1/auth/me");
            Assert.Equal("ADMINISTRATOR", (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("role").GetString());
        }
    }

    [PostgreSqlFact]
    public async Task KeyedMutation_IsReplayedWithItsBodyAndETag_AndTheKeyCannotBeReused()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator);
        using (client)
        using (signIn)
        {
            var key = Guid.NewGuid().ToString();
            var settings = new { printer = $"zebra-{fixture.Run}" };

            using var first = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", csrf, key, settings));
            using var replay = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", csrf, key, settings));
            using var reused = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", csrf, key, new { printer = "other" }));

            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.NotNull(first.Headers.ETag);
            Assert.False(first.Headers.Contains("Idempotency-Replayed"));
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal("true", replay.Headers.GetValues("Idempotency-Replayed").Single());
            Assert.Equal(first.Headers.ETag, replay.Headers.ETag);
            Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
            Assert.Equal("IDEMPOTENCY_KEY_REUSED", (await ApiTestHost.ProblemAsync(reused)).GetProperty("code").GetString());

            var stale = Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", csrf, Guid.NewGuid().ToString(), settings);
            stale.Headers.TryAddWithoutValidation("If-Match", "\"v999999\"");
            using var staleResponse = await client.SendAsync(stale);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleResponse.StatusCode);

            // D9: the stored setting is not written blind: a save without If-Match is refused (428).
            using var blind = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", csrf, Guid.NewGuid().ToString(), settings));
            Assert.Equal((HttpStatusCode)428, blind.StatusCode);
        }
    }

    // Label templates belong to the account (owner, 26 Nov 2026): one list per tenant with its version. A list with two
    // templates under one name is refused whole; a saved template's settings are normalized like the label settings;
    // a stored list is written only over the version read (412 on a stale one, 428 without If-Match).
    [PostgreSqlFact]
    public async Task ShippingLabelTemplates_AreOneVersionedListPerTenant()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator);
        using (client)
        using (signIn)
        {
            using var read = await client.GetAsync("/api/v1/settings/shipping-label-templates");
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            var version = (await read.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetInt64();
            HttpRequestMessage Save(object body, long? ifMatch)
            {
                var request = Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label-templates", csrf, Guid.NewGuid().ToString(), body);
                if (ifMatch is > 0) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{ifMatch}\"");
                return request;
            }

            using var duplicate = await client.SendAsync(Save(new { templates = new object[] { new { id = "a", name = "Depo", settings = new { } }, new { id = "b", name = "Depo", settings = new { } } } }, version));
            Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
            Assert.Equal("SHIPPING_LABEL_TEMPLATES_INVALID", (await ApiTestHost.ProblemAsync(duplicate)).GetProperty("code").GetString());

            var templates = new { templates = new object[] { new { id = "template-1", name = $"  Depo {fixture.Run}  ", savedAt = "2026-11-26T09:00:00Z", settings = new { senderName = "Örnek Mağaza", printer = "dropped" } } } };
            using var saved = await client.SendAsync(Save(templates, version));
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var body = await saved.Content.ReadFromJsonAsync<JsonElement>();
            var savedVersion = body.GetProperty("version").GetInt64();
            Assert.True(savedVersion > version);
            var template = Assert.Single(body.GetProperty("settings").GetProperty("templates").EnumerateArray());
            Assert.Equal($"Depo {fixture.Run}", template.GetProperty("name").GetString());
            Assert.Equal("Örnek Mağaza", template.GetProperty("settings").GetProperty("senderName").GetString());
            Assert.False(template.GetProperty("settings").TryGetProperty("printer", out _));

            using var again = await client.GetAsync("/api/v1/settings/shipping-label-templates");
            Assert.Equal(savedVersion, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("version").GetInt64());
            using var stale = await client.SendAsync(Save(templates, savedVersion + 100));
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            using var blind = await client.SendAsync(Save(new { templates = Array.Empty<object>() }, null));
            Assert.Equal((HttpStatusCode)428, blind.StatusCode);
        }
    }

    // A record written before keys were scoped to the user (raw key) whose outcome is unknown still stops
    // a blind replay of the same key.
    [PostgreSqlFact]
    public async Task AnUnfinishedRecordUnderTheOldKeyFormat_StillBlocksTheReplay()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator);
        using (client)
        using (signIn)
        {
            var key = Guid.NewGuid().ToString();
            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTimeOffset.UtcNow;
                db.ApiIdempotencyRecords.Add(new ApiIdempotencyRecord { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, RouteTemplate = "/api/v1/settings/shipping-label", IdempotencyKey = key, RequestHash = "legacy-sha256", State = "UNKNOWN", CreatedAt = now.AddHours(-1), ExpiresAt = now.AddDays(6) });
                await db.SaveChangesAsync();
            }

            using var replay = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", csrf, key, new { printer = $"legacy-{fixture.Run}" }));

            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
            Assert.Equal("IDEMPOTENCY_RESULT_UNKNOWN", (await ApiTestHost.ProblemAsync(replay)).GetProperty("code").GetString());
        }
    }

    [PostgreSqlFact]
    public async Task RoleMatrix_ReadOnlyReadsOnly_OperationsWorksOrdersButNotSettings()
    {
        var (readOnly, readOnlyCsrf, readOnlySignIn) = await fixture.SignInAsync(MembershipRole.ReadOnly);
        var (operations, operationsCsrf, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations);
        using (readOnly)
        using (readOnlySignIn)
        using (operations)
        using (operationsSignIn)
        {
            Assert.Equal(HttpStatusCode.OK, readOnlySignIn.StatusCode);
            Assert.Equal(HttpStatusCode.OK, operationsSignIn.StatusCode);
            var order = $"/api/v1/orders/{Guid.NewGuid():D}/instant-process";

            using var readOnlyList = await readOnly.GetAsync("/api/v1/orders");
            using var readOnlyPicking = await readOnly.SendAsync(Keyed(HttpMethod.Post, order, readOnlyCsrf, Guid.NewGuid().ToString()));
            using var readOnlySettings = await readOnly.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", readOnlyCsrf, Guid.NewGuid().ToString(), new { printer = "x" }));
            using var operationsPicking = await operations.SendAsync(Keyed(HttpMethod.Post, order, operationsCsrf, Guid.NewGuid().ToString()));
            using var operationsSettings = await operations.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/shipping-label", operationsCsrf, Guid.NewGuid().ToString(), new { printer = "x" }));

            Assert.Equal(HttpStatusCode.OK, readOnlyList.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, readOnlyPicking.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, readOnlySettings.StatusCode);
            // Past the role gate: the unknown order is the endpoint's own answer.
            Assert.NotEqual(HttpStatusCode.Forbidden, operationsPicking.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, operationsPicking.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, operationsSettings.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(operationsSettings)).GetProperty("code").GetString());

            // SEC-009: the catalogue workbook carries cost prices; READONLY is refused, a working role downloads it.
            using var readOnlyExport = await readOnly.GetAsync("/api/v1/products/transfer/export.xlsx");
            using var operationsExport = await operations.GetAsync("/api/v1/products/transfer/export.xlsx");
            Assert.Equal(HttpStatusCode.Forbidden, readOnlyExport.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(readOnlyExport)).GetProperty("code").GetString());
            Assert.Equal(HttpStatusCode.OK, operationsExport.StatusCode);
            await operationsExport.Content.ReadAsByteArrayAsync();
        }
    }

    [PostgreSqlFact]
    public async Task WrongPassword_IsRefusedAndAudited()
    {
        using var client = fixture.Host!.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);

        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Operations), password = "Wrong-Password#2026" }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var scope = fixture.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userId = await db.Users.Where(user => user.Email == fixture.Email(MembershipRole.Operations)).Select(user => user.Id).SingleAsync();
        Assert.True(await db.AuditLogs.AnyAsync(entry => entry.ActorUserId == userId && entry.Action == AuthAudit.LoginFailed && entry.Reason.StartsWith("wrong-password")));
    }

    private static HttpRequestMessage Keyed(HttpMethod method, string path, string csrf, string key, object? body = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }
}
