using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Settings;

// Ayarlar › Güvenlik › "Sahip ve Yöneticiler İçin İki Adımlı Doğrulama Zorunlu" (IND-002 b, 7 Dec 2026), off unless the
// owner turns it on (the owner decided MFA is not forced on him by us):
//   GET /api/v1/settings/security-policy   the workspace switch and whether the server forces it anyway (every signed-in role)
//   PUT /api/v1/settings/security-policy   owner only; takes the password (and authenticator code) again. Turning it on
//                                          is refused unless the owner's own authenticator is on, so the switch never
//                                          locks out the person who sets it. Written to ops.audit_logs.
public static class SecurityPolicyEndpoints
{
    public const string Route = "/api/v1/settings/security-policy";
    public const string Changed = "SECURITY_POLICY_CHANGED";

    public sealed record SaveRequest(bool RequireMfaForElevatedRoles, string? Password, string? Code = null, string? RecoveryCode = null);

    public static IEndpointRouteBuilder MapSecurityPolicyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(Route, GetAsync).RequireGate(ApiGate.SignedIn).Produces<SecurityPolicyView>();
        endpoints.MapPut(Route, SaveAsync).RequireGate(ApiGate.Owner).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .Idempotent("sets the switch the body names; If-Match refuses a stale repeat").IfMatch(required: false).Produces<SecurityPolicyView>();
        return endpoints;
    }

    private static async Task<IResult> GetAsync(HttpContext http, AppDbContext db, IConfiguration configuration)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var (requireMfa, version) = await TenantSecurityPolicy.ReadAsync(db, tenant.TenantId, http.RequestAborted);
        return View(http, requireMfa, TenantSecurityPolicy.ServerRequiresMfa(configuration), version);
    }

    private static async Task<IResult> SaveAsync(SaveRequest request, HttpContext http, AppDbContext db, IConfiguration configuration, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        if (Tenant(http) is not { } tenant) return Unauthorized(http);
        var setting = await db.TenantSettings.SingleOrDefaultAsync(x => x.TenantId == tenant.TenantId && x.Key == TenantSecurityPolicy.SettingKey, http.RequestAborted);
        if (SettingsEndpoints.Precondition(http, setting) is { } precondition) return precondition;
        var current = TenantSecurityPolicy.Parse(setting?.ValueJson);
        if (current == request.RequireMfaForElevatedRoles) return View(http, current, TenantSecurityPolicy.ServerRequiresMfa(configuration), setting?.Version ?? 0);
        if (request.RequireMfaForElevatedRoles && !await db.UserSecurities.AnyAsync(x => x.UserId == tenant.UserId && x.TotpState == TotpState.Enabled, http.RequestAborted))
            return Problem(http, new("MFA_REQUIRED_TO_ENFORCE", "Bu zorunluluğu açmadan önce kendi hesabınızda Authenticator’ı etkinleştirin.", 409));
        if (await AuthEndpoints.ReauthenticateAsync(new AuthEndpoints.ReauthenticateRequest(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, db, protection, totp, hasher, time) is { } refusal) return refusal;

        var now = time.GetUtcNow();
        if (setting is null)
        {
            setting = new TenantSetting { TenantId = tenant.TenantId, Key = TenantSecurityPolicy.SettingKey, ValueJson = TenantSecurityPolicy.Serialize(request.RequireMfaForElevatedRoles), UpdatedAt = now, Version = 1 };
            db.TenantSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = TenantSecurityPolicy.Serialize(request.RequireMfaForElevatedRoles);
            setting.UpdatedAt = now;
            setting.BumpVersion();
        }
        var detail = $"require-mfa-for-elevated-roles={(request.RequireMfaForElevatedRoles ? "on" : "off")}; ip={http.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
        db.AuditLogs.Add(new AuditLog { TenantId = tenant.TenantId, ActorUserId = tenant.UserId, Action = Changed, TargetType = "TenantSetting", TargetId = TenantSecurityPolicy.SettingKey, Reason = detail, CorrelationId = http.TraceIdentifier, CreatedAt = now });
        try
        {
            await db.SaveChangesAsync(http.RequestAborted);
        }
        catch (DbUpdateException exception) when (exception is DbUpdateConcurrencyException || SettingsEndpoints.IsUniqueViolation(exception))
        {
            return Problem(http, new("PRECONDITION_FAILED", "Ayarlar başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412));
        }
        return View(http, request.RequireMfaForElevatedRoles, TenantSecurityPolicy.ServerRequiresMfa(configuration), setting.Version);
    }

    private static IResult View(HttpContext http, bool requireMfa, bool server, long version)
    {
        if (version > 0) http.Response.Headers.ETag = $"\"v{version}\"";
        return Results.Ok(new { requireMfaForElevatedRoles = requireMfa, enforcedByServer = server, version });
    }
}
