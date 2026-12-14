using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F2, first slice: the send decision of one automatic price/stock build. Legacy (the switch off for the
// platform, a rebuild, a send from the panel, the shadow or mirror off) is exactly the old call: PriceInventorySendPolicy.
// TrendyolFields, nothing read, nothing recorded. Deciding from the model (OfferWriteShadow.DecidesFromModel), each offer's
// lanes are read once per build, the build's desired values folded in, and OfferWriteDecision.Choose answers: the model's answer
// where it is the legacy one, else the legacy one (recorded as a MODEL_DECISION row with its cause), and never a send for an
// offer without a code. What the build does with the fields afterwards (the price riding along, a refused price, held and
// first prices, settling) is the same shared code for both answers.
internal sealed class OfferWriteModelDecider
{
    public static readonly OfferWriteModelDecider Legacy = new(null, null, null, false);

    private readonly IReadOnlyDictionary<Guid, OfferWriteState>? rows;
    private readonly OfferWriteObservations? observations;
    private readonly OfferWriteShadow? shadow;
    private readonly bool unreadable;

    private OfferWriteModelDecider(IReadOnlyDictionary<Guid, OfferWriteState>? rows, OfferWriteObservations? observations, OfferWriteShadow? shadow, bool unreadable)
    {
        this.rows = rows;
        this.observations = observations;
        this.shadow = shadow;
        this.unreadable = unreadable;
    }

    public bool DecidesFromModel => observations is not null;

    // The offers of this build the no-code rule held back: not sent and not settled, so their marks stay due and they go once
    // their code arrives (a settle would mark them sent at values never sent).
    private readonly HashSet<Guid> heldBack = [];

    public bool HoldsBack(Guid offerId) => heldBack.Contains(offerId);

    // offers: the build's rows. Only those whose marks are not current are read: the build skips the others before it decides
    // (the mark shortcut), so a catch-up pass over the whole catalogue reads the few that changed, not every offer.
    public static async Task<OfferWriteModelDecider> ForBuildAsync(AppDbContext db, OfferWriteObservations? observations, Guid tenantId, string platformCode,
        IEnumerable<(ChannelOffer Offer, InventoryItem? Inventory)> offers, CancellationToken cancellationToken)
    {
        var shadow = OfferWriteShadow.Current;
        if (observations is not { CurrentIsDecision: true } || !shadow.DecidesFromModel(platformCode)) return Legacy;
        var due = offers.Where(row => row.Inventory is { } inventory && !MarksCurrent(row.Offer, inventory)).Select(row => row.Offer.Id).Distinct().ToArray();
        var read = await shadow.ReadDecisionRowsAsync(db, tenantId, due, cancellationToken);
        return new(read ?? new Dictionary<Guid, OfferWriteState>(), observations, shadow, read is null);
    }

    // The build's own shortcut (PriceInventoryComposer, standard build): both marks current, no line and nothing decided.
    internal static bool MarksCurrent(ChannelOffer offer, InventoryItem inventory) =>
        offer.LastPriceHash == PriceInventoryComposer.StandardPriceHash(offer) && offer.LastStockProjectionVersion == inventory.ProjectionVersion;

    // The fields a Trendyol line sends (the legacy rule: PriceInventorySendPolicy.TrendyolFields), decided as above.
    public PriceInventorySendPolicy.SentFields TrendyolFields(ChannelOffer offer, string code, OfferDesired desired, string priceHash, long projectionVersion)
    {
        var legacy = PriceInventorySendPolicy.TrendyolFields(offer, code, desired.Quantity, desired.SalePrice, desired.ListPrice, priceHash, projectionVersion);
        if (observations is null || shadow is null) return legacy;
        // A price not in force never goes whatever the marks say (the build: price = priceKnown && …), and the model has no desired
        // price then: the legacy price field is compared as the build uses it, so that alone is no parting.
        var choice = Decide(rows!.GetValueOrDefault(offer.Id), unreadable, offer, code, desired, new(legacy.Quantity, legacy.Price && desired.PriceKnown));
        observations.ModelDecided(offer.Id, choice);
        shadow.Count(choice);
        if (choice.Cause == OfferWriteDecision.NoCode) heldBack.Add(offer.Id);
        return new(choice.Fields.Stock, choice.Fields.Price);
    }

    // The offer's lanes as the background fold would make them for this build (a moved address or cleared marks forget what was
    // confirmed; the desired values are the build's own, from OfferDesiredValues), then the choice. Holds are not folded in: the
    // build applies its first-price, owner and refused-price holds after the decision, the same way for either answer. A send in
    // flight past its window is not given up here (that needs the job's state): the model then waits where legacy sends, a parting
    // that falls back to legacy.
    internal static OfferWriteDecision.Choice Decide(OfferWriteState? row, bool unreadable, ChannelOffer offer, string code, OfferDesired desired, OfferWriteDecision.Fields legacy)
    {
        if (row is null) return OfferWriteDecision.Choose(legacy, null, null, code, unreadable);
        var stock = OfferWriteShadow.StockLane(row);
        var price = OfferWriteShadow.PriceLane(row);
        var marksCleared = offer.LastStockProjectionVersion is null && offer.LastPriceHash is null && offer.LastSentCode is null;
        if (row.Code is not null && !string.Equals(row.Code, code, StringComparison.Ordinal)
            || marksCleared && (stock.Confirmed.State != OfferConfirmedStates.None || price.Confirmed.State != OfferConfirmedStates.None))
        {
            stock = OfferWriteStateMachine.Readdressed(stock);
            price = OfferWriteStateMachine.Readdressed(price);
        }
        stock = OfferWriteStateMachine.Desire(stock, desired.StockMode, OfferLaneValue.Stock(desired.Quantity), desired.StockHash);
        price = OfferWriteStateMachine.Desire(price, desired.StockMode == OfferLaneModes.Blocked ? OfferLaneModes.Blocked : OfferLaneModes.Send, desired.PriceValue, desired.PriceHash);
        return OfferWriteDecision.Choose(legacy, stock, price, code);
    }
}
