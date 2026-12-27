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
    // A line with a held part (a refused or guarded price kept back) says nothing of that part, so its records stay. A refusal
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

    // What a cut whose price was written says; its record is about the stock alone.
    internal const string PriceWrittenText = "fiyat yazıldı, stok gönderilmedi";

    // The 15-minute pass, once its build ended well: a cut send whose values went back to the ones the marketplace last
    // confirmed for the code has nothing left to send, so no answer would ever close its record. Stock and price in force are
    // both compared here, not by the build's lines: an offer the build left out (held, invalid, past the batch limit) may still
    // owe its price. A price that cannot be sent leaves the record open; a record that says the price was written waits for its
    // stock alone. What the marketplace confirmed is read where the send's own decision reads it: the offer's model row, its
    // LastSent* only without one (OfferConfirmed), and only while the row vouches for it as that decision asks
    // (OfferConfirmedStates.Trusted): a value in doubt, or a row that could not be read, leaves the record open. A record without
    // its offer's id is matched by the code the offer was confirmed at; one whose offer is gone has nothing left to send. The same
    // read closes the store's two notes the pass has just answered (L26-3): the stock held for the closed price switch (the pass builds only past that gate) and, when the
    // build read its offers and found every one's stock (stockComplete), the offers without a panel stock. Saves what it closes.
    public static async Task CloseEqualNotSentAsync(AppDbContext db, TimeProvider clock, Guid tenantId, Guid connectionId, bool stockComplete, CancellationToken cancellationToken)
    {
        var prefix = ConnectionPrefix(connectionId);
        var pricePolicyKey = $"stock-projection-price-policy:{connectionId:N}";
        var stockKey = stockComplete ? $"price-inventory-inventory-required:{connectionId:N}" : pricePolicyKey;
        var open = await db.OperationalIssues
            .Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved
                && (x.Code == PriceStockService.NotSentRowCode && x.DedupeKey.StartsWith(prefix) || x.DedupeKey == pricePolicyKey || x.DedupeKey == stockKey))
            .ToListAsync(cancellationToken);
        var answered = open.Where(issue => issue.DedupeKey == pricePolicyKey || issue.DedupeKey == stockKey).ToList();
        open = open.Except(answered).ToList();
        if (open.Count == 0)
        {
            if (Close(answered, clock)) await db.SaveChangesAsync(cancellationToken);
            return;
        }
        var offerIds = open.Select(issue => Guid.TryParse(issue.Subject, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
        var codes = open.Where(issue => issue.Subject is null).Select(issue => issue.DedupeKey[prefix.Length..issue.DedupeKey.LastIndexOf(':')]).ToArray();
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (offerIds.Contains(x.Id) || x.LastSentCode != null && codes.Contains(x.LastSentCode)))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var rows = await OfferConfirmedReader.KnownRowsAsync(db, tenantId, offers.Keys, cancellationToken);
        var variantIds = offers.Values.Select(x => x.VariantId).ToArray();
        var available = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.Available, cancellationToken);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, tenantId, variants.Values.Select(x => x.ProductId), cancellationToken);
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleAsync(cancellationToken);
        bool Settled(OperationalIssue issue)
        {
            var code = issue.DedupeKey[prefix.Length..issue.DedupeKey.LastIndexOf(':')];
            ChannelOffer? offer;
            if (issue.Subject is null) offer = offers.Values.Where(x => string.Equals(x.LastSentCode, code, StringComparison.Ordinal)).ToList() is [var single] ? single : null;
            else if (!Guid.TryParse(issue.Subject, out var offerId)) return false;
            else if (!offers.TryGetValue(offerId, out offer)) return true;
            if (offer is null || rows is null || !available.TryGetValue(offer.VariantId, out var units) || !variants.TryGetValue(offer.VariantId, out var variant)) return false;
            var row = rows.GetValueOrDefault(offer.Id);
            if (row is not null && !OfferConfirmedStates.Trusted(row.StockConfirmedState)) return false;
            var confirmed = OfferConfirmed.Of(row, offer);
            if (confirmed.InFlight || confirmed.QuantityAt(code) != PanelStockExpectation.Quantity(platformCode.ToUpperInvariant(), units, offer.SafetyStock)) return false;
            if (issue.Summary.Contains(PriceWrittenText, StringComparison.Ordinal)) return true;
            if (row is not null && !OfferConfirmedStates.Trusted(row.PriceConfirmedState)) return false;
            var (list, sale, known) = PriceInventoryComposer.OutboundInForce(platformCode, offer, variant, cards, PriceInventoryComposer.OutboundListPrice(offer), PriceInventoryComposer.OutboundSalePrice(offer));
            return known && confirmed.SaleAt(code) == sale && confirmed.ListAt(code) == list;
        }
        if (Close([.. answered, .. open.Where(Settled)], clock)) await db.SaveChangesAsync(cancellationToken);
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
