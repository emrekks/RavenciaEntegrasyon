using System.Security.Cryptography;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The owner's APNs key on PostgreSQL: stored encrypted and bound to its tenant, read back whole, refused when it is not one.
[Collection("postgres-integration")]
public sealed class PushApnsStorePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private readonly PushApnsStore store = new(new EphemeralDataProtectionProvider(), fixture.TimeProvider);

    internal static string NewKey(ECCurve? curve = null)
    {
        using var key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKeyPem();
    }

    [PostgreSqlFact]
    public async Task AStoredKeyIsEncryptedAndReadBackByItsTenantOnly()
    {
        var (tenant, other) = (await SeedTenant(), await SeedTenant());
        var pem = NewKey();
        Assert.Null(await Save(tenant, " ABCDE12345 ", "TEAM567890", $"\r\n{pem}\r\n"));

        await using var db = fixture.CreateContext();
        var row = await db.PushApnsCredentials.AsNoTracking().SingleAsync(x => x.TenantId == tenant);
        Assert.StartsWith("b1.", row.ProtectedPrivateKey, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", row.ProtectedPrivateKey, StringComparison.Ordinal);
        var read = await store.ReadAsync(db, tenant, CancellationToken.None);
        Assert.Equal(new ApnsCredentials("ABCDE12345", "TEAM567890", pem), read);
        Assert.DoesNotContain("PRIVATE", read!.ToString(), StringComparison.Ordinal);
        Assert.Null(await store.ReadAsync(db, other, CancellationToken.None));

        // The same ciphertext on another tenant's row does not decrypt.
        db.PushApnsCredentials.Add(new PushApnsCredential { TenantId = other, KeyId = row.KeyId, TeamId = row.TeamId, ProtectedPrivateKey = row.ProtectedPrivateKey, UpdatedAt = row.UpdatedAt });
        await db.SaveChangesAsync();
        Assert.Null(await store.ReadAsync(db, other, CancellationToken.None));
    }

    [PostgreSqlFact]
    public async Task ASecondSaveReplacesTheKeyAndRemovingItIsRepeatable()
    {
        var tenant = await SeedTenant();
        var second = NewKey();
        Assert.Null(await Save(tenant, "ABCDE12345", "TEAM567890", NewKey()));
        Assert.Null(await Save(tenant, "FGHIJ12345", "TEAM567890", second));
        await using var db = fixture.CreateContext();
        Assert.Equal(new ApnsCredentials("FGHIJ12345", "TEAM567890", second), await store.ReadAsync(db, tenant, CancellationToken.None));
        await store.RemoveAsync(db, tenant, Guid.NewGuid(), "test", CancellationToken.None);
        await store.RemoveAsync(db, tenant, Guid.NewGuid(), "test", CancellationToken.None);
        Assert.Null(await store.ReadAsync(db, tenant, CancellationToken.None));
        var audit = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenant).OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(["PUSH_APNS_KEY_SAVED", "PUSH_APNS_KEY_SAVED", "PUSH_APNS_KEY_REMOVED"], audit.Select(x => x.Action));
        Assert.All(audit, row => Assert.DoesNotContain("PRIVATE", row.Reason!, StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task AnythingButAP256KeyAndTenCharacterIdsIsRefused()
    {
        var tenant = await SeedTenant();
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var rsa = RSA.Create(2048);
        string[] keys = ["", "not a key", NewKey(ECCurve.NamedCurves.nistP384), NewKey(ECCurve.NamedCurves.brainpoolP256r1), rsa.ExportPkcs8PrivateKeyPem(), ec.ExportECPrivateKeyPem(), ec.ExportSubjectPublicKeyInfoPem(),
            "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----", new string('A', 100_000)];
        foreach (var key in keys) Assert.NotNull(await Save(tenant, "ABCDE12345", "TEAM567890", key));
        foreach (var id in new[] { "", "ABCDE1234", "ABCDE123456", "abcde12345", "ABCDE1234-", "ABCDE1234İ" })
        {
            Assert.NotNull(await Save(tenant, id, "TEAM567890", NewKey()));
            Assert.NotNull(await Save(tenant, "ABCDE12345", id, NewKey()));
        }
        await using var db = fixture.CreateContext();
        Assert.False(await db.PushApnsCredentials.AnyAsync(x => x.TenantId == tenant));
    }

    // A curve the platform does not know must be the same refusal, whatever the platform throws for it.
    [PostgreSqlFact]
    public async Task AKeyOnACurveThePlatformDoesNotKnowIsRefused()
    {
        var tenant = await SeedTenant();
        using var known = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var der = known.ExportPkcs8PrivateKey();
        byte[] p256 = [0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07];
        foreach (var last in new byte[] { 0x01, 0x05, 0x7F })
        {
            var other = der.ToArray();
            other[other.AsSpan().IndexOf(p256) + p256.Length - 1] = last;
            Assert.NotNull(await Save(tenant, "ABCDE12345", "TEAM567890", PemEncoding.WriteString("PRIVATE KEY", other)));
        }
    }

    private async Task<string?> Save(Guid tenant, string keyId, string teamId, string key)
    {
        await using var db = fixture.CreateContext();
        return await store.SaveAsync(db, tenant, Guid.NewGuid(), "test", new PushApnsRequest(keyId, teamId, key), CancellationToken.None);
    }

    private async Task<Guid> SeedTenant()
    {
        await using var db = fixture.CreateContext();
        var tenant = PushTestData.NewTenant();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant.Id;
    }
}
