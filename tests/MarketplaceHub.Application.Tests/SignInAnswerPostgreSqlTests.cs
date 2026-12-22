using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What POST /auth/login says about the password beside the session's state: the panel offers it to the phone's password app by it.
[Collection("postgres-integration")]
public sealed class SignInAnswerPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlFact]
    public async Task AOneTimePasswordIsNamed_WithAndWithoutTheSecondFactor_AndOnlyAfterTheRightPassword()
    {
        foreach (var (authenticator, oneTime, state) in new[] { (false, false, "ACTIVE"), (false, true, "PASSWORD_CHANGE_REQUIRED"), (true, false, "MFA_CHALLENGE"), (true, true, "MFA_CHALLENGE") })
        {
            var email = $"answer-{authenticator}-{oneTime}-{fixture.Run}@example.invalid".ToLowerInvariant();
            await CreateUserAsync(email, authenticator, oneTime);
            var answer = await SignInAsync(email, ApiEndToEndFixture.Password, HttpStatusCode.OK);
            Assert.Equal((state, oneTime), (answer.GetProperty("state").GetString(), answer.GetProperty("mustChangePassword").GetBoolean()));
            var refused = await SignInAsync(email, "Wrong-Password#2026", HttpStatusCode.Unauthorized);
            Assert.False(refused.TryGetProperty("mustChangePassword", out _));
        }
    }

    private async Task<JsonElement> SignInAsync(string email, string password, HttpStatusCode expected)
    {
        using var client = fixture.Host!.ClientFromOwnNetwork();
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email, password }));
        Assert.Equal(expected, signIn.StatusCode);
        return await signIn.Content.ReadFromJsonAsync<JsonElement>();
    }

    private async Task CreateUserAsync(string email, bool authenticator, bool oneTimePassword)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var now = DateTimeOffset.UtcNow;
        var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, DisplayName = "E2E Giriş", ForcePasswordChange = oneTimePassword, CreatedAt = now, UpdatedAt = now };
        var created = await users.CreateAsync(user, ApiEndToEndFixture.Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = authenticator ? TotpState.Enabled : TotpState.Disabled });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, UserId = user.Id, Role = MembershipRole.Operations, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
    }
}
