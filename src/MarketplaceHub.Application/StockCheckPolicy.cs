namespace MarketplaceHub.Application;

// The stock difference control (Stok Farkı Kontrolü, phase A, 30 Nov 2026): the panel reads what stock every marketplace
// holds per listing (STOCK_CHECK, a read-only catalog pass) and compares it with what the panel would send now. Until then
// the panel only sent when its own stock moved, so a marketplace kept any stock it held when the automatic writes were
// switched on (baseline) or that was entered on its own seller panel, and nothing noticed. This policy decides, for one
// connection and variant, whether the two numbers may be compared at all and what the comparison says. It never sends and
// never writes stock: correcting a difference is a later phase and the owner's choice.
public static class StockCheckPolicy
{
    public const string ResourceType = "STOCK_CHECK";
    // The run's position (page cursor, start, counts) beside the telemetry cursor of the same flow.
    public const string StateCursorResource = "STOCK_CHECK_STATE";
    // The observation row of the stock check: the listing's own total, kept apart from the Shopify import's location rows.
    public const string ListingLocation = "__listing__";
    // Every four hours: a difference is confirmed by the second read, so at most about eight hours after it appears.
    public const int DefaultIntervalSeconds = 14_400;
    // Spreads the connections over the interval (a stable offset per connection), like the reference reads' slots.
    public const int DefaultJitterSeconds = 3_600;
    // A marketplace clock and ours may differ a little; an order or cancellation this close before the read is treated as
    // having come after it.
    public static readonly TimeSpan OrderActivityMargin = TimeSpan.FromMinutes(2);
    // The scan waits this long at most for an order read that started after its last page before it compares; rows
    // still not covered are held (ORDER_READ_PENDING) instead of compared.
    public static readonly TimeSpan OrderReadMaxWait = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan OrderReadRecheck = TimeSpan.FromSeconds(30);
    // A confirmed difference needs this many reads in a row showing it in the same direction.
    public const int ConfirmingReads = 2;

    public static bool Supports(string? platformCode) => platformCode is "TRENDYOL" or "HEPSIBURADA" or "SHOPIFY" or "N11" or "PAZARAMA" or "PTTAVM";

    public static StockCheckOutcome Compare(StockCheckInput input, StockCheckPrevious? previous)
    {
        var observed = input.ObservedAt.ToUniversalTime();
        var sameRead = previous?.ObservedAt is { } before && before.ToUniversalTime() == observed;
        decimal? difference = input.MarketplaceQuantity is { } remote && input.PanelQuantity is { } panel ? remote - panel : null;

        // 1. Not comparable: nothing to compare, or the stock is not the seller's to send.
        if (input.NotComparableReason is { } notComparable)
            return new(StockCheckStates.NotComparable, null, notComparable, null, null, 0);
        if (input.MarketplaceQuantity is null) return new(StockCheckStates.NotComparable, null, StockCheckReasons.NoStockInAnswer, null, null, 0);
        if (input.PanelQuantity is null) return new(StockCheckStates.NotComparable, null, StockCheckReasons.NoInventory, null, null, 0);

        // 2. Held: the two numbers are not of the same moment. The run of reads so far is kept as it was (neither broken
        // nor advanced), so a hold never makes a difference look confirmed.
        var hold = HoldReason(input, observed);
        if (hold is not null)
            return new(StockCheckStates.Held, previous?.Direction, hold, difference, previous?.DifferentSince, previous?.ConsecutiveDifferentReads ?? 0);

        // 3. Compared.
        if (difference == 0) return new(StockCheckStates.Match, null, null, 0, null, 0);
        var direction = input.PassiveListing ? StockCheckDirections.Passive : difference > 0 ? StockCheckDirections.MarketplaceHigher : StockCheckDirections.MarketplaceLower;
        var continues = previous is { ConsecutiveDifferentReads: > 0 } && previous.Direction == direction;
        // The same observation compared again (a retried slice) is still one read.
        var reads = continues ? (sameRead ? previous!.ConsecutiveDifferentReads : previous!.ConsecutiveDifferentReads + 1) : 1;
        var since = continues ? previous!.DifferentSince ?? observed : observed;
        return new(reads >= ConfirmingReads ? StockCheckStates.Different : StockCheckStates.Pending, direction, null, difference, since, reads);
    }

