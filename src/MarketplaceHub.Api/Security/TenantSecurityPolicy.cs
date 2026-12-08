using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Api.Security;

// Ayarlar › Güvenlik › "Sahip ve Yöneticiler İçin İki Adımlı Doğrulama Zorunlu" (IND-002 b): the workspace's own switch,
// stored in tenant_settings under "security-policy" as {"requireMfaForElevatedRoles":true}. Off when missing or unreadable.
// Either this or the server's Security:RequireMfaForElevatedRoles turns ElevatedRoleMfaMiddleware's enforcement on.
// Only an owner with an active authenticator turns it on (SecurityPolicyEndpoints).
public static class TenantSecurityPolicy
{
    public const string SettingKey = "security-policy";
    public const string RequireMfaProperty = "requireMfaForElevatedRoles";

    public static async Task<(bool RequireMfa, long Version)> ReadAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var setting = await db.TenantSettings.AsNoTracking().Where(x => x.TenantId == tenantId && x.Key == SettingKey)
            .Select(x => new { x.ValueJson, x.Version }).SingleOrDefaultAsync(cancellationToken);
        return (Parse(setting?.ValueJson), setting?.Version ?? 0);
    }

    public static bool Parse(string? valueJson)
    {
        if (string.IsNullOrWhiteSpace(valueJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(valueJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(RequireMfaProperty, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string Serialize(bool requireMfa) => JsonSerializer.Serialize(new Dictionary<string, bool> { [RequireMfaProperty] = requireMfa });

    // The server switch (compose: MARKETPLACEHUB_REQUIRE_MFA_FOR_ELEVATED_ROLES).
    public static bool ServerRequiresMfa(IConfiguration configuration) => configuration.GetValue<bool>(ElevatedRoleMfaMiddleware.SettingKey);

    // Whether an owner or administrator of this workspace must have an authenticator before changing anything.
    public static async Task<bool> RequiresMfaAsync(IConfiguration configuration, AppDbContext db, Guid? tenantId, CancellationToken cancellationToken) =>
        ServerRequiresMfa(configuration) || tenantId is Guid tenant && (await ReadAsync(db, tenant, cancellationToken)).RequireMfa;
}
