using System.Text.Json;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Operations;

// The notification center (İşlem Takibi › Bildirimler). The bell sends every notification it shows (POST), marks them
// read or unread and removes them from itself (dismiss); the center lists them for a week: a person's own notifications and the
// tenant's shared notices. Reads are open to every signed-in role, writes to every role that works in the panel.
public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1/notifications").WithGates(ApiGate.SignedIn, ApiGate.Working);
        // { items, nextCursor, hasMore }, newest first. categories and severities are comma lists; state is UNREAD or READ.
        api.MapGet("", async (HttpContext http, IPanelNotificationService service, int? limit, string? after, string? categories, string? severities,
            DateTimeOffset? from, DateTimeOffset? to, DateTimeOffset? dateFrom, DateTimeOffset? dateTo, string? search, string? state) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            var result = await service.PageAsync(tenant.TenantId, tenant.UserId,
                new PanelNotificationQuery(limit, after, List(categories), List(severities), EndpointHelpers.Unified(dateFrom, from),
                    EndpointHelpers.Unified(dateTo, to), search, state),
                http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : Problem(http, result.Error!);
        }).Produces<PageResult<PanelNotificationView>>();
        api.MapGet("/summary", async (HttpContext http, IPanelNotificationService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.SummaryAsync(tenant.TenantId, tenant.UserId, http.RequestAborted)) : Unauthorized(http)).Produces<PanelNotificationSummary>();
        // The tenant's "Yeni Sipariş" notifications (NewOrderNoticePolicy) for the bell, newest first: every signed-in role,
        // like the order list (GET /orders) they lead to. The job alerts ("job-alert:", JobFailureAlertPolicy) come with them.
        // Polled by every open panel: an unchanged list is answered 304 without its body (RevalidatedJson, PRF-001).
        api.MapGet("/new-orders", async (HttpContext http, IPanelNotificationService service, IOptions<JsonOptions> json) =>
            Tenant(http) is { } tenant ? RevalidatedJson.Answer(http, await service.NewOrdersAsync(tenant.TenantId, tenant.UserId, http.RequestAborted), json.Value.SerializerOptions) : Unauthorized(http))
            .Produces<IReadOnlyList<PanelNotificationView>>();
        // The bell's Çalışanlar tab: the tenant's running background runs (a bulk return decision), with their counts, and the
        // returns their open items hold (the returns list marks them "Sırada").
        api.MapGet("/background-runs", async (HttpContext http, IBackgroundRunService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.ActiveAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<IReadOnlyList<BackgroundRunView>>();
        api.MapGet("/background-runs/subjects", async (HttpContext http, IBackgroundRunService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.OpenSubjectsAsync(tenant.TenantId, http.RequestAborted)) : Unauthorized(http))
            .Produces<IReadOnlyList<Guid>>();
        api.MapGet("/background-runs/{id:guid}", async (Guid id, HttpContext http, IBackgroundRunService service) =>
            Tenant(http) is not { } tenant ? Unauthorized(http)
            : await service.DetailAsync(tenant.TenantId, id, http.RequestAborted) is { } detail ? Results.Ok(detail)
            : Problem(http, new ServiceError("RESOURCE_NOT_FOUND", "Arka plan işlemi bulunamadı.", 404)))
            .Produces<BackgroundRunDetailView>();
        // Çalışanlar's marketplace sends (RunningSendPolicy): a product's publication, update or picture send, a price/stock
        // send and a sale status change a person started that have not ended; jobIds (a comma list) adds the open send jobs
        // this browser was answered with, an automatic one it got back too. Polled by every open panel: an unchanged list
        // is answered 304 without its body.
        api.MapGet("/running-sends", async (HttpContext http, IBackgroundRunService service, IOptions<JsonOptions> json, string? jobIds) =>
            Tenant(http) is { } tenant
                ? RevalidatedJson.Answer(http, await service.RunningSendsAsync(tenant.TenantId, RunningSendPolicy.StartedJobIds(jobIds), http.RequestAborted), json.Value.SerializerOptions)
                : Unauthorized(http))
            .Produces<IReadOnlyList<RunningSendView>>();
        api.MapPost("", async (HttpContext http, IPanelNotificationService service, SaveRequest request) =>
        {
            if (Tenant(http) is not { } tenant) return Unauthorized(http);
            // A browser writes only its user's own notifications: whether a notice is the whole tenant's is the server's
            // call, and the background notices (attention:…) are recorded by the server alone (JobEndpoints /attention).
            var items = (request.Items ?? []).Where(item => !PanelNotificationPolicy.IsServerKey(item.ClientKey))
                .Select(item => new PanelNotificationInput(item.ClientKey ?? string.Empty, item.Severity, item.Category, item.Title, item.Message ?? string.Empty,
                item.Href, item.ActionLabel, item.PlatformCode, item.StoreName, item.Count,
                item.Payload is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } payload ? payload.GetRawText() : null,
                item.CreatedAt, Shared: false, item.Read)).ToList();
            var result = await service.SaveAsync(tenant.TenantId, tenant.UserId, items, http.RequestAborted);
            return result.Succeeded ? Results.Ok(new { saved = result.Value }) : Problem(http, result.Error!);
        }).Idempotent("stores each notice under its client key; a repeat writes the same rows").Produces<NotificationsSavedView>();
        api.MapPost("/read", async (HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection) =>
            Tenant(http) is { } tenant
                ? Results.Ok(new { updated = await service.MarkReadAsync(tenant.TenantId, tenant.UserId, selection, http.RequestAborted) })
                : Unauthorized(http))
                .Idempotent("marks the selection read").Produces<NotificationsUpdatedView>();
        api.MapPost("/unread", async (HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection) =>
            Tenant(http) is { } tenant
                ? Results.Ok(new { updated = await service.MarkUnreadAsync(tenant.TenantId, tenant.UserId, selection, http.RequestAborted) })
                : Unauthorized(http))
                .Idempotent("marks the selection unread").Produces<NotificationsUpdatedView>();
        api.MapPost("/dismiss", async (HttpContext http, IPanelNotificationService service, PanelNotificationSelection selection) =>
            Tenant(http) is { } tenant
                ? Results.Ok(new { updated = await service.DismissAsync(tenant.TenantId, tenant.UserId, selection, http.RequestAborted) })
                : Unauthorized(http))
                .Idempotent("dismisses the selection").Produces<NotificationsUpdatedView>();
        return endpoints;
    }

    public sealed record SaveRequest(IReadOnlyList<SaveItem>? Items);

    public sealed record SaveItem(string? ClientKey, string? Severity, string? Category, string? Title, string? Message, string? Href, string? ActionLabel,
        string? PlatformCode, string? StoreName, int? Count, JsonElement? Payload, DateTimeOffset? CreatedAt, bool Shared, bool Read);
    // Shared is still read from older browsers and ignored.

}
