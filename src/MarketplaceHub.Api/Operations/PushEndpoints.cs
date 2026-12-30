using System.Security.Claims;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// Phone notifications of the iOS app, for the signed-in person in the signed-in workspace. The switches and the phone are the
// person's own, so every signed-in role writes them, READONLY included. The key they are
// signed with is the installation's (ApnsKey); no endpoint reads or changes it.
//   GET    /api/v1/notifications/push                the kinds offered to the caller with their switches, the caller's phones counted
//   GET    /api/v1/notifications/push/badge          the number on the app's icon, the one a push carries
//   PUT    /api/v1/notifications/push/kinds          turn kinds on or off
//   PUT    /api/v1/notifications/push/device         this phone receives the notifications (the app calls it at every start)
//   POST   /api/v1/notifications/push/device/remove  "Bildirimleri Kapat" on this phone
// A device token is a secret: no answer carries one.
public static class PushEndpoints
{
    public static IEndpointRouteBuilder MapPushEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var push = endpoints.MapGroup("/api/v1/notifications/push").WithGates(ApiGate.SignedIn, ApiGate.SignedIn);
        push.MapGet("", async (HttpContext http, PushSettingsService service) =>
            Caller(http) is { } caller ? Results.Ok(await service.GetAsync(caller, http.RequestAborted)) : Unauthorized(http)).Produces<PushSettingsView>();
        push.MapGet("/badge", async (HttpContext http, PushSettingsService service) =>
            Caller(http) is { } caller ? Results.Ok(await service.BadgeAsync(caller, http.RequestAborted)) : Unauthorized(http)).Produces<PushBadgeView>();
        push.MapPut("/kinds", async (HttpContext http, PushSettingsService service, PushKindsRequest request) =>
            Caller(http) is not { } caller ? Unauthorized(http)
            : await service.SaveKindsAsync(caller, request.Kinds, http.RequestAborted) is { } error ? Problem(http, error)
            : Results.Ok(await service.GetAsync(caller, http.RequestAborted)))
            .Idempotent("sets the named kinds to the values the body gives").Produces<PushSettingsView>();
        push.MapPut("/device", async (HttpContext http, PushSettingsService service, PushDeviceRequest request) =>
            Caller(http) is not { } caller ? Unauthorized(http)
            : await service.RegisterDeviceAsync(caller, request, http.RequestAborted) is { } error ? Problem(http, error) : Results.NoContent())
            .Idempotent("registers the phone; a repeat finds it and marks it seen").Produces(StatusCodes.Status204NoContent);
        push.MapPost("/device/remove", async (HttpContext http, PushSettingsService service, PushDeviceRequest request) =>
            Caller(http) is not { } caller ? Unauthorized(http)
            : await service.RemoveDeviceAsync(caller, request, http.RequestAborted) is { } error ? Problem(http, error) : Results.NoContent())
            .Idempotent("removes the phone; a repeat finds none").Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }

    private static PushCaller? Caller(HttpContext http) => Tenant(http) is { } tenant
        ? new(tenant.TenantId, tenant.UserId, Guid.TryParse(http.User.FindFirstValue("session_id"), out var session) ? session : Guid.Empty,
            RoleAuthorizationMiddleware.IsElevated(tenant.Role), RoleAuthorizationMiddleware.IsPlatformAdministrator(http.User))
        : null;
}
