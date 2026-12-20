using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phases F2-F4: the send decision of one automatic price/stock build. Legacy (the switch off for the platform, a
// send from the panel, a resend, the shadow or mirror off) is exactly the old call: nothing read, nothing recorded. Deciding from
// the model (OfferWriteModel.DecidesFromModel), each offer's lanes are read once per build, the build's desired values folded in,
// and OfferWriteDecision answers (F4: the model's due lanes go, a lane left out where the reason is accepted, legacy where the model
// has no row, never a send for an offer without a code). What the build does with the answer afterwards (the price riding along, a
// refused price, held and first prices, settling) is the same shared code for every answer.
// - Trendyol decides each field (TrendyolFields); the other builds decide a line as a whole (LineDue).
// - An offer the no-code rule or an accepted reason left out is never settled (HoldsBack): its marks stay due.
// - Review of 20 Dec 2026: every choice that differs from legacy is handed to the composer (PriceInventoryComposer.modelChoices) and
//   travels on the job (PriceInventoryJobPayload.ModelChoices); the SUBMIT rebuild replays exactly those (Replay), so the request it
//   checks is the one queued and never turns SUPERSEDED for a decision alone.
// - A lane in doubt (its send ended UNKNOWN or AMBIGUOUS, nothing on its way) is decided even where the marks say "sent", so the
//   value goes again (the owner's rule: a confirmation not known is not one), at most MaxUncertainRetries resends of the same value.
// One send of an offer as the send log keeps it: when, the stock and sale price it carried (null: left out) and why (its trigger).
// DoubtStock/DoubtPrice (F4c): the send carried the lane only because the model sent it for its doubt (its job's ModelChoices say so).
internal sealed record OfferSendTrace(DateTimeOffset At, decimal? Quantity, decimal? SalePrice, string? Trigger = null, bool DoubtStock = false, bool DoubtPrice = false);

internal sealed class OfferWriteModelDecider
{
    public static readonly OfferWriteModelDecider Legacy = new(null, null, null, false, new HashSet<string>(), null, new HashSet<Guid>());

    // A lane in doubt whose very value was sent again this many times for its doubt (in the last day, after the send that first carried
    // it) is not sent again: it waits for the nightly read, which reads the marketplace's value and sends a real difference (review of
    // 20 Dec 2026: no send every 15 minutes for an answer never given). Only resends of the same value count: ordinary sends of a value
    // that changes during the day never do, and a new value starts the count again. An applied send that left the lane AMBIGUOUS
    // (an older send never reported back, OverlapPending) counts like an UNKNOWN one: the lane is still in doubt after it.
    internal const int MaxUncertainRetries = 3;
    internal static readonly TimeSpan UncertainRetryWindow = TimeSpan.FromDays(1);

    private readonly IReadOnlyDictionary<Guid, OfferWriteState>? rows;
    private readonly OfferWriteObservations? observations;
    private readonly OfferWriteModel? shadow;
    private readonly bool unreadable;
    private readonly IReadOnlySet<string> accepted;
    private readonly PriceInventoryComposer? composer;
    private readonly IReadOnlySet<Guid> refusedPriceVariants;
    // The jobs of the model rows' sends in flight that are still queued, running or retrying (null: not looked up, no reason
    // accepted). A send in flight whose job is over is not "on its way": it may have landed or not (UNKNOWN, due).
    private IReadOnlySet<Guid>? activeInFlightJobs;
    // The offers whose marks may be current yet whose lane is in doubt, within the retry bound: decided like a due offer.
    private IReadOnlySet<Guid> uncertain = new HashSet<Guid>();
    // The lanes whose resends for their doubt are spent, per offer (F4c): never sent for their doubt again in this build.
    private IReadOnlyDictionary<Guid, OfferWriteDecision.Fields> exhausted = new Dictionary<Guid, OfferWriteDecision.Fields>();
    // A SUBMIT rebuild's replay of the job's own choices (null: not a replay).
    private IReadOnlyDictionary<Guid, OfferModelChoice>? replay;
    private readonly HashSet<Guid> heldBack = [];

    private OfferWriteModelDecider(IReadOnlyDictionary<Guid, OfferWriteState>? rows, OfferWriteObservations? observations, OfferWriteModel? shadow, bool unreadable,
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

    // A test's decider that decides from the given rows (no database); uncertainOffers: the offers in doubt within the retry bound.
    internal static OfferWriteModelDecider ForTest(IReadOnlyDictionary<Guid, OfferWriteState> rows, IReadOnlySet<string> accepted, IReadOnlySet<Guid>? activeJobs = null,
        IReadOnlySet<Guid>? uncertainOffers = null, PriceInventoryComposer? composer = null) =>
        new(rows, new OfferWriteObservations(), new OfferWriteModel(true, null), false, accepted, composer, new HashSet<Guid>())
        {
            activeInFlightJobs = activeJobs,
            uncertain = uncertainOffers ?? new HashSet<Guid>()
        };

    // A SUBMIT rebuild's decider: the job's recorded choices, legacy for every other offer (it reads no model row).
    internal static OfferWriteModelDecider Replay(IReadOnlyDictionary<Guid, OfferModelChoice> choices) =>
        new(null, null, null, false, new HashSet<string>(), null, new HashSet<Guid>()) { replay = choices };

    public bool HoldsBack(Guid offerId) => heldBack.Contains(offerId);

    // offers: the build's rows. marksCurrent: the build's own shortcut for its platform (null: the build checks its marks itself).
    // Every offer of the build is read (F4: an offer whose marks are current may still hold a lane in doubt).
    public static async Task<OfferWriteModelDecider> ForBuildAsync<TInventory>(AppDbContext db, OfferWriteObservations? observations, Guid tenantId, Guid connectionId, string platformCode,
        IEnumerable<(ChannelOffer Offer, TInventory Inventory)> offers, Func<ChannelOffer, InventoryItem, bool>? marksCurrent, PriceInventoryComposer composer, CancellationToken cancellationToken)
    {
        if (composer.ReplayChoices is { } replayed) return Replay(replayed);
        var shadow = OfferWriteModel.Current;
        if (observations is not { CurrentIsDecision: true } || !shadow.DecidesFromModel(platformCode)) return Legacy;
        var ids = offers.Where(row => row.Inventory is InventoryItem).Select(row => row.Offer.Id).Distinct().ToArray();
        var read = await shadow.ReadDecisionRowsAsync(db, tenantId, ids, cancellationToken);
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
        var inDoubt = rowsRead.Values.Where(InDoubt).ToArray();
        // The bound is read on the shadow's own connection and timeout; a read that fails leaves the doubt unasked (legacy's answer).
        var traces = inDoubt.Length == 0 ? null
            : await shadow.ReadSendTracesAsync(db, tenantId, connectionId, [.. inDoubt.Select(row => row.OfferId)], composer.Clock.GetUtcNow() - UncertainRetryWindow, cancellationToken);
        var spent = traces is null ? new Dictionary<Guid, OfferWriteDecision.Fields>()
            : inDoubt.ToDictionary(row => row.OfferId, row => DoubtResendsSpent(row, traces.GetValueOrDefault(row.OfferId) ?? []));
        // An offer is asked for its doubt while one of its lanes in doubt still has resends left.
        var uncertain = inDoubt.Where(row => spent.TryGetValue(row.OfferId, out var lanes) && StillInDoubt(row, lanes)).Select(row => row.OfferId).ToHashSet();
        return new(rowsRead, observations, shadow, read is null, accepted, composer, refused) { activeInFlightJobs = active, uncertain = uncertain, exhausted = spent };
    }

    // A lane whose last send ended without a known answer (UNKNOWN) or met another send (AMBIGUOUS), with nothing on its way.
    internal static bool InDoubt(OfferWriteState row) =>
        row.StockMode == OfferLaneModes.Send && row.StockInFlightJobId is null && row.StockConfirmedState is OfferConfirmedStates.Unknown or OfferConfirmedStates.Ambiguous
        || row.StockMode != OfferLaneModes.Blocked && row.PriceInFlightJobId is null && row.PriceConfirmedState is OfferConfirmedStates.Unknown or OfferConfirmedStates.Ambiguous;

    // Per lane in doubt, whether its resends are spent: the sends (newest first) that carried the lane's desired value only for its doubt
    // (DoubtStock/DoubtPrice, from the sending job's ModelChoices), counted back until a send that carried another value of that lane.
    // An ordinary send of the same value (the stock riding along a price change, a send legacy made) is passed over: the count starts
    // after the value fell into doubt. A send that left the lane out and a send the owner started are passed over too. A lane not in
    // doubt is never spent.
    private static readonly HashSet<string> OwnerTriggers = new(StringComparer.Ordinal) { PriceStockSendTriggers.PanelSend, PriceStockSendTriggers.Resend, PriceStockSendTriggers.FullReconcile };

    internal static OfferWriteDecision.Fields DoubtResendsSpent(OfferWriteState row, IReadOnlyList<OfferSendTrace> sends)
    {
        bool Spent(Func<OfferSendTrace, decimal?> carried, Func<OfferSendTrace, bool> forDoubt, decimal? desired)
        {
            if (desired is not { } value) return false;
            var resends = 0;
            foreach (var send in sends)
            {
                if (send.Trigger is { } trigger && OwnerTriggers.Contains(trigger) || carried(send) is not { } sent) continue;
                if (sent != value) break;
                if (forDoubt(send)) resends++;
            }
            return resends >= MaxUncertainRetries;
        }
        var (stockInDoubt, priceInDoubt) = LanesInDoubt(row);
        return new(stockInDoubt && Spent(send => send.Quantity, send => send.DoubtStock, row.StockDesired),
            priceInDoubt && Spent(send => send.SalePrice, send => send.DoubtPrice, row.PriceDesiredSale));
    }

    private static (bool Stock, bool Price) LanesInDoubt(OfferWriteState row) =>
        (row.StockMode == OfferLaneModes.Send && row.StockInFlightJobId is null && row.StockConfirmedState is OfferConfirmedStates.Unknown or OfferConfirmedStates.Ambiguous,
         row.StockMode != OfferLaneModes.Blocked && row.PriceInFlightJobId is null && row.PriceConfirmedState is OfferConfirmedStates.Unknown or OfferConfirmedStates.Ambiguous);

    // Whether a lane of the row is in doubt with resends left.
    internal static bool StillInDoubt(OfferWriteState row, OfferWriteDecision.Fields spent)
    {
        var (stock, price) = LanesInDoubt(row);
        return stock && !spent.Stock || price && !spent.Price;
    }

    // The standard build's shortcut (Trendyol, Hepsiburada, Shopify): both marks current, no line and nothing decided.
    internal static bool MarksCurrent(ChannelOffer offer, InventoryItem inventory) =>
        offer.LastPriceHash == PriceInventoryComposer.StandardPriceHash(offer) && offer.LastStockProjectionVersion == inventory.ProjectionVersion;

    // The price the marketplace confirmed for the offer at this code: the model row's (OfferConfirmed), LastSent* without one.
    public OfferConfirmed Confirmed(ChannelOffer offer) => OfferConfirmed.Of(rows?.GetValueOrDefault(offer.Id), offer);
    public decimal? ConfirmedSaleAt(ChannelOffer offer, string code) => Confirmed(offer).SaleAt(code);

    // The fields a Trendyol line sends (the legacy rule: PriceInventorySendPolicy.TrendyolFields), decided as above.
    public PriceInventorySendPolicy.SentFields TrendyolFields(ChannelOffer offer, string code, OfferDesired desired, string priceHash, long projectionVersion)
    {
        var legacy = PriceInventorySendPolicy.TrendyolFields(offer, code, desired.Quantity, desired.SalePrice, desired.ListPrice, priceHash, projectionVersion);
        if (replay is not null) return Replayed(offer.Id) is { } kept ? new(kept.Stock, kept.Price) : legacy;
        if (observations is null || shadow is null) return legacy;
        // A price not in force never goes whatever the marks say (the build: price = priceKnown && …), and the model has no desired
        // price then: the legacy price field is compared as the build uses it, so that alone is no parting.
        var legacyFields = new OfferWriteDecision.Fields(legacy.Quantity, legacy.Price && desired.PriceKnown);
        var choice = Decide(rows!.GetValueOrDefault(offer.Id), unreadable, offer, code, desired, legacyFields, accepted, Barred(offer, code), activeInFlightJobs, exhausted.GetValueOrDefault(offer.Id),
            PriceRecordsDisagree(offer, code));
        Record(offer, choice, legacyFields);
        return new(choice.Fields.Stock, choice.Fields.Price);
    }

    // Whether a line build (n11, Pazarama, PTT AVM, Hepsiburada, Shopify) sends this offer's line. legacyDue: the build's own
    // answer (its marks not current). A due line is decided here, and so is a line whose marks are current but whose lane is in
    // doubt (F4, within the retry bound); any other line whose marks are current is skipped by the build as before.
    // fieldLevel: the build decides its fields later (Trendyol): only whether to go on to them (a lane in doubt does).
    // forced: a resend (the nightly or hourly reconcile's correction, a resend from the panel): always the legacy answer, never
    // decided nor accepted, in every build (review of 14 Dec 2026, M1; such builds are no send decision either: Begin).
    public bool LineDue(ChannelOffer offer, string code, OfferDesired desired, bool legacyDue, bool fieldLevel = false, bool forced = false)
    {
        if (forced) return legacyDue;
        if (replay is not null) return Replayed(offer.Id) is { } kept ? fieldLevel || kept.Stock : legacyDue;
        if (observations is null || shadow is null) return legacyDue;
        if (fieldLevel) return legacyDue || uncertain.Contains(offer.Id);
        if (!legacyDue && !uncertain.Contains(offer.Id)) return false;
        var choice = DecideLine(rows!.GetValueOrDefault(offer.Id), unreadable, offer, code, desired, legacyDue, accepted, Barred(offer, code), activeInFlightJobs, exhausted.GetValueOrDefault(offer.Id),
            PriceRecordsDisagree(offer, code));
        Record(offer, choice, new(legacyDue, legacyDue));
        return choice.Fields.Stock;
    }

    // The job's recorded choice of an offer (a lane it left out is never settled, as when it was decided).
    private OfferModelChoice? Replayed(Guid offerId)
    {
        if (!replay!.TryGetValue(offerId, out var kept)) return null;
        if (kept.SkippedStock || kept.SkippedPrice) heldBack.Add(offerId);
        return kept;
    }

    private void Record(ChannelOffer offer, OfferWriteDecision.Choice choice, OfferWriteDecision.Fields legacy)
    {
        observations!.ModelDecided(offer.Id, choice);
        shadow!.Count(choice);
        var noCode = choice.Cause == OfferWriteDecision.NoCode;
        if (noCode || choice.Skipped.Stock || choice.Skipped.Price) heldBack.Add(offer.Id);
        if (composer is not null && (noCode || choice.Fields != legacy || choice.Skipped != default))
            composer.modelChoices[offer.Id] = new(offer.Id, choice.Fields.Stock, choice.Fields.Price, choice.Skipped.Stock || noCode, choice.Skipped.Price || noCode,
                DoubtStock: choice.Fields.Stock && !legacy.Stock, DoubtPrice: choice.Fields.Price && !legacy.Price);
    }

    // No reason is accepted for an offer whose price is held by the owner or the build (PriceHeldVariantIds), is a first-ever
    // price at this code by either record (the model row's confirmed price, or LastSent*, which decision B's baseline clears even
    // where the model's baseline write was missed: review of 20 Dec 2026), or was refused by Trendyol.
    private bool Barred(ChannelOffer offer, string code) =>
        accepted.Count > 0 && (composer?.PriceHeldFor(offer.VariantId) == true
            || FullStockReconcileRuns.FirstEverPrice(offer.LastSentCode, offer.LastSentSalePrice, code) || ConfirmedSaleAt(offer, code) is null
            || refusedPriceVariants.Contains(offer.VariantId));

    // ARC-001 exit review (20 Dec 2026): no reason is accepted on the price lane while the two records of the price confirmed at this
    // code disagree: LastSent* holds a price at this code other than the model row's (sale, or list). "Fiyat ve Stokları Güncelle"
    // writes the price it read from the marketplace into LastSent* at the offer's code and never tells the model
    // (CatalogImportService.UpsertCatalogOfferAndInventory): the model's confirmed 120 then stands beside a marketplace showing 99,
    // and a panel price set back to 120 would be left out as VALUE_ALREADY_CONFIRMED while legacy sends it. A confirmation the
    // other record contradicts is not known (the owner's rule): the price lane takes legacy's answer, as PTT AVM's build takes a
    // price as confirmed only by both records. The stock lane keeps its own answer.
    private bool PriceRecordsDisagree(ChannelOffer offer, string code) =>
        accepted.Count > 0 && rows?.GetValueOrDefault(offer.Id) is { } row
        && FullStockReconcileRuns.ConfirmedPrice(offer.LastSentCode, offer.LastSentSalePrice, code) is { } sale
        && (OfferConfirmed.Model(row).SaleAt(code) != sale || OfferConfirmed.Model(row).ListAt(code) != (offer.LastSentListPrice ?? sale));

    // The offer's lanes as the background fold would make them for this build (a moved address or cleared marks forget what was
    // confirmed; the desired values are the build's own, from OfferDesiredValues). Holds are not folded in: the build applies its
    // holds after the decision, the same way for every answer. A send in flight past its window is not given up here (that needs
    // the job's state): the model then waits where legacy sends, a parting that falls back to legacy unless accepted.
    internal static OfferWriteDecision.Choice Decide(OfferWriteState? row, bool unreadable, ChannelOffer offer, string code, OfferDesired desired, OfferWriteDecision.Fields legacy,
        IReadOnlySet<string>? accepted = null, bool barred = false, IReadOnlySet<Guid>? activeInFlightJobs = null, OfferWriteDecision.Fields exhausted = default, bool priceBarred = false)
    {
        if (row is null) return OfferWriteDecision.Choose(legacy, null, null, code, unreadable);
        var (stock, price) = Lanes(row, offer, code, desired, activeInFlightJobs);
        return OfferWriteDecision.Choose(legacy, stock, price, code, accepted: accepted, barred: barred, exhausted: exhausted, priceBarred: priceBarred);
    }

    internal static OfferWriteDecision.Choice DecideLine(OfferWriteState? row, bool unreadable, ChannelOffer offer, string code, OfferDesired desired, bool legacyDue,
        IReadOnlySet<string>? accepted = null, bool barred = false, IReadOnlySet<Guid>? activeInFlightJobs = null, OfferWriteDecision.Fields exhausted = default, bool priceBarred = false)
    {
        if (row is null) return OfferWriteDecision.ChooseLine(legacyDue, null, null, code, unreadable);
        var (stock, price) = Lanes(row, offer, code, desired, activeInFlightJobs);
        return OfferWriteDecision.ChooseLine(legacyDue, stock, price, code, accepted: accepted, barred: barred, exhausted: exhausted, priceBarred: priceBarred);
    }

    // activeInFlightJobs (when a reason is accepted): a send in flight whose job is over is no longer on its way: like the fold's
    // event 9 it is given up, and a submitted one may have landed or not (UNKNOWN: due), so it never stands for the value.
    internal static (OfferLane Stock, OfferLane Price) Lanes(OfferWriteState row, ChannelOffer offer, string code, OfferDesired desired, IReadOnlySet<Guid>? activeInFlightJobs = null)
    {
        var stock = GiveUpEnded(OfferWriteModel.StockLane(row), activeInFlightJobs);
        var price = GiveUpEnded(OfferWriteModel.PriceLane(row), activeInFlightJobs);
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
