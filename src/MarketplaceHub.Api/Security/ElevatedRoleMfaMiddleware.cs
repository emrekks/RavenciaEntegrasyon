using System.Security.Claims;
using MarketplaceHub.Infrastructure.Security;

namespace MarketplaceHub.Api.Security;

// With Security:RequireMfaForElevatedRoles on, or the workspace's own switch (TenantSecurityPolicy, Ayarlar › Güvenlik),
// an owner or administrator without an enabled authenticator can still sign in, read and set up MFA (every /api/v1/auth
// route stays open), but cannot change anything else until MFA is enabled. Both are off by default; the former
// Security:TotpEnabled key was read nowhere and is gone. The workspace switch is read only for a request the rule would
// refuse (an elevated role without an authenticator changing something), so other requests cost no extra query.
// The Admin Paneli (/api/v1/platform, the Platform gate) has no switch: without an enabled authenticator its reads are refused
// too. With one the code was asked at sign-in, so a session that gets here has passed it.
public sealed class ElevatedRoleMfaMiddleware(RequestDelegate next)
{
    internal const string PlatformMessage = "Admin Paneli için iki adımlı doğrulama zorunludur; önce Güvenlik ayarlarından kurun.";
    public const string SettingKey = TenantSecurityPolicy.ServerSettingKey;

    public async Task InvokeAsync(HttpContext context, IConfiguration configuration, TenantSecurityPolicy policy)
    {
        if (IsPlatformRequest(context) && !HasAuthenticator(context))
        {
            await ApiProblems.WriteAsync(context, "MFA_ENROLLMENT_REQUIRED", PlatformMessage, StatusCodes.Status403Forbidden);
            return;
        }
        if (MustEnrollFirst(context, enforced: true)
            && await policy.RequiresMfaAsync(configuration, Guid.TryParse(context.User.FindFirstValue("tenant_id"), out var tenantId) ? tenantId : null, context.RequestAborted))
        {
            await ApiProblems.WriteAsync(context, "MFA_ENROLLMENT_REQUIRED", "Yönetici rolleri için iki adımlı doğrulama zorunludur; değişiklik yapmadan önce Güvenlik ayarlarından kurun.", StatusCodes.Status403Forbidden);
            return;
        }
        await next(context);
    }

    internal static bool MustEnrollFirst(HttpContext context, bool enforced)
    {
        if (!enforced) return false;
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method)) return false;
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/api/v1") || path.StartsWithSegments("/api/v1/auth") || path.StartsWithSegments("/api/v1/hooks")) return false;
        var role = context.User.FindFirstValue(ClaimTypes.Role);
        if (role is not ("OWNER" or "ADMINISTRATOR")) return false;
        return !HasAuthenticator(context);
    }

    private static bool HasAuthenticator(HttpContext context) => context.User.FindFirstValue(SessionAuthMiddleware.MfaClaim) == "enabled";

    private static bool IsPlatformRequest(HttpContext context) =>
        RoleAuthorizationMiddleware.IsPlatformArea(context.Request.Path.Value) || context.GetEndpoint()?.Metadata.GetMetadata<Common.RequiredGate>()?.Gate == Common.ApiGate.Platform;
}
