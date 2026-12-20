namespace MarketplaceHub.Application;

// Offer write model, phases F2-F4. The send decision of an automatic price/stock build ("does this offer's stock, its price need a
// send") answered from the model (OfferWriteStateMachine.NeedsSend over the offer's lanes); the legacy marks and LastSent*
// (PriceInventorySendPolicy.TrendyolFields, the line builds' mark checks) are only the fallback where the model has no answer.
// F4 (owner, 20 Dec 2026: "Evet, göndermesin", the model is the one decision source):
// - a lane the model holds due is sent, even where legacy would settle it (a confirmation not known is not a confirmation);
// - a lane legacy would send and the model holds idle is left out when the reason is accepted (OfferWriteModel.AcceptByDefault:
//   the value is on its way in a send still out, or, on the PRICE lane only, the marketplace confirmed it to the model itself).
//   Never a reason of doubt, refusal, baseline or hold, never an offer whose price is held or is a first price (barred);
// - no readable model row: the legacy answer for that offer (never a guess); an offer without a marketplace code is never due.
// Every decision is counted (OfferWriteModel.Count: the five-minute "Offer write model decisions" line); a parting is also kept on
// the job with its lanes (PriceInventoryJobPayload.ModelChoices), so the job's SUBMIT rebuilds the same request.
public static class OfferWriteDecision
{
    public const string NoModelRow = "NO_MODEL_ROW";
    public const string ModelUnreadable = "MODEL_UNREADABLE";
    public const string NoCode = "NO_CODE";
    public const string AcceptedPrefix = "ACCEPTED:";
    public const string InFlightCarriesValue = "IN_FLIGHT_CARRIES_VALUE";
    public const string ValueAlreadyConfirmed = "VALUE_ALREADY_CONFIRMED";

    // The reasons an owner may accept (plan of 14 Dec 2026). Anything else in the switch is ignored (with a warning).
    public static readonly IReadOnlySet<string> AcceptableReasons = new HashSet<string>(StringComparer.Ordinal) { InFlightCarriesValue, ValueAlreadyConfirmed };

    public const string StockLane = "STOCK";
    public const string PriceLane = "PRICE";

    // Review of 14 Dec 2026 (M2): a confirmed value is the model's last applied send, not what the marketplace holds today (its own
    // stock changes, such as a cancellation putting a unit back, never reach CONFIRMED; Observed is measured only). On the STOCK lane
    // that would let a send be skipped while the marketplace sells a unit the panel no longer has, so the stock lane accepts
    // IN_FLIGHT_CARRIES_VALUE only; VALUE_ALREADY_CONFIRMED applies to the PRICE lane only.
    public static bool AcceptableFor(string laneName, string reason) =>
        AcceptableReasons.Contains(reason) && (laneName == PriceLane || reason == InFlightCarriesValue);

    public readonly record struct Fields(bool Stock, bool Price);

    // Fields: what the build uses. FromModel: the model's answer was used (equal to legacy, accepted, or the no-code rule).
    // Cause: why not (or NO_CODE, or ACCEPTED:<cause>). Model: the model's own answer when it had one. Skipped: the lanes left out
    // by an accepted reason (legacy would have sent them): never settled, so their marks stay due.
    public sealed record Choice(Fields Fields, bool FromModel, string? Cause, Fields? Model)
    {
        public Fields Skipped { get; init; }
    }

    // The model's answer for an offer's two lanes (the no-code rule is NeedsSend's own).
    public static Fields Model(OfferLane stock, OfferLane price, string? code) =>
        new(OfferWriteStateMachine.NeedsSend(stock, code), OfferWriteStateMachine.NeedsSend(price, code));

    // The accepted reasons of a switch value: the acceptable ones it names (Ignored: the others, for a warning).
    public static (IReadOnlySet<string> Accepted, IReadOnlyList<string> Ignored) ParseAccepted(string? value)
    {
        var named = (value ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.ToUpperInvariant()).Distinct().ToList();
        return (named.Where(AcceptableReasons.Contains).ToHashSet(StringComparer.Ordinal), named.Where(x => !AcceptableReasons.Contains(x)).ToList());
    }

