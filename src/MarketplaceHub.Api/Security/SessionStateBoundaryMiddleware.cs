using MarketplaceHub.Domain;

namespace MarketplaceHub.Api.Security;

public sealed class SessionStateBoundaryMiddleware(RequestDelegate next)
{
    private static readonly HashSet<(string Method, string Path)> PasswordChangeAllowlist = new()
    {
        ("GET", "/api/v1/auth/csrf"), ("GET", "/api/v1/auth/me"), ("GET", "/api/v1/auth/contact"),
        ("POST", "/api/v1/auth/change-password"), ("POST", "/api/v1/auth/logout")
    };
    private static readonly HashSet<(string Method, string Path)> MfaAllowlist = new()
    {
        ("GET", "/api/v1/auth/csrf"), ("GET", "/api/v1/auth/me"), ("GET", "/api/v1/auth/contact"),
        ("POST", "/api/v1/auth/mfa/challenge"), ("POST", "/api/v1/auth/logout")
    };

    // Signed in without a workspace, for an invitation that waits (PendingInvitations): without a tenant nothing else may answer.
    private static bool ReachesInvitations(HttpContext context, (string Method, string Path) key)
    {
        if (key is ("GET", "/api/v1/auth/csrf" or "/api/v1/auth/me" or "/api/v1/auth/contact" or "/api/v1/auth/invitations") or ("POST", "/api/v1/auth/logout")) return true;
        return key.Method == "POST" && context.Request.Path.StartsWithSegments("/api/v1/auth/invitations", StringComparison.Ordinal, out var rest)
            && rest.Value?.Split('/') is ["", var id, "accept" or "decline"] && Guid.TryParse(id, out _);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Items["UserSession"] is UserSession session)
        {
            var key = (context.Request.Method.ToUpperInvariant(), context.Request.Path.Value ?? string.Empty);
            var allowed = session.State switch
            {
                SessionState.PasswordChangeRequired => PasswordChangeAllowlist.Contains(key),
                SessionState.MfaChallenge => MfaAllowlist.Contains(key),
                SessionState.Revoked => false,
                SessionState.Active when session.TenantId is null => ReachesInvitations(context, key),
                _ => true
            };
            if (!allowed)
            {
                await ApiProblems.WriteAsync(context, "SESSION_STATE_FORBIDDEN", "Oturumun şu anki adımı bu işleme izin vermiyor.", StatusCodes.Status403Forbidden);
                return;
            }
        }
        await next(context);
    }
}
