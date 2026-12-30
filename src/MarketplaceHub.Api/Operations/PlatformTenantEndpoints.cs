using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// The installation's workspaces, for the platform administrator alone (ApiGate.Platform; the panel's Admin Paneli).
//   GET  /api/v1/platform/tenants               every workspace with its state
//   GET  /api/v1/platform/tenants/{id}          its problems with who solves each, its stores and what was done to it
//   PUT  /api/v1/platform/tenants/{id}/name     Adını Değiştir (PlatformTenantService.RenameAsync), over the version read
//   POST /api/v1/platform/tenants/{id}/close    Kapat (TenantLifecycleService.CloseAsync)
//   POST /api/v1/platform/tenants/{id}/reopen   Aktif Et (TenantLifecycleService.ReopenAsync)
// Renaming, closing and reopening ask for the password (and the code) again. The same work from the server: PlatformTenantCommands.
public static class PlatformTenantEndpoints
{
    public const int ReasonLength = 512;

    public sealed record ChangeRequest(string? Reason, string? Password, string? Code = null, string? RecoveryCode = null);

    public sealed record RenameRequest(string? DisplayName, string? Reason, string? Password, string? Code = null, string? RecoveryCode = null);

    public static IEndpointRouteBuilder MapPlatformTenantEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/tenants").WithGates(ApiGate.Platform, ApiGate.Platform);
        group.MapGet("", async (PlatformTenantService tenants, HttpContext http) => Results.Ok(await tenants.ListAsync(http.RequestAborted))).Produces<PlatformTenantList>();
        group.MapGet("/{id:guid}", async (Guid id, PlatformTenantService tenants, HttpContext http) =>
            await tenants.DetailAsync(id, http.RequestAborted) is { } detail ? Results.Ok(detail) : Answer(PlatformTenantChange.NotFound)).Produces<PlatformTenantDetail>();
        group.MapPut("/{id:guid}/name", async (Guid id, RenameRequest request, PlatformTenantService tenants, HttpContext http, UserManager<ApplicationUser> users,
                IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
            !TryIfMatch(http, out var version, out var failure) ? failure!
                : NameOf(request.DisplayName) is not { } name ? ApiProblems.Of(null, "INVALID_REQUEST", NameMessage, 400)
                : await ChangeAsync(new(request.Reason, request.Password, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
                    (actor, reason) => tenants.RenameAsync(id, version, name, actor, reason, http.TraceIdentifier, http.RequestAborted)))
            .RequireRateLimiting(AuthEndpoints.StepRateLimit).IfMatch().Idempotent(WriteReasons.VersionGuarded).Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/close", (Guid id, ChangeRequest request, PlatformTenantService tenants, HttpContext http, UserManager<ApplicationUser> users,
                IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
                ChangeAsync(request, http, users, protection, totp, hasher, time, (actor, reason) => tenants.CloseAsync(id, actor, reason, http.TraceIdentifier, http.RequestAborted)))
            .RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("closes an open workspace; a repeat finds it closed and changes nothing").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/reopen", (Guid id, ChangeRequest request, PlatformTenantService tenants, HttpContext http, UserManager<ApplicationUser> users,
                IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
                ChangeAsync(request, http, users, protection, totp, hasher, time, (actor, reason) => tenants.ReopenAsync(id, actor, reason, http.TraceIdentifier, http.RequestAborted)))
            .RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("reopens a closed workspace; a repeat finds it open and changes nothing").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    // A workspace's name, as opening one and renaming one take it; null: refused with NameMessage.
    internal static string? NameOf(string? typed) => TypedName.Clean(typed) is { Length: > 0 and <= PlatformTenantOwnerService.NameLength } name ? name : null;
    internal static readonly string NameMessage = $"Çalışma alanının adı 1-{PlatformTenantOwnerService.NameLength} karakter olmalıdır.";

    internal static async Task<IResult> ChangeAsync(ChangeRequest request, HttpContext http, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time,
        Func<Guid, string, Task<PlatformTenantChange>> change)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length is 0 or > ReasonLength) return ApiProblems.Of(null, "INVALID_REQUEST", $"Nedeni yazın (en çok {ReasonLength} karakter).", 400);
        if (await AuthEndpoints.ReauthenticateAsync(new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        return Answer(await change(session.UserId, reason));
    }

    internal static IResult Answer(PlatformTenantChange outcome) => outcome switch
    {
        PlatformTenantChange.NotFound => ApiProblems.Of(null, "PLATFORM_TENANT_NOT_FOUND", "Firma bulunamadı.", 404),
        PlatformTenantChange.Own => ApiProblems.Of(null, "PLATFORM_TENANT_IS_OWN", "Kendi çalışma alanınız kapatılamaz.", 409),
        PlatformTenantChange.StillRunning => ApiProblems.Of(null, "PLATFORM_TENANT_STILL_RUNNING", "Kapatılırken başlamış bir gönderim henüz bitmedi; birkaç dakika sonra yeniden deneyin.", 409),
        PlatformTenantChange.BeingDeleted => ApiProblems.Of(null, "PLATFORM_TENANT_BEING_DELETED", "Bu çalışma alanı için kalıcı silme istendi ya da yapıldı.", 409),
        PlatformTenantChange.NotClosed => ApiProblems.Of(null, "PLATFORM_TENANT_NOT_CLOSED", "Önce çalışma alanını kapatın.", 409),
        PlatformTenantChange.WrongName => ApiProblems.Of(null, "PLATFORM_TENANT_NAME_MISMATCH", "Firma adını listede göründüğü gibi yazın.", 400),
        PlatformTenantChange.Stale => ApiProblems.Of(null, "PLATFORM_TENANT_STALE", "Çalışma alanı bu sırada değişti; güncel adını kontrol edip yeniden deneyin.", 412),
        PlatformTenantChange.DeletionIsOff => ApiProblems.Of(null, "PLATFORM_TENANT_DELETION_OFF", "Kalıcı silme bu kurulumda henüz kapalı.", 409),
        _ => Results.NoContent()
    };
}
