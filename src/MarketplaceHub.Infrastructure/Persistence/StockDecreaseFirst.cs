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

    // At most this many owner's sends are raised by one decrease (one variant rarely has more than one waiting).
    internal const int OwnerSendCap = 50;

    // The decrease's values already wait in a job of their own key or of a late answer's follow-up (SupersededMarker), behind
    // it: the decrease adds no second job, so that one is raised. An owner's send of the same values ("Gönder", the due stock of
    // an opening) too, when it carries the stock of one of the variants: the write lane takes -3 after every automatic send
    // (DispatcherLanes.LeaseFilters).
    public static async Task RaiseSameValuesAsync(AppDbContext db, Guid tenantId, Guid connectionId, string valuesKey, IEnumerable<PriceInventoryPushLine> lines, StockSendTier tier, CancellationToken cancellationToken)
    {
        var followUps = valuesKey + PriceInventoryOutboxPolicy.SupersededMarker;
        await RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync
            && (x.JobDedupKey == valuesKey || x.JobDedupKey.StartsWith(followUps))), tier, cancellationToken);
        await RaiseOwnersAsync(db, tenantId, OwnerSendsCarryingStock(db, tenantId, lines.Select(line => line.VariantId))
            .Where(x => x.ConnectionId == connectionId && (x.JobDedupKey == valuesKey || x.JobDedupKey.StartsWith(followUps))), tier, cancellationToken);
    }

    // A decrease's send found newer values at its turn (a price edit, another movement) and stopped. The newer change of one of
    // its variants (PTT AVM sends a product whole, so a sibling's edit counts) waits as a dispatch or as the send it made, and
    // carries the lowered stock as well: it is raised. Both carry the variant's correlation id (StockProjectionOutbox). So is an
    // owner's send queued after the stopped one that carries the stock of one of the variants: its values were read after the
    // decrease.
    public static async Task RaiseReplacementsAsync(AppDbContext db, IntegrationJob stopped, IEnumerable<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        var tier = TierOf(stopped.Priority);
        if (!IsDecrease(tier)) return;
        var variantIds = lines.Select(line => line.VariantId).Distinct().ToArray();
        var variants = variantIds.Select(StockProjectionOutbox.CorrelationId).ToArray();
        await RaiseAsync(db.IntegrationJobs.Where(x => x.TenantId == stopped.TenantId && x.ConnectionId == stopped.ConnectionId && variants.Contains(x.CorrelationId)
            && (x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.PriceInventorySync)), tier, cancellationToken);
        await RaiseOwnersAsync(db, stopped.TenantId, OwnerSendsCarryingStock(db, stopped.TenantId, variantIds)
            .Where(x => x.ConnectionId == stopped.ConnectionId && x.CreatedAt > stopped.CreatedAt), tier, cancellationToken);
    }

    // The owner's waiting sends (-3) whose line of one of the variants carries its stock: neither left out as already confirmed
    // (QuantityOmitted) nor held because he sent the price alone (StockHeld). A price-only "Platformlarda Güncelle" keeps its place.
    // The payload is matched in the database, one containment per variant, so no payload is read here; the text column is cast to
    // jsonb only on the owner's waiting sends of the tenant that name one of the variants and hold valid JSON (CASE fixes that
    // order), so one malformed payload is skipped instead of failing every decrease (PostgreSQL 16 and later: pg_input_is_valid).
    private static IQueryable<IntegrationJob> OwnerSendsCarryingStock(AppDbContext db, Guid tenantId, IEnumerable<Guid> variantIds)
    {
        var ids = variantIds.Distinct().ToArray();
        var lines = ids.Select(variantId => JsonSerializer.Serialize(new { Lines = new[] { new { VariantId = variantId, QuantityOmitted = false, StockHeld = false } } })).ToArray();
        var names = ids.Select(variantId => variantId.ToString("D")).ToArray();
        return db.IntegrationJobs.FromSqlInterpolated($"""
                SELECT * FROM integration.jobs
                WHERE CASE WHEN "TenantId" = {tenantId} AND "JobType" = {MarketplaceJobTypes.PriceInventorySync} AND "Priority" = {JobPriorityPolicy.UserAction}
                    AND "Status" IN ('PENDING', 'RETRY_SCHEDULED') AND EXISTS (SELECT 1 FROM unnest({names}::text[]) AS variant(id) WHERE strpos("PayloadJson", variant.id) > 0)
                    AND pg_input_is_valid("PayloadJson", 'jsonb') THEN "PayloadJson"::jsonb @> ANY ({lines}::jsonb[]) ELSE false END
                """)
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Priority == JobPriorityPolicy.UserAction
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled));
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
                          where entry.TenantId == tenantId && ids.Contains(item.VariantId) && entry.SourceType == OrderInventoryStockPolicy.OrderLineSourceType
                              && entry.MovementType == ProductActivityTypes.OrderReceived && entry.QuantityDelta < 0 && entry.RecordedAt >= queuedAt
                          select item.VariantId).Distinct().ToListAsync(cancellationToken)];
    }

    // One statement: a job a worker is leasing at that moment holds its row lock, so the update waits and then finds it running
    // and leaves it; a lease meeting this update skips the row (SKIP LOCKED) and takes the raised job next. A job that runs or
    // has ended is never touched, nor one already at the tier or ahead of it. Of a raised one only the priority and, as with
    // every change of the row, its version change: its payload, id and trigger stay.
    private static Task<int> RaiseAsync(IQueryable<IntegrationJob> jobs, StockSendTier tier, CancellationToken cancellationToken)
    {
        var priority = JobPriorityPolicy.ForStockSend(tier);
        var last = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
        return Raise(jobs.Where(x => x.Priority > priority && x.Priority <= last), priority, cancellationToken);
    }

    // The owner's sends chosen (at most OwnerSendCap), raised the same way while they still wait at -3.
    private static async Task RaiseOwnersAsync(AppDbContext db, Guid tenantId, IQueryable<IntegrationJob> owners, StockSendTier tier, CancellationToken cancellationToken)
    {
        var ids = await owners.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(OwnerSendCap).Select(x => x.Id).ToListAsync(cancellationToken);
        if (ids.Count == 0) return;
        await Raise(db.IntegrationJobs.Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.Priority == JobPriorityPolicy.UserAction),
            JobPriorityPolicy.ForStockSend(tier), cancellationToken);
    }

    private static Task<int> Raise(IQueryable<IntegrationJob> jobs, int priority, CancellationToken cancellationToken) =>
        jobs.Where(x => x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Priority, priority).SetProperty(x => x.Version, x => x.Version + 1), cancellationToken);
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
