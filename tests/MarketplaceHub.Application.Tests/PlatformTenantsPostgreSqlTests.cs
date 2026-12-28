using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The installation's workspaces for the platform administrator (tenant plan 2.3): what the list and the detail say, and closing and reopening
// one with the password asked again. His own workspace cannot be closed by any way.
[Collection("postgres-integration")]
public sealed class PlatformTenantsPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Tenants = "/api/v1/platform/tenants";

    [PostgreSqlFact]
    public async Task TheAdministratorSeesEveryWorkspace_AndClosesAndReopensAnotherOne()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, codes) = await AdministratorAsync();
        using (client)
        {
            var list = await client.GetFromJsonAsync<JsonElement>(Tenants);
            var rows = list.GetProperty("items").EnumerateArray().ToList();
            var (mine, theirs) = (Row(rows, fixture.TenantId), Row(rows, other.Tenant));
            Assert.Equal((true, "ACTIVE", 0), (mine.GetProperty("own").GetBoolean(), mine.GetProperty("state").GetString(), mine.GetProperty("stores").GetInt32()));
            Assert.Equal((false, "ACTIVE", 1, 1, 1), (theirs.GetProperty("own").GetBoolean(), theirs.GetProperty("state").GetString(), theirs.GetProperty("stores").GetInt32(), theirs.GetProperty("failingStores").GetInt32(), theirs.GetProperty("waitingJobs").GetInt32()));
            Assert.Equal((list.GetProperty("total").GetInt32(), rows.Count), (list.GetProperty("open").GetInt32() + list.GetProperty("closed").GetInt32(), list.GetProperty("total").GetInt32()));

            // Codes and counts, never a failure's text: it may hold an order number or a buyer's name.
            var body = await client.GetStringAsync($"{Tenants}/{other.Tenant}");
            Assert.DoesNotContain("SECRET-BUYER", body, StringComparison.Ordinal);
            var detail = JsonDocument.Parse(body).RootElement;
            Assert.Equal(("REMOTE_RATE_LIMITED", 1), (detail.GetProperty("errors")[0].GetProperty("code").GetString(), detail.GetProperty("errors")[0].GetProperty("count").GetInt32()));
            Assert.Equal(("TRENDYOL", "ACTIVE", "AUTH_FAILED"), (detail.GetProperty("stores")[0].GetProperty("platformCode").GetString(), detail.GetProperty("stores")[0].GetProperty("status").GetString(), detail.GetProperty("stores")[0].GetProperty("errorCode").GetString()));

            Assert.Equal((HttpStatusCode.BadRequest, "INVALID_REQUEST"), await PostAsync(client, csrf, other.Tenant, "close", new { reason = " ", password = ApiEndToEndFixture.Password, recoveryCode = codes[0] }));
            Assert.Equal("open", await StateAsync(other.Tenant));
            // The password alone is not enough: the account has an authenticator.
            Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, csrf, other.Tenant, "close", new { reason = "deneme", password = ApiEndToEndFixture.Password })).Status);
            Assert.Equal("open", await StateAsync(other.Tenant));

            Assert.Equal((HttpStatusCode.Conflict, "PLATFORM_TENANT_IS_OWN"), await PostAsync(client, csrf, fixture.TenantId, "close", new { reason = "deneme", password = ApiEndToEndFixture.Password, recoveryCode = codes[1] }));
            Assert.Equal("open", await StateAsync(fixture.TenantId));

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "close", new { reason = "Ödeme bekleniyor", password = ApiEndToEndFixture.Password, recoveryCode = codes[2] })).Status);
            Assert.Equal("closed", await StateAsync(other.Tenant));
            detail = await client.GetFromJsonAsync<JsonElement>($"{Tenants}/{other.Tenant}");
            Assert.Equal("CLOSED", detail.GetProperty("tenant").GetProperty("state").GetString());
            var closing = detail.GetProperty("history")[0];
            Assert.Equal((TenantLifecycleService.ClosedAction, "Ödeme bekleniyor", "E2E Owner"), (closing.GetProperty("action").GetString(), closing.GetProperty("reason").GetString(), closing.GetProperty("actorName").GetString()));

            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(client, csrf, other.Tenant, "reopen", new { reason = "Ödendi", password = ApiEndToEndFixture.Password, recoveryCode = codes[3] })).Status);
            Assert.Equal("READING_ORDERS", Row((await client.GetFromJsonAsync<JsonElement>(Tenants)).GetProperty("items").EnumerateArray().ToList(), other.Tenant).GetProperty("state").GetString());

            Assert.Equal((HttpStatusCode.NotFound, "PLATFORM_TENANT_NOT_FOUND"), await PostAsync(client, csrf, Guid.CreateVersion7(), "close", new { reason = "yok", password = ApiEndToEndFixture.Password, recoveryCode = codes[4] }));
            using var missing = await client.GetAsync($"{Tenants}/{Guid.CreateVersion7()}");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    [PostgreSqlFact]
    public async Task TheOwnerOfAWorkspaceReachesNoneOfIt()
    {
        var other = await SeedOtherAsync();
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        {
            foreach (var path in new[] { Tenants, $"{Tenants}/{fixture.TenantId}" })
                using (var read = await client.GetAsync(path)) Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
            foreach (var change in new[] { "close", "reopen" })
                Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await PostAsync(client, csrf, other.Tenant, change, new { reason = "deneme", password = ApiEndToEndFixture.Password }));
            Assert.Equal("open", await StateAsync(other.Tenant));
        }
    }

    // The server's own console does the same work through the same service, and not without the operator's authorization.
    [PostgreSqlFact]
    public async Task TheServersCommandsCloseAndReopen_AndRefuseTheAdministratorsOwnWorkspace()
    {
        const string authorization = "MARKETPLACEHUB_BREAK_GLASS_AUTHORIZED";
        var other = await SeedOtherAsync();
        (await AdministratorAsync()).Client.Dispose();
        var services = fixture.Host!.Services;
        var output = new StringWriter();
        Task<bool> Run(params string[] args) => PlatformTenantCommands.RunAsync(args, services, output, CancellationToken.None);

        Assert.False(await Run("migrate"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run("tenant", "disable", other.Code, "deneme"));
        Assert.Equal("open", await StateAsync(other.Tenant));
        Environment.SetEnvironmentVariable(authorization, "true");
        try
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Run("tenant", "disable", other.Code));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("tenant", "disable", "no-such-tenant", "deneme"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run("tenant", "disable", $"e2e-{fixture.Run}", "deneme"));
            Assert.Equal("open", await StateAsync(fixture.TenantId));

            Assert.True(await Run("tenant", "disable", other.Code, "deneme"));
            Assert.Equal("closed", await StateAsync(other.Tenant));
            Assert.True(await Run("tenant", "list"));
            Assert.Contains($"{other.Code}\tCLOSED\t", output.ToString(), StringComparison.Ordinal);
            Assert.True(await Run("tenant", "enable", other.Code, "deneme bitti"));
            Assert.Equal("open", await StateAsync(other.Tenant));
        }
        finally { Environment.SetEnvironmentVariable(authorization, null); }
    }

    private static JsonElement Row(List<JsonElement> rows, Guid tenant) => rows.Single(row => row.GetProperty("id").GetGuid() == tenant);

    private async Task<string> StateAsync(Guid tenant)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tenants.AnyAsync(row => row.Id == tenant && row.Status == RecordStatus.Disabled) ? "closed" : "open";
    }

    private static async Task<(HttpStatusCode Status, string? Code)> PostAsync(HttpClient client, string csrf, Guid tenant, string change, object body)
    {
        using var response = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"{Tenants}/{tenant}/{change}", csrf, body));
        return (response.StatusCode, response.IsSuccessStatusCode ? null : (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
    }

    // The fixture's owner, made the administrator, with the authenticator on; one recovery code a password check.
    private async Task<(HttpClient Client, string Csrf, string[] Codes)> AdministratorAsync()
    {
        await using (var scope = fixture.Host!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var email = fixture.Email(MembershipRole.Owner);
            var userId = await db.Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
            if (!await db.PlatformAdministrators.AnyAsync(row => row.UserId == userId)) db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = userId, CreatedAt = DateTimeOffset.UtcNow });
            // Each test enrols it anew.
            await db.UserSecurities.Where(row => row.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Disabled).SetProperty(row => row.ProtectedTotpSecret, (string?)null));
            await db.SaveChangesAsync();
        }
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        signIn.Dispose();
        var secret = await ApiSecurityEndToEndTests.StartSetupAsync(client, csrf, new { password = ApiEndToEndFixture.Password });
        return (client, csrf, await ApiSecurityEndToEndTests.ConfirmAsync(client, csrf, secret));
    }

    private async Task<(Guid Tenant, string Code)> SeedOtherAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"other-{Guid.NewGuid():N}"[..20], DisplayName = "Öteki Firma", CreatedAt = now, UpdatedAt = now };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = $"pt-{tenant.Id:N}", Status = ConnectionStatus.Active, ApiVersion = "V1", LastErrorCode = "AUTH_FAILED" };
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(store);
        db.IntegrationJobs.Add(IntegrationJobFactory.New(new(tenant.Id, store.Id, "PLATFORM_TENANTS_TEST", "{}", $"pt:{tenant.Id:N}", "platform-tenants-test", now.AddHours(1)) { CreatedAt = now }));
        var failed = IntegrationJobFactory.New(new(tenant.Id, store.Id, "PLATFORM_TENANTS_TEST", "{}", $"pt-failed:{tenant.Id:N}", "platform-tenants-test", now) { CreatedAt = now });
        (failed.Status, failed.LastErrorCode, failed.LastErrorSummary, failed.StartedAt) = (JobStatus.Dead, "REMOTE_RATE_LIMITED", "SECRET-BUYER 5551112233", now.AddMinutes(-5));
        db.IntegrationJobs.Add(failed);
        await db.SaveChangesAsync();
        return (tenant.Id, tenant.Code);
    }
}