    // stock, price: the offer's lanes with the build's desired values folded in (null: no model row; unreadable: the read failed).
    // A field-level decision (Trendyol: each lane on its own).
    // exhausted (F4c): the lanes whose resends for their doubt are spent (the retry bound); they are not sent for their doubt again.
    // priceBarred: no reason is accepted on the price lane alone (its two records of the confirmed price disagree,
    // OfferWriteModelDecider.PriceRecordsDisagree); the stock lane keeps its own answer.
    public static Choice Choose(Fields legacy, OfferLane? stock, OfferLane? price, string? code, bool unreadable = false, IReadOnlySet<string>? accepted = null, bool barred = false,
        Fields exhausted = default, bool priceBarred = false)
    {
        if (string.IsNullOrWhiteSpace(code)) return new(default, true, NoCode, default(Fields));
        if (stock is null || price is null) return new(legacy, false, unreadable ? ModelUnreadable : NoModelRow, null);
        var model = Model(stock, price, code);
        if (model == legacy) return new(model, true, null, model);
        var stockAccepted = model.Stock != legacy.Stock && Accepts(StockLane, legacy.Stock, model.Stock, stock, code, accepted, barred);
        var priceAccepted = model.Price != legacy.Price && Accepts(PriceLane, legacy.Price, model.Price, price, code, accepted, barred || priceBarred);
        // F4 (owner, 20 Dec 2026: a value whose confirmation is not known is not confirmed, it is sent): a lane the model holds due for
        // its doubt goes even where legacy would settle it (DoubtDue). A value on its way with another value is not sent beside it: the
        // late answer's follow-up sends the panel's value then (PriceStockService.DecideFollowUp; PriceStockSupersededPostgreSqlTests).
        var due = DoubtDue(model, stock, price, code, exhausted);
        var used = new Fields(stockAccepted ? model.Stock : legacy.Stock || due.Stock, priceAccepted ? model.Price : legacy.Price || due.Price);
        var skipped = new Fields(stockAccepted, priceAccepted);
        if (used == model)
        {
            // An accepted lane names the choice (ACCEPTED:...); else the lane the model sent where legacy would not.
            var lead = stockAccepted ? AcceptedPrefix + Cause("STOCK", true, stock, code)
                : priceAccepted ? AcceptedPrefix + Cause("PRICE", true, price, code)
                : model.Stock != legacy.Stock ? Cause("STOCK", legacy.Stock, stock, code) : Cause("PRICE", legacy.Price, price, code);
            return new(used, true, lead, model) { Skipped = skipped };
        }
        var cause = model.Stock != used.Stock ? Cause("STOCK", legacy.Stock, stock, code) : Cause("PRICE", legacy.Price, price, code);
        return new(used, false, cause, model) { Skipped = skipped };
    }

    // A line-level decision (n11, Pazarama, PTT AVM, Hepsiburada, Shopify: a due offer's line goes whole). Fields carry the line
    // answer in both places; the line is idle in the model when neither lane is due.
    public static Choice ChooseLine(bool legacyDue, OfferLane? stock, OfferLane? price, string? code, bool unreadable = false, IReadOnlySet<string>? accepted = null, bool barred = false,
        Fields exhausted = default, bool priceBarred = false)
    {
        var legacy = new Fields(legacyDue, legacyDue);
        if (string.IsNullOrWhiteSpace(code)) return new(default, true, NoCode, default(Fields));
        if (stock is null || price is null) return new(legacy, false, unreadable ? ModelUnreadable : NoModelRow, null);
        var lanes = Model(stock, price, code);
        var modelDue = lanes.Stock || lanes.Price;
        var model = new Fields(modelDue, modelDue);
        if (modelDue == legacyDue) return new(model, true, null, lanes);
        var cause = (legacyDue ? OfferWriteStateMachine.MaySend(stock) : lanes.Stock) ? Cause("STOCK", legacyDue, stock, code) : Cause("PRICE", legacyDue, price, code);
        // F4: the model holds a lane due where legacy would skip the line (a lane in doubt): the line goes.
        if (!legacyDue) return DoubtDue(lanes, stock, price, code, exhausted) is { Stock: false, Price: false } ? new(legacy, false, cause, lanes) : new(model, true, cause, lanes);
        // Legacy sends the line, the model holds both lanes idle: left out only when each lane that could send rests on an
        // accepted reason (a lane that cannot send at all, such as a depot's stock, is idle for both answers).
        var acceptable = legacyDue && LaneAccepted(StockLane, stock, code, accepted, barred) && LaneAccepted(PriceLane, price, code, accepted, barred || priceBarred);
        if (acceptable) return new(model, true, AcceptedPrefix + cause, lanes) { Skipped = legacy };
        return new(legacy, false, cause, lanes);
    }

