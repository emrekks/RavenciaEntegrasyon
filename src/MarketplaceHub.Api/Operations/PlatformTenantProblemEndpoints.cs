using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Operations;

// What the Admin Paneli's window of a workspace asks beside its detail (PlatformTenantEndpoints).
//   GET  /api/v1/platform/tenants/{id}/stores/{connectionId}/today   the store's counts of today, when its row is opened
//   POST /api/v1/platform/tenants/{id}/notices                       Firmaya Bildir (PlatformTenantNoticeService)
// The notice asks for no password: its text is fixed, it changes nothing of the workspace, and the same problem is told once in twelve hours.
public static class PlatformTenantProblemEndpoints
{
    // The problem to tell, as the detail lists it; the text is the server's own.
    public sealed record NoticeRequest(string? Kind, Guid? ConnectionId = null);

    public static IEndpointRouteBuilder MapPlatformTenantProblemEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/tenants").WithGates(ApiGate.Platform, ApiGate.Platform);
        group.MapGet("/{id:guid}/stores/{connectionId:guid}/today", async (Guid id, Guid connectionId, PlatformTenantStoreDay day, HttpContext http) =>
            await day.ReadAsync(id, connectionId, http.RequestAborted) is { } view ? Results.Ok(view) : ApiProblems.Of(null, "PLATFORM_TENANT_STORE_NOT_FOUND", "Mağaza bulunamadı.", 404)).Produces<PlatformStoreDayView>();
        group.MapPost("/{id:guid}/notices", NotifyAsync)
            .Idempotent("the same problem of a store is told once in twelve hours; a repeat is refused (409) and writes nothing").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static async Task<IResult> NotifyAsync(Guid id, NoticeRequest request, PlatformTenantNoticeService notices, HttpContext http)
    {
        if (http.Items["UserSession"] is not UserSession session) return ApiProblems.Unauthenticated(http);
        if (request.Kind is not { } kind || !PlatformProblemKinds.All.Contains(kind)) return ApiProblems.Of(null, "INVALID_REQUEST", "Hangi sorunun bildirileceği belirtilmedi.", 400);
        return await notices.SendAsync(id, kind, request.ConnectionId, session.UserId, http.TraceIdentifier, http.RequestAborted) switch
        {
            PlatformNoticeOutcome.Done => Results.NoContent(),
            PlatformNoticeOutcome.Over => ApiProblems.Of(null, "PLATFORM_TENANT_PROBLEM_OVER", "Bu sorun artık yok; pencereyi yenileyin.", 409),
            PlatformNoticeOutcome.ToldAlready => ApiProblems.Of(null, "PLATFORM_TENANT_TOLD_ALREADY", "Bu sorun firmaya son 12 saat içinde bildirildi.", 409),
            PlatformNoticeOutcome.Nobody => ApiProblems.Of(null, "PLATFORM_TENANT_NOBODY_TO_TELL", "Firmanın bildirimi görecek etkin bir sahibi ya da yöneticisi yok.", 409),
            _ => ApiProblems.Of(null, "PLATFORM_TENANT_NOT_FOUND", "Firma bulunamadı.", 404)
        };
    }
}
