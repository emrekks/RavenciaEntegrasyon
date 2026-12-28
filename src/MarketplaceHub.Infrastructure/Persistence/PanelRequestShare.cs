using System.Threading.RateLimiting;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The requests one workspace's screens have under way at once (tenant plan 5.1, WorkspaceLimits.PanelRequests), so that no workspace takes
// the whole database connection pool. One more waits in line, for LongestWait at most: the screens do not repeat a refused read, so only a
// line that long or that slow is refused. One for the application; counted for each API copy.
public sealed class PanelRequestPlaces : IDisposable
{
    public const int Line = 256;
    public static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    // The number is part of the key: a changed limit starts a count of its own, and the old one ends with its last request.
    private readonly PartitionedRateLimiter<(Guid TenantId, int Places)> limiter = PartitionedRateLimiter.Create<(Guid TenantId, int Places), (Guid TenantId, int Places)>(workspace =>
        RateLimitPartition.GetConcurrencyLimiter(workspace, key => new ConcurrencyLimiterOptions { PermitLimit = key.Places, QueueLimit = Line, QueueProcessingOrder = QueueProcessingOrder.OldestFirst }));

    // A place now, without waiting; not acquired: there is none.
    public RateLimitLease Try(Guid tenantId, int places) => limiter.AttemptAcquire((tenantId, places));

    public async ValueTask<RateLimitLease?> WaitAsync(Guid tenantId, int places, TimeSpan longest, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(longest);
        try { return await limiter.AcquireAsync((tenantId, places), 1, wait.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    public void Dispose() => limiter.Dispose();
}

// What the request under way may take, asked once by the API (PanelRequestShareMiddleware). While the limits are only counted
// (Tenants:Quotas) nothing waits and no query is cut; the log says what would have.
public class PanelRequestShare(AppDbContext db, TenantQuotas quotas)
{
    public const string TooLongCode = "SCREEN_QUERY_TOO_LONG";

    // The seconds this request's queries were given; null: the usual limit.
    public int? QuerySeconds { get; private set; }

    public bool Enforces => quotas.Enforces;

    // Null: no limit.
    public virtual async ValueTask<(int Requests, int QuerySeconds)?> OfAsync(Guid tenantId, CancellationToken cancellationToken) =>
        await quotas.LimitsAsync(db, tenantId, cancellationToken) is { } limits ? (limits.PanelRequests, limits.QuerySeconds) : null;

    // Every query the request's own context sends from here on ends after so many seconds.
    public void CutQueriesAfter(int seconds)
    {
        db.Database.SetCommandTimeout(seconds);
        QuerySeconds = seconds;
    }

    public string TooLongMessage => $"Bu ekranın bilgisi {QuerySeconds} saniyede okunamadı. Tarih aralığını daraltın ya da filtre ekleyip yeniden deneyin.";

    // Whether the failure is a query that ran into that limit. No free connection, or none in time, is a timeout as well and not this one.
    public bool Cut(Exception exception)
    {
        if (QuerySeconds is null) return false;
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is Npgsql.NpgsqlException { InnerException: TimeoutException waited } && waited.Message.Contains("reading", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public void TellWouldWait(Guid tenantId, int places) => quotas.TellWouldWaitForAPlace(tenantId, places);

    public void TellLong(Guid tenantId, string? route, TimeSpan took, int seconds) => quotas.TellLongRequest(tenantId, route, took, seconds);
}
