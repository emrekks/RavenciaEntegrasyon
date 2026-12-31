namespace MarketplaceHub.Application;

// PlatformConnection.OpeningState: a connection that opens by itself with its next passed test (owner, 31 Dec 2026: typing the keys is the
// whole job, the test and the opening are the panel's). One its owner switched off or hid never opens by itself.
public static class ConnectionOpeningStates
{
    // Connected and never opened. Until its first passed test its store number may still be corrected; its first opening switches its writes on.
    public const string New = "NEW";
    // It was open before; its new keys wait for a passed test.
    public const string Waiting = "WAITING";
}

// PlatformConnection.FirstSendState. A store connected from 31 Dec 2026 on sends price and stock by itself (owner: "onlarda açık gelsin"),
// but not before its orders and products have been read once, and its owner sees beforehand what the first send changes. Until then the two
// automatic write rows (PRICE_WRITE, STOCK_WRITE) stay off, so every gate that asks them holds the sends back.
public static class FirstSendStates
{
    public const string Orders = "ORDERS";
    public const string Products = "PRODUCTS";
    // Everything is read: the send starts at FirstSendAt, or earlier when its owner starts it. Without a time only its owner starts it.
    public const string Scheduled = "SCHEDULED";
    // The rows are on; the full stock and price check that is the first send is being queued.
    public const string Starting = "STARTING";
    // Its owner switched the sending off before the first send: nothing goes, and switching it on again waits for the reads as before.
    public const string Off = "OFF";

    public static bool Waits(string? state) => state is Orders or Products or Scheduled;
}

public static class FirstSendPolicy
{
    // What the owner has to look at the numbers and to switch the sending off.
    public static readonly TimeSpan Notice = TimeSpan.FromHours(1);
    public const int ShownItems = 200;
    // A price below half or above twice what the store asks now is more likely a mistake than a price: such a send waits for its owner.
    public static bool FarOff(decimal? before, decimal? price) => before is > 0 and { } was && price is { } now && (now * 2 < was || now > was * 2);
    // A send that would leave more than half of what the store sells without stock, five variants or more, is more likely a stock the panel does
    // not know yet than a sold-out store: it waits for its owner. A variant whose stock there is unknown counts as sold.
    public static bool Empties(int onSale, int emptied) => emptied >= 5 && emptied * 2 > onSale;
    // How long after a failed read of the store's products the panel matches them again by itself.
    public static readonly TimeSpan MatchAgain = TimeSpan.FromDays(1);
    // How the job key of that match begins.
    public const string MatchKey = "first-match:";
    public const string WaitsCode = "FIRST_SEND_WAITS";
    public const string WaitsMessage = "Otomatik fiyat ve stok gönderimi bu mağazada açık; ilk gönderimin ne beklediği Pazaryerine Yazma sekmesinde yazar.";
    public const string NotReadyCode = "FIRST_SEND_NOT_READY";
}

// An order placed before its store opened here for the first time (PlatformConnection.ConnectedAt) that had already left (or never left) the
// shelf when the panel first read it: the panel's stock never held those units, so it takes nothing (as OrderLineLateMatchStockPolicy for a line matched later). Without it the months of old
// orders a new store brings would be taken from stock once more, and the wrong stock sent to every store.
public static class NewStoreOrderPolicy
{
    public static bool TakesNothing(DateTimeOffset orderedAt, DateTimeOffset? connectedAt, string? derivedStatus) =>
        connectedAt is { } connected && orderedAt < connected && OrderLineLateMatchStockPolicy.OrderHasSettled(derivedStatus);
}

// What the test of a new store's keys said, with the answer to its creation: the connection is kept either way. Fields: what to correct
// (ConnectionCheckFields); empty when the marketplace could not be asked, which the panel tries again by itself.
public sealed record ConnectionCheckView(bool Passed, string? Code, string? Message, IReadOnlyList<string> Fields, bool RetriesItself);

public static class ConnectionCheckFields
{
    // The store's number, name or address.
    public const string Store = "externalStoreId";
    // The API keys, all of them: no marketplace says which one is wrong.
    public const string Keys = "credential";

    // The boxes a refused test points at. Where a marketplace signs in with the store number too, its refusal may mean either.
    public static IReadOnlyList<string> For(string platformCode, string? errorCode, string? errorClass)
    {
        if (string.IsNullOrWhiteSpace(errorCode)) return [];
        if (errorCode.EndsWith("_STORE_MISMATCH", StringComparison.Ordinal)) return [Store];
        if (errorCode.Contains("_CREDENTIAL_FORMAT", StringComparison.Ordinal)) return [Keys];
        if (errorClass != nameof(AdapterErrorClass.Authentication) || errorCode.Contains("_SCOPE", StringComparison.Ordinal) || errorCode.Contains("_CAPABILITY", StringComparison.Ordinal)) return [];
        return PlatformProfile.TryOf(platformCode)?.StoreIdSignsIn == true ? [Store, Keys] : [Keys];
    }
}

// What the first automatic send changes at the marketplace. Counted in products; an item is one variant. A value the panel has not read from the
// marketplace is null (unknown), and counts as changed. Hold: why it does not
// start by itself; null where it does.
public sealed record FirstSendView(string State, DateTimeOffset? StartsAt, int Products = 0, int PriceProducts = 0, int StockProducts = 0, int SoldOutProducts = 0,
    IReadOnlyList<FirstSendItemView>? Items = null, int MoreItems = 0, string? Hold = null);

public interface IFirstSendService
{
    Task<ServiceResult<FirstSendView>> GetAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    // The owner looked at the numbers and does not wait for the hour.
    Task<ServiceResult<FirstSendView>> StartAsync(Guid tenantId, Guid connectionId, Guid actorUserId, CancellationToken cancellationToken);
}

public sealed record FirstSendItemView(Guid ProductId, Guid VariantId, string ProductName, string Sku, decimal? PriceBefore, decimal? Price, decimal? StockBefore, decimal Stock);
