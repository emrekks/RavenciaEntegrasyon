using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;

namespace MarketplaceHub.Api.Operations;

// Admin Paneli › Sunucu › Kuyruk ve Kota: the job queue of the whole installation. Its slots and the marketplaces' counters are shared by
// every firm, so every figure counts all of them; a row that belongs to one firm names it. For the platform administrator in the
// installation's own workspace alone. Another firm's failed job is told by its job type and reason, never by the job or its record.
//   GET /api/v1/platform/queue/lanes            each lane's slots, running and waiting jobs, and the longest wait with its firm
//   GET /api/v1/platform/queue/types            attempts, failures, waits and durations per job type (hours 1-168, default 24)
//   GET /api/v1/platform/queue/types/failures   one job type's failed attempts by reason, and a page of them (page, pageSize 1-200)
//   GET /api/v1/platform/queue/states           the number of jobs in each state (dateFrom)
//   GET /api/v1/platform/queue/quota            the marketplaces' request counters, per store or shared by the server's address
//   GET /api/v1/platform/queue/order-latency    the last 24 hours' orders, from the marketplace's order time to the panel
public static class PlatformQueueEndpoints
{
    public static IEndpointRouteBuilder MapPlatformQueueEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/platform/queue").WithGates(ApiGate.Platform, ApiGate.Platform).RequireHostWorkspace();
        group.MapGet("/lanes", async (HttpContext http, IQueueHealthService service, int? hours) => Results.Ok(await service.LanesAsync(null, Window(hours), http.RequestAborted)))
            .Produces<IReadOnlyList<LaneMetricView>>();
        group.MapGet("/types", async (HttpContext http, IJobOperationsService service, int? hours) => Results.Ok(await service.MetricsAsync(null, Window(hours), http.RequestAborted)))
            .Produces<IReadOnlyList<JobTypeMetricView>>();
        group.MapGet("/types/failures", async (HttpContext http, IJobOperationsService service, string? jobType, int? hours, int? page, int? pageSize) =>
        {
            if (EndpointHelpers.Tenant(http) is not { } tenant) return EndpointHelpers.Unauthorized(http);
            if (string.IsNullOrWhiteSpace(jobType)) throw new RequestArgumentException("jobType zorunludur.");
            var request = NumberedPageRequest.From(page, pageSize);
            return Results.Ok(await service.FailuresAsync(tenant.TenantId, jobType, Window(hours), request.Page, request.PageSize, http.RequestAborted, everyFirm: true));
        }).Produces<JobTypeFailuresView>();
        group.MapGet("/states", async (HttpContext http, IJobOperationsService service, DateTimeOffset? dateFrom) => Results.Ok(await service.CountAsync(null, dateFrom, null, http.RequestAborted)))
            .Produces<IReadOnlyList<JobCountView>>();
        group.MapGet("/quota", async (HttpContext http, IQueueHealthService service) => Results.Ok(await service.QuotaAsync(null, http.RequestAborted)))
            .Produces<IReadOnlyList<QuotaUsageView>>();
        group.MapGet("/order-latency", async (HttpContext http, IQueueHealthService service) => Results.Ok(await service.OrderLatencyAsync(null, http.RequestAborted)))
            .Produces<IReadOnlyList<OrderLatencyView>>();
        return endpoints;
    }

    private static TimeSpan Window(int? hours) => TimeSpan.FromHours(Math.Clamp(hours ?? 24, 1, 168));
}
