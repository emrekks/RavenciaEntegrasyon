using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stok ve Fiyat Kontrolü" writes every panel stock of a connection to its marketplace: its routes are the owner's and
// administrators' (reads included); Başlat needs an Idempotency-Key.
[Collection("postgres-integration")]
public sealed class FullStockReconcileApiTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private WebApplicationFactory<SessionAuthMiddleware> Host() => fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting("FeatureFlags:ExternalWrites", "true"));

    private static async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, ApiEndToEndFixture fixture, MembershipRole role)
    {
        var client = host.CreateClient();
        using var csrfResponse = await client.GetAsync("/api/v1/auth/csrf");
        var csrf = (await csrfResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    [PostgreSqlFact]
    public async Task Only_the_owner_and_administrators_reach_the_full_stock_reconciliation()
    {
        using var host = Host();
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting, MembershipRole.ReadOnly })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                using var overview = await client.GetAsync("/api/v1/connections/full-stock-reconcile");
                Assert.True(overview.StatusCode == HttpStatusCode.Forbidden, $"{role}: {(int)overview.StatusCode}");
                var start = ApiTestHost.Json(HttpMethod.Post, "/api/v1/connections/full-stock-reconcile/runs", csrf, new { connectionIds = new[] { Guid.NewGuid() } });
                start.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                using var refused = await client.SendAsync(start);
                Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            }
        }
        var (owner, ownerCsrf) = await SignInAsync(host, fixture, MembershipRole.Owner);
        using (owner)
        {
            using var overview = await owner.GetAsync("/api/v1/connections/full-stock-reconcile");
            Assert.Equal(HttpStatusCode.OK, overview.StatusCode);
            using var keyless = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/connections/full-stock-reconcile/runs", ownerCsrf, new { connectionIds = new[] { Guid.NewGuid() } }));
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
        }
    }
}
