using System.Net;
using System.Text;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters;

// A job that reads or checks its orders one by one went on asking after the marketplace's gateway had turned it away, one refused request
// for each order left (tenant plan 5.2; seen 23 in one scan). After RefusalsBeforeStop gateway pages in a row from one host the run's further
// requests to it are answered here with such a page, without a quota token and without being sent, so every adapter and loop goes on as if the
// gateway had refused them. A gateway lets some calls pass and stops the next, so one page alone stops nothing and any other answer starts the
// count again. Outside a job (the panel's own requests) nothing is counted. While the limits are only counted (Tenants:Quotas) every request is
// sent and the log says where the run would have stopped. It is the outermost handler of the marketplace clients.
internal sealed class GatewayStopHandler(TenantQuotas quotas, ILogger<GatewayStopHandler>? logger = null) : DelegatingHandler
{
    internal const int RefusalsBeforeStop = 3;
    private const string Page = "<!DOCTYPE html><title>Stopped after repeated gateway refusals</title>";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (JobQuotaScope.Current is not { } run || request.RequestUri?.Host is not { Length: > 0 } host) return await base.SendAsync(request, cancellationToken);
        var refusals = run.GatewayRefusals;
        var met = refusals.GetValueOrDefault(host);
        if (met == RefusalsBeforeStop)
            logger?.LogInformation("Gateway stop ({Mode}): job {JobId} met {Refusals} gateway pages in a row from {Host}", quotas.Enforces ? "enforce, asks no further" : "counting only, asks on", run.JobId, met, host);
        if (met >= RefusalsBeforeStop && quotas.Enforces)
        {
            refusals[host] = met + 1;
            return new HttpResponseMessage(HttpStatusCode.Forbidden) { RequestMessage = request, Content = new StringContent(Page, Encoding.UTF8, "text/html") };
        }
        var response = await base.SendAsync(request, cancellationToken);
        if (await IsGatewayPageAsync(response, cancellationToken)) refusals.AddOrUpdate(host, 1, static (_, count) => count + 1);
        else refusals[host] = 0;
        return response;
    }

    // Read as the adapters read it (MarketplaceErrorRules.GatewayBlocked); the body stays there for them.
    private static async Task<bool> IsGatewayPageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode != HttpStatusCode.Forbidden) return false;
        await response.Content.LoadIntoBufferAsync(MarketplaceResponseLimits.MaxResponseBytes, cancellationToken);
        return MarketplaceErrorRules.LooksLikeHtml(await response.Content.ReadBufferedStringAsync(cancellationToken));
    }
}
