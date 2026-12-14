namespace MarketplaceHub.Application;

// Offer write model, phase F2, first slice (owner's approval of 13 Dec 2026, Trendyol first). The send decision of an automatic
// price/stock build ("does this offer's stock, its price need a send") answered from the model (OfferWriteStateMachine.NeedsSend
// over the offer's lanes) instead of the legacy marks and LastSent* columns (PriceInventorySendPolicy.TrendyolFields).
// The rule of the slice: the model decides only where its answer is the legacy one. Where the two part, or the model has no row
// it can read, the legacy answer is the one used for that offer (never a guess) and the parting is recorded with its cause. The
// one documented exception is an offer without a marketplace code: never due (NeedsSend), whatever the legacy answer says.
// So the values sent and the fields carried stay byte for byte the legacy ones; what F2's next steps change is which causes of
// parting are accepted as the model's (each one an owner decision with its live count), not this function.
public static class OfferWriteDecision
{
    public const string NoModelRow = "NO_MODEL_ROW";
    public const string ModelUnreadable = "MODEL_UNREADABLE";
    public const string NoCode = "NO_CODE";

    public readonly record struct Fields(bool Stock, bool Price);

    // Fields: what the build uses. FromModel: the model's answer was used (equal to legacy, or the no-code rule). Cause: why not,
    // or NO_CODE. Model: the model's own answer when it had one.
    public sealed record Choice(Fields Fields, bool FromModel, string? Cause, Fields? Model);

    // The model's answer for an offer's two lanes (the no-code rule is NeedsSend's own).
    public static Fields Model(OfferLane stock, OfferLane price, string? code) =>
        new(OfferWriteStateMachine.NeedsSend(stock, code), OfferWriteStateMachine.NeedsSend(price, code));

    // stock, price: the offer's lanes with the build's desired values folded in (null: no model row; unreadable: the read failed).
    public static Choice Choose(Fields legacy, OfferLane? stock, OfferLane? price, string? code, bool unreadable = false)
    {
        if (string.IsNullOrWhiteSpace(code)) return new(default, true, NoCode, default(Fields));
        if (stock is null || price is null) return new(legacy, false, unreadable ? ModelUnreadable : NoModelRow, null);
        var model = Model(stock, price, code);
        if (model == legacy) return new(model, true, null, model);
        var cause = model.Stock != legacy.Stock ? Cause("STOCK", legacy.Stock, stock, code) : Cause("PRICE", legacy.Price, price, code);
        return new(legacy, false, cause, model);
    }

    // Which way the lane parted and the model's reason, e.g. STOCK_MODEL_IDLE:VALUE_ALREADY_CONFIRMED (legacy sends a value the
    // marketplace already confirmed) or PRICE_MODEL_DUE:UNTRUSTED_AMBIGUOUS (the model doubts what legacy takes as sent).
    public static string Cause(string laneName, bool legacyDue, OfferLane lane, string code) =>
        $"{laneName}_{(legacyDue ? "MODEL_IDLE" : "MODEL_DUE")}:{LaneReason(lane, code)}";

    public static string LaneReason(OfferLane lane, string code) =>
        lane.Mode != OfferLaneModes.Send ? $"MODE_{lane.Mode}"
        : lane.Desired is null ? "NO_DESIRED_VALUE"
        : lane.SuppressedThrough is { } through && lane.DesiredVersion <= through ? "BASELINE"
        : lane.RefusedHash is not null && string.Equals(lane.RefusedHash, lane.DesiredHash, StringComparison.Ordinal) ? "REFUSED"
        : lane.InFlight is { } inFlight ? inFlight.Value == lane.Desired || inFlight.Version == lane.DesiredVersion ? "IN_FLIGHT_CARRIES_VALUE" : "IN_FLIGHT_OTHER_VALUE"
        : !OfferConfirmedStates.Trusted(lane.Confirmed.State) ? $"UNTRUSTED_{lane.Confirmed.State}"
        : !string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal) ? "CODE_DIFFERS"
        : lane.Confirmed.Value == lane.Desired ? "VALUE_ALREADY_CONFIRMED"
        : "VALUE_DIFFERS";
}
