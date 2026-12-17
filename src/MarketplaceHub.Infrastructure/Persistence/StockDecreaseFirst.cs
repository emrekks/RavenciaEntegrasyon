using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner, 16 Dec 2026: a stock decrease goes ahead of a store's queued price and stock sends (JobPriorityPolicy.ForStockSend).
// The dispatch of the change and the send it makes are queued at that priority; this class raises a job that already waits when
// the decrease would otherwise end behind it. Only the order of the sends changes, never what they carry.
internal static class StockDecreaseFirst
{
    // Whether the job carries a decrease: only a decrease is queued at that priority (or raised to it) among these two types.
    public static bool Is(int priority) => priority == JobPriorityPolicy.ForStockSend(lowersStock: true);

    // The decrease's values already wait in a job of their own key or of a late answer's follow-up (SupersededMarker), behind the
    // price edits: the decrease adds no second job, so that one is raised.
    public static Task<int> RaiseSameValuesAsync(AppDbContext db, Guid tenantId, string valuesKey, CancellationToken cancellationToken)
    {
        var followUps = valuesKey + PriceInventoryOutboxPolicy.SupersededMarker;
        return RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync
            && (x.JobDedupKey == valuesKey || x.JobDedupKey.StartsWith(followUps))), cancellationToken);
    }

    // A decrease's send found newer values at its turn (a price edit, another movement) and stopped. The newer change of one of
    // its variants (PTT AVM sends a product whole, so a sibling's edit counts) waits as a dispatch or as the send it made, and
    // carries the lowered stock as well: it is raised. Both carry the variant's correlation id (StockProjectionOutbox).
    public static async Task RaiseReplacementsAsync(AppDbContext db, IntegrationJob stopped, IEnumerable<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        if (!Is(stopped.Priority)) return;
        var variants = lines.Select(line => StockProjectionOutbox.CorrelationId(line.VariantId)).Distinct().ToArray();
        await RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == stopped.TenantId && x.ConnectionId == stopped.ConnectionId && variants.Contains(x.CorrelationId)
            && (x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.PriceInventorySync)), cancellationToken);
    }

    // One statement: a job a worker is leasing at that moment holds its row lock, so the update waits and then finds it running
    // and leaves it; a lease meeting this update skips the row (SKIP LOCKED) and takes the raised job next. A job that runs or
    // has ended, and one the owner started (UserAction), are never touched; of a raised one only the priority and, as with every
    // change of the row, its version change.
    private static Task<int> RaiseAsync(IQueryable<IntegrationJob> jobs, CancellationToken cancellationToken) =>
        jobs.Where(x => (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.Priority == JobPriorityPolicy.Writes)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Priority, JobPriorityPolicy.ForStockSend(true)).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
}

// What a dispatch's own run reads of its job row: whether a decrease queued it (the send it makes keeps its place), and, for the
// follow-up of a late answer (IND-001, source "superseded:{polled job}"), the polled job and the moment of that answer (the
// dispatch was queued in the poll's own save, so its creation time is that moment).
internal sealed record StockDispatchOrigin(bool LowersStock, StockDispatchOrigin.LateAnswer? FollowUp)
{
    public sealed record LateAnswer(Guid PolledJobId, DateTimeOffset At);

    // The dispatch's own job row, read on its tenant as well as its id (the job runs for that tenant, so the answer is the same), which
    // gives the read its own tenant condition (ARC-011).
    internal static IQueryable<IntegrationJob> Job(AppDbContext db, Guid tenantId, Guid id) => db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == id);

    public static async Task<StockDispatchOrigin?> ReadAsync(AppDbContext db, Guid tenantId, string? sourceEventId, Guid? jobId, CancellationToken cancellationToken)
    {
        if (jobId is not { } id) return null;
        var job = await Job(db, tenantId, id).Select(x => new { x.Priority, x.CreatedAt }).SingleOrDefaultAsync(cancellationToken);
        if (job is null) return null;
        const string prefix = StockProjectionOutboxPolicy.SupersededSourcePrefix;
        var followUp = sourceEventId?.StartsWith(prefix, StringComparison.Ordinal) == true && Guid.TryParseExact(sourceEventId[prefix.Length..], "N", out var polledJobId)
            ? new LateAnswer(polledJobId, job.CreatedAt)
            : null;
        return new(StockDecreaseFirst.Is(job.Priority), followUp);
    }
}
