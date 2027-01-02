using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Queues a STOCK_PROJECTION_DISPATCH for every connection with an ACTIVE offer of a changed variant whose automatic
// price/stock writes are open. The jobs are added to the caller's unit of work, so they commit together with the
// stock (or price) change, and the job's creation time is the change's time (the order freshness gate, decision C).
internal static class StockProjectionOutbox
{
    public static async Task EnqueueAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<StockProjectionChange> changes, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (changes.Count == 0) return;
        var variantIds = changes.Select(change => change.VariantId).Distinct().ToArray();
        // A passive connection refuses every job, so it gets none; the reconcile scan catches it up
        // once it is active again.
        var activeOffers = await (from offer in db.ChannelOffers.AsNoTracking()
                                  join connection in db.PlatformConnections.AsNoTracking() on new { offer.TenantId, Id = offer.ConnectionId } equals new { connection.TenantId, connection.Id }
                                  where offer.TenantId == tenantId && variantIds.Contains(offer.VariantId) && offer.Status == "ACTIVE"
                                      && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                                  select new { offer.ConnectionId, offer.VariantId, connection.SettingsJson })
            .ToListAsync(cancellationToken);
        // Owner decision A: a connection whose master switch or automatic price/stock policies are off gets no
        // dispatch at all (it would only finish without sending). What changes meanwhile is never sent: switching
        // the writes on marks every offer as sent at its values then (decision B). The worker checks the gate again.
        var (open, connections, policies) = await AutomaticPriceStockWrites.OpenConnectionRowsAsync(db, tenantId, activeOffers.Select(offer => offer.ConnectionId).Distinct().ToArray(), cancellationToken);
        // Write gates, plan item 6 phase F2: WritePermission's ChangeEnqueue stage must also pass, over the rows just read
        // (MarketplaceSync:WriteGates:ChangeEnqueue:UseWritePermission).
        open = WriteGateDecision.DecideLoaded(WriteGateLog.Of(db), WriteGateSwitches.Of(db), WriteGateFamily.ChangeEnqueue, "StockProjectionOutbox.EnqueueAsync", WriteGateStage.ChangeEnqueue, tenantId,
            activeOffers.Select(offer => offer.ConnectionId), open, connections, policies, globalWrites: false);
        var targets = StockProjectionOutboxPolicy.FanOut(changes, activeOffers
            .Where(offer => open.Contains(offer.ConnectionId))
            .Select(offer => (offer.ConnectionId, offer.VariantId)));
        await AddDispatchesAsync(db, tenantId, targets, now, cancellationToken);
    }

    // E: a price edit of offers (from the panel or a product file) is sent like a stock change, to the offer's own
    // connection only; the dispatch sends the offer's current values and only the offers whose price changed go out.
    // priceChanged: whether an offer's save changed its price (a PRICE_EDIT send) or only its safety stock or status (a
    // stock send); null when every offer given was repriced.
    public static Task EnqueuePriceChangesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<ChannelOffer> offers, DateTimeOffset now, CancellationToken cancellationToken, Func<ChannelOffer, bool>? priceChanged = null) =>
        EnqueueOfferChangesAsync(db, tenantId, [.. offers.Select(offer => OfferQueuedChange.Of(offer, priceChanged is null || priceChanged(offer)))], now, cancellationToken);

    // The same, for offer edits taken when each was made (OfferQueuedChange): an offer edited twice in one unit of work (the bulk
    // write, POST /variants/bulk-writes) queues each edit under the key its versions gave then, as two single requests would.
    public static async Task EnqueueOfferChangesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<OfferQueuedChange> offers, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changed = offers.Where(offer => offer.Status == "ACTIVE").ToList();
        if (changed.Count == 0) return;
        var connectionIds = changed.Select(offer => offer.ConnectionId).Distinct().ToArray();
        var activeConnections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id) && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        var (open, connections, policies) = await AutomaticPriceStockWrites.OpenConnectionRowsAsync(db, tenantId, activeConnections, cancellationToken);
        // Write gates: WritePermission's ChangeEnqueue stage must also pass, over the rows just read
        // (MarketplaceSync:WriteGates:PriceChangeEnqueue:UseWritePermission, bound since 19 Dec 2026).
        open = WriteGateDecision.DecideLoaded(WriteGateLog.Of(db), WriteGateSwitches.Of(db), WriteGateFamily.PriceChangeEnqueue, "StockProjectionOutbox.EnqueuePriceChangesAsync", WriteGateStage.ChangeEnqueue, tenantId,
            activeConnections, open, connections, policies, globalWrites: false);
        var targets = changed
            .Where(offer => open.Contains(offer.ConnectionId))
            .Select(offer => new StockProjectionTarget(offer.ConnectionId, offer.VariantId,
                offer.PriceChanged ? $"{PriceEvent}{offer.OfferId:N}:p{offer.PriceVersion}" : $"offer:{offer.OfferId:N}:v{offer.Version}",
                StockProjectionOutboxPolicy.PriceChangeDedupKey(offer.ConnectionId, offer.VariantId, offer.PriceVersion, offer.Version)))
            .ToList();
        await AddDispatchesAsync(db, tenantId, targets, now, cancellationToken);
    }

    // IND-001 (audit of 6 Dec 2026): a poll whose superseded answer moved an offer's mark back queues one dispatch per variant
    // of its connection, in the poll's own save, under the same rules as a change: the offer ACTIVE, the connection ACTIVE or
    // VERIFIED, its automatic price/stock writes open (decision A). The dispatch itself checks the switches and the order
    // freshness gate again (decision C) and builds from the marks as they are then, so a value taken meanwhile goes nowhere.
    // lowered: the variants of variantIds whose stock is now less than the late answer carried (a decrease; null: none). Such a
    // correction takes the place of what lowered the stock: a sale's when an order took units after the stale send was queued.
    // Answers how many variants have a dispatch for it now: 0 when the connection or its writes are closed.
    public static async Task<int> EnqueueSupersededAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid polledJobId, IReadOnlyCollection<Guid> variantIds, DateTimeOffset now, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? lowered = null)
    {
        if (variantIds.Count == 0) return 0;
        var operational = await db.PlatformConnections.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken);
        var rows = operational ? await AutomaticPriceStockWrites.OpenConnectionRowsAsync(db, tenantId, [connectionId], cancellationToken) : ([], [], []);
        var supersededOpen = rows.Open.Contains(connectionId);
        if (operational)
            supersededOpen = WriteGateDecision.DecideLoaded(WriteGateLog.Of(db), WriteGateSwitches.Of(db), WriteGateFamily.ChangeEnqueue, "StockProjectionOutbox.EnqueueSupersededAsync", WriteGateStage.ChangeEnqueue, tenantId,
                [connectionId], rows.Open, rows.Connections, rows.Policies, globalWrites: false).Contains(connectionId);
        if (!supersededOpen) return 0;
        var ids = variantIds.Distinct().ToArray();
        var active = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId) && x.Status == "ACTIVE")
            .Select(x => x.VariantId).Distinct().ToListAsync(cancellationToken);
        var decreases = active.Where(variantId => lowered?.Contains(variantId) == true).ToArray();
        var sold = await StockDecreaseFirst.SoldSinceAsync(db, tenantId, polledJobId, decreases, cancellationToken);
        var targets = active.Order()
            .Select(variantId => new StockProjectionTarget(connectionId, variantId, StockProjectionOutboxPolicy.SupersededSourceEvent(polledJobId), StockProjectionOutboxPolicy.SupersededDedupKey(connectionId, variantId, polledJobId),
                !decreases.Contains(variantId) ? StockSendTier.PriceOrIncrease : sold.Contains(variantId) ? StockSendTier.Sale : StockSendTier.Decrease))
            .ToList();
        await AddDispatchesAsync(db, tenantId, targets, now, cancellationToken);
        return targets.Count;
    }

    // The correlation id of a variant's dispatch, which the send it makes carries on.
    internal const string CorrelationPrefix = "stock:";
    // The source event of a price edit, and how it reads in a dispatch's payload.
    internal const string PriceEvent = "price:";
    internal const string PriceEventMark = "\"" + PriceEvent;
    internal static string CorrelationId(Guid variantId) => $"{CorrelationPrefix}{variantId:N}";

    private static async Task AddDispatchesAsync(AppDbContext db, Guid tenantId, IReadOnlyList<StockProjectionTarget> targets, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (targets.Count == 0) return;
        var dedupKeys = targets.Select(target => target.DedupKey).ToArray();
        var existing = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && dedupKeys.Contains(job.JobDedupKey))
            .Select(job => job.JobDedupKey)
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken);
        // The keys of the jobs this unit of work holds already, read once (the tracker's Local view runs a change detection on
        // every read: once per target was most of a thousand-offer save's time); each job added below joins them.
        var local = db.IntegrationJobs.Local.Where(job => job.TenantId == tenantId).Select(job => job.JobDedupKey).ToHashSet(StringComparer.Ordinal);
        foreach (var target in targets)
        {
            if (existing.Contains(target.DedupKey) || !local.Add(target.DedupKey)) continue;
            var payload = JsonSerializer.Serialize(new { variantId = target.VariantId, sourceEventId = target.SourceEventId });
            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, target.ConnectionId, MarketplaceJobTypes.StockProjectionDispatch, payload, target.DedupKey, CorrelationId(target.VariantId), now)
            {
                Priority = JobPriorityPolicy.ForStockSend(target.Tier),
                MaxAttempts = 10,
                CreatedAt = now
            });
        }
    }

    internal static bool StoredExternalWritesEnabled(string? settingsJson) => ConnectionSettings.ExternalWritesEnabled(settingsJson);
}

// One offer edit as the outbox takes it, read when the edit was made: its versions then name the send (its dedup key and
// source event). PriceChanged: the edit changed the offer's price (a PRICE_EDIT send), else only its safety stock or status.
internal readonly record struct OfferQueuedChange(Guid OfferId, Guid ConnectionId, Guid VariantId, string Status, long PriceVersion, long Version, bool PriceChanged)
{
    public static OfferQueuedChange Of(ChannelOffer offer, bool priceChanged) =>
        new(offer.Id, offer.ConnectionId, offer.VariantId, offer.Status, offer.PriceVersion, offer.Version, priceChanged);
}
