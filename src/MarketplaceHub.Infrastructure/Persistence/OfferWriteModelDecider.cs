using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F2: the send decision of one automatic price/stock build. Legacy (the switch off for the platform, a
// rebuild, a send from the panel, the shadow or mirror off) is exactly the old call: nothing read, nothing recorded. Deciding
// from the model (OfferWriteShadow.DecidesFromModel), each offer's lanes are read once per build, the build's desired values
// folded in, and OfferWriteDecision answers: the model's answer where it is the legacy one, else the legacy one (recorded as a
// MODEL_DECISION row with its cause), never a send for an offer without a code, and a lane left out where the owner accepted
// the reason (OfferWriteShadow.AcceptedReasons). What the build does with the answer afterwards (the price riding along, a
// refused price, held and first prices, settling) is the same shared code for every answer.
// - Trendyol decides each field (TrendyolFields); the other builds decide a line as a whole (LineDue).
// - An offer the no-code rule or an accepted reason left out is never settled (HoldsBack): its marks stay due.
internal sealed class OfferWriteModelDecider
{
    public static readonly OfferWriteModelDecider Legacy = new(null, null, null, false, new HashSet<string>(), null, new HashSet<Guid>());

    private readonly IReadOnlyDictionary<Guid, OfferWriteState>? rows;
    private readonly OfferWriteObservations? observations;
    private readonly OfferWriteShadow? shadow;
    private readonly bool unreadable;
    private readonly IReadOnlySet<string> accepted;
    private readonly PriceInventoryComposer? composer;
    private readonly IReadOnlySet<Guid> refusedPriceVariants;
    // The jobs of the model rows' sends in flight that are still queued, running or retrying (null: not looked up, no reason
    // accepted). A send in flight whose job is over is not "on its way": it may have landed or not (UNKNOWN, due).
    private IReadOnlySet<Guid>? activeInFlightJobs;
    private readonly HashSet<Guid> heldBack = [];

    private OfferWriteModelDecider(IReadOnlyDictionary<Guid, OfferWriteState>? rows, OfferWriteObservations? observations, OfferWriteShadow? shadow, bool unreadable,
        IReadOnlySet<string> accepted, PriceInventoryComposer? composer, IReadOnlySet<Guid> refusedPriceVariants)
    {
        this.rows = rows;
        this.observations = observations;
        this.shadow = shadow;
        this.unreadable = unreadable;
        this.accepted = accepted;
        this.composer = composer;
        this.refusedPriceVariants = refusedPriceVariants;
    }

    public bool DecidesFromModel => observations is not null;

    // A test's decider that decides from the given rows (no database).
    internal static OfferWriteModelDecider ForTest(IReadOnlyDictionary<Guid, OfferWriteState> rows, IReadOnlySet<string> accepted, IReadOnlySet<Guid>? activeJobs = null) =>
        new(rows, new OfferWriteObservations(), new OfferWriteShadow(true, null), false, accepted, null, new HashSet<Guid>()) { activeInFlightJobs = activeJobs };

    public bool HoldsBack(Guid offerId) => heldBack.Contains(offerId);

    // offers: the build's rows. marksCurrent: the build's own shortcut for its platform (null: every offer is read). Only the
    // offers whose marks are not current are read: the build skips the others before it decides.
    public static async Task<OfferWriteModelDecider> ForBuildAsync<TInventory>(AppDbContext db, OfferWriteObservations? observations, Guid tenantId, Guid connectionId, string platformCode,
        IEnumerable<(ChannelOffer Offer, TInventory Inventory)> offers, Func<ChannelOffer, InventoryItem, bool>? marksCurrent, PriceInventoryComposer composer, CancellationToken cancellationToken)
    {
        var shadow = OfferWriteShadow.Current;
        if (observations is not { CurrentIsDecision: true } || !shadow.DecidesFromModel(platformCode)) return Legacy;
        var due = offers.Where(row => row.Inventory is InventoryItem inventory && (marksCurrent is null || !marksCurrent(row.Offer, inventory))).Select(row => row.Offer.Id).Distinct().ToArray();
        var read = await shadow.ReadDecisionRowsAsync(db, tenantId, due, cancellationToken);
        var rowsRead = read ?? new Dictionary<Guid, OfferWriteState>();
        var accepted = shadow.AcceptedReasons(platformCode);
        // With a reason accepted: a price Trendyol refused (owner decision of 27 Nov 2026) bars its offer, and only a send in flight on
        // a job still queued, running or retrying stands for its value. Read on the shadow's own connection with its timeout; when
        // that read fails the build fails open toward sending: no reason is accepted in it (the plain decision, legacy wherever the
        // model parts), never a lane left out and never a failed build (review of 14 Dec 2026).
        IReadOnlySet<Guid> refused = new HashSet<Guid>();
        IReadOnlySet<Guid>? active = null;
        if (accepted.Count > 0)
        {
            var inFlight = rowsRead.Values.SelectMany(row => new[] { row.StockInFlightJobId, row.PriceInFlightJobId }).OfType<Guid>().Distinct().ToArray();
            if (await shadow.ReadAcceptGuardsAsync(db, tenantId, connectionId, inFlight, cancellationToken) is { } guards) (refused, active) = (guards.Refused, guards.Active);
            else accepted = new HashSet<string>();
        }
        return new(rowsRead, observations, shadow, read is null, accepted, composer, refused) { activeInFlightJobs = active };
    }

    // The standard build's shortcut (Trendyol, Hepsiburada, Shopify): both marks current, no line and nothing decided.
    internal static bool MarksCurrent(ChannelOffer offer, InventoryItem inventory) =>
        offer.LastPriceHash == PriceInventoryComposer.StandardPriceHash(offer) && offer.LastStockProjectionVersion == inventory.ProjectionVersion;

    // The fields a Trendyol line sends (the legacy rule: PriceInventorySendPolicy.TrendyolFields), decided as above.
    public PriceInventorySendPolicy.SentFields TrendyolFields(ChannelOffer offer, string code, OfferDesired desired, string priceHash, long projectionVersion)
    {
        var legacy = PriceInventorySendPolicy.TrendyolFields(offer, code, desired.Quantity, desired.SalePrice, desired.ListPrice, priceHash, projectionVersion);
        if (observations is null || shadow is null) return legacy;
        // A price not in force never goes whatever the marks say (the build: price = priceKnown && …), and the model has no desired
        // price then: the legacy price field is compared as the build uses it, so that alone is no parting.
        var choice = Decide(rows!.GetValueOrDefault(offer.Id), unreadable, offer, code, desired, new(legacy.Quantity, legacy.Price && desired.PriceKnown), accepted, Barred(offer, code), activeInFlightJobs);
        Record(offer, choice);
        return new(choice.Fields.Stock, choice.Fields.Price);
    }

    // Whether a line build (n11, Pazarama, PTT AVM, Hepsiburada, Shopify) sends this offer's line. legacyDue: the build's own
    // answer (its marks not current). Only a due line is decided here: a line whose marks are current is skipped by the build as
    // before (the background comparator measures those). fieldLevel: the build decides its fields later (Trendyol): untouched.
    // forced: a resend (the nightly or hourly reconcile's correction, a resend from the panel): always the legacy answer, never
    // decided nor accepted, in every build (review of 14 Dec 2026, M1; such builds are no send decision either: Begin).
    public bool LineDue(ChannelOffer offer, string code, OfferDesired desired, bool legacyDue, bool fieldLevel = false, bool forced = false)
    {
        if (observations is null || shadow is null || fieldLevel || forced || !legacyDue) return legacyDue;
        var choice = DecideLine(rows!.GetValueOrDefault(offer.Id), unreadable, offer, code, desired, legacyDue, accepted, Barred(offer, code), activeInFlightJobs);
        Record(offer, choice);
        return choice.Fields.Stock;
    }

    private void Record(ChannelOffer offer, OfferWriteDecision.Choice choice)
    {
        observations!.ModelDecided(offer.Id, choice);
        shadow!.Count(choice);
        if (choice.Cause == OfferWriteDecision.NoCode || choice.Skipped.Stock || choice.Skipped.Price) heldBack.Add(offer.Id);
    }

    // No reason is accepted for an offer whose price is held by the owner or the build (PriceHeldVariantIds), is a first-ever
    // price at this code (the scheduled passes hold it; FullStockReconcileRuns.FirstEverPrice), or was refused by Trendyol.
    // F4: the confirmed price is the model row's (OfferConfirmed), LastSent* only for an offer without one.
    private bool Barred(ChannelOffer offer, string code) =>
        accepted.Count > 0 && (composer?.PriceHeldFor(offer.VariantId) == true
            || OfferConfirmed.Of(rows!.GetValueOrDefault(offer.Id), offer).SaleAt(code) is null
            || refusedPriceVariants.Contains(offer.VariantId));

    // The offer's lanes as the background fold would make them for this build (a moved address or cleared marks forget what was
    // confirmed; the desired values are the build's own, from OfferDesiredValues). Holds are not folded in: the build applies its
    // holds after the decision, the same way for every answer. A send in flight past its window is not given up here (that needs
    // the job's state): the model then waits where legacy sends, a parting that falls back to legacy unless accepted.
    internal static OfferWriteDecision.Choice Decide(OfferWriteState? row, bool unreadable, ChannelOffer offer, string code, OfferDesired desired, OfferWriteDecision.Fields legacy,
        IReadOnlySet<string>? accepted = null, bool barred = false, IReadOnlySet<Guid>? activeInFlightJobs = null)
    {
        if (row is null) return OfferWriteDecision.Choose(legacy, null, null, code, unreadable);
        var (stock, price) = Lanes(row, offer, code, desired, activeInFlightJobs);
        return OfferWriteDecision.Choose(legacy, stock, price, code, accepted: accepted, barred: barred);
    }

    internal static OfferWriteDecision.Choice DecideLine(OfferWriteState? row, bool unreadable, ChannelOffer offer, string code, OfferDesired desired, bool legacyDue,
        IReadOnlySet<string>? accepted = null, bool barred = false, IReadOnlySet<Guid>? activeInFlightJobs = null)
    {
        if (row is null) return OfferWriteDecision.ChooseLine(legacyDue, null, null, code, unreadable);
        var (stock, price) = Lanes(row, offer, code, desired, activeInFlightJobs);
        return OfferWriteDecision.ChooseLine(legacyDue, stock, price, code, accepted: accepted, barred: barred);
    }

    // activeInFlightJobs (when a reason is accepted): a send in flight whose job is over is no longer on its way: like the fold's
    // event 9 it is given up, and a submitted one may have landed or not (UNKNOWN: due), so it never stands for the value.
    internal static (OfferLane Stock, OfferLane Price) Lanes(OfferWriteState row, ChannelOffer offer, string code, OfferDesired desired, IReadOnlySet<Guid>? activeInFlightJobs = null)
    {
        var stock = GiveUpEnded(OfferWriteShadow.StockLane(row), activeInFlightJobs);
        var price = GiveUpEnded(OfferWriteShadow.PriceLane(row), activeInFlightJobs);
        var marksCleared = offer.LastStockProjectionVersion is null && offer.LastPriceHash is null && offer.LastSentCode is null;
        if (row.Code is not null && !string.Equals(row.Code, code, StringComparison.Ordinal)
            || marksCleared && (stock.Confirmed.State != OfferConfirmedStates.None || price.Confirmed.State != OfferConfirmedStates.None))
        {
            stock = OfferWriteStateMachine.Readdressed(stock);
            price = OfferWriteStateMachine.Readdressed(price);
        }
        stock = OfferWriteStateMachine.Desire(stock, desired.StockMode, OfferLaneValue.Stock(desired.Quantity), desired.StockHash);
        price = OfferWriteStateMachine.Desire(price, desired.StockMode == OfferLaneModes.Blocked ? OfferLaneModes.Blocked : OfferLaneModes.Send, desired.PriceValue, desired.PriceHash);
        return (stock, price);
    }

    private static OfferLane GiveUpEnded(OfferLane lane, IReadOnlySet<Guid>? activeJobs) =>
        activeJobs is null || lane.InFlight is not { } inFlight || activeJobs.Contains(inFlight.JobId) ? lane
        : lane with
        {
            InFlight = null,
            OverlapPending = false,
            Confirmed = inFlight.Phase == OfferInFlightPhases.Claimed ? lane.Confirmed : lane.Confirmed with { State = OfferConfirmedStates.Unknown }
        };
}
