using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// What a price/stock request carries and how its answer is read, per the marketplaces' documents (checked 30 Oct 2026):
// - Trendyol refuses an identical request for 15 minutes ("15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!"),
//   takes a line with only the stock or only the prices, and allows 30 price requests a minute per barcode. A line
//   therefore carries only the values that differ from the ones Trendyol last confirmed.
// - PTT AVM refuses the same request within five minutes.
// - Pazarama may answer a batch up to four hours late, so its batch is waited for eight.
// The pipeline (outbox, dispatch gates, monitoring) may use these helpers; they read no state of their own.
// What a save of a channel offer changed. Price: a value the outbound price is made of (list and sale price, currency,
// VAT rate and inclusion, rounding); only that is a new price version and a price send. SafetyStock: the quantity sent
// (available less safety stock) changed, a stock send. Status: the offer was switched on or off.
public sealed record ChannelOfferChange(bool Price, bool SafetyStock, bool Status)
{
    public bool Any => Price || SafetyStock || Status;
}

public static class ChannelOfferChangePolicy
{
    public static ChannelOfferChange Classify(ChannelOffer offer, decimal listPrice, decimal salePrice, string currency, decimal? vatRate, string vatInclusion, string roundingMode, decimal safetyStock, string status) => new(
        offer.ListPrice != listPrice || offer.SalePrice != salePrice
            || !string.Equals(offer.Currency?.Trim(), currency, StringComparison.OrdinalIgnoreCase)
            || vatRate is not null && offer.VatRate != vatRate
            || !string.Equals(offer.VatInclusion?.Trim(), vatInclusion, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(offer.RoundingMode?.Trim(), roundingMode, StringComparison.OrdinalIgnoreCase),
        offer.SafetyStock != safetyStock,
        !string.Equals(offer.Status, status, StringComparison.Ordinal));
}

public static class PriceInventorySendPolicy
{
    // The variants whose line names a marketplace code another variant's line names too (barcode, merchant SKU or Hepsiburada SKU, each
    // among its own kind): one request cannot carry both.
    public static IReadOnlySet<Guid> VariantsSharingACode(IReadOnlyCollection<PriceInventoryPushLine> lines)
    {
        IEnumerable<Guid> Shared(Func<PriceInventoryPushLine, string?> code) => lines.Where(line => !string.IsNullOrWhiteSpace(code(line)))
            .GroupBy(line => code(line)!.Trim(), StringComparer.OrdinalIgnoreCase).Where(group => group.Count() > 1).SelectMany(group => group.Select(line => line.VariantId));
        return Shared(line => line.Barcode).Concat(Shared(line => line.MerchantSku)).Concat(Shared(line => line.HepsiburadaSku)).ToHashSet();
    }

    public static readonly TimeSpan DefaultPollDeadline = TimeSpan.FromHours(4);
    public static readonly TimeSpan PazaramaPollDeadline = TimeSpan.FromHours(8);

    // How long a submitted price/stock batch is polled before the job goes to manual review.
    public static TimeSpan PollDeadline(string? platformCode) =>
        string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase) ? PazaramaPollDeadline : DefaultPollDeadline;

    public sealed record SentFields(bool Quantity, bool Price)
    {
        public bool Any => Quantity || Price;
    }

    // The fields a Trendyol line sends. A field goes when its mark says it changed (a new stock projection or price
    // version) and its value differs from the one Trendyol last confirmed for the same barcode. A mark cleared on
    // purpose (null: a reset, a new address) always sends, and so does a value never confirmed.
    public static SentFields TrendyolFields(ChannelOffer offer, string code, decimal quantity, decimal salePrice, decimal listPrice, string priceHash, long projectionVersion)
    {
        var priceMarked = offer.LastPriceHash != priceHash;
        var stockMarked = offer.LastStockProjectionVersion != projectionVersion;
        var sameCode = offer.LastSentCode is not null && string.Equals(offer.LastSentCode, code, StringComparison.Ordinal);
        var price = priceMarked && (offer.LastPriceHash is null || !sameCode || offer.LastSentSalePrice != salePrice || offer.LastSentListPrice != listPrice);
        var stock = stockMarked && (offer.LastStockProjectionVersion is null || !sameCode || offer.LastSentQuantity != quantity);
        return new(stock, price);
    }

    // Whether the values of a line are the ones the marketplace last confirmed for the same code: a refusal of the
    // request as a repeat (Trendyol's 15 minutes, PTT AVM's five) then means the marketplace already holds them.
    public static bool MatchesLastSent(ChannelOffer offer, PriceInventoryPushLine line) =>
        offer.LastSentCode is not null && string.Equals(offer.LastSentCode, line.Barcode, StringComparison.Ordinal)
        && (line.QuantityOmitted || offer.LastSentQuantity == line.Quantity)
        && (line.PriceOmitted || offer.LastSentSalePrice == line.SalePrice && offer.LastSentListPrice == line.ListPrice);

