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
        await ShadowAsync(db, tenantId, activeOffers.Select(offer => offer.ConnectionId), open, "StockProjectionOutbox.EnqueueAsync", cancellationToken);
        // Write gates, plan item 6 phase F2: WritePermission's ChangeEnqueue stage must also pass, over the rows just read
        // (MarketplaceSync:WriteGates:ChangeEnqueue:UseWritePermission).
        open = WriteGateDecision.DecideLoaded(null, WriteGateFamily.ChangeEnqueue, "StockProjectionOutbox.EnqueueAsync", WriteGateStage.ChangeEnqueue, tenantId,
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
    public static async Task EnqueuePriceChangesAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<ChannelOffer> offers, DateTimeOffset now, CancellationToken cancellationToken, Func<ChannelOffer, bool>? priceChanged = null)
    {
        var changed = offers.Where(offer => offer.Status == "ACTIVE").ToList();
        if (changed.Count == 0) return;
        var connectionIds = changed.Select(offer => offer.ConnectionId).Distinct().ToArray();
        var activeConnections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id) && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
            .Select(x => x.Id)
            .ToListAsync(cancellationToken);
        var (open, connections, policies) = await AutomaticPriceStockWrites.OpenConnectionRowsAsync(db, tenantId, activeConnections, cancellationToken);
        await ShadowAsync(db, tenantId, activeConnections, open, "StockProjectionOutbox.EnqueuePriceChangesAsync", cancellationToken);
        // Not measured yet: bound only when MarketplaceSync:WriteGates:PriceChangeEnqueue:UseWritePermission is set (default off).
        open = WriteGateDecision.DecideLoaded(null, WriteGateFamily.PriceChangeEnqueue, "StockProjectionOutbox.EnqueuePriceChangesAsync", WriteGateStage.ChangeEnqueue, tenantId,
            activeConnections, open, connections, policies, globalWrites: false);
        var targets = changed
            .Where(offer => open.Contains(offer.ConnectionId))
            .Select(offer => new StockProjectionTarget(offer.ConnectionId, offer.VariantId,
                priceChanged is null || priceChanged(offer) ? $"price:{offer.Id:N}:p{offer.PriceVersion}" : $"offer:{offer.Id:N}:v{offer.Version}",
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
    public static async Task EnqueueSupersededAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid polledJobId, IReadOnlyCollection<Guid> variantIds, DateTimeOffset now, CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? lowered = null)
    {
        if (variantIds.Count == 0) return;
        var operational = await db.PlatformConnections.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && (x.Status == "ACTIVE" || x.Status == "VERIFIED"), cancellationToken);
        var rows = operational ? await AutomaticPriceStockWrites.OpenConnectionRowsAsync(db, tenantId, [connectionId], cancellationToken) : ([], [], []);
        var supersededOpen = rows.Open.Contains(connectionId);
        if (operational) await ShadowAsync(db, tenantId, [connectionId], supersededOpen ? [connectionId] : [], "StockProjectionOutbox.EnqueueSupersededAsync", cancellationToken);
        if (operational)
            supersededOpen = WriteGateDecision.DecideLoaded(null, WriteGateFamily.ChangeEnqueue, "StockProjectionOutbox.EnqueueSupersededAsync", WriteGateStage.ChangeEnqueue, tenantId,
                [connectionId], rows.Open, rows.Connections, rows.Policies, globalWrites: false).Contains(connectionId);
        if (!supersededOpen) return;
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
    }

    // Write gates, plan item 6 phase F1: each connection the outbox judged (an operational one with an active offer) and whether it
    // let it through (decision A), compared with WritePermission's ChangeEnqueue stage. Decides nothing.
    private static async Task ShadowAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> judged, IReadOnlyCollection<Guid> open, string path, CancellationToken cancellationToken)
    {
        foreach (var connectionId in judged.Distinct())
            await WriteGateShadow.Current.CompareAsync(db, null, path, tenantId, connectionId, open.Contains(connectionId), cancellationToken, WriteGateStage.ChangeEnqueue);
    }

    // The correlation id of a variant's dispatch, which the send it makes carries on.
    internal static string CorrelationId(Guid variantId) => $"stock:{variantId:N}";

    private static async Task AddDispatchesAsync(AppDbContext db, Guid tenantId, IReadOnlyList<StockProjectionTarget> targets, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (targets.Count == 0) return;
        var dedupKeys = targets.Select(target => target.DedupKey).ToArray();
        var existing = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && dedupKeys.Contains(job.JobDedupKey))
            .Select(job => job.JobDedupKey)
            .ToHashSetAsync(StringComparer.Ordinal, cancellationToken);
        foreach (var target in targets)
        {
            if (existing.Contains(target.DedupKey) || db.IntegrationJobs.Local.Any(job => job.TenantId == tenantId && job.JobDedupKey == target.DedupKey)) continue;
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
