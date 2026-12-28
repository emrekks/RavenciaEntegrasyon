using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;

namespace MarketplaceHub.Api.Operations;

// A closed workspace's last way out, for the platform administrator alone (tenant plan 6.2):
//   GET  /api/v1/platform/tenants/{id}/export            its products, orders and invoices with the PDFs, in one archive
//   POST /api/v1/platform/tenants/{id}/deletion          Kalıcı Olarak Sil; refused while Platform:TenantDeletionEnabled is off. The worker does it
//                                                        once a backup taken after the closing is there (TenantDeletionService)
//   POST /api/v1/platform/tenants/{id}/deletion/cancel   Silmeyi İptal Et, until it has begun
// Both posts ask for the password (and the code) again.
public static class PlatformTenantDeletionEndpoints
{
    // Name: the workspace's name, typed.
    public sealed record DeletionRequest(string? Name, string? Reason, string? Password, string? Code = null, string? RecoveryCode = null);

    public static IEndpointRouteBuilder MapPlatformTenantDeletionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/tenants").WithGates(ApiGate.Platform, ApiGate.Platform);
        group.MapGet("/{id:guid}/export", async (Guid id, TenantExport export, HttpContext http) =>
        {
            if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
            var (outcome, fileName) = await export.BeginAsync(id, session.UserId, http.TraceIdentifier, http.RequestAborted);
            if (outcome is not PlatformTenantChange.Done) return PlatformTenantEndpoints.Answer(outcome);
            http.Response.Headers.CacheControl = "private, no-store";
            // ZipArchive ends every entry with a few bytes written synchronously, also when it is used asynchronously; the content itself goes out asynchronously.
            if (http.Features.Get<IHttpBodyControlFeature>() is { } body) body.AllowSynchronousIO = true;
            return Results.Stream(output => export.WriteAsync(id, output, http.RequestAborted), "application/zip", fileName);
        }).Produces(StatusCodes.Status200OK, contentType: "application/zip");
        group.MapPost("/{id:guid}/deletion", (Guid id, DeletionRequest request, TenantDeletionService deletion, HttpContext http, UserManager<ApplicationUser> users,
                IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
                PlatformTenantEndpoints.ChangeAsync(new(request.Reason, request.Password, request.Code, request.RecoveryCode), http, users, protection, totp, hasher, time,
                    (actor, reason) => deletion.RequestAsync(id, actor, request.Name, reason, http.TraceIdentifier, http.RequestAborted)))
            .RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("asks for a closed workspace's deletion; a repeat finds it asked for and changes nothing").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/{id:guid}/deletion/cancel", (Guid id, PlatformTenantEndpoints.ChangeRequest request, TenantDeletionService deletion, HttpContext http, UserManager<ApplicationUser> users,
                IDataProtectionProvider protection, TotpService totp, TokenHasher hasher, TimeProvider time) =>
                PlatformTenantEndpoints.ChangeAsync(request, http, users, protection, totp, hasher, time, (actor, reason) => deletion.CancelAsync(id, actor, reason, http.TraceIdentifier, http.RequestAborted)))
            .RequireRateLimiting(AuthEndpoints.StepRateLimit).Idempotent("takes the request back; a repeat finds none and changes nothing").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}
