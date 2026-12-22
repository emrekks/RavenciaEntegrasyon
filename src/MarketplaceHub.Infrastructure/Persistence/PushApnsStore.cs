using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>The tenant's APNs credentials, the private key decrypted (PKCS#8 PEM). Never logged: ToString names the Key ID only.</summary>
public sealed record ApnsCredentials(string KeyId, string TeamId, string PrivateKeyPem)
{
    public override string ToString() => $"ApnsCredentials {{ KeyId = {KeyId} }}";
}

// The APNs signing key the owner enters in the panel, one per tenant, encrypted with Data Protection and bound to the tenant
// (BoundSecret) like the Claude API key (AiSettingsService). It has a table of its own instead of a tenant_settings row because the
// read-only database role reads tenant_settings values; a column of its own is hidden from it (install-readonly-db-role.sh).
public sealed class PushApnsStore(IDataProtectionProvider dataProtection, TimeProvider timeProvider)
{
    private const string ProtectionPurpose = "MarketplaceHub.PushApns.v1";
    private const string KeyLabel = "PRIVATE KEY";
    // The DER form of P-256's object identifier (1.2.840.10045.3.1.7), as a public key names its curve.
    private static readonly byte[] P256Parameters = [0x06, 0x08, 0x2A, 0x86, 0x48, 0xCE, 0x3D, 0x03, 0x01, 0x07];
    private const int MaximumKeyText = 2_000;
    private readonly IDataProtector protector = dataProtection.CreateProtector(ProtectionPurpose);

    // Null: none stored, or the stored key cannot be decrypted here (the owner enters it again).
    public async Task<ApnsCredentials?> ReadAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var stored = await db.PushApnsCredentials.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        if (stored is null) return null;
        try { return new(stored.KeyId, stored.TeamId, BoundSecret.Unprotect(protector, Scope(tenantId), stored.ProtectedPrivateKey)); }
        catch (CryptographicException) { return null; }
    }

    // Stores or replaces the credentials with their audit row in one save; the error in Turkish when they are not usable.
    public async Task<string?> SaveAsync(AppDbContext db, Guid tenantId, Guid userId, string correlationId, PushApnsRequest request, CancellationToken cancellationToken)
    {
        var (keyId, teamId) = (request.KeyId?.Trim() ?? "", request.TeamId?.Trim() ?? "");
        if (!IsAppleId(keyId)) return "Key ID 10 karakter olmalı; yalnız büyük harf ve rakam içerir.";
        if (!IsAppleId(teamId)) return "Team ID 10 karakter olmalı; yalnız büyük harf ve rakam içerir.";
        if (NormalizeKey(request.PrivateKey) is not { } pem) return "Dosya geçerli bir APNs anahtarı (.p8) değil.";
        var stored = await db.PushApnsCredentials.SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        var isNew = stored is null;
        var protectedKey = BoundSecret.Protect(protector, Scope(tenantId), pem);
        if (stored is null)
        {
            stored = new PushApnsCredential { TenantId = tenantId, KeyId = keyId, TeamId = teamId, ProtectedPrivateKey = protectedKey };
            db.PushApnsCredentials.Add(stored);
        }
        (stored.KeyId, stored.TeamId, stored.ProtectedPrivateKey, stored.UpdatedAt) = (keyId, teamId, protectedKey, timeProvider.GetUtcNow());
        Audit(db, tenantId, userId, correlationId, "PUSH_APNS_KEY_SAVED", $"APNs anahtarı {(isNew ? "kaydedildi" : "değiştirildi")} (Key ID {keyId}).");
        await db.SaveChangesAsync(cancellationToken);
        return null;
    }

    // One statement finds and removes the row, so of two removals at once the later finds none and writes no audit row.
    public async Task RemoveAsync(AppDbContext db, Guid tenantId, Guid userId, string correlationId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var removed = await db.Database.SqlQuery<string>($"""DELETE FROM ops.push_apns_credentials WHERE "TenantId" = {tenantId} RETURNING "KeyId" AS "Value" """).ToListAsync(cancellationToken);
        if (removed.Count == 0) return;
        Audit(db, tenantId, userId, correlationId, "PUSH_APNS_KEY_REMOVED", $"APNs anahtarı kaldırıldı (Key ID {removed[0]}).");
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static string Scope(Guid tenantId) => $"tenant:{tenantId:N}/push-apns";

    private static bool IsAppleId(string value) => value.Length == 10 && value.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));

    // The key alone, written again as PEM (nothing else of the file is kept); null when it is not one PKCS#8 P-256 private key.
    private static string? NormalizeKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaximumKeyText || !PemEncoding.TryFind(text, out var fields) || text[fields.Label] != KeyLabel) return null;
        try
        {
            var der = Convert.FromBase64String(text[fields.Base64Data]);
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(der, out var read);
            // The curve's id is read from the exported public key: the platforms name an imported curve differently.
            return read == der.Length && new PublicKey(key).EncodedParameters?.RawData.AsSpan().SequenceEqual(P256Parameters) == true ? PemEncoding.WriteString(KeyLabel, der) : null;
        }
        catch (CryptographicException) { return null; }
        // A curve this platform does not support (PlatformNotSupportedException).
        catch (NotSupportedException) { return null; }
    }

    private void Audit(AppDbContext db, Guid tenantId, Guid userId, string correlationId, string action, string reason) => db.AuditLogs.Add(new AuditLog
    {
        TenantId = tenantId,
        ActorUserId = userId,
        Action = action,
        TargetType = "PushApnsCredential",
        TargetId = tenantId.ToString("D"),
        Reason = reason,
        CorrelationId = correlationId,
        CreatedAt = timeProvider.GetUtcNow()
    });
}