    private static bool LaneAccepted(string laneName, OfferLane lane, string code, IReadOnlySet<string>? accepted, bool barred) =>
        !OfferWriteStateMachine.MaySend(lane) && (lane.Mode != OfferLaneModes.Send || lane.Desired is null) || Accepts(laneName, true, false, lane, code, accepted, barred);

    private static bool Accepts(string laneName, bool legacyDue, bool modelDue, OfferLane lane, string code, IReadOnlySet<string>? accepted, bool barred) =>
        legacyDue && !modelDue && !barred && accepted is { Count: > 0 } && LaneReason(lane, code) is var reason && AcceptableFor(laneName, reason) && accepted.Contains(reason);

    // Which way the lane parted and the model's reason, e.g. STOCK_MODEL_IDLE:VALUE_ALREADY_CONFIRMED (legacy sends a value the
    // marketplace confirmed to the model) or PRICE_MODEL_DUE:UNTRUSTED_AMBIGUOUS (the model doubts what legacy takes as sent).
    public static string Cause(string laneName, bool legacyDue, OfferLane lane, string code) =>
        $"{laneName}_{(legacyDue ? "MODEL_IDLE" : "MODEL_DUE")}:{LaneReason(lane, code)}";

    // VALUE_ALREADY_CONFIRMED is a value the model itself confirmed (CONFIRMED) or a read verified (OBSERVED); a value the model
    // only took from LastSent* (LEGACY, seeded) is VALUE_EQUALS_LEGACY: legacy's own record, which legacy then judged not sent.
    // F4b: a lane in doubt: nothing on its way, and the answer of its last send not known (UNKNOWN), or met by another send (AMBIGUOUS).
    public static bool InDoubt(OfferLane lane, string code) =>
        LaneReason(lane, code) is var reason && (reason == "UNTRUSTED_" + OfferConfirmedStates.Unknown || reason == "UNTRUSTED_" + OfferConfirmedStates.Ambiguous);

    // The model's due lanes that go beyond legacy: those in doubt only, never one whose resends are spent (exhausted).
    public static Fields DoubtDue(Fields model, OfferLane stock, OfferLane price, string code, Fields exhausted = default) =>
        new(model.Stock && InDoubt(stock, code) && !exhausted.Stock, model.Price && InDoubt(price, code) && !exhausted.Price);

    public static string LaneReason(OfferLane lane, string code) =>
        lane.Mode != OfferLaneModes.Send ? $"MODE_{lane.Mode}"
        : lane.Desired is null ? "NO_DESIRED_VALUE"
        : lane.HoldReason is { } hold ? $"HELD_{hold}"
        : lane.SuppressedThrough is { } through && lane.DesiredVersion <= through ? "BASELINE"
        : lane.RefusedHash is not null && string.Equals(lane.RefusedHash, lane.DesiredHash, StringComparison.Ordinal) ? "REFUSED"
        : lane.InFlight is { } inFlight ? inFlight.Value == lane.Desired || inFlight.Version == lane.DesiredVersion ? InFlightCarriesValue : "IN_FLIGHT_OTHER_VALUE"
        : !OfferConfirmedStates.Trusted(lane.Confirmed.State) ? $"UNTRUSTED_{lane.Confirmed.State}"
        : !string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal) ? "CODE_DIFFERS"
        : lane.Confirmed.Value != lane.Desired ? "VALUE_DIFFERS"
        : lane.Confirmed.State == OfferConfirmedStates.Legacy ? "VALUE_EQUALS_LEGACY"
        : ValueAlreadyConfirmed;
}
