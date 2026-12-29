using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The tabs of one browser share its session cookie: a tab left open as one person must not read or write in the workspace of the next one.
[Collection("postgres-integration")]
public sealed class ScreenAccountPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlFact]
    public async Task A_screen_of_another_account_is_refused_before_anything_is_read_or_written()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using var held = signIn;
        using (client)
        {
            var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");
            var (tenant, user) = (me.GetProperty("tenantId").GetGuid(), me.GetProperty("id").GetGuid());
            var seen = DateTimeOffset.UtcNow.AddMinutes(-20);
            await ChangeSessionAsync(user, session => session.SetProperty(row => row.LastSeenAt, seen));

            (HttpMethod Method, string Path, object? Body)[] requests =
            [
                (HttpMethod.Get, "/api/v1/orders", null), (HttpMethod.Get, "/api/v1/auth/sessions", null), (HttpMethod.Put, "/api/v1/settings/shipping-label", new { senderName = "Yanlış Firma" }),
                (HttpMethod.Post, "/api/v1/auth/logout", null), (HttpMethod.Post, "/hubs/operations/negotiate?negotiateVersion=1", null)
            ];
            foreach (var screen in new[] { $"{Guid.NewGuid()}:{user}", $"{tenant}:{Guid.NewGuid()}", $"{user}:{tenant}", $"{tenant}", $"{tenant}:", $":{Guid.NewGuid()}", ":", "anonymous" })
                foreach (var (method, path, body) in requests)
                {
                    using var refused = await SendAsync(client, csrf, method, path, body, screen);
                    Assert.Equal((screen, path, HttpStatusCode.Unauthorized, ScreenAccount.RefusalCode), (screen, path, refused.StatusCode, (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString()));
                }

            // Nothing was written, the session was not ended, and the other tab did not keep it alive.
            await using (var scope = fixture.Host!.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var session = await db.UserSessions.AsNoTracking().SingleAsync(row => row.UserId == user && row.TenantId == tenant);
                Assert.Equal(SessionState.Active, session.State);
                Assert.True(session.LastSeenAt < DateTimeOffset.UtcNow.AddMinutes(-19));
            }
            using (var label = await client.GetAsync("/api/v1/settings/shipping-label")) Assert.DoesNotContain("Yanlış Firma", await label.Content.ReadAsStringAsync());

            // The screen's own account, and a request that belongs to no screen (a link, an image), go by the session.
            foreach (var screen in new[] { $"{tenant}:{user}", $"{tenant}:{user}".ToUpperInvariant(), $":{user}", null })
                using (var allowed = await SendAsync(client, csrf, HttpMethod.Get, "/api/v1/orders", null, screen)) Assert.Equal((screen, HttpStatusCode.OK), (screen, allowed.StatusCode));

            // The same person at a sign-in step (a changed password asks for the code again) is told that, not that someone else is signed in.
            await ChangeSessionAsync(user, session => session.SetProperty(row => row.State, SessionState.MfaChallenge).SetProperty(row => row.TenantId, (Guid?)null));
            using var step = await SendAsync(client, csrf, HttpMethod.Get, "/api/v1/orders", null, $"{tenant}:{user}");
            Assert.Equal((HttpStatusCode.Forbidden, "SESSION_STATE_FORBIDDEN"), (step.StatusCode, (await ApiTestHost.ProblemAsync(step)).GetProperty("code").GetString()));
        }
    }

    private async Task ChangeSessionAsync(Guid user, Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<UserSession>> change)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AppDbContext>().UserSessions.Where(row => row.UserId == user && row.State == SessionState.Active).ExecuteUpdateAsync(change));
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string csrf, HttpMethod method, string path, object? body, string? screen)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (screen is not null) Assert.True(request.Headers.TryAddWithoutValidation(ScreenAccount.HeaderName, screen));
        return await client.SendAsync(request);
    }
}

public sealed class TypedNameTests
{
    [Theory]
    [InlineData("  Moda Evi ", "Moda Evi")]
    [InlineData("\u202EModa\u202C\u200F Evi\u200B", "Moda Evi")]
    [InlineData("Moda\tEvi\n", "Moda Evi")]
    [InlineData("Şık & Güzel <Butik> \"1\"", "Şık & Güzel <Butik> \"1\"")]
    [InlineData("\u202E\u200B ", "")]
    [InlineData("Moda\u2028Evi\u2029", "Moda Evi")]
    [InlineData("Moda\U000E0001 Evi\U000E0041\U000E007F", "Moda Evi")]
    [InlineData("Çiçek 🌸 Evi", "Çiçek 🌸 Evi")]
    [InlineData(null, "")]
    public void A_typed_name_keeps_what_is_seen(string? typed, string kept) => Assert.Equal(kept, TypedName.Clean(typed));
}
