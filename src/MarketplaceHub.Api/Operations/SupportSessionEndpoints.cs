using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

namespace MarketplaceHub.Api.Operations;

// "Paneline Gir" of the Admin Paneli's firm window (SupportSessionService): POST /api/v1/platform/tenants/{id}/support-session asks for the reason,
// the password and the code, and answers with the cookie of a support session in place of the administrator's own. POST /auth/support/end gives
// his own back (AuthEndpoints); what he may ask in between is SupportSessionMiddleware's.
public static class SupportSessionEndpoints
{
    public static IEndpointRouteBuilder MapSupportSessionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/v1/platform/tenants/{id:guid}/support-session", EnterAsync).RequireGate(ApiGate.Platform).RequireRateLimiting(AuthEndpoints.StepRateLimit)
            .NotIdempotent("each call opens a new support session and ends the one before").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static async Task<IResult> EnterAsync(Guid id, PlatformTenantEndpoints.ChangeRequest request, SupportSessionService support, HttpContext http, UserManager<ApplicationUser> users,
        IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > PlatformTenantEndpoints.ReasonLength) return ApiProblems.Of(null, "INVALID_REQUEST", $"Nedeni yazın (en çok {PlatformTenantEndpoints.ReasonLength} karakter).", 400);
        if (await AuthEndpoints.ReauthenticateAsync(new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        var (outcome, token) = await support.EnterAsync(id, session.UserId, session.Id, session.SessionVersion, SessionLifetime.SupportIdle, reason, http.TraceIdentifier, http.RequestAborted);
        switch (outcome)
        {
            case PlatformSupportEntry.Done:
                // It lives as long as the browser's own session cookie would: after the hour the browser still has to name it to get that one back.
                AuthEndpoints.SetSessionCookie(http.Response, token!, SessionLifetime.CookieExpiry(session));
                return Results.NoContent();
            case PlatformSupportEntry.IsOff: return ApiProblems.Of(null, "PLATFORM_SUPPORT_OFF", "Firmanın paneline girmek bu kurulumda kapalı.", 409);
            case PlatformSupportEntry.Own: return ApiProblems.Of(null, "PLATFORM_TENANT_IS_OWN", "Burası kendi çalışma alanınız; panelinize zaten girebilirsiniz.", 409);
            case PlatformSupportEntry.Closed: return ApiProblems.Of(null, "PLATFORM_TENANT_CLOSED", "Bu çalışma alanı kapalı; paneline girilemez.", 409);
            default: return ApiProblems.Of(null, "PLATFORM_TENANT_NOT_FOUND", "Firma bulunamadı.", 404);
        }
    }
}
