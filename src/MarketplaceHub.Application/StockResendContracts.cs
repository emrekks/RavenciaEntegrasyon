namespace MarketplaceHub.Application;

// Ürünler › "Stoğu Pazaryerlerine Yeniden Gönder" (owner, 30 Nov 2026). When the automatic price/stock writes were switched
// on, every offer was marked as sent at its current values without a request (AutomaticPriceStockWrites baseline), so a
// marketplace that already held another stock keeps it until the panel stock changes again; every existing send from the
// panel builds only offers whose marks are not current and answers "nothing changed". This action sends the panel's
// stock of the chosen models again, once, through the normal PRICE_INVENTORY_SYNC pipeline, whatever the marks say. It
// changes nothing the automatic path considers due for any other offer. The first run is one model; a run over the whole
// catalogue is a separate owner decision, so a request is capped.
public static class StockResendPolicy
{
    // A request covers at most this many models (a selected card is its whole model), so a mis-click cannot send the
    // catalogue.
    public const int MaxModels = 50;
    // Selected cards read per request, before they are widened to their models.
    public const int MaxCards = 500;
    // Every marketplace takes up to 1,000 lines in one request; a resend is one request per marketplace.
    public const int MaxVariants = 1000;

    public const string Warning = "Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur.";
    public const string PriceUnchanged = "Fiyatlar değişmez; yalnız stok gönderilir.";
    public const string PttAvmPriceNote = "PttAVM stoğu fiyatsız almaz: stokla birlikte normal gönderimin göndereceği geçerli fiyat gider.";

    public const string InProgressCode = "STOCK_RESEND_IN_PROGRESS";
    public const string InProgressMessage = "Önceki stok yeniden gönderimi sürüyor; işler bitince yeniden deneyin. İşlem Takibi’nde izleyebilirsiniz.";
    public const string TooManyModelsCode = "STOCK_RESEND_TOO_MANY_MODELS";
    public const string NothingToSendCode = "STOCK_RESEND_NOTHING_TO_SEND";

    // The dedup key of one request's job on one connection: the key names the request, so the same click again finds its
    // jobs and no other request's.
    public const string DedupPrefix = "stock-resend:";

    public static string DedupKey(string requestHash, Guid connectionId) => $"{DedupPrefix}{requestHash}:{connectionId:N}";

    public static string RequestPrefix(string requestHash) => $"{DedupPrefix}{requestHash}:";

    public static string TooManyModelsMessage(int models) =>
        $"Seçimde {models} model var; bir seferde en fazla {MaxModels} modelin stoğu yeniden gönderilir. Tüm ürünler için gönderim ayrı bir karardır.";

    // The price a platform's stock request carries: PTT AVM takes no stock without one; every other platform sends the
    // stock alone and its price mark stays as it is.
    public static bool SendsPrice(string platformCode) => string.Equals(platformCode, "PTTAVM", StringComparison.OrdinalIgnoreCase);

    // Trendyol, Hepsiburada and Shopify build a stock-only line by holding the price (as "Platformlarda Güncelle" with the
    // stock alone); n11 and Pazarama hold it inside the build.
    public static bool HoldsPriceInRequest(string platformCode) =>
        platformCode.ToUpperInvariant() is "TRENDYOL" or "HEPSIBURADA" or "SHOPIFY";
}

// One variant row of a marketplace in the confirmation window. State: SEND (goes with Quantity), NOT_LINKED (no active
// offer or marketplace link: "bağlı değil"), NOT_SENT (linked, but the build leaves it out, with the reason).
public static class StockResendRowStates
{
    public const string Send = "SEND";
    public const string NotLinked = "NOT_LINKED";
    public const string NotSent = "NOT_SENT";
}

public sealed record StockResendRequest(IReadOnlyList<Guid>? ProductIds);

public sealed record StockResendVariantRow(
    Guid VariantId,
    string Sku,
    string? ModelCode,
    decimal Available,
    decimal? Quantity,
    decimal? LastSentQuantity,
    DateTimeOffset? LastSentAt,
    string State,
    string? Reason);

// A marketplace of the window. Eligible false: skipped, SkipReason says why (passive, writes off, automatic writes off).
public sealed record StockResendConnectionPreview(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    bool Eligible,
    string? SkipReason,
    string? PriceNote,
    int SendCount,
    IReadOnlyList<StockResendVariantRow> Variants);

public sealed record StockResendPreview(
    int ModelCount,
    int CardCount,
    int VariantCount,
    int MaxModels,
    string Warning,
    string PriceNote,
    IReadOnlyList<StockResendConnectionPreview> Connections);

public sealed record StockResendQueuedJob(Guid ConnectionId, string PlatformCode, string DisplayName, Guid JobId, int LineCount);

public sealed record StockResendSkippedConnection(Guid ConnectionId, string PlatformCode, string DisplayName, string Reason);

public sealed record StockResendQueued(int ModelCount, IReadOnlyList<StockResendQueuedJob> Jobs, IReadOnlyList<StockResendSkippedConnection> Skipped, bool Replayed);
