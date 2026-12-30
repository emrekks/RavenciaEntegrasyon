using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ways round the workspace wall that no route sweep takes, since each uses only what the caller may do. A is the fixture's workspace, B is
// made by each test.
[Collection("postgres-integration")]
public sealed class WorkspaceWallPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Users = "/api/v1/settings/users";
    private const string Tenants = "/api/v1/platform/tenants";
    private const string Taken = "Ele-Gecen-Kapi#2027";

    // B invites a person who works in A. A's administrator resets that person's password (allowed: the person is a member of A alone), signs in
    // with the one-time password and accepts B's invitation.
    [PostgreSqlFact]
    public async Task A_password_reset_in_A_does_not_open_the_workspace_that_invited_the_person()
    {
        var b = await WorkspaceAsync("owner");
        var victim = fixture.Email(MembershipRole.Accounting);
        var owner = await SignInAsync(b.Email, ApiEndToEndFixture.Password);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(owner, Users, new { email = victim, displayName = "Davetli", role = "ADMINISTRATOR", password = ApiEndToEndFixture.Password })).Status);

        var attacker = await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password);
        var id = await InDb(db => db.Users.Where(user => user.Email == victim).Select(user => user.Id).SingleAsync());
        var reset = await SendAsync(attacker, $"{Users}/{id}/password-reset", new { password = ApiEndToEndFixture.Password });
        // Refusing here would be one right answer; the person still being able to work with their own password is not what is asked.
        if (reset.Status != HttpStatusCode.OK) return;
        await AssertClosedToAsync(victim, reset.Body.GetProperty("temporaryPassword").GetString()!, b.Tenant);
    }

    // A's administrator makes an account for a future customer's address and keeps its one-time password. Later the platform administrator opens
    // that customer's workspace: the address has an account, so it is invited as the OWNER, and A's administrator accepts.
    [PostgreSqlFact]
    public async Task An_account_A_made_for_somebody_does_not_become_the_owner_of_their_workspace()
    {
        var configuration = fixture.Host!.Services.GetRequiredService<IConfiguration>();
        string[] room = [InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Disk, InstallationRoomPolicy.LimitKeyPrefix + InstallationRoomPolicy.Connections];
        configuration[PlatformTenantOwnerService.OpeningKey] = "true";
        foreach (var key in room) configuration[key] = "1000";
        try
        {
            var shortName = $"wall-{Guid.NewGuid():N}"[..20];
            var customer = $"{shortName}@example.invalid";
            var attacker = await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password);
            var made = await SendAsync(attacker, Users, new { email = customer, displayName = "Müşteri", role = "READONLY", password = ApiEndToEndFixture.Password });
            Assert.Equal(HttpStatusCode.OK, made.Status);

            var (platform, csrf, codes) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
            var opened = await SendAsync((platform, csrf, ""), Tenants, new { displayName = "Müşteri Mağazası", shortName, ownerName = "Müşteri", ownerEmail = customer, reason = "Yeni müşteri", password = ApiEndToEndFixture.Password, recoveryCode = codes[0] });
            if (opened.Status != HttpStatusCode.OK || !opened.Body.GetProperty("invited").GetBoolean()) return;
            await AssertClosedToAsync(customer, made.Body.GetProperty("temporaryPassword").GetString()!, opened.Body.GetProperty("tenantId").GetGuid());
        }
        finally
        {
            configuration[PlatformTenantOwnerService.OpeningKey] = "false";
            foreach (var key in room) configuration[key] = null;
        }
    }

    // Whoever holds the one-time password A handed out: does it lead into the other workspace?
    private async Task AssertClosedToAsync(string email, string oneTimePassword, Guid tenant)
    {
        var thief = await SignInAsync(email, oneTimePassword);
        Assert.Equal("PASSWORD_CHANGE_REQUIRED", thief.State);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(thief, "/api/v1/auth/change-password", new { currentPassword = oneTimePassword, newPassword = Taken })).Status);
        var invitations = (await thief.Client.GetFromJsonAsync<JsonElement>("/api/v1/auth/invitations")).EnumerateArray().ToList();
        if (invitations.Count == 0) return;
        var accept = $"/api/v1/auth/invitations/{Assert.Single(invitations).GetProperty("id").GetGuid()}/accept";
        Assert.DoesNotContain("code", invitations[0].EnumerateObject().Select(property => property.Name));
        await SendAsync(thief, accept, new { });
        var accepted = await SendAsync(thief, accept, new { code = "ABCD-EFGH" });
        var inside = await SignInAsync(email, Taken, tenant);
        var me = inside.State == "ACTIVE" ? (await inside.Client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me")).GetRawText() : "";
        using var orders = await inside.Client.GetAsync("/api/v1/orders");
        using var people = await inside.Client.GetAsync(Users);
        Assert.False(orders.IsSuccessStatusCode && me.Contains(tenant.ToString(), StringComparison.OrdinalIgnoreCase),
            $"accept {(int)accepted.Status}; inside B as {me}; B's orders {(int)orders.StatusCode}; B's people {(int)people.StatusCode} {await people.Content.ReadAsStringAsync()}");
    }

    // A seller id is public (it stands in the shop's address). A types B's into a draft connection it never tests.
    [PostgreSqlFact]
    public async Task A_typed_seller_id_does_not_show_the_other_sellers_request_counts()
    {
        using var strict = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting(TenantIsolationChecks.ScopeRequiredKey, "enforce").UseSetting("Database:TenantStoreClaims", "enforce"));
        var b = await WorkspaceAsync("quota");
        var seller = Random.Shared.NextInt64(100_000_000, 999_999_999).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var key = $"trendyol:orders:apigw.trendyol.com:{seller}:fg";
        await InDb(async db =>
        {
            db.PlatformConnections.Add(new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = b.Tenant, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "B mağazası", ExternalStoreId = seller, Status = ConnectionStatus.Active, ApiVersion = "V2", SettingsJson = "{}", Version = 1 });
            await db.SaveChangesAsync();
            return await db.Database.ExecuteSqlAsync($"""INSERT INTO integration.rate_limit_usage ("Key", "Minute", "Requests") VALUES ({key}, date_trunc('minute', now()) - interval '5 minutes', 4321)""");
        });
        var a = await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password, host: strict);
        var before = await QuotaAsync();
        Assert.DoesNotContain("4321", before, StringComparison.Ordinal);
        var draft = await SendAsync(a, "/api/v1/connections", new { displayName = "Deneme", environment = "PRODUCTION", externalStoreId = seller, apiVersion = "V2", platformCode = "TRENDYOL" });
        Assert.True((int)draft.Status is 200 or 201, $"{draft.Status} {draft.Body}");
        var after = await QuotaAsync();
        Assert.DoesNotContain("4321", after, StringComparison.Ordinal);

        // No screen of a workspace shows it any more; asked for one workspace, the read itself still tells of no other's.
        async Task<string> QuotaAsync()
        {
            await using var scope = strict.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
            return JsonSerializer.Serialize(await scope.ServiceProvider.GetRequiredService<IQueueHealthService>().QuotaAsync(fixture.TenantId, CancellationToken.None));
        }
    }

    // A person of both workspaces signs into B: A's list of users says when.
    [PostgreSqlFact]
    public async Task As_user_list_does_not_tell_of_a_sign_in_into_B()
    {
        var b = await WorkspaceAsync("shared");
        var person = fixture.Email(MembershipRole.ReadOnly);
        await InDb(async db =>
        {
            var id = await db.Users.Where(user => user.Email == person).Select(user => user.Id).SingleAsync();
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = b.Tenant, UserId = id, Role = MembershipRole.ReadOnly, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        Assert.Equal("ACTIVE", (await SignInAsync(person, ApiEndToEndFixture.Password, fixture.TenantId)).State);
        var a = await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password);
        async Task<string?> LastAsync() => (await a.Client.GetFromJsonAsync<JsonElement>(Users)).GetProperty("items").EnumerateArray().Single(row => row.GetProperty("email").GetString() == person).GetProperty("lastLoginAt").GetString();
        var before = await LastAsync();
        Assert.Equal("ACTIVE", (await SignInAsync(person, ApiEndToEndFixture.Password, b.Tenant)).State);
        Assert.Equal(before, await LastAsync());
    }

    // Every route of the Admin Paneli, called by the owner of a workspace who does not manage the installation.
    [PostgreSqlFact]
    public async Task A_workspaces_owner_reaches_no_platform_route()
    {
        var b = await WorkspaceAsync("platform");
        var owner = await SignInAsync(b.Email, ApiEndToEndFixture.Password);
        var tried = 0;
        foreach (var endpoint in fixture.Host!.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().DistinctBy(x => (x.RoutePattern.RawText, string.Join(",", x.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []))))
        {
            var pattern = "/" + endpoint.RoutePattern.RawText?.TrimStart('/');
            if (!pattern.StartsWith("/api/v1/platform", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
            {
                var path = System.Text.RegularExpressions.Regex.Replace(pattern, "\\{[^}]*\\}", b.Tenant.ToString());
                // One session takes only so many steps a minute (RateLimitPolicies.StepsPerMinute); a refusal for that would say nothing of the wall.
                if (tried > 0 && tried % 8 == 0) owner = await SignInAsync(b.Email, ApiEndToEndFixture.Password);
                using var request = ApiTestHost.Json(new HttpMethod(method), path, owner.Csrf, method == "GET" ? null : new { });
                request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
                using var response = await owner.Client.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{method} {path} {(int)response.StatusCode}");
                tried++;
            }
        }
        Assert.True(tried > 10, $"{tried}");
    }

    private sealed record Hook(Guid Tenant, Guid PublicId, string Route, string Shop, string Secret);

    // A's webhook address with B's route, B's signature or B's shop, and the other way round: nothing is taken in for either workspace. The last
    // two calls are each workspace's own and are taken, once each, for itself.
    [PostgreSqlFact]
    public async Task A_webhook_address_takes_nothing_with_another_workspaces_credentials()
    {
        var (a, b) = (await HookAsync(), await HookAsync());
        using var client = fixture.Host!.ClientFromOwnNetwork();
        async Task<int> DeliverAsync(Hook address, string route, string signedWith, string shop, int id)
        {
            var body = $"{{\"id\":{id}}}";
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/hooks/{address.PublicId:D}/{route}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Shopify-Topic", "orders/updated");
            request.Headers.Add("X-Shopify-Shop-Domain", $"{shop}.myshopify.com");
            request.Headers.Add("X-Shopify-Hmac-Sha256", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signedWith), Encoding.UTF8.GetBytes(body))));
            using var response = await client.SendAsync(request);
            return (int)response.StatusCode;
        }
        Task<(int, int)> TakenAsync() => InDb(async db => (await db.InboxMessages.CountAsync(x => x.TenantId == a.Tenant), await db.InboxMessages.CountAsync(x => x.TenantId == b.Tenant)));
        Assert.Equal(404, await DeliverAsync(a, b.Route, b.Secret, b.Shop, 1));
        Assert.Equal(404, await DeliverAsync(b, a.Route, a.Secret, a.Shop, 2));
        Assert.Equal(404, await DeliverAsync(a, b.Route, a.Secret, a.Shop, 3));
        Assert.Equal(401, await DeliverAsync(a, a.Route, b.Secret, a.Shop, 4));
        Assert.Equal(401, await DeliverAsync(a, a.Route, b.Secret, b.Shop, 5));
        await DeliverAsync(a, a.Route, a.Secret, b.Shop, 6);
        Assert.Equal((0, 0), await TakenAsync());
        Assert.Equal(200, await DeliverAsync(a, a.Route, a.Secret, a.Shop, 7));
        Assert.Equal((1, 0), await TakenAsync());
        Assert.Equal(200, await DeliverAsync(b, b.Route, b.Secret, b.Shop, 7));
        Assert.Equal((1, 1), await TakenAsync());
    }

    private async Task<Hook> HookAsync()
    {
        var b = await WorkspaceAsync("hook");
        await using var scope = fixture.Host!.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(b.Tenant);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = Guid.NewGuid().ToString("N")[..12];
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = b.Tenant, PublicId = Guid.CreateVersion7(), PlatformCode = "SHOPIFY", Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = $"shop-{run}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        db.PlatformConnections.Add(store);
        var protector = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("MarketplaceHub.WebhookVerifier.v1");
        db.WebhookSubscriptions.Add(new WebhookSubscription { Id = Guid.CreateVersion7(), TenantId = b.Tenant, ConnectionId = store.Id, RouteTokenHash = scope.ServiceProvider.GetRequiredService<TokenHasher>().Hash($"route-{run}"), AuthenticationType = "HMAC_SHA256", ProtectedVerifierSecret = BoundSecret.ProtectForConnection(protector, b.Tenant, store.Id, JsonSerializer.Serialize(new { ClientSecret = $"secret-{run}" })), Status = "ACTIVE" });
        await db.SaveChangesAsync();
        return new(b.Tenant, store.PublicId, $"route-{run}", store.ExternalStoreId, $"secret-{run}");
    }

    // A public link's token, changed, cut, or sent to the address of the other kind of document; and the link of a workspace that was closed.
    [PostgreSqlFact]
    public async Task A_changed_public_token_opens_nothing_and_says_nothing()
    {
        var protection = fixture.Host!.Services.GetRequiredService<IDataProtectionProvider>();
        var (tenant, document) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var manual = new Uri(ManualOrderInvoiceDocumentLink.Create(protection, "https://hub.ravencia-test.com/", tenant, document)).AbsolutePath.Split('/')[^2];
        var provider = new Uri(InvoiceDocumentLink.Create(protection, "https://hub.ravencia-test.com/", tenant, document, document)).AbsolutePath.Split('/')[^2];
        var changed = manual[..^4] + (manual[^4] == 'A' ? 'B' : 'A') + manual[^3..];
        var client = (await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password)).Client;
        var answers = new HashSet<string>();
        foreach (var kind in new[] { "invoice-documents", "manual-invoice-documents" })
            foreach (var token in new[] { manual, provider, changed, manual[..^6], $"{tenant:N}:{document:N}", fixture.TenantId.ToString("D"), "x" })
                foreach (var end in new[] { "content", InvoiceDocumentLink.PdfFileName })
                {
                    using var response = await client.GetAsync($"/api/v1/public/{kind}/{token}/{end}");
                    answers.Add($"{(int)response.StatusCode} {response.Content.Headers.ContentLength} {response.Headers.CacheControl}");
                }
        Assert.StartsWith("404", Assert.Single(answers), StringComparison.Ordinal);
    }

    // Two open panels on the real hub, over real requests (long polling): each workspace's change reaches its own panel alone.
    [PostgreSqlFact]
    public async Task A_change_of_B_reaches_no_open_panel_of_A()
    {
        var b = await WorkspaceAsync("live");
        var (own, foreign) = (await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password), await SignInAsync(b.Email, ApiEndToEndFixture.Password));
        async Task<string> OpenAsync((HttpClient Client, string Csrf, string State) session)
        {
            var token = (await SendAsync(session, "/hubs/operations/negotiate?negotiateVersion=1", new { })).Body.GetProperty("connectionToken").GetString()!;
            var address = $"/hubs/operations?id={Uri.EscapeDataString(token)}";
            (await session.Client.GetAsync(address)).EnsureSuccessStatusCode().Dispose();
            using var hello = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent("{\"protocol\":\"json\",\"version\":1}\u001e") };
            hello.Headers.Add("X-CSRF-TOKEN", session.Csrf);
            (await session.Client.SendAsync(hello)).EnsureSuccessStatusCode().Dispose();
            Assert.Equal("{}\u001e", await session.Client.GetStringAsync(address));
            return address;
        }
        // What the panel receives in the time given; an open poll that ends without a message says nothing.
        static async Task<string> HeardAsync(HttpClient client, string address, TimeSpan time)
        {
            var heard = new StringBuilder();
            using var end = new CancellationTokenSource(time);
            try { while (true) heard.Append(await client.GetStringAsync(address, end.Token)); }
            catch (OperationCanceledException) { return heard.ToString(); }
        }
        var (ownAddress, foreignAddress) = (await OpenAsync(own), await OpenAsync(foreign));
        var now = DateTimeOffset.UtcNow;
        IntegrationOutboxEvent Change(Guid tenant) => new() { Id = Guid.CreateVersion7(), TenantId = tenant, ResourceType = "orders", OperationType = "updated", AggregateType = "Order", AggregateId = Guid.CreateVersion7(), AggregateVersion = 1, PayloadJson = "{}", CreatedAt = now, NextAttemptAt = now };
        var (ofA, ofB) = (Change(fixture.TenantId), Change(b.Tenant));
        await InDb(db => { db.IntegrationOutboxEvents.AddRange(ofA, ofB); return db.SaveChangesAsync(); });
        var services = fixture.Host!.Services;
        using var sender = ActivatorUtilities.CreateInstance<MarketplaceHub.Api.Realtime.OperationsRealtimeBroadcaster>(services);
        await sender.StartAsync(CancellationToken.None);
        var heard = await Task.WhenAll(HeardAsync(own.Client, ownAddress, TimeSpan.FromSeconds(12)), HeardAsync(foreign.Client, foreignAddress, TimeSpan.FromSeconds(12)));
        await sender.StopAsync(CancellationToken.None);
        Assert.Contains(ofA.Id.ToString(), heard[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ofB.Id.ToString(), heard[1], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ofB.Id.ToString(), heard[0], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ofA.Id.ToString(), heard[1], StringComparison.OrdinalIgnoreCase);
    }

    // A's label settings carry the sender's name and address: a workspace without its own is told it has none.
    [PostgreSqlFact]
    public async Task Label_settings_of_A_are_none_in_B()
    {
        var b = await WorkspaceAsync("label");
        var (own, other) = (await SignInAsync(fixture.Email(MembershipRole.Administrator), ApiEndToEndFixture.Password), await SignInAsync(b.Email, ApiEndToEndFixture.Password));
        foreach (var (path, body) in new (string, object)[] { ("/api/v1/settings/shipping-label", new { senderName = "Ornek Gonderici" }), ("/api/v1/settings/shipping-label-templates", new { templates = new[] { new { id = "t1", name = "Depo", settings = new { senderName = "Ornek Gonderici" } } } }) })
        {
            using var save = ApiTestHost.Json(HttpMethod.Put, path, own.Csrf, body);
            using var saved = await own.Client.SendAsync(save);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            Assert.Contains("Ornek Gonderici", await own.Client.GetStringAsync(path), StringComparison.Ordinal);
            var read = await other.Client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal((JsonValueKind.Null, 0L), (read.GetProperty("settings").ValueKind, read.GetProperty("version").GetInt64()));
        }
    }

    private async Task<(Guid Tenant, string Email)> WorkspaceAsync(string name)
    {
        var (tenant, email, now) = (Guid.CreateVersion7(), $"wall-{name}-{Guid.NewGuid():N}@example.invalid", DateTimeOffset.UtcNow);
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Tenants.Add(new Tenant { Id = tenant, Code = $"wall-{Guid.NewGuid():N}"[..20], DisplayName = $"Duvar {name}", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, DisplayName = "B sahibi", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now };
        Assert.True((await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(user, ApiEndToEndFixture.Password)).Succeeded);
        db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant, UserId = user.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        return (tenant, email);
    }

    private async Task<T> InDb<T>(Func<AppDbContext, Task<T>> read)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static int network;

    private async Task<(HttpClient Client, string Csrf, string State)> SignInAsync(string email, string password, Guid? tenantId = null, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<MarketplaceHub.Api.Security.SessionAuthMiddleware>? host = null)
    {
        var client = (host ?? fixture.Host!).CreateClient();
        client.DefaultRequestHeaders.Add(ApiTestHost.ClientAddressHeader, $"198.18.200.{Interlocked.Increment(ref network) % 250 + 1}");
        var csrf = await fixture.Host!.CsrfAsync(client);
        var answer = await SendAsync((client, csrf, ""), "/api/v1/auth/login", tenantId is null ? new { email, password } : new { email, password, tenantId });
        return (client, csrf, answer.Status == HttpStatusCode.OK ? answer.Body.GetProperty("state").GetString()! : $"{answer.Status} {answer.Body}");
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync((HttpClient Client, string Csrf, string State) session, string path, object body)
    {
        using var request = ApiTestHost.Json(HttpMethod.Post, path, session.Csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement);
    }
}
