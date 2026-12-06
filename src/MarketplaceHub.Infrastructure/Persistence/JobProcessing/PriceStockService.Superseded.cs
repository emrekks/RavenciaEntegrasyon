using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a poll's answer leaves behind besides the offers' own marks (audit of 6 Dec 2026):
// - IND-001 / COD-003: a stale line taken by the marketplace sets its moved mark back (RecordSentSuperseded). When the
//   newer version had already been taken as sent, nothing else would send the current value before the 15-minute
//   catch-up scan, so one single-variant STOCK_PROJECTION_DISPATCH is queued in the poll's own save.
// - IND-007: an absolute-value price/stock request whose answer never became clear keeps its ExternalEffect record open
//   until a later send of the same offers is confirmed for every field it carried; then the record is closed SUPERSEDED.
internal sealed partial class PriceStockService
{
    private readonly record struct MovedMark(Guid OfferId, Guid VariantId, PriceInventorySendPolicy.SentFields Moved);

    // Before the poll's save: the follow-up dispatches go in the same save as the marks they make up for. A send of the offer
    // still waiting for its own answer (another job's SUBMITTED row within the poll window) decides when that answer comes:
    // no dispatch now. The dispatch is a normal one (StockProjectionOutbox.EnqueueSupersededAsync): the connection's switches
    // and the order freshness gate apply to it as to any change, its build sends only what the marks still say is due, and
    // the send it queues shares the price/stock dedup key of any other send of the same values.
    private async Task QueueSupersededFollowUpsAsync(Guid tenantId, Guid connectionId, Guid polledJobId, string? platformCode, IReadOnlyList<MovedMark> moved, CancellationToken cancellationToken)
    {
        if (moved.Count == 0) return;
        var offerIds = moved.Select(mark => mark.OfferId).Distinct().ToArray();
        var now = timeProvider.GetUtcNow();
        var since = (now - PriceInventorySendPolicy.PollDeadline(platformCode)).ToUniversalTime();
        var inFlight = (await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.OfferId) && x.JobId != polledJobId
                    && x.Result == PriceStockSendResults.Submitted && x.CreatedAt >= since)
                .Select(x => x.OfferId).Distinct().ToListAsync(cancellationToken))
            .ToHashSet();
        var variants = moved.Where(mark => PriceInventorySendPolicy.NeedsCompensation(mark.Moved, inFlight.Contains(mark.OfferId)))
            .Select(mark => mark.VariantId).Distinct().ToArray();
        await StockProjectionOutbox.EnqueueSupersededAsync(db, tenantId, connectionId, polledJobId, variants, now, cancellationToken);
    }

    // After the poll's save. A failure here never fails the poll that was already recorded: it is logged and the next confirmed
    // send of the same offers tries again.
    private async Task SettleSupersededEffectsAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> confirmedOffers, CancellationToken cancellationToken)
    {
        if (confirmedOffers.Count == 0) return;
        try { await PriceInventoryEffectSupersession.SettleAsync(db, tenantId, connectionId, confirmedOffers, timeProvider, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(exception, "Settling superseded price/stock effect records of connection {ConnectionId} failed; the next confirmed send tries again", connectionId);
        }
    }
}

// IND-007 (audit of 6 Dec 2026): a price/stock request carries absolute values, so an unclear one (its job ended dead with
// PRICE_INVENTORY_OUTCOME_UNKNOWN, its ExternalEffect record open) says nothing any more once a later send of the same
// offers was confirmed for every field it carried (the stock where it carried the stock, the price where it carried the
// price; APPLIED, UNCHANGED or SUPERSEDED rows of the send log written after the unclear request went out). The record is
// then closed as SUPERSEDED, as a superseded product publish is (PublicationJobSupersession), and the notice the effect sweep
// raised when it closed it as unresolved is resolved. A record whose job may still run (queued, leased, retrying) is left
// to that job; one whose job is gone (retention) is left to the sweep. Only records that share an offer with the
// confirmed send just recorded are looked at.
internal static class PriceInventoryEffectSupersession
{
    private static readonly string[] ConfirmedResults = [PriceStockSendResults.Applied, PriceStockSendResults.Unchanged, PriceStockSendResults.Superseded];

