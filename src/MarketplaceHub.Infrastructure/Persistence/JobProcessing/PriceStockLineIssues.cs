using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The per-code problem records of the price and stock sends ("price-inventory:{connection}:{code}:{reason}") and when they
// close by themselves: a refusal once the marketplace takes a later send of the code, a "not sent" record once the code's
// stock goes, or once the panel wants exactly what the marketplace last confirmed and there is nothing left to send.
internal static class PriceStockLineIssues
{
    private static string ConnectionPrefix(Guid connectionId) => $"price-inventory:{connectionId}:";

    // The refusals of the lines this answer took: every field of such a line was sent, or equals what the marketplace holds.
    // A line with a held part (a refused or first price kept back) says nothing of that part, so its records stay. A refusal
    // seen after this request went out is a newer send's and stays too. Saved by the caller.
    public static async Task CloseRefusalsAsync(AppDbContext db, TimeProvider clock, Guid tenantId, Guid connectionId, IEnumerable<PriceInventoryPushLine> takenLines, DateTimeOffset? sentAt, CancellationToken cancellationToken)
    {
        var prefix = ConnectionPrefix(connectionId);
        // PTT AVM's records name the product code its answer lists instead of the barcode.
        var codes = takenLines.Where(line => !line.PriceHeld && !line.StockHeld)
            .SelectMany(line => new[] { line.Barcode, line.ExternalVariantId })
            .Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => $"{prefix}{code}:").ToHashSet(StringComparer.Ordinal);
        if (codes.Count == 0) return;
        var seenBefore = (sentAt ?? DateTimeOffset.MaxValue).ToUniversalTime();
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && x.Kind == null && x.Code != PriceStockService.NotSentRowCode
                && x.DedupeKey.StartsWith(prefix) && x.LastSeenAt <= seenBefore)
            .ToListAsync(cancellationToken);
        Close(open.Where(issue => codes.Contains(issue.DedupeKey[..(issue.DedupeKey.LastIndexOf(':') + 1)])).ToList(), clock);
    }

    // One read for the whole answer: the open "not sent" records close for the codes whose stock went through, and for the
    // offers this answer carried under another code than the record's (review of 8 Dec 2026: a changed barcode). Saved by the caller.
    public static async Task CloseNotSentAsync(AppDbContext db, TimeProvider clock, Guid tenantId, Guid connectionId, IReadOnlyCollection<string> barcodes, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0 && barcodes.Count == 0) return;
        var keys = barcodes.Distinct(StringComparer.Ordinal).Select(barcode => PriceStockService.NotSentIssueKey(connectionId, barcode)).ToArray();
        var carried = lines.GroupBy(line => line.OfferId.ToString("D"), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(line => PriceStockService.NotSentIssueKey(connectionId, line.Barcode)).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var offers = carried.Keys.ToArray();
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Code == PriceStockService.NotSentRowCode && x.Status != IssueStatus.Resolved
                && (keys.Contains(x.DedupeKey) || x.Subject != null && offers.Contains(x.Subject)))
            .ToListAsync(cancellationToken);
        Close(open.Where(issue => keys.Contains(issue.DedupeKey) || issue.Subject is { } offer && carried.TryGetValue(offer, out var sentKeys) && !sentKeys.Contains(issue.DedupeKey)).ToList(), clock);
    }

    // The 15-minute pass, once its build ended well: a cut send whose values went back to the ones the marketplace last
    // confirmed for the code has nothing left to send, so no answer would ever close its record. Stock and price in force are
    // both compared here, not by the build's lines: an offer the build left out (held, invalid, past the batch limit) may still
    // owe its price. A price that cannot be sent leaves the record open. Saves what it closes.
    public static async Task CloseEqualNotSentAsync(AppDbContext db, TimeProvider clock, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var prefix = ConnectionPrefix(connectionId);
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Code == PriceStockService.NotSentRowCode && x.Status != IssueStatus.Resolved && x.Subject != null && x.DedupeKey.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        var offerIds = open.Select(issue => Guid.TryParse(issue.Subject, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (offerIds.Length == 0) return;
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var variantIds = offers.Values.Select(x => x.VariantId).ToArray();
        var available = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.Available, cancellationToken);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, tenantId, variants.Values.Select(x => x.ProductId), cancellationToken);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleAsync(cancellationToken);
        bool Equal(OperationalIssue issue)
        {
            if (!Guid.TryParse(issue.Subject, out var offerId) || !offers.TryGetValue(offerId, out var offer) || offer.LastSentCode is null
                || issue.DedupeKey != PriceStockService.NotSentIssueKey(connectionId, offer.LastSentCode) || !available.TryGetValue(offer.VariantId, out var units) || !variants.TryGetValue(offer.VariantId, out var variant)) return false;
            var (list, sale, known) = PriceInventoryComposer.OutboundInForce(platformCode, offer, variant, cards, PriceInventoryComposer.OutboundListPrice(offer), PriceInventoryComposer.OutboundSalePrice(offer));
            return offer.LastSentQuantity == PanelStockExpectation.Quantity(platformCode.ToUpperInvariant(), units, offer.SafetyStock)
                && known && offer.LastSentSalePrice == sale && offer.LastSentListPrice == list;
        }
        if (Close(open.Where(Equal).ToList(), clock)) await db.SaveChangesAsync(cancellationToken);
    }

    // The clock is read only when a record closes (a golden run's clock moves on every read).
    private static bool Close(List<OperationalIssue> issues, TimeProvider clock)
    {
        if (issues.Count == 0) return false;
        var now = clock.GetUtcNow();
        foreach (var issue in issues) IssueRecorder.Close(issue, now);
        return true;
    }
}