    // A line the marketplace accepted: the values it carried are now the confirmed ones. A field left out keeps the value
    // confirmed before it, unless the code changed (then nothing is known of the new code but what this line sent).
    public static void RecordSent(ChannelOffer offer, PriceInventoryPushLine line, DateTimeOffset sentAt)
    {
        var sameCode = offer.LastSentCode is not null && string.Equals(offer.LastSentCode, line.Barcode, StringComparison.Ordinal);
        if (!sameCode)
        {
            // A price known without a code (read from the marketplace, or held before a panel price pulled the stored one)
            // is what the marketplace holds for this listing: a line that carried no accepted price keeps it, so a refused
            // price is tried again (Pazarama compares with it; review of 18 Nov 2026).
            var keepKnownPrice = offer.LastSentCode is null && line.PriceOmitted;
            offer.LastSentQuantity = null;
            if (!keepKnownPrice)
            {
                offer.LastSentSalePrice = null;
                offer.LastSentListPrice = null;
            }
        }
        offer.LastSentCode = line.Barcode;
        if (!line.QuantityOmitted) offer.LastSentQuantity = line.Quantity;
        if (!line.PriceOmitted)
        {
            offer.LastSentSalePrice = line.SalePrice;
            offer.LastSentListPrice = line.ListPrice;
        }
        offer.LastSentAt = sentAt.ToUniversalTime();
    }

    // A line taken after its stock or price moved on (scan of 2 Dec 2026, FS-1; every marketplace since 6 Dec 2026, COD-003).
    // While it waited for its answer a newer version may have been settled without a request because its value equalled the
    // one confirmed before this line (Trendyol, TrendyolFields; 5 → 6 in flight → 5), or a newer send may have been
    // confirmed first (two requests whose answers came back in reverse order: the marketplace's own order of applying them is
    // not known). The marketplace may now hold what this line carried, so a field whose carried value is not the one
    // confirmed before is marked as not sent: the stock mark is cleared and the price mark names this line's price, and the
    // next send compares the current value with what the marketplace may hold instead of keeping a value it may not hold.
    // A field carrying the value confirmed before moves nothing (the same value twice). Returns the fields whose mark moved.
    // Nothing confirmed before (LastSentCode null) moves nothing either (review of 7 Dec 2026): the offer was never sent (its
    // marks are due anyway) or its address changed (the reset cleared the marks), or the writes were switched on meanwhile and
    // decision B's baseline marked its current values as sent without a confirmation; a stale answer must not then turn a
    // value changed while the writes were off into an automatic send.
    public static SentFields RecordSentSuperseded(ChannelOffer offer, PriceInventoryPushLine line, bool stockCurrent, bool priceCurrent, DateTimeOffset sentAt)
    {
        if (offer.LastSentCode is null)
        {
            RecordSent(offer, line, sentAt);
            return new(false, false);
        }
        var sameCode = string.Equals(offer.LastSentCode, line.Barcode, StringComparison.Ordinal);
        var quantityMoved = !stockCurrent && !line.QuantityOmitted && !line.StockHeld && !(sameCode && offer.LastSentQuantity == line.Quantity);
        var priceMoved = !priceCurrent && !line.PriceOmitted && !line.PriceHeld && !(sameCode && offer.LastSentSalePrice == line.SalePrice && offer.LastSentListPrice == line.ListPrice);
        RecordSent(offer, line, sentAt);
        if (quantityMoved) offer.LastStockProjectionVersion = null;
        if (priceMoved) offer.LastPriceHash = line.PriceHash;
        return new(quantityMoved, priceMoved);
    }

    // IND-001 (audit of 6 Dec 2026): a polled line whose superseded answer moved a mark back to "not sent" while the newer
    // version had already been taken as sent (settled without a request, or a newer send confirmed first) leaves nothing
    // queued to send the current value: before, it waited for the 15-minute catch-up scan. The poll then queues one
    // single-variant dispatch in the same save, unless another send of the offer is still waiting for its answer: that poll
    // decides again and queues its own follow-up if its answer is stale too. Limit (stated, not handled): when that other send
    // ends without an applied answer (UNKNOWN, refused, its window passed), nobody queues the follow-up; the cleared mark is
    // then sent by the 15-minute catch-up scan as before (an hour later when its values sit on a dead unclear job, and not at
    // all by itself when the marketplace refused those very values, which wait for a new value or the owner).
    // The dispatch builds from the marks as they are when it runs, so it sends nothing when the value was taken meanwhile.
    public static bool NeedsCompensation(SentFields moved, bool otherSendInFlight) => moved.Any && !otherSendInFlight;

    // Whether a polled line's stock still is the offer's current one: the same stock projection and, when the line names
    // it, the same safety stock (a safety stock edit clears the stock mark; the answer of an older send must not set it
    // back). A line queued before lines carried the safety stock is judged by the projection alone.
    public static bool StockCurrent(PriceInventoryPushLine line, long projectionVersion, decimal safetyStock) =>
        line.ProjectionVersion == projectionVersion && (line.SafetyStock is null || line.SafetyStock == safetyStock);

    // Whether a polled line's price still is the offer's current one.
    public static bool PriceCurrent(PriceInventoryPushLine line, long priceVersion) => line.PriceVersion == priceVersion;

    public static void ClearSent(ChannelOffer offer)
    {
        offer.LastSentCode = null;
        offer.LastSentQuantity = null;
        offer.LastSentSalePrice = null;
        offer.LastSentListPrice = null;
        offer.LastSentAt = null;
    }
}
