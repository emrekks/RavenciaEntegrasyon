using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the price/stock builds of one job run computed and decided, for the offer write model's shadow (phase F0). The
// composer only appends here (no query, no write, no effect on a line); the run hands it to OfferWriteShadow after its
// own save. One batch per build: Decision says the build was the running pipeline's send decision (an automatic dispatch or
// the catch-up pass), where the shadow compares its own decision with the pipeline's.
internal sealed class OfferWriteObservations
{
    // How the build treated an offer it observed.
    internal enum LegacyOutcome
    {
        // No line and nothing settled: the marks were current, the line was held whole, or it fell out for another reason.
        NoLine,
        // Marked as sent without a request (the values equal the confirmed ones, a depot listing's stock, …).
        Settled,
        Line
    }

    internal sealed class Item(ChannelOffer offer, string code, OfferDesired desired, long projectionVersion, string legacyPriceHash)
    {
        public Guid OfferId { get; } = offer.Id;
        public Guid VariantId { get; } = offer.VariantId;
        public string Code { get; } = code;
        public OfferDesired Desired { get; } = desired;
        public long ProjectionVersion { get; } = projectionVersion;
        public long PriceVersion { get; } = offer.PriceVersion;
        // The running pipeline's own record of the offer as the build read it.
        public bool StockMarkCurrent { get; } = offer.LastStockProjectionVersion == projectionVersion;
        public bool PriceMarkCurrent { get; } = offer.LastPriceHash == legacyPriceHash;
        public bool MarksCleared { get; } = offer.LastStockProjectionVersion is null && offer.LastPriceHash is null && offer.LastSentCode is null;
        public string? LastSentCode { get; } = offer.LastSentCode;
        public decimal? LastSentQuantity { get; } = offer.LastSentQuantity;
        public decimal? LastSentSalePrice { get; } = offer.LastSentSalePrice;
        public decimal? LastSentListPrice { get; } = offer.LastSentListPrice;
        public DateTimeOffset? LastSentAt { get; } = offer.LastSentAt;
        public LegacyOutcome Outcome { get; set; }
        public bool StockCarried { get; set; }
        public bool PriceCarried { get; set; }
        public bool StockHeld { get; set; }
        public string? PriceHoldReason { get; set; }
        // F2: the decision of a build whose platform decides from the model (null: legacy decided alone, the switch is off).
        public OfferWriteDecision.Choice? ModelChoice { get; set; }
    }

    internal sealed class Batch(Guid tenantId, Guid connectionId, string platformCode, bool decision)
    {
        public Guid TenantId { get; } = tenantId;
        public Guid ConnectionId { get; } = connectionId;
        public string PlatformCode { get; } = platformCode.Trim().ToUpperInvariant();
        public bool Decision { get; } = decision;
        public Dictionary<Guid, Item> Items { get; } = [];
    }

    private readonly List<Batch> batches = [];
    private readonly bool decisions;

    // decisions: false for the builds of a job's SUBMIT (a rebuild of what an earlier decision queued).
    public OfferWriteObservations(bool decisions = true) => this.decisions = decisions;

    private OfferWriteObservations(List<Batch> shared, bool decisions)
    {
        batches = shared;
        this.decisions = decisions;
    }

    // The same store for the rebuilds of a SUBMIT: observed, never compared.
    public OfferWriteObservations ForRebuild() => new(batches, decisions: false);

    public IReadOnlyList<Batch> Batches => batches;

    public bool IsEmpty => batches.All(batch => batch.Items.Count == 0);

    // Whether the build under way is a send decision (an automatic build, not a SUBMIT's rebuild nor a send from the panel).
    public bool CurrentIsDecision => batches.Count > 0 && batches[^1].Decision;

    // F2: what the model decided for an offer the build observed (Desired came first).
    public void ModelDecided(Guid offerId, OfferWriteDecision.Choice choice)
    {
        if (batches.Count > 0 && batches[^1].Items.TryGetValue(offerId, out var item)) item.ModelChoice = choice;
    }

    public void Begin(Guid tenantId, Guid connectionId, string platformCode, bool decision) =>
        batches.Add(new(tenantId, connectionId, platformCode, decision && decisions));

    public void Desired(ChannelOffer offer, string code, OfferDesired desired, long projectionVersion, string legacyPriceHash)
    {
        if (batches.Count == 0) return;
        batches[^1].Items[offer.Id] = new(offer, code, desired, projectionVersion, legacyPriceHash);
    }

    // The build's decision: its lines (before the batch limit: a line cut by it goes with the next pass), what it settled
    // without a request, and the first prices it held.
    public void Decided(IEnumerable<PriceInventoryPushLine> lines, IEnumerable<Guid> settledOfferIds, IReadOnlyCollection<Guid> firstPricesHeld)
    {
        if (batches.Count == 0) return;
        var items = batches[^1].Items;
        foreach (var offerId in settledOfferIds)
            if (items.TryGetValue(offerId, out var item)) item.Outcome = LegacyOutcome.Settled;
        foreach (var line in lines)
        {
            if (!items.TryGetValue(line.OfferId, out var item)) continue;
            item.Outcome = LegacyOutcome.Line;
            item.StockCarried = !line.QuantityOmitted;
            item.PriceCarried = !line.PriceOmitted;
            item.StockHeld = line.StockHeld;
            if (line.PriceHeld) item.PriceHoldReason = firstPricesHeld.Contains(line.VariantId) ? OfferHoldReasons.FirstPrice : OfferHoldReasons.OwnerHold;
        }
        // A first price held on a line the loop shield skipped is held all the same.
        foreach (var item in items.Values.Where(item => item.Outcome == LegacyOutcome.NoLine && firstPricesHeld.Contains(item.VariantId)))
            item.PriceHoldReason = OfferHoldReasons.FirstPrice;
    }
}
