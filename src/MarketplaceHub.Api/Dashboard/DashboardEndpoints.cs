using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using static MarketplaceHub.Api.Common.EndpointHelpers;

namespace MarketplaceHub.Api.Dashboard;

public static class DashboardEndpoints
{
    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api/v1").WithGates(ApiGate.SignedIn, ApiGate.Elevated);
        api.MapGet("/dashboard/bootstrap", async (HttpContext http, IDashboardReadService service) =>
            Tenant(http) is { } tenant ? Results.Ok(await service.BootstrapAsync(tenant.TenantId, http.RequestAborted)) : MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http)).Produces<DashboardBootstrapView>();
        // The performance panel in one request: the chosen calendar days (tenant time zone, yyyy-MM-dd) and the
        // previous period of equal elapsed time, per day × store × currency.
        api.MapGet("/dashboard/performance", async (HttpContext http, IDashboardReadService service, string? from, string? to, string? dateFrom, string? dateTo) =>
        {
            if (Tenant(http) is not { } tenant) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!TryDay(EndpointHelpers.Unified(dateFrom, from), out var start) || !TryDay(EndpointHelpers.Unified(dateTo, to), out var end))
                return MarketplaceHub.Api.Security.ApiProblems.Of(http, "REVENUE_RANGE_INVALID", "Tarihler yyyy-AA-gg biçiminde olmalıdır.", 400);
            var result = await service.PerformanceAsync(tenant.TenantId, start, end, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : MarketplaceHub.Api.Security.ApiProblems.Of(http, result.Error!);
        }).Produces<DashboardPerformanceView>();
        // One calendar day's cancellations per store (tenant time zone, yyyy-MM-dd; today when left out).
        api.MapGet("/dashboard/cancellations", async (HttpContext http, IDashboardReadService service, string? day) =>
        {
            if (Tenant(http) is not { } tenant) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (!TryDay(day, out var value))
                return MarketplaceHub.Api.Security.ApiProblems.Of(http, "REVENUE_RANGE_INVALID", "Tarihler yyyy-AA-gg biçiminde olmalıdır.", 400);
            var result = await service.CancellationsAsync(tenant.TenantId, value, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : MarketplaceHub.Api.Security.ApiProblems.Of(http, result.Error!);
        }).Produces<DashboardCancellationsView>();
        api.MapGet("/dashboard/integration-matrix", async (HttpContext http, AppDbContext db, TimeProvider timeProvider) =>
            Tenant(http) is { } tenant ? Results.Ok(await DashboardIntegrationMatrix.QueryAsync(db, tenant.TenantId, timeProvider.GetUtcNow(), http.RequestAborted)) : MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http)).Produces<IReadOnlyList<DashboardIntegrationRowView>>();
        // Entegrasyon Durumu › "Görüldü Olarak İşaretle": the owner's mark that he has seen a flow's failures up to the newest
        // one shown (IntegrationFailureAcknowledgements). Only a mark: no job is retried, cancelled or removed. The owner
        // and administrators.
        api.MapPost("/dashboard/integration-acknowledgements", async (HttpContext http, AppDbContext db, TimeProvider timeProvider, DashboardIntegrationAcknowledgeCommand command) =>
        {
            if (Tenant(http) is not { } tenant) return MarketplaceHub.Api.Security.ApiProblems.Unauthenticated(http);
            if (RequireIdempotency(http) is { } missingKey) return missingKey;
            var result = await IntegrationFailureAcknowledgements.AcknowledgeAsync(db, tenant.TenantId, tenant.UserId, command, timeProvider.GetUtcNow(), http.TraceIdentifier, http.RequestAborted);
            return result.Succeeded ? Results.Ok(result.Value) : MarketplaceHub.Api.Security.ApiProblems.Of(http, result.Error!);
        }).RequireGate(ApiGate.Elevated).RequireIdempotencyKey().Produces<DashboardIntegrationAcknowledgeResult>();
        return endpoints;
    }

    internal static bool TryDay(string? value, out DateOnly? day)
    {
        day = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed)) return false;
        day = parsed;
        return true;
    }

}
