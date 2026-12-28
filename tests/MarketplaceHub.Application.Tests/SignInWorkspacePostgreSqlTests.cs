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

// An account of two workspaces: which one a sign-in opens, that the first password change keeps it, the name the panel shows, and the
// phone, which gets the notices of the workspace it is signed in to (tenant plan 3.1).
[Collection("postgres-integration")]
public sealed class SignInWorkspacePostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string NewPassword = "Kuzey-Ruzgar-Kapi#2027";

    [PostgreSqlFact]
    public async Task TheFirstPasswordChangeKeepsTheChosenWorkspace_AndThePanelNamesIt()
    {
        var account = await AccountOfTwoAsync(changePassword: true);
        using var client = fixture.Host!.ClientFromOwnNetwork();
        var csrf = await fixture.Host.CsrfAsync(client);
        using (var unchosen = await SignInAsync(client, csrf, account, null))
        {
            var problem = await ApiTestHost.ProblemAsync(unchosen);
            Assert.Equal((HttpStatusCode.Conflict, "TENANT_SELECTION_REQUIRED"), (unchosen.StatusCode, problem.GetProperty("code").GetString()));
            Assert.Equal(["Eski Firma", "Yeni Firma"], problem.GetProperty("tenants").EnumerateArray().Select(option => option.GetProperty("displayName").GetString()));
        }
        // The newer one is chosen: taking the oldest membership at the password step would open the other.
        using (var chosen = await SignInAsync(client, csrf, account, account.Newer)) Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        var waiting = await MeAsync(client);
        Assert.Equal(("PASSWORD_CHANGE_REQUIRED", JsonValueKind.Null), (waiting.GetProperty("state").GetString(), waiting.GetProperty("workspaceName").ValueKind));
        await ChangePasswordAsync(client, csrf);
        var me = await MeAsync(client);
        Assert.Equal(("ACTIVE", account.Newer, "Yeni Firma"), (me.GetProperty("state").GetString(), me.GetProperty("tenantId").GetGuid(), me.GetProperty("workspaceName").GetString()));
    }

    // Signed in for an invitation, with no workspace; two open to the account while it changes its password: none is picked for it.
    [PostgreSqlFact]
    public async Task WorkspacesThatOpenDuringThePasswordChangeAreNotChosenForThePerson()
    {
        var account = await AccountOfTwoAsync(changePassword: true);
        using var client = fixture.Host!.ClientFromOwnNetwork();
        var csrf = await fixture.Host.CsrfAsync(client);
        using (var chosen = await SignInAsync(client, csrf, account, account.Older)) Assert.Equal(HttpStatusCode.OK, chosen.StatusCode);
        await InScope(db => db.UserSessions.Where(x => x.UserId == account.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.TenantId, (Guid?)null)));
        await ChangePasswordAsync(client, csrf);
        var me = await MeAsync(client);
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (me.GetProperty("tenantId").ValueKind, me.GetProperty("workspaceName").ValueKind));
    }

    [PostgreSqlFact]
    public async Task OnePhoneOfTwoWorkspacesBelongsToTheOneItIsSignedInTo()
    {
        var account = await AccountOfTwoAsync(changePassword: false);
        var phone = PushDevicePostgreSqlTests.NewToken();
        foreach (var workspace in new[] { account.Older, account.Newer, account.Older })
        {
            using var client = fixture.Host!.ClientFromOwnNetwork();
            var csrf = await fixture.Host.CsrfAsync(client);
            using (var signIn = await SignInAsync(client, csrf, account, workspace)) Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            using (var registered = await client.SendAsync(ApiTestHost.Json(HttpMethod.Put, "/api/v1/notifications/push/device", csrf, new { token = phone, environment = PushEnvironments.Production })))
                Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
            await InScope(async db => Assert.Equal(workspace, (await db.PushDevices.AsNoTracking().SingleAsync(x => x.DeviceToken == phone)).TenantId));
        }
    }

    private static Task<HttpResponseMessage> SignInAsync(HttpClient client, string csrf, Account account, Guid? workspace) =>
        client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = account.Email, password = ApiEndToEndFixture.Password, tenantId = workspace }));

    private static Task<JsonElement> MeAsync(HttpClient client) => client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");

    private static async Task ChangePasswordAsync(HttpClient client, string csrf)
    {
        using var changed = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/change-password", csrf, new { currentPassword = ApiEndToEndFixture.Password, newPassword = NewPassword }));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
    }

    private sealed record Account(Guid Id, string Email, Guid Older, Guid Newer);

    private async Task<Account> AccountOfTwoAsync(bool changePassword)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (id, now) = (Guid.CreateVersion7(), DateTimeOffset.UtcNow);
        var email = $"two-{id:N}@example.invalid";
        var created = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(
            new ApplicationUser { Id = id, UserName = email, Email = email, DisplayName = "Deneme", ForcePasswordChange = changePassword, CreatedAt = now, UpdatedAt = now }, ApiEndToEndFixture.Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(error => error.Description)));
        db.UserSecurities.Add(new UserSecurity { UserId = id, TotpState = TotpState.Disabled });
        var workspaces = new[] { "Eski Firma", "Yeni Firma" }.Select((name, index) => new Tenant { Id = Guid.CreateVersion7(), Code = $"two-{Guid.NewGuid():N}"[..30], DisplayName = name, CreatedAt = now.AddDays(index - 2), UpdatedAt = now }).ToArray();
        db.Tenants.AddRange(workspaces);
        await db.SaveChangesAsync();
        foreach (var workspace in workspaces)
            db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = workspace.Id, UserId = id, Role = MembershipRole.Owner, CreatedAt = workspace.CreatedAt, UpdatedAt = now });
        await db.SaveChangesAsync();
        return new(id, email, workspaces[0].Id, workspaces[1].Id);
    }

    private async Task InScope(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
