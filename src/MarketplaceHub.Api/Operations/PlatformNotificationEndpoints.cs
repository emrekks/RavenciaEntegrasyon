using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// The Admin Paneli's own bell (AdminNoticePolicy), for the platform administrator alone. Its notices are kept in the installation's own
// workspace: a session in any other workspace finds none.
//   GET  /api/v1/platform/notifications           the week's notices, newest first; the red shield of the own panel is counted from them
//   POST /api/v1/platform/notifications/read      marks the selection read for this person
//   POST /api/v1/platform/notifications/unread    takes that mark back
//   POST /api/v1/platform/notifications/dismiss   removes the selection from the bell; the week's list keeps it
public static class PlatformNotificationEndpoints
{
    public static IEndpointRouteBuilder MapPlatformNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/notifications").WithGates(ApiGate.Platform, ApiGate.Platform);
        // Polled while a panel is open: an unchanged list is answered 304 without its body.
        group.MapGet("", async (HttpContext http, IPanelNotificationService service, IOptions<JsonOptions> json) =>
            Tenant(http) is { } tenant ? RevalidatedJson.Answer(http, await service.AdminNoticesAsync(tenant.TenantId, tenant.UserId, http.RequestAborted), json.Value.SerializerOptions) : Unauthorized(http))
            .Produces<IReadOnlyList<AdminNoticeView>>();
        group.MapPost("/read", (HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection) => MarkAsync(http, service, selection, AdminNoticeMark.Read))
            .Idempotent("marks the selection read").Produces<NotificationsUpdatedView>();
        group.MapPost("/unread", (HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection) => MarkAsync(http, service, selection, AdminNoticeMark.Unread))
            .Idempotent("marks the selection unread").Produces<NotificationsUpdatedView>();
        group.MapPost("/dismiss", (HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection) => MarkAsync(http, service, selection, AdminNoticeMark.Dismiss))
            .Idempotent("dismisses the selection").Produces<NotificationsUpdatedView>();
        return endpoints;
    }

    private static async Task<IResult> MarkAsync(HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection, AdminNoticeMark mark) =>
        Tenant(http) is { } tenant ? Results.Ok(new { updated = await service.MarkAdminNoticesAsync(tenant.TenantId, tenant.UserId, selection, mark, http.RequestAborted) }) : Unauthorized(http);
}
