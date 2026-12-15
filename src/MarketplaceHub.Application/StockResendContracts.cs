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
    public const string PttAvmPriceNote = "PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM'ye yazılır. PttAVM'de elle değiştirilmiş bir fiyat bu fiyatla değişir.";

    public const string InProgressCode = "STOCK_RESEND_IN_PROGRESS";
    public const string InProgressMessage = "Önceki pazaryerine gönderim (stok ya da stok ve fiyat) sürüyor; işler bitince yeniden deneyin. İşlem Takibi’nde izleyebilirsiniz.";
    public const string TooManyModelsCode = "STOCK_RESEND_TOO_MANY_MODELS";
    public const string NothingToSendCode = "STOCK_RESEND_NOTHING_TO_SEND";
    // Both kinds of request ("Stok", "Stok ve Fiyat") answer with these words; the codes are as before.
    public const string NothingToSendPrefix = "Pazaryerine gönderilecek satır yok: ";
    // A marketplace choice that holds no usable id (review of 15 Dec 2026: [Guid.Empty] read as "every marketplace").
    public const string NoMarketplaceChosenMessage = "Pazaryeri seçimi geçersiz: seçilen pazaryerlerinin hiçbiri okunamadı. Hiçbir şey gönderilmedi; pencereyi yeniden açıp deneyin.";

    // The marketplaces a request chose: empty ids dropped, each once, in one order (the build and the request hash read the
    // same list).
    public static Guid[] ChosenConnectionIds(StockResendRequest request) => [.. (request.ConnectionIds ?? []).Where(id => id != Guid.Empty).Distinct().Order()];

    // A selection was given but nothing of it is left: refused, never widened to every marketplace.
    public static bool ChoiceIsEmpty(StockResendRequest request) => request.ConnectionIds is { Count: > 0 } && ChosenConnectionIds(request).Length == 0;

    // Review of 30 Nov 2026: a PTT AVM product may hold cards outside the selection (another brand's card of the same model
    // code, a draft). A draft's variants are never sent by a resend; other cards ride along only with the owner's consent.
    public const string PttAvmDraftSiblingCode = "PTTAVM_RESEND_DRAFT_SIBLING";
    public const string PttAvmDraftSiblingMessage = "PttAVM ürünü taslak bir kartın varyantlarını da içeriyor; gönderilmedi.";
    public const string PttAvmRideAlongCode = "PTTAVM_RESEND_RIDE_ALONG_UNCONFIRMED";
    public const string PttAvmRideAlongMessage = "PttAVM ürünü seçmediğiniz kartların varyantlarını da içeriyor; onaylanmadığı için gönderilmedi.";
    public const string PttAvmProductCodeMissingMessage = "PttAVM ürün kodu henüz eşleşmedi; PttAVM ürün eşleştirmesi bekleniyor, gönderilmedi.";

    public static string PttAvmSiblingRefusedMessage(IReadOnlyCollection<string> refusedSkus) =>
        $"Aynı PttAVM ürünündeki {string.Join(", ", refusedSkus.Take(3))}{(refusedSkus.Count > 3 ? $" ve {refusedSkus.Count - 3} varyant daha" : "")} gönderilemediği için PttAVM ürünü gönderilmedi.";

    // The dedup key of one request's job on one connection: the key names the request, so the same click again finds its
    // jobs and no other request's.
    public const string DedupPrefix = "stock-resend:";

    // "Stok ve Fiyat" (owner, 15 Dec 2026): a request that sends the price too has keys of its own, so a stock-only request
    // with the same Idempotency-Key never answers for it (nor the other way round). Every key keeps DedupPrefix, so the
    // open-job check sees both kinds.
    public const string PricePart = "price:";

    public static string DedupKey(string requestHash, Guid connectionId, bool includePrice = false) => $"{RequestPrefix(requestHash, includePrice)}{connectionId:N}";

    public static string RequestPrefix(string requestHash, bool includePrice = false) => $"{DedupPrefix}{(includePrice ? PricePart : "")}{requestHash}:";

    public static string TooManyModelsMessage(int models) =>
        $"Seçimde {models} model var; bir seferde en fazla {MaxModels} modelin stoğu yeniden gönderilir. Tüm ürünler için gönderim ayrı bir karardır.";

    // The price a platform's stock request carries: PTT AVM takes no stock without one; every other platform sends the
    // stock alone and its price mark stays as it is.
    public static bool SendsPrice(string platformCode) => string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);

    // Trendyol, Hepsiburada and Shopify build a stock-only line by holding the price (as "Platformlarda Güncelle" with the
    // stock alone); n11 and Pazarama hold it inside the build.
    public static bool HoldsPriceInRequest(string platformCode) =>
        platformCode.ToUpperInvariant() is PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.Shopify;

    private static readonly (string Code, string Name)[] PlatformNames = [(PlatformCodes.Trendyol, "Trendyol"), (PlatformCodes.Hepsiburada, "Hepsiburada"), (PlatformCodes.N11, "N11"), (PlatformCodes.Pazarama, "Pazarama"), (PlatformCodes.Shopify,
        "Shopify")];

    // What the window says of prices for the marketplaces that will be written (review of 30 Nov 2026: "fiyatlar değişmez"
    // is not true for PTT AVM, where the panel's price goes with the stock).
    public static string PriceNote(IEnumerable<string> platformCodes)
    {
        var codes = platformCodes.Select(code => code.ToUpperInvariant()).ToHashSet();
        var stockOnly = PlatformNames.Where(platform => codes.Contains(platform.Code)).Select(platform => platform.Name).ToList();
        var ptt = codes.Contains(PlatformCodes.PttAvm);
        if (!ptt) return "Fiyatlar değişmez; yalnız stok gönderilir.";
        var others = stockOnly.Count == 0 ? "" : $"{Join(stockOnly)} fiyatları değişmez, yalnız stok gönderilir. ";
        return others + PttAvmPriceNote;
    }

    // "Stok ve Fiyat": every marketplace written takes the price in force with the stock, as a due stock send of the same
    // offer would (owner rule of 18 Nov 2026: Özel Fiyat, else the saved panel price); the composer's own exceptions stay.
    public const string WithPriceNote = "Stokla birlikte geçerli fiyat da gönderilir (Özel Fiyat varsa o, yoksa panel fiyatı). "
        + "Trendyol'un reddettiği fiyat yeniden gönderilmez, yalnız stok gider; fiyatı olmayan varyantın yalnız stoğu gider.";
    public const string ConnectionNotFoundMessage = "Bağlantı bulunamadı; gönderilmedi.";

    private static string Join(IReadOnlyList<string> names) => names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.Take(names.Count - 1))} ve {names[^1]}";
}

