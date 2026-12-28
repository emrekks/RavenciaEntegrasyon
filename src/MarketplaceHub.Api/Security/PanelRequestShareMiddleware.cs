using System.Diagnostics;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Metadata;

namespace MarketplaceHub.Api.Security;

// Takes a workspace's place for each request of its screens and bounds how long a screen's query may run (PanelRequestShare). It stands
// behind the session lookup and the role checks, which name the workspace and refuse what it may not ask; the network's own limits (RateLimitPolicies) run before that. Not counted: the live
// channel, pictures, a request without a workspace, and what a person pressed and waits for (ServerBudget: a connection test, picking, an
// invoice). A file (Excel, PDF) takes a place, its queries keep the usual time.
public sealed class PanelRequestShareMiddleware(RequestDelegate next, PanelRequestPlaces places)
{
    public async Task InvokeAsync(HttpContext http, PanelRequestShare share)
    {
        if (!Counts(http) || Common.EndpointHelpers.Tenant(http) is not { } tenant || await share.OfAsync(tenant.TenantId, http.RequestAborted) is not { } given)
        {
            await next(http);
            return;
        }
        using var place = share.Enforces ? await places.WaitAsync(tenant.TenantId, given.Requests, PanelRequestPlaces.LongestWait, http.RequestAborted) : places.Try(tenant.TenantId, given.Requests);
        if (place is not { IsAcquired: true })
        {
            if (share.Enforces)
            {
                await ApiProblems.WriteAsync(http, RateLimitPolicies.Rejected);
                return;
            }
            share.TellWouldWait(tenant.TenantId, given.Requests);
        }
        if (!AnswersAScreen(http))
        {
            await next(http);
            return;
        }
        if (share.Enforces) share.CutQueriesAfter(given.QuerySeconds);
        var started = Stopwatch.GetTimestamp();
        await next(http);
        if (!share.Enforces && Stopwatch.GetElapsedTime(started) is var took && took > TimeSpan.FromSeconds(given.QuerySeconds))
            share.TellLong(tenant.TenantId, (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText, took, given.QuerySeconds);
    }

    internal static bool Counts(HttpContext http) => http.Request.Path.StartsWithSegments("/api") && !RateLimitPolicies.IsMediaContent(http.Request)
        && http.GetEndpoint()?.Metadata.GetMetadata<Operations.ServerBudget>() is null;

    // A read that answers with data, not with a file.
    internal static bool AnswersAScreen(HttpContext http) => (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        && http.GetEndpoint()?.Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>().Any(answer => answer.StatusCode == StatusCodes.Status200OK
            && answer.ContentTypes.Any(type => !type.Contains("json", StringComparison.OrdinalIgnoreCase))) != true;
}
