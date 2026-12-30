using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// The packages and what a workspace runs with, for the platform administrator, and a workspace's own for itself (WorkspacePackageService; Admin Paneli).
//   GET /api/v1/platform/packages                the packages with their limits, their read intervals and how many workspaces have them
//   PUT /api/v1/platform/packages/{id}           a package's name, limits and read intervals, over the version that was read (If-Match)
//   PUT /api/v1/platform/tenants/{id}/package    the workspace's package and the limits given to it alone, over the version that was read (If-Match); asks for the password (and the
//                                                code) again
//   GET /api/v1/settings/package                 what the signed-in workspace's own package allows and how much of it is used (Ayarlar › Paketim); every role, no other workspace's
public static class WorkspacePackageEndpoints
{
    public sealed record PackageRequest(string? Name, WorkspaceLimits? Limits, IReadOnlyList<WorkspaceReadPace>? Cadences, string? FullStockFrequency);
    // Own: null or an empty number leaves the package's.
    public sealed record TenantPackageRequest(Guid PackageId, WorkspaceLimitOverrides? Own, string? Password, string? Code = null, string? RecoveryCode = null);

    public static IEndpointRouteBuilder MapWorkspacePackageEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform").WithGates(ApiGate.Platform, ApiGate.Platform);
        group.MapGet("/packages", async (WorkspacePackageService packages, HttpContext http) => Results.Ok(await packages.ListAsync(http.RequestAborted))).Produces<WorkspacePackageList>();
        group.MapPut("/packages/{id:guid}", SaveAsync).IfMatch().Idempotent(WriteReasons.VersionGuarded).Produces(StatusCodes.Status204NoContent);
        group.MapPut("/tenants/{id:guid}/package", GiveAsync).RequireRateLimiting(AuthEndpoints.StepRateLimit).IfMatch().Idempotent(WriteReasons.VersionGuarded)
            .Produces(StatusCodes.Status204NoContent);
        endpoints.MapGroup("/api/v1/settings/package").WithGates(ApiGate.SignedIn, ApiGate.Elevated).MapGet("", OwnAsync).Produces<OwnPackageView>();
        return endpoints;
    }

    // The workspace is the session's; the request names none.
    private static async Task<IResult> OwnAsync(WorkspacePackageService packages, HttpContext http) =>
        Tenant(http) is not { } tenant ? Unauthorized(http)
            : await packages.OwnAsync(tenant.TenantId, http.RequestAborted) is { } package ? Results.Ok(package)
            : ApiProblems.Of(null, "WORKSPACE_WITHOUT_PACKAGE", "Bu çalışma alanı bir pakete bağlı değil.", 404);

    private static async Task<IResult> SaveAsync(Guid id, PackageRequest request, WorkspacePackageService packages, HttpContext http)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        if (!TryIfMatch(http, out var version, out var failure)) return failure!;
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > WorkspacePackageService.NameLength) return Invalid($"Paketin adı 1-{WorkspacePackageService.NameLength} karakter olmalıdır.");
        if (request.Limits is null || request.Cadences is null || request.FullStockFrequency is null) return Invalid("Paketin sınırlarını ve okuma hızlarını yazın.");
        return Answer(await packages.SaveAsync(id, version, new(name, request.Limits, request.Cadences, request.FullStockFrequency), session.UserId, http.TraceIdentifier, http.RequestAborted));
    }

    private static async Task<IResult> GiveAsync(Guid id, TenantPackageRequest request, WorkspacePackageService packages, HttpContext http, UserManager<ApplicationUser> users, IDataProtectionProvider protection, TotpService totp,
        TokenHasher hasher, TimeProvider time)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        if (!TryIfMatch(http, out var version, out var failure)) return failure!;
        if (await AuthEndpoints.ReauthenticateAsync(new(request.Password ?? string.Empty, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time) is { } refusal) return refusal;
        return Answer(await packages.GiveAsync(id, version, request.PackageId, request.Own ?? WorkspaceLimitOverrides.None, session.UserId, http.TraceIdentifier, http.RequestAborted));
    }

    private static IResult Answer(WorkspacePackageChange change) => change.Outcome switch
    {
        WorkspacePackageOutcome.Done => Results.NoContent(),
        WorkspacePackageOutcome.Invalid => Invalid(change.Message!),
        WorkspacePackageOutcome.Stale => ApiProblems.Of(null, "PLATFORM_PACKAGE_STALE", "Paket başka bir oturumda değişti; sayfayı yenileyip yeniden deneyin.", 412),
        WorkspacePackageOutcome.NameTaken => ApiProblems.Of(null, "PLATFORM_PACKAGE_NAME_TAKEN", "Bu adla bir paket var; başka bir ad yazın.", 409),
        WorkspacePackageOutcome.Host => ApiProblems.Of(null, "PLATFORM_TENANT_WITHOUT_PACKAGE", "Kendi çalışma alanınız pakete bağlı değildir.", 409),
        _ => ApiProblems.Of(null, "PLATFORM_PACKAGE_NOT_FOUND", "Paket ya da kiracı bulunamadı.", 404)
    };

    private static IResult Invalid(string message) => ApiProblems.Of(null, "INVALID_REQUEST", message, 400);
}