    // The holds, in the order they are named on the screen.
    internal static string? HoldReason(StockCheckInput input, DateTimeOffset observed)
    {
        // A price/stock job of the connection is queued, running or retrying: what it sends lands after the read.
        if (input.SendInFlight) return StockCheckReasons.SendInFlight;
        // A send was applied after the read: the read shows the marketplace before it.
        if (input.LastSentAt is { } sent && sent.ToUniversalTime() > observed) return StockCheckReasons.SentAfterRead;
        // The automatic writes are on and the panel's stock moved since the offer's last send: the send is on its way.
        if (input.SendPending) return StockCheckReasons.SendPending;
        // An order or cancellation of this variant on this marketplace at or after the read: the marketplace counted it
        // before or after the read and the panel may not have read it yet; either way the two numbers differ by it.
        if (input.LastOrderActivityAt is { } activity && activity.ToUniversalTime() >= observed - OrderActivityMargin) return StockCheckReasons.OrderAfterRead;
        // No order read of this connection started after the read and finished: an order placed before the read is
        // already off the marketplace's stock but maybe not yet off the panel's.
        if (input.ReadsOrders && !OrdersReadAfter(observed, input.OrderReadAttemptAt, input.OrderReadSuccessAt)) return StockCheckReasons.OrderReadPending;
        return null;
    }

    // The same rule the stock send waits by (OrderFreshnessGatePolicy.OrdersReadAfter).
    public static bool OrdersReadAfter(DateTimeOffset observedAt, DateTimeOffset? lastAttemptAt, DateTimeOffset? lastSuccessAt) =>
        OrderFreshnessGatePolicy.OrdersReadAfter(observedAt, lastAttemptAt, lastSuccessAt);

    // Due like any interval read: once the interval and the connection's stable offset have passed since the last run.
    public static bool IsDue(DateTimeOffset? lastQueuedAt, int intervalSeconds, int jitterSeconds, DateTimeOffset now) =>
        lastQueuedAt is not { } last || last.AddSeconds(Math.Max(intervalSeconds, 600) + Math.Max(0, jitterSeconds)) <= now;

    public static string StateLabel(string? state) => state switch
    {
        StockCheckStates.Match => "Eşit",
        StockCheckStates.Pending => "Doğrulanıyor",
        StockCheckStates.Different => "Farklı",
        StockCheckStates.Held => "Bekletiliyor",
        StockCheckStates.NotComparable => "Karşılaştırılamıyor",
        _ => "Bilinmiyor"
    };

    public static string DirectionLabel(string? direction) => direction switch
    {
        StockCheckDirections.MarketplaceHigher => "Pazaryeri Fazla",
        StockCheckDirections.MarketplaceLower => "Pazaryeri Az",
        StockCheckDirections.Passive => "Pasif İlan",
        _ => ""
    };

    public static string ReasonLabel(string? reason) => reason switch
    {
        StockCheckReasons.SendInFlight => "Fiyat-stok gönderimi sürüyor",
        StockCheckReasons.SentAfterRead => "Okumadan sonra gönderim yapıldı",
        StockCheckReasons.SendPending => "Panel stoğu değişti, gönderim bekliyor",
        StockCheckReasons.OrderAfterRead => "Okuma sırasında sipariş veya iptal geldi",
        StockCheckReasons.OrderReadPending => "Sipariş okuması bekleniyor",
        StockCheckReasons.NoStockInAnswer => "Pazaryeri yanıtında stok yok",
        StockCheckReasons.NoInventory => "Panelde stok kaydı yok",
        StockCheckReasons.NoActiveOffer => "Bu pazaryerinde aktif teklif yok",
        StockCheckReasons.MarketplaceFulfilled => "Stok pazaryeri deposunda",
        StockCheckReasons.MultiLocation => "Pazaryerinde birden çok stok konumu var",
        StockCheckReasons.AwaitingCompare => "Okundu, karşılaştırma bekleniyor",
        _ => ""
    };
}

