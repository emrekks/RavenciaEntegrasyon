using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Stoğu Pazaryerlerine Yeniden Gönder" writes to every marketplace, so it has the gate of the other owner-level writes:
// the owner and administrators only, for the preview as for the send; the send needs an Idempotency-Key.
[Collection("postgres-integration")]
public sealed class StockResendApiTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string PreviewPath = "/api/v1/products/stock-resend/preview";
    private const string SendPath = "/api/v1/products/stock-resend";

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

    private static HttpRequestMessage Post(string path, string csrf, bool key)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, path, csrf, new { productIds = Array.Empty<Guid>() });
        if (key) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    [PostgreSqlFact]
    public async Task Only_the_owner_and_administrators_preview_or_send_a_stock_resend()
    {
        using var host = Host();
        foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting, MembershipRole.ReadOnly })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                foreach (var path in new[] { PreviewPath, SendPath })
                {
                    using var refused = await client.SendAsync(Post(path, csrf, key: true));
                    Assert.True(refused.StatusCode == HttpStatusCode.Forbidden, $"{role} {path}: {(int)refused.StatusCode}");
                    Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
                }
            }
        }
        foreach (var role in new[] { MembershipRole.Owner, MembershipRole.Administrator })
        {
            var (client, csrf) = await SignInAsync(host, fixture, role);
            using (client)
            {
                // Past the role check: an empty selection is refused by the service; a send without a key by the key check.
                using var preview = await client.SendAsync(Post(PreviewPath, csrf, key: false));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, preview.StatusCode);
                using var keyless = await client.SendAsync(Post(SendPath, csrf, key: false));
                Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
                using var send = await client.SendAsync(Post(SendPath, csrf, key: true));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, send.StatusCode);
            }
        }
    }
}
