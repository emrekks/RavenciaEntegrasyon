using System.Security.Cryptography;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;

public sealed class TrendyolEFaturamAuthenticationHandler(AppDbContext db, IDataProtectionProvider dataProtection, IOptions<TrendyolEFaturamOptions> options)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector(BoundSecret.CredentialPurpose);

    public async Task<TrendyolEFaturamRequestContext?> LoadAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        await TenantGate.EnsureOpenAsync(db, tenantId, cancellationToken);
        var connection = TenantGate.AsTheWriteFoundIt(db, await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(
            x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM" && x.ApiVersion == "1.0.0",
            cancellationToken));
        var credential = await db.PlatformCredentials.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.CredentialType == "EMAIL_PASSWORD" && x.RevokedAt == null)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (connection is null || credential is null) return null;

        TrendyolEFaturamCredentialPayload? payload;
        TrendyolEFaturamConnectionSettings? settings;
        try
        {
            payload = JsonSerializer.Deserialize<TrendyolEFaturamCredentialPayload>(BoundSecret.UnprotectForConnection(_protector, credential.TenantId, credential.ConnectionId, credential.ProtectedPayload));
            settings = JsonSerializer.Deserialize<TrendyolEFaturamConnectionSettings>(connection.SettingsJson);
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            return null;
        }

        if (payload is null || settings is null
            || string.IsNullOrWhiteSpace(payload.Email)
            || string.IsNullOrWhiteSpace(payload.Password)) return null;
        if (!IntegrationRuntimePolicy.TryResolveBaseAddress(connection.Environment, options.Value.StageBaseAddress, options.Value.ProductionBaseAddress, out var baseAddress)) return null;
        return new(connection, baseAddress, payload, settings, credential.Id);
    }
}

public sealed record TrendyolEFaturamRequestContext(
    PlatformConnection Connection,
    Uri BaseAddress,
    TrendyolEFaturamCredentialPayload Credential,
    TrendyolEFaturamConnectionSettings Settings,
    // Keys the access-token cache: a rotated credential gets a new id and never reuses the old token.
    Guid CredentialId)
{
    public bool ExternalWritesEnabled => Settings.ExternalWritesEnabled;
}

public sealed record TrendyolEFaturamAccessContext(
    string AccessToken,
    long CompanyId,
    long UserId,
    DateTimeOffset? IssuedAt = null,
    DateTimeOffset? NotBefore = null,
    DateTimeOffset? ExpiresAt = null,
    string? Issuer = null,
    string? Audience = null,
    bool? HasInvoiceCreatePrivilege = null,
    bool? HasInvoiceReadPrivilege = null)
{
    // The generated ToString would print the bearer token.
    public override string ToString() => $"TrendyolEFaturamAccessContext {{ CompanyId = {CompanyId}, ExpiresAt = {ExpiresAt:O} }}";
}
