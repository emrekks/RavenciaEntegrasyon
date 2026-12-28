using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Security;

// Ayarlar › Güvenlik › "Sahip ve Yöneticiler İçin İki Adımlı Doğrulama Zorunlu" (IND-002 b): the workspace's own switch,
// stored in tenant_settings under "security-policy" as {"requireMfaForElevatedRoles":true}. Off when missing or unreadable.
// Either this or the server's Security:RequireMfaForElevatedRoles turns the API's ElevatedRoleMfaMiddleware enforcement
// on. Only an owner with an active authenticator turns it on (SecurityPolicyEndpoints). Scoped: it reads and writes with
// the request's own context (ARC-004: the API layer calls this instead of taking AppDbContext).
public sealed class TenantSecurityPolicy(AppDbContext db)
{
    public const string SettingKey = "security-policy";
    public const string RequireMfaProperty = "requireMfaForElevatedRoles";
    // The server switch (compose: MARKETPLACEHUB_REQUIRE_MFA_FOR_ELEVATED_ROLES).
    public const string ServerSettingKey = "Security:RequireMfaForElevatedRoles";
    public const string Changed = "SECURITY_POLICY_CHANGED";

    public async Task<(bool RequireMfa, long Version)> ReadAsync(Guid tenantId, CancellationToken cancellationToken)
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

    public static bool ServerRequiresMfa(IConfiguration configuration) => configuration.GetValue<bool>(ServerSettingKey);

    // Whether an owner or administrator of this workspace must have an authenticator before changing anything.
    public async Task<bool> RequiresMfaAsync(IConfiguration configuration, Guid? tenantId, CancellationToken cancellationToken) =>
        ServerRequiresMfa(configuration) || tenantId is Guid tenant && (await ReadAsync(tenant, cancellationToken)).RequireMfa;

    // Whether the account manages the installation (Admin Paneli). Its second factor is always required.
    public Task<bool> IsPlatformAdministratorAsync(Guid userId, CancellationToken cancellationToken) =>
        db.PlatformAdministrators.AnyAsync(x => x.UserId == userId && x.RevokedAt == null, cancellationToken);

    // Whether taking this workspace away leaves the platform administrator without one to sign in to. A workspace that had invited him for help
    // may let him go; the last one he can enter may not.
    public async Task<bool> IsPlatformAdministratorsLastWorkspaceAsync(Guid userId, Guid tenantId, CancellationToken cancellationToken) =>
        await IsPlatformAdministratorAsync(userId, cancellationToken)
        && !await db.TenantMemberships.AcrossTenants("TenantMembership@TenantSecurityPolicy.IsPlatformAdministratorsLastWorkspaceAsync").AsNoTracking()
            .AnyAsync(x => x.UserId == userId && x.TenantId != tenantId && x.Status == RecordStatus.Active
                && db.Tenants.Any(tenant => tenant.Id == x.TenantId && tenant.Status == RecordStatus.Active), cancellationToken);

    // Whether any workspace the account is an owner or administrator of requires the second factor. The authenticator is the
    // account's, not a workspace's, so turning it off asks this and not only about the workspace signed into.
    // The installation's administrator always needs it.
    public async Task<bool> RequiresMfaOfUserAsync(IConfiguration configuration, Guid userId, CancellationToken cancellationToken)
    {
        if (await IsPlatformAdministratorAsync(userId, cancellationToken)) return true;
        var elevated = await db.TenantMemberships.AcrossTenants("TenantMembership@TenantSecurityPolicy.RequiresMfaOfUserAsync").AsNoTracking()
            .Where(x => x.UserId == userId && x.Status == RecordStatus.Active && (x.Role == MembershipRole.Owner || x.Role == MembershipRole.Administrator)
                && db.Tenants.Any(tenant => tenant.Id == x.TenantId && tenant.Status == RecordStatus.Active))
            .Select(x => x.TenantId).ToListAsync(cancellationToken);
        if (elevated.Count == 0) return false;
        if (ServerRequiresMfa(configuration)) return true;
        var switches = await db.TenantSettings.AcrossTenants("TenantSetting@TenantSecurityPolicy.RequiresMfaOfUserAsync").AsNoTracking()
            .Where(x => elevated.Contains(x.TenantId) && x.Key == SettingKey).Select(x => x.ValueJson).ToListAsync(cancellationToken);
        return switches.Any(Parse);
    }

    // The stored switch, tracked, for the owner's change (null when never saved).
    public Task<TenantSetting?> LoadForChangeAsync(Guid tenantId, CancellationToken cancellationToken) =>
        db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Key == SettingKey, cancellationToken);

    public Task<bool> HasActiveAuthenticatorAsync(Guid userId, CancellationToken cancellationToken) =>
        db.UserSecurities.AnyAsync(x => x.UserId == userId && x.TotpState == TotpState.Enabled, cancellationToken);

    // Writes the switch and its audit row in one save; returns the new version. A concurrent change surfaces as the
    // context's DbUpdateException (concurrency or unique key), for the caller to answer.
    public async Task<long> SaveAsync(TenantSetting? setting, Guid tenantId, Guid actorUserId, bool requireMfa, string sourceAddress, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenantId, Key = SettingKey, ValueJson = Serialize(requireMfa), UpdatedAt = now, Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = Serialize(requireMfa);
            setting.UpdatedAt = now;
            setting.BumpVersion();
        }
        var detail = $"require-mfa-for-elevated-roles={(requireMfa ? "on" : "off")}; ip={sourceAddress}";
        db.AuditLogs.Add(new AuditLog { TenantId = tenantId, ActorUserId = actorUserId, Action = Changed, TargetType = "TenantSetting", TargetId = SettingKey, Reason = detail, CorrelationId = correlationId, CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        return setting.Version;
    }
}
