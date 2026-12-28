using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Bootstrap;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The right to manage the installation (iam.platform_administrators, tenant plan 2.1): it belongs to one account, no role of a workspace
// gives it, and without the second factor it opens nothing.
[Collection("postgres-integration")]
public sealed class PlatformAdministratorPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Area = "/api/v1/platform/no-such-route";
    private const string Users = "/api/v1/settings/users";

    [PostgreSqlFact]
    public async Task NoRoleOfAWorkspaceOpensThePlatformArea()
    {
        foreach (var role in Enum.GetValues<MembershipRole>())
        {
            var (client, csrf, signIn) = await fixture.SignInAsync(role, ownNetwork: true);
            using (client)
            using (signIn)
                foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete })
                    Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await SendAsync(client, method, Area, csrf));
        }
        using var anonymous = fixture.Host!.ClientFromOwnNetwork();
        Assert.Equal((HttpStatusCode.Unauthorized, "AUTHENTICATION_REQUIRED"), await SendAsync(anonymous, HttpMethod.Get, Area, null));
    }

    // The right is read on every request: given it works at once, taken back it ends at once. It opens nothing before the authenticator is on.
    [PostgreSqlFact]
    public async Task TheRight_NeedsTheSecondFactorForReadsToo_AndEndsWhenTakenBack()
    {
        // The lowest role of the workspace: the right comes from the account alone.
        var userId = await UserIdAsync(MembershipRole.ReadOnly);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.ReadOnly, ownNetwork: true);
        using (client)
        using (signIn)
        {
            await InScope(async db => { db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = userId, CreatedAt = DateTimeOffset.UtcNow }); await db.SaveChangesAsync(); });
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
                Assert.Equal((HttpStatusCode.Forbidden, "MFA_ENROLLMENT_REQUIRED"), await SendAsync(client, method, Area, csrf));

            await InScope(db => db.UserSecurities.Where(row => row.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(row => row.TotpState, TotpState.Enabled)));
            // Past every gate: the route itself does not exist.
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
                Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, method, Area, csrf)).Status);
            // It is no role: what the workspace keeps from this account stays kept.
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await SendAsync(client, HttpMethod.Get, Users, csrf));

            using (var status = await client.GetAsync("/api/v1/auth/security-status"))
                Assert.True((await status.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mfaRequired").GetBoolean());
            using (var disable = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/mfa/disable", csrf, new { password = ApiEndToEndFixture.Password, code = "000000" })))
                Assert.Equal("MFA_DISABLE_NOT_ALLOWED", (await ApiTestHost.ProblemAsync(disable)).GetProperty("code").GetString());

            await InScope(db => db.PlatformAdministrators.Where(row => row.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow)));
            Assert.Equal((HttpStatusCode.Forbidden, "PERMISSION_DENIED"), await SendAsync(client, HttpMethod.Get, Area, csrf));
        }
    }

    // An owner of the same workspace could otherwise sign in as the administrator with the one-time password this gives.
    [PostgreSqlFact]
    public async Task AnotherOwnerNeitherResetsNorDisablesTheAdministrator()
    {
        var userId = await UserIdAsync(MembershipRole.Operations);
        await InScope(async db => { db.PlatformAdministrators.Add(new PlatformAdministrator { UserId = userId, CreatedAt = DateTimeOffset.UtcNow }); await db.SaveChangesAsync(); });
        var (owner, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Owner, ownNetwork: true);
        using (owner)
        using (signIn)
        {
            foreach (var reset in new[] { "password-reset", "mfa-reset" })
                using (var refused = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"{Users}/{userId}/{reset}", csrf, new { password = ApiEndToEndFixture.Password })))
                {
                    Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
                    Assert.Equal("USER_IS_PLATFORM_ADMINISTRATOR", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
                }
            using (var refused = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Put, $"{Users}/{userId}/status", csrf, new { active = false, password = ApiEndToEndFixture.Password })))
                Assert.Equal("USER_IS_PLATFORM_ADMINISTRATOR", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
            await InScope(db => db.PlatformAdministrators.Where(row => row.UserId == userId).ExecuteUpdateAsync(set => set.SetProperty(row => row.RevokedAt, DateTimeOffset.UtcNow)));
            using var allowed = await owner.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"{Users}/{userId}/password-reset", csrf, new { password = ApiEndToEndFixture.Password }));
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    // On a database of its own: the migration gives the right to the installation's first owner and to nobody else; a new installation's
    // bootstrap gives it to the owner it makes.
    [PostgreSqlFact]
    public async Task TheInstallationsFirstOwnerHasTheRight_AfterTheMigrationAndAfterANewInstallation()
    {
        var test = new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        var admin = new Npgsql.NpgsqlConnectionStringBuilder(test.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString;
        foreach (var existing in new[] { true, false })
        {
            var database = $"mh_padmin_{Guid.NewGuid():N}"[..32];
            await ExecuteAsync(admin, $"CREATE DATABASE \"{database}\"");
            try
            {
                var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(new Npgsql.NpgsqlConnectionStringBuilder(test.ConnectionString) { Database = database, Pooling = false }.ConnectionString).Options;
                await using var db = TestDb.New(options);
                var all = db.Database.GetMigrations().ToList();
                var added = all.FindIndex(name => name.EndsWith("_AddPlatformAdministrators", StringComparison.Ordinal));
                await db.GetService<IMigrator>().MigrateAsync(existing ? all[added - 1] : null);
                Guid owner;
                if (existing)
                {
                    // The model writes these columns; at this migration they do not exist yet, so they are here for the seeding only.
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE iam.tenants ADD COLUMN \"PackageId\" uuid, ADD COLUMN \"DeletionRequestedAt\" timestamptz, ADD COLUMN \"DeletionStartedAt\" timestamptz, ADD COLUMN \"DeletedAt\" timestamptz");
                    var now = DateTimeOffset.UtcNow;
                    var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = "first", DisplayName = "First", CreatedAt = now, UpdatedAt = now };
                    db.Tenants.Add(tenant);
                    var accounts = new[] { "first", "second" }.Select(name => new ApplicationUser { Id = Guid.CreateVersion7(), UserName = name, Email = $"{name}@example.invalid", DisplayName = name, CreatedAt = now, UpdatedAt = now }).ToList();
                    db.Users.AddRange(accounts);
                    owner = accounts[0].Id;
                    db.TenantMemberships.AddRange(accounts.Select(account => new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenant.Id, UserId = account.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now }));
                    db.BootstrapStates.Add(new BootstrapState { Key = "initial-owner", CompletedAt = now, TenantId = tenant.Id, OwnerUserId = owner, ConfigurationFingerprint = "00" });
                    await db.SaveChangesAsync();
                    await db.Database.ExecuteSqlRawAsync("ALTER TABLE iam.tenants DROP COLUMN \"PackageId\", DROP COLUMN \"DeletionRequestedAt\", DROP COLUMN \"DeletionStartedAt\", DROP COLUMN \"DeletedAt\"");
                    await db.GetService<IMigrator>().MigrateAsync(all[added]);
                }
                else
                {
                    await using var scope = fixture.Host!.Services.CreateAsyncScope();
                    var users = new UserManager<ApplicationUser>(new Microsoft.AspNetCore.Identity.EntityFrameworkCore.UserStore<ApplicationUser, IdentityRole<Guid>, AppDbContext, Guid>(db),
                        scope.ServiceProvider.GetRequiredService<IOptions<IdentityOptions>>(), new PasswordHasher<ApplicationUser>(), [], [], new UpperInvariantLookupNormalizer(), new IdentityErrorDescriber(), scope.ServiceProvider,
                        Microsoft.Extensions.Logging.Abstractions.NullLogger<UserManager<ApplicationUser>>.Instance);
                    var bootstrap = new BootstrapService(db, users, Options.Create(new BootstrapOptions { Enabled = true, TenantCode = "first", TenantDisplayName = "First", OwnerEmail = "first@example.invalid", OwnerDisplayName = "First", OwnerPassword = ApiEndToEndFixture.Password }), TimeProvider.System);
                    await bootstrap.RunAsync(CancellationToken.None);
                    await bootstrap.RunAsync(CancellationToken.None);
                    owner = await db.Users.Select(user => user.Id).SingleAsync();
                }
                var row = await db.PlatformAdministrators.AsNoTracking().SingleAsync();
                Assert.Equal((owner, (DateTimeOffset?)null), (row.UserId, row.RevokedAt));
            }
            finally
            {
                await ExecuteAsync(admin, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
            }
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> UserIdAsync(MembershipRole role)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var email = fixture.Email(role);
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Users.Where(user => user.Email == email).Select(user => user.Id).SingleAsync();
    }

    private async Task InScope(Func<AppDbContext, Task> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private static async Task<(HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, HttpMethod method, string path, string? csrf)
    {
        using var response = await client.SendAsync(ApiTestHost.Json(method, path, method == HttpMethod.Get ? null : csrf, method == HttpMethod.Get ? null : new { }));
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.StartsWith('{') ? JsonDocument.Parse(body).RootElement.GetProperty("code").GetString() : null);
    }
}
