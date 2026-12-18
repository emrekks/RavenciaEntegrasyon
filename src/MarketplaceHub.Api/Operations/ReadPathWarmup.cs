using System.Diagnostics;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Operations;

/// <summary>
/// Runs the panel's most polled reads once, right after the API starts, so the first user after a deploy does not pay for
/// them. Measured on live (Caddy access log, 24 h to 16 Dec 2026, 17 API starts): 102 of the 160 requests that took 300 ms
/// or more were the first hits of a route after a start (orders summary 316 ms median against 34 ms warm, invoice
/// workspace summary 423 ms against 84 ms); the cost is the first compilation of each query and its code, not the data.
/// The reads go through the same services as the requests (their caches and locks included) and only read; a read that
/// fails is logged and left to the first request, and nothing here delays or stops the start.
/// The Hakediş summary joined on 18 Dec 2026 (same log, 24 h to 18 Dec 08:00Z, 11 starts): 9 of its 63 requests were a
/// route's first hit after a start, 597 ms median against 242 ms warm.
/// </summary>
public sealed class ReadPathWarmup(IServiceScopeFactory scopes, IHostApplicationLifetime lifetime, IHostEnvironment environment, IConfiguration configuration,
    ILogger<ReadPathWarmup> logger) : BackgroundService
{
    // The stores of a few tenants are enough to compile every query; the rest of a larger install is served warm code.
    internal const int MaxTenants = 3;

    internal sealed record Read(string Name, Func<IServiceProvider, Guid, CancellationToken, Task> Run);

    internal sealed record Outcome(int Tenants, int Succeeded, int Failed);

    // The reads behind the routes every open panel polls (menu counters and page summaries).
    internal static readonly IReadOnlyList<Read> Reads =
    [
        new("orders summary with cards", (services, tenantId, cancellationToken) => services.GetRequiredService<IMarketplaceSalesService>()
            .OrderSummaryWithCardsAsync(tenantId, new OrderListQuery(), null, new OrderListQuery(ResentNotShipped: true), new OrderListQuery(MicroExport: true), cancellationToken)),
        new("orders menu counter", (services, tenantId, cancellationToken) => services.GetRequiredService<IMarketplaceSalesService>()
            .OrderSummaryAsync(tenantId, new OrderListQuery(), cancellationToken, ["PENDING"], allowCached: true)),
        new("invoice workspace summary", (services, tenantId, cancellationToken) => services.GetRequiredService<IInvoicingBillingService>()
            .WorkspaceSummaryAsync(tenantId, cancellationToken)),
        new("product summary", (services, tenantId, cancellationToken) => services.GetRequiredService<ICatalogService>()
            .ProductSummaryAsync(tenantId, cancellationToken)),
        new("payouts summary", (services, tenantId, cancellationToken) => services.GetRequiredService<IPayoutsService>()
            .SummaryAsync(tenantId, new PayoutQuery([], null, false), cancellationToken))
    ];

    // On in production; elsewhere (development, the test hosts) only when ReadWarmup:Enabled says so.
    internal static bool Enabled(IConfiguration configuration, IHostEnvironment environment) =>
        configuration.GetValue("ReadWarmup:Enabled", environment.IsProduction());

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled(configuration, environment)) return;
        try
        {
            // After the host answers requests: the warm-up never stands between a deploy and its health check.
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var onStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
            await started.Task.WaitAsync(stoppingToken);
            var watch = Stopwatch.StartNew();
            var outcome = await RunAsync(scopes, TenantsAsync, Reads, logger, stoppingToken);
            logger.LogInformation("Read warm-up: {Succeeded} reads of {Tenants} tenants in {ElapsedMs} ms, {Failed} failed.", outcome.Succeeded, outcome.Tenants, watch.ElapsedMilliseconds, outcome.Failed);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Read warm-up did not run; the first requests compile their reads themselves.");
        }
    }

    // The tenants with a working store, at most MaxTenants.
    internal static Task<IReadOnlyList<Guid>> TenantsAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<ReadWarmupTenants>().ListAsync(MaxTenants, cancellationToken);

    // One read after the other, each in a scope of its own (a request's lifetime): a failed read leaves the others alone.
    internal static async Task<Outcome> RunAsync(IServiceScopeFactory scopes, Func<IServiceProvider, CancellationToken, Task<IReadOnlyList<Guid>>> tenantsOf,
        IReadOnlyList<Read> reads, ILogger logger, CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> tenants;
        await using (var scope = scopes.CreateAsyncScope()) tenants = await tenantsOf(scope.ServiceProvider, cancellationToken);
        var (succeeded, failed) = (0, 0);
        foreach (var tenantId in tenants.Take(MaxTenants))
            foreach (var read in reads)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await read.Run(scope.ServiceProvider, tenantId, cancellationToken);
                    succeeded++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    failed++;
                    logger.LogWarning(exception, "Read warm-up: {Read} failed for tenant {TenantId}; its first request runs it cold.", read.Name, tenantId);
                }
            }
        return new(tenants.Take(MaxTenants).Count(), succeeded, failed);
    }
}
