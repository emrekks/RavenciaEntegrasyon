using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner, 16 Dec 2026: a stock decrease goes ahead of a store's queued price and stock sends; 17 Dec 2026: a sale's decrease
// goes ahead of any other (JobPriorityPolicy.ForStockSend). The dispatch of the change and the send it makes are queued at its
// tier; this class raises a job that already waits when the decrease would otherwise end behind it. Only the order of the
// sends changes, never what they carry.
internal static class StockDecreaseFirst
{
    // The tier a dispatch or send was queued at (or raised to); an owner's send at -3 carries no decrease of its own.
    public static StockSendTier TierOf(int priority) => JobPriorityPolicy.StockSendTierOf(priority);

    public static bool IsDecrease(StockSendTier tier) => tier != StockSendTier.PriceOrIncrease;

    // The decrease's values already wait in a job of their own key or of a late answer's follow-up (SupersededMarker), behind
    // it: the decrease adds no second job, so that one is raised. An owner's send of the same values ("Gönder", the due stock of
    // an opening) too: the write lane takes -3 after every automatic send (DispatcherLanes.LeaseFilters).
    public static Task<int> RaiseSameValuesAsync(AppDbContext db, Guid tenantId, string valuesKey, StockSendTier tier, CancellationToken cancellationToken)
    {
        var followUps = valuesKey + PriceInventoryOutboxPolicy.SupersededMarker;
        return RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync
            && (x.JobDedupKey == valuesKey || x.JobDedupKey.StartsWith(followUps))), tier, cancellationToken);
    }

    // A decrease's send found newer values at its turn (a price edit, another movement) and stopped. The newer change of one of
    // its variants (PTT AVM sends a product whole, so a sibling's edit counts) waits as a dispatch or as the send it made, and
    // carries the lowered stock as well: it is raised. Both carry the variant's correlation id (StockProjectionOutbox). So is an
    // owner's send queued after the stopped one that carries one of the variants: its values were read after the decrease.
    public static async Task RaiseReplacementsAsync(AppDbContext db, IntegrationJob stopped, IEnumerable<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        var tier = TierOf(stopped.Priority);
        if (!IsDecrease(tier)) return;
        var variantIds = lines.Select(line => line.VariantId).ToHashSet();
        var variants = variantIds.Select(StockProjectionOutbox.CorrelationId).ToArray();
        await RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == stopped.TenantId && x.ConnectionId == stopped.ConnectionId && variants.Contains(x.CorrelationId)
            && (x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.PriceInventorySync)), tier, cancellationToken);
        var owners = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == stopped.TenantId && x.ConnectionId == stopped.ConnectionId && x.JobType == MarketplaceJobTypes.PriceInventorySync
                && x.Priority == JobPriorityPolicy.UserAction && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.CreatedAt > stopped.CreatedAt)
            .Select(x => new { x.Id, x.PayloadJson })
            .ToListAsync(cancellationToken);
        var carrying = owners.Where(owner => LinesOf(owner.PayloadJson).Any(line => variantIds.Contains(line.VariantId))).Select(owner => owner.Id).ToArray();
        if (carrying.Length > 0) await RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == stopped.TenantId && carrying.Contains(x.Id)), tier, cancellationToken);
    }

    // A late answer's correction (IND-001) lowers what a sale lowered when an order took units of the variant after the stale
    // send was queued (its values were read then); any other lowering is a decrease of its own. The variants of the first kind.
    public static async Task<HashSet<Guid>> SoldSinceAsync(AppDbContext db, Guid tenantId, Guid polledJobId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return [];
        var since = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == polledJobId).Select(x => (DateTimeOffset?)x.CreatedAt).SingleOrDefaultAsync(cancellationToken);
        if (since is not { } queuedAt) return [];
        var ids = variantIds.ToArray();
        return [.. await (from entry in db.StockLedgerEntries.AsNoTracking()
                          join item in db.InventoryItems.AsNoTracking() on new { entry.TenantId, Id = entry.InventoryItemId } equals new { item.TenantId, item.Id }
                          where entry.TenantId == tenantId && ids.Contains(item.VariantId) && entry.SourceType == OrderLineSourceType
                              && entry.MovementType == ProductActivityTypes.OrderReceived && entry.QuantityDelta < 0 && entry.RecordedAt >= queuedAt
                          select item.VariantId).Distinct().ToListAsync(cancellationToken)];
    }

    // The source type of an order line's stock rows (OrderIngestionService.OrderLineSource).
    private const string OrderLineSourceType = "ORDER_LINE";

    // One statement: a job a worker is leasing at that moment holds its row lock, so the update waits and then finds it running
    // and leaves it; a lease meeting this update skips the row (SKIP LOCKED) and takes the raised job next. A job that runs or
    // has ended is never touched, nor one already at the tier or ahead of it; an owner's send (-3) only while it waits. Of a
    // raised one only the priority and, as with every change of the row, its version change: its payload, id and trigger stay.
    private static Task<int> RaiseAsync(IQueryable<IntegrationJob> jobs, StockSendTier tier, CancellationToken cancellationToken)
    {
        var priority = JobPriorityPolicy.ForStockSend(tier);
        var last = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
        return jobs.Where(x => (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)
                && (x.Priority > priority && x.Priority <= last || x.Priority == JobPriorityPolicy.UserAction && x.JobType == MarketplaceJobTypes.PriceInventorySync))
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Priority, priority).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
    }

    private static IReadOnlyList<PriceInventoryPushLine> LinesOf(string payloadJson)
    {
        try { return JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)?.Lines ?? []; }
        catch (JsonException) { return []; }
    }
}

// What a dispatch's own run reads of its job row: the tier a change queued it at (the send it makes keeps that place), and, for
// the follow-up of a late answer (IND-001, source "superseded:{polled job}"), the polled job and the moment of that answer (the
// dispatch was queued in the poll's own save, so its creation time is that moment).
internal sealed record StockDispatchOrigin(StockSendTier Tier, StockDispatchOrigin.LateAnswer? FollowUp)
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
        return new(StockDecreaseFirst.TierOf(job.Priority), followUp);
    }
}