// One variant row of a marketplace in the confirmation window. State: SEND (goes with Quantity), NOT_LINKED (no active
// offer or marketplace link: "bağlı değil"), NOT_SENT (linked, but the build leaves it out, with the reason).
public static class StockResendRowStates
{
    public const string Send = "SEND";
    public const string NotLinked = "NOT_LINKED";
    public const string NotSent = "NOT_SENT";
}

// AcknowledgeRideAlong: the owner ticked that the PTT AVM product may carry the cards he did not select that the window
// listed; without it such a PTT AVM product is not sent.
// IncludePrice ("Stok ve Fiyat", owner 15 Dec 2026): the resent stock carries the price in force on every marketplace (false:
// the stock alone, as before). There is no price-only choice: n11, Pazarama and PTT AVM take price and stock together, and
// a Trendyol line cannot be forced with the price alone. ConnectionIds: the marketplaces chosen in the window (null or
// empty: every eligible one, as before); a chosen one that is not the tenant's or not eligible is refused with its reason,
// and a list with nothing but empty ids is refused whole (422).
public sealed record StockResendRequest(IReadOnlyList<Guid>? ProductIds, bool AcknowledgeRideAlong = false, bool IncludePrice = false, IReadOnlyList<Guid>? ConnectionIds = null);

// Quantity: the stock the request writes; null on a sent line whose stock does not go (an n11depom SKU with "Stok ve
// Fiyat": n11 keeps that stock, the price alone is sent).
// SalePrice/ListPrice: the price the request writes (PTT AVM, or every marketplace with IncludePrice; null where no price
// goes). PriceNote: why a sent line carries no price (a Trendyol price refusal, no price in force). LastSent*: what the
// marketplace last confirmed. CardStatus: the colour card's status (ARCHIVED is sent too, as the automatic path does).
public sealed record StockResendVariantRow(
    Guid VariantId,
    string Sku,
    string? ModelCode,
    decimal Available,
    decimal? Quantity,
    decimal? LastSentQuantity,
    DateTimeOffset? LastSentAt,
    string State,
    string? Reason,
    decimal? SalePrice = null,
    decimal? ListPrice = null,
    decimal? LastSentSalePrice = null,
    decimal? LastSentListPrice = null,
    string? CardStatus = null,
    string? PriceNote = null);

// A card the owner did not select that goes with a selected one because PTT AVM keeps both as one product.
public sealed record StockResendRideAlongCard(Guid ProductId, string Title, string? BrandName, bool OtherBrand, string? CardStatus, IReadOnlyList<StockResendVariantRow> Variants);

// A marketplace of the window. Eligible false: skipped, SkipReason says why (passive, writes off, automatic writes off).
// SendCount counts every line that goes, the ride-along cards' too.
public sealed record StockResendConnectionPreview(
    Guid ConnectionId,
    string PlatformCode,
    string DisplayName,
    bool Eligible,
    string? SkipReason,
    string? PriceNote,
    int SendCount,
    IReadOnlyList<StockResendVariantRow> Variants,
    IReadOnlyList<StockResendRideAlongCard>? RideAlong = null,
    int PriceCount = 0);

public sealed record StockResendPreview(
    int ModelCount,
    int CardCount,
    int VariantCount,
    int MaxModels,
    string Warning,
    string PriceNote,
    IReadOnlyList<StockResendConnectionPreview> Connections,
    bool RequiresRideAlongAcknowledgement = false,
    bool IncludePrice = false);

public sealed record StockResendQueuedJob(Guid ConnectionId, string PlatformCode, string DisplayName, Guid JobId, int LineCount);

public sealed record StockResendSkippedConnection(Guid ConnectionId, string PlatformCode, string DisplayName, string Reason);

public sealed record StockResendQueued(int ModelCount, IReadOnlyList<StockResendQueuedJob> Jobs, IReadOnlyList<StockResendSkippedConnection> Skipped, bool Replayed);
