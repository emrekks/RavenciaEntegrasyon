using System.Linq.Expressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which of a store's first reads (ActivationBootstrap) a job of that store waits for, read off the first read's key. Every order, stock and
// product job waits for the first order read, so that nothing is counted twice while it still brings the orders of a pause; the return reads
// wait for the first return read too. A product import files its products under the marketplace's categories (not Shopify's, a store's own
// types): on Trendyol and Pazarama, which have a brand list, it waits for both lists, elsewhere only while the category list is being read,
// since it reads a list that is missing itself. Nothing waits for more than that: until 31 Dec 2026 everything waited for all of them, a store's new orders for its lists.
internal static class FirstReads
{
    public const string Orders = "orders";
    public const string Returns = "returns";

    private static readonly HashSet<string> ReturnReads = [MarketplaceJobTypes.ReturnSync, MarketplaceJobTypes.HepsiburadaReturnSync, MarketplaceJobTypes.ReturnStatusSync, MarketplaceJobTypes.ReturnReconciliation];
    private static readonly HashSet<string> ImportsIntoLists = [MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.HepsiburadaProductSync];

    public static Expression<Func<IntegrationJob, bool>> HeldBy(string jobType, string? platformCode)
    {
        var (returns, imports) = (ReturnReads.Contains(jobType), ImportsIntoLists.Contains(jobType));
        var brands = imports && platformCode is not null && ConnectionReferencePlan.SupportsBrands(platformCode);
        return first => first.JobDedupKey.EndsWith(":orders") || returns && first.JobDedupKey.EndsWith(":returns")
            || imports && first.Status == JobStatus.Leased && first.JobDedupKey.EndsWith(":categories")
            || brands && (first.JobDedupKey.Contains(":categories") || first.JobDedupKey.Contains(":brands"));
    }

    internal sealed record Open(Guid Id, Guid TenantId, Guid ConnectionId, string JobType, string JobDedupKey, int Priority);

    // Beside the installation's own workspace the orders, returns and questions of a first read are reads like any other, not long jobs: a
    // small package runs one long job at a time (TenantJobShare), and behind a list read for an hour a store's first month of orders moved one
    // day in some minutes, its new orders and its products waiting for it (31 Dec 2026). The lists stay the first import's own work.
    public static int PriorityOf(string jobType, bool otherWorkspace) => !otherWorkspace ? JobPriorityPolicy.InitialDataSync
        : DispatcherLanes.OrderReadJobTypes.Contains(jobType) ? JobPriorityPolicy.Realtime
        : ReturnReads.Contains(jobType) || jobType == MarketplaceJobTypes.QuestionSync ? JobPriorityPolicy.Interactive
        : JobPriorityPolicy.InitialDataSync;

    // The first reads queued before that rule, still waiting in the first import's lane, get it too (the scheduler's pass). Answers the open
    // first reads' keys by store.
    public static async Task<ILookup<Guid, string>> MoveAheadAsync(AppDbContext db, IReadOnlyList<Open> open, CancellationToken cancellationToken)
    {
        foreach (var rows in open.Where(row => row.Priority == JobPriorityPolicy.InitialDataSync && PriorityOf(row.JobType, otherWorkspace: true) != row.Priority).GroupBy(row => (row.TenantId, row.JobType)))
        {
            if (!await HostWorkspace.IsAnotherAsync(db, rows.Key.TenantId, cancellationToken)) continue;
            using var part = db.ServeTenant(rows.Key.TenantId);
            var (ids, priority) = (rows.Select(row => row.Id).ToArray(), PriorityOf(rows.Key.JobType, otherWorkspace: true));
            await db.IntegrationJobs.Where(job => job.TenantId == rows.Key.TenantId && ids.Contains(job.Id) && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
                .ExecuteUpdateAsync(set => set.SetProperty(job => job.Priority, priority), cancellationToken);
        }
        return open.ToLookup(row => row.ConnectionId, row => row.JobDedupKey);
    }

    // The scheduler's question: whether the open first read keeps a policy's job from being queued.
    public static bool Holds(string firstReadKey, string policy) => firstReadKey.EndsWith(":orders", StringComparison.Ordinal)
        || policy.StartsWith("RETURN", StringComparison.Ordinal) && firstReadKey.EndsWith(":returns", StringComparison.Ordinal);
}
