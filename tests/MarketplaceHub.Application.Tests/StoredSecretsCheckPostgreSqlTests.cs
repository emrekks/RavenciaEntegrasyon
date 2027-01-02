using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "secrets check", which the monthly restore drill asks of a restored set: the encrypted values of every workspace that open with the key
// ring at hand, as counts. Another ring or an empty one opens none of them, and the check leaves the ring as it found it.
[Collection("postgres-integration")]
public sealed class StoredSecretsCheckPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task EveryEncryptedValueIsTried_AndOnlyTheRightKeyRingOpensIt()
    {
        var root = Directory.CreateTempSubdirectory("stored-secrets-").FullName;
        try
        {
            var written = Ring(Path.Combine(root, "written"), generate: true);
            await using var db = fixture.CreateContext();
            var now = DateTimeOffset.UtcNow;
            var before = Counts(await StoredSecretsCheck.CountAsync(db, written, CancellationToken.None));
            var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"sec-{Guid.NewGuid():N}"[..20], DisplayName = "Deneme", CreatedAt = now, UpdatedAt = now };
            var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = $"{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
            db.AddRange(tenant, store);
            await db.SaveChangesAsync();
            var purpose = written.CreateProtector(BoundSecret.CredentialPurpose);
            // One that opens, one written for another store (it opens nowhere, on live neither), one replaced since (not asked).
            db.PlatformCredentials.AddRange(
                Credential(BoundSecret.ProtectForConnection(purpose, tenant.Id, store.Id, "{}"), null),
                Credential(BoundSecret.ProtectForConnection(purpose, tenant.Id, Guid.CreateVersion7(), "{}"), null),
                Credential("gone", now));
            db.WebhookSubscriptions.Add(new WebhookSubscription { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, RouteTokenHash = $"route-{Guid.NewGuid():N}", AuthenticationType = "API_KEY", ProtectedVerifierSecret = BoundSecret.ProtectForConnection(written.CreateProtector("MarketplaceHub.WebhookVerifier.v1"), tenant.Id, store.Id, "secret"), Status = "ACTIVE" });
            await db.SaveChangesAsync();
            // An authenticator, and two invoices' recipients under the one key (without the user and the invoices: no foreign keys in this transaction).
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                var user = Guid.CreateVersion7();
                db.UserSecurities.Add(new UserSecurity { UserId = user, TotpState = TotpState.Enabled, ProtectedTotpSecret = BoundSecret.Protect(written.CreateProtector(AuthEndpoints.TotpPurpose), BoundSecret.UserScope(user), "secret") });
                foreach (var recipient in new[] { "{}", "{\"Name\":\"x\"}" })
                    db.InvoicePartySnapshots.Add(new InvoicePartySnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InvoiceId = Guid.CreateVersion7(), Role = "RECEIVER", ProtectedContent = written.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1").Protect(recipient), ContentHash = "x", CreatedAt = now });
                await db.SaveChangesAsync();
                await transaction.CommitAsync();
            }

            var (readable, total) = Counts(await StoredSecretsCheck.CountAsync(db, written, CancellationToken.None));
            Assert.Equal((before.Readable + 4, before.Total + 5), (readable, total));

            // A ring that was lost: nothing opens, and no fresh key is put into the empty folder.
            var empty = Path.Combine(root, "empty");
            Assert.Equal((0, total), Counts(await StoredSecretsCheck.CountAsync(db, Ring(empty, generate: false), CancellationToken.None)));
            Assert.Empty(Directory.GetFileSystemEntries(empty));
            // Another installation's ring.
            var other = Ring(Path.Combine(root, "other"), generate: true);
            other.CreateProtector("x").Protect("x");
            Assert.Equal((0, total), Counts(await StoredSecretsCheck.CountAsync(db, other, CancellationToken.None)));

            PlatformCredential Credential(string content, DateTimeOffset? revokedAt) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, CredentialType = "API_KEY", ProtectedPayload = content, MaskedHint = "***", CreatedAt = now, RevokedAt = revokedAt, Version = 1 };
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static IDataProtectionProvider Ring(string folder, bool generate)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().PersistKeysToFileSystem(Directory.CreateDirectory(folder)).SetApplicationName("MarketplaceHub");
        services.Configure<KeyManagementOptions>(options => options.AutoGenerateKeys = generate);
        return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
    }

    // The line restore-drill.sh reads; its pattern there and here must stay the same.
    private static (int Readable, int Total) Counts(string line)
    {
        var match = System.Text.RegularExpressions.Regex.Match(line, "^Secrets check: readable=([0-9]+) total=([0-9]+)( [A-Za-z]+=[0-9]+/[0-9]+)*$");
        Assert.True(match.Success, line);
        return (int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value));
    }
}