    public static async Task<int> SettleAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> confirmedOffers, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (confirmedOffers.Count == 0) return 0;
        var records = await db.ExternalEffectRecords
            .Where(x => x.TenantId == tenantId && x.EffectType == MarketplaceJobTypes.PriceInventorySync
                && (x.CompletedAt == null || x.Outcome == ExternalEffectReconcilePolicy.UnresolvedOutcome))
            .ToListAsync(cancellationToken);
        if (records.Count == 0) return 0;
        // The clock is read only when a record is closed: a poll with nothing to settle reads it no more than before.
        DateTimeOffset? now = null;
        var keys = records.Select(x => x.IdempotencyKey).ToArray();
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && keys.Contains(x.EffectIdempotencyKey))
            .Select(x => new { x.Id, x.ConnectionId, x.EffectIdempotencyKey, x.Status, x.PayloadJson, x.CreatedAt })
            .ToListAsync(cancellationToken);
        var settled = new List<ExternalEffectRecord>();
        foreach (var record in records)
        {
            var owners = jobs.Where(x => x.EffectIdempotencyKey == record.IdempotencyKey).ToList();
            if (owners.Count == 0 || owners.Any(x => x.ConnectionId != connectionId)) continue;
            if (owners.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)) continue;
            // Jobs sharing a key carried the same values (the key is the values' dedup key); the newest names them.
            var lines = PayloadLines(owners.OrderByDescending(x => x.CreatedAt).First().PayloadJson);
            if (lines.Count == 0 || !lines.Any(line => confirmedOffers.Contains(line.OfferId))) continue;
            var sentAt = (record.SentAt ?? record.CreatedAt).ToUniversalTime();
            var ownerIds = owners.Select(x => x.Id).ToArray();
            var offerIds = lines.Select(line => line.OfferId).Distinct().ToArray();
            var later = await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.OfferId) && !ownerIds.Contains(x.JobId)
                    && x.CreatedAt > sentAt && ConfirmedResults.Contains(x.Result))
                .Select(x => new { x.OfferId, Stock = x.NewQuantity != null, Price = x.NewSalePrice != null })
                .ToListAsync(cancellationToken);
            var stock = later.Where(x => x.Stock).Select(x => x.OfferId).ToHashSet();
            var price = later.Where(x => x.Price).Select(x => x.OfferId).ToHashSet();
            if (!lines.All(line => (line.QuantityOmitted || stock.Contains(line.OfferId)) && (line.PriceOmitted || price.Contains(line.OfferId)))) continue;
            now ??= clock.GetUtcNow().ToUniversalTime();
            record.CompletedAt ??= now;
            record.Outcome = ExternalEffectReconcilePolicy.SupersededOutcome;
            settled.Add(record);
        }
        if (settled.Count == 0) return 0;
        var issueKeys = settled.Select(x => $"external-effect:{x.Id}").ToArray();
        var issues = await db.OperationalIssues.Where(x => x.TenantId == tenantId && issueKeys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved).ToListAsync(cancellationToken);
        foreach (var issue in issues)
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
        try { await db.SaveChangesAsync(cancellationToken); }
        catch
        {
            // Nothing of this pass is left for the caller's next save: the records and notices stay as they were.
            foreach (var entity in settled.Cast<object>().Concat(issues)) db.Entry(entity).State = EntityState.Detached;
            throw;
        }
        return settled.Count;
    }

    private static IReadOnlyList<PriceInventoryPushLine> PayloadLines(string payloadJson)
    {
        try { return System.Text.Json.JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.Lines ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }
}