public static class StockCheckStates
{
    public const string Match = "MATCH";
    public const string Pending = "PENDING";
    public const string Different = "DIFFERENT";
    public const string Held = "HELD";
    public const string NotComparable = "NOT_COMPARABLE";
}

public static class StockCheckDirections
{
    // The marketplace shows more than the panel would send: it can sell what is not there (oversell risk).
    public const string MarketplaceHigher = "MARKETPLACE_HIGHER";
    // The marketplace shows less: sales are lost.
    public const string MarketplaceLower = "MARKETPLACE_LOWER";
    // The listing is closed for a reason other than its stock (ListingSaleState.ClosedBeyondStock): it sells nothing now.
    public const string Passive = "PASSIVE";
}

public static class StockCheckReasons
{
    public const string SendInFlight = "SEND_IN_FLIGHT";
    public const string SentAfterRead = "SENT_AFTER_READ";
    public const string SendPending = "SEND_PENDING";
    public const string OrderAfterRead = "ORDER_AFTER_READ";
    public const string OrderReadPending = "ORDER_READ_PENDING";
    public const string NoStockInAnswer = "NO_STOCK_IN_ANSWER";
    public const string NoInventory = "NO_INVENTORY";
    public const string NoActiveOffer = "NO_ACTIVE_OFFER";
    public const string MarketplaceFulfilled = "MARKETPLACE_FULFILLED";
    public const string MultiLocation = "MULTI_LOCATION";
    // A listing read for the first time whose comparison (the end of the run) has not been made yet.
    public const string AwaitingCompare = "AWAITING_COMPARE";
}

// What one comparison works from. PanelQuantity is the quantity the stock send would put on the marketplace now
// (StockCheckExpectation: available less safety stock, never below 0, the platform's cap); null without a stock row or
// an active offer. LastOrderActivityAt is the latest order or cancellation time of this variant on this connection.
public sealed record StockCheckInput(
    decimal? MarketplaceQuantity,
    DateTimeOffset ObservedAt,
    decimal? PanelQuantity,
    string? NotComparableReason = null,
    bool SendInFlight = false,
    DateTimeOffset? LastSentAt = null,
    bool SendPending = false,
    DateTimeOffset? LastOrderActivityAt = null,
    bool ReadsOrders = false,
    DateTimeOffset? OrderReadAttemptAt = null,
    DateTimeOffset? OrderReadSuccessAt = null,
    bool PassiveListing = false);

public sealed record StockCheckPrevious(string? State, string? Direction, int ConsecutiveDifferentReads, DateTimeOffset? DifferentSince, DateTimeOffset? ObservedAt);

public sealed record StockCheckOutcome(string State, string? Direction, string? Reason, decimal? Difference, DateTimeOffset? DifferentSince, int ConsecutiveDifferentReads);

// The position of a connection's stock check, kept as JSON in its STOCK_CHECK_STATE cursor. An unreadable cursor starts afresh.
public sealed record StockCheckState(
    Guid? RunJobId = null,
    DateTimeOffset? StartedAt = null,
    string? Next = null,
    int Pages = 0,
    int Received = 0,
    int Matched = 0,
    int Unmatched = 0,
    // The last page's read time; the comparison waits for an order read that started after it.
    DateTimeOffset? LastPageAt = null,
    bool PagesDone = false,
    int CompletedRuns = 0,
    DateTimeOffset? LastCompletedAt = null)
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static StockCheckState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return System.Text.Json.JsonSerializer.Deserialize<StockCheckState>(json, Options) ?? new(); }
        catch (System.Text.Json.JsonException) { return new(); }
    }

    public string ToJson() => System.Text.Json.JsonSerializer.Serialize(this, Options);

    public StockCheckState Begin(Guid jobId, DateTimeOffset now) => this with { RunJobId = jobId, StartedAt = now.ToUniversalTime(), Next = null, Pages = 0, Received = 0, Matched = 0, Unmatched = 0, LastPageAt = null, PagesDone = false };

    public StockCheckState Complete(DateTimeOffset now) => this with { RunJobId = null, Next = null, PagesDone = false, CompletedRuns = CompletedRuns + 1, LastCompletedAt = now.ToUniversalTime() };
}
