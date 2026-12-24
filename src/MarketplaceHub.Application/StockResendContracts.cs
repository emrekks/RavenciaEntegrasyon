namespace MarketplaceHub.Application;

// Ürünler › "Stok ve Fiyatı Yeniden Gönder" (owner, 30 Nov 2026; named "Zorla Yeniden Gönder" until 18 Dec 2026, when the
// owner asked for a plainer name and for the price alone as a third choice, StockResendKinds). When the automatic
// price/stock writes were switched on, every offer was marked as sent at its current values without a request
// (AutomaticPriceStockWrites baseline), so a marketplace that already held another stock keeps it until the panel stock
// changes again; every existing send from the panel builds only offers whose marks are not current and answers "nothing
// changed". This action sends the panel's stock (and/or the price in force) of the chosen models again, once, through the
// normal PRICE_INVENTORY_SYNC pipeline, whatever the marks say. It changes nothing the automatic path considers due for
// any other offer. The first run is one model; a run over the whole catalogue is a separate owner decision, so a request
// is capped.

// "Ne Gönderilsin?" (owner, 18 Dec 2026: "İster tek stok, ister fiyat, ister ikisi de"). STOCK: the panel stock (PTT AVM takes
// its price with it, as before). STOCK_AND_PRICE: the stock with the price in force. PRICE: the price in force; a marketplace
// that takes no price without its stock (StockResendPolicy.TakesPriceAlone false) gets the panel stock with it, and the
// window says so for that store. A request without a kind (an older web) is STOCK, or STOCK_AND_PRICE with IncludePrice.
public static class StockResendKinds
{
    public const string Stock = "STOCK";
    public const string Price = "PRICE";
    public const string StockAndPrice = "STOCK_AND_PRICE";

    public static bool IsKnown(string? kind) => kind is Stock or Price or StockAndPrice;
    public static bool CarriesPrice(string kind) => kind is Price or StockAndPrice;
}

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
    // "Fiyat": what the window warns of instead; the second when a marketplace written takes the stock along.
    public const string PriceWarning = "Paneldeki geçerli fiyat pazaryerine yazılır.";
    public const string PriceWithStockWarning = "Paneldeki geçerli fiyat pazaryerine yazılır; fiyatı stokla birlikte alan mağazaya paneldeki stok da yazılır, panelde 0 olan varyant orada 0 olur.";
    public const string PttAvmPriceNote = "PttAVM stoğu fiyatsız almaz: stokla birlikte paneldeki geçerli fiyat da PttAVM'ye yazılır. PttAVM'de elle değiştirilmiş bir fiyat bu fiyatla değişir.";
    public const string UnknownKindMessage = "Ne gönderileceği okunamadı (Stok, Fiyat ya da Stok ve Fiyat). Hiçbir şey gönderilmedi; pencereyi yeniden açıp deneyin.";

    // The kind a request asks for: its Kind, else what an older web meant by IncludePrice; null for a Kind that is not one of
    // the three (refused, never read as another kind).
    public static string? KindOf(StockResendRequest request)
    {
        if (request.Kind is null) return request.IncludePrice ? StockResendKinds.StockAndPrice : StockResendKinds.Stock;
        var kind = request.Kind.Trim().ToUpperInvariant();
        return StockResendKinds.IsKnown(kind) ? kind : null;
    }

    // Of the six marketplaces only Trendyol takes a price line without its stock (PlatformProfile.TakesPriceWithoutStock, with
    // its sources); everywhere else "Fiyat" sends the panel stock with the price.
    public static bool TakesPriceAlone(string platformCode) => PlatformProfile.TryOfIgnoreCase(platformCode)?.TakesPriceWithoutStock == true;

    // Whether a request of this kind writes the stock / the price on this marketplace.
    public static bool WritesStock(string kind, string platformCode) => kind != StockResendKinds.Price || !TakesPriceAlone(platformCode);
    public static bool WritesPrice(string kind, string platformCode) => StockResendKinds.CarriesPrice(kind) || SendsPrice(platformCode);

    public const string InProgressCode = "STOCK_RESEND_IN_PROGRESS";
    public const string InProgressMessage = "Önceki pazaryerine gönderim (stok, fiyat ya da ikisi) sürüyor; işler bitince yeniden deneyin. İşlem Takibi’nde izleyebilirsiniz.";
    public const string TooManyModelsCode = "STOCK_RESEND_TOO_MANY_MODELS";
    public const string NothingToSendCode = "STOCK_RESEND_NOTHING_TO_SEND";
    // Every kind of request answers with these words; the codes are as before.
    public const string NothingToSendPrefix = "Pazaryerine gönderilecek satır yok: ";
    // A marketplace choice that holds no usable id (review of 15 Dec 2026: [Guid.Empty] read as "every marketplace").
    public const string NoMarketplaceChosenMessage = "Pazaryeri seçimi geçersiz: seçilen pazaryerlerinin hiçbiri okunamadı. Hiçbir şey gönderilmedi; pencereyi yeniden açıp deneyin.";

    // The marketplaces a request chose: empty ids dropped, each once, in one order (the build and the request hash read the
    // same list).
    public static Guid[] ChosenConnectionIds(StockResendRequest request) => [.. (request.ConnectionIds ?? []).Where(id => id != Guid.Empty).Distinct().Order()];

    // A selection was given but nothing of it is left: refused, never widened to every marketplace.
    public static bool ChoiceIsEmpty(StockResendRequest request) => request.ConnectionIds is { Count: > 0 } && ChosenConnectionIds(request).Length == 0;

    // Why a request is refused before anything is read (422): a marketplace choice with no usable id, a kind not one of the three.
    public static string? Refusal(StockResendRequest request) => ChoiceIsEmpty(request) ? NoMarketplaceChosenMessage : KindOf(request) is null ? UnknownKindMessage : null;

    // Review of 30 Nov 2026: a PTT AVM product may hold cards outside the selection (another brand's card of the same model
    // code, a draft). A draft's variants are never sent by a resend; other cards ride along only with the owner's consent.
    public const string PttAvmDraftSiblingCode = "PTTAVM_RESEND_DRAFT_SIBLING";
    public const string PttAvmDraftSiblingMessage = "PttAVM ürünü taslak bir kartın varyantlarını da içeriyor; gönderilmedi.";
    public const string PttAvmRideAlongCode = "PTTAVM_RESEND_RIDE_ALONG_UNCONFIRMED";
    public const string PttAvmRideAlongMessage = "PttAVM ürünü seçmediğiniz kartların varyantlarını da içeriyor; onaylanmadığı için gönderilmedi.";
    public const string PttAvmProductCodeMissingMessage =
        "PttAVM ürün kodu panelde kayıtlı değil; ürünün stok ve fiyat değişiklikleri PttAVM'ye gitmiyor. Kod gece Yayın Kontrolü'nde yazılır; ertesi gün hâlâ yazılmadıysa ürünü Platformdan Ürün Çek ile okutun.";

    public static string PttAvmSiblingRefusedMessage(IReadOnlyCollection<string> refusedSkus) =>
        $"Aynı PttAVM ürünündeki {string.Join(", ", refusedSkus.Take(3))}{(refusedSkus.Count > 3 ? $" ve {refusedSkus.Count - 3} varyant daha" : "")} gönderilemediği için PttAVM ürünü gönderilmedi.";

    // The dedup key of one request's job on one connection: the key names the request, so the same click again finds its
    // jobs and no other request's.
    public const string DedupPrefix = "stock-resend:";

    // "Stok ve Fiyat" (owner, 15 Dec 2026) and "Fiyat" (18 Dec 2026): a request of each kind has keys of its own, so a request
    // with the same Idempotency-Key never answers for another kind. Every key keeps DedupPrefix, so the open-job check sees
    // all three; a stock-only key is as before.
    public const string PricePart = "price:";
    public const string PriceOnlyPart = "priceonly:";

    public static string DedupKey(string requestHash, Guid connectionId, string kind = StockResendKinds.Stock) => $"{RequestPrefix(requestHash, kind)}{connectionId:N}";

    public static string RequestPrefix(string requestHash, string kind = StockResendKinds.Stock) =>
        $"{DedupPrefix}{kind switch { StockResendKinds.StockAndPrice => PricePart, StockResendKinds.Price => PriceOnlyPart, _ => "" }}{requestHash}:";

    public static string TooManyModelsMessage(int models) =>
        $"Seçimde {models} model var; bir seferde en fazla {MaxModels} model yeniden gönderilir. Tüm ürünler için gönderim ayrı bir karardır.";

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

    // "Fiyat" (owner, 18 Dec 2026): the price in force by the same rules; where it goes alone, and where the stock goes with it
    // (one short line for that store, never silently).
    public const string PriceOnlyNote = "Geçerli fiyat gönderilir (Özel Fiyat varsa o, yoksa panel fiyatı). Trendyol'un reddettiği fiyat yeniden gönderilmez; fiyatı olmayan varyant gönderilmez.";
    public const string PriceAloneStoreNote = "Yalnız fiyat gönderilir; bu mağazadaki stok değişmez.";

    public static string PriceWithStockStoreNote(string platformCode) =>
        $"{PlatformProfile.TryOfIgnoreCase(platformCode)?.DisplayName ?? platformCode} fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.";

    // A line "Fiyat" leaves out on a marketplace that takes the price alone (no price in force, a price Trendyol refused).
    public const string PriceOnlyNotSentReason = "Gönderilmez: geçerli fiyat yok, Trendyol bu fiyatı reddetmiş ya da ilan bu mağazada canlı değil.";

    // The composer options of one marketplace for the chosen kind, all of which a send from the panel already has: STOCK holds
    // the price where the request can leave it out (as before); STOCK_AND_PRICE carries the price in force (ResendPrice, as the
    // owner-started Stok ve Fiyat Kontrolü does); PRICE holds the stock where the marketplace takes the price alone (HoldStock,
    // as "Platformlarda Güncelle" with the price only) and is STOCK_AND_PRICE everywhere else.
    public static StockResendBuildOptions BuildOptions(string kind, string platformCode) => kind switch
    {
        StockResendKinds.Price when TakesPriceAlone(platformCode) => new(HoldPrice: false, HoldStock: true, ResendPrice: true),
        StockResendKinds.Price or StockResendKinds.StockAndPrice => new(HoldPrice: false, HoldStock: false, ResendPrice: true),
        _ => new(HoldPrice: HoldsPriceInRequest(platformCode), HoldStock: false, ResendPrice: false)
    };

    // What the window says of prices on one marketplace (null: nothing beyond the request's note).
    public static string? StoreNote(string kind, string platformCode) => kind switch
    {
        StockResendKinds.StockAndPrice => WithPriceNote,
        StockResendKinds.Price => TakesPriceAlone(platformCode) ? PriceAloneStoreNote : PriceWithStockStoreNote(platformCode),
        _ => SendsPrice(platformCode) ? PttAvmPriceNote : null
    };

    // The request's note and warning over the marketplaces that will be written.
    public static string RequestNote(string kind, IEnumerable<string> writingPlatforms) => kind switch
    {
        StockResendKinds.StockAndPrice => WithPriceNote,
        StockResendKinds.Price => PriceOnlyNote,
        _ => PriceNote(writingPlatforms)
    };

    public static string RequestWarning(string kind, IEnumerable<StockResendConnectionPreview> connections) =>
        kind != StockResendKinds.Price ? Warning : connections.Any(x => x.Eligible && x.SendCount > 0 && x.WritesStock) ? PriceWithStockWarning : PriceWarning;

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

// Where a "Pazaryerinde Şu An" value of the window comes from.
public static class StockResendKnownSources
{
    // The marketplace confirmed a send of this value (the offer write model's CONFIRMED lane).
    public const string Send = "SEND";
    // A read saw it: the nightly reconciliation's read (or a lane the read confirmed, OBSERVED).
    public const string Read = "READ";
    // The owner's Pazaryeri Karşılaştırması read it.
    public const string Comparison = "COMPARISON";
}

// AcknowledgeRideAlong: the owner ticked that the PTT AVM product may carry the cards he did not select that the window
// listed; without it such a PTT AVM product is not sent.
// Kind (StockResendKinds, owner 18 Dec 2026): what goes; one that is not one of the three is refused (422). IncludePrice
// ("Stok ve Fiyat", 15 Dec 2026) is what an older web sends instead; with a Kind it is not read. ConnectionIds: the
// marketplaces chosen in the window (null or empty: every eligible one, as before); a chosen one that is not the tenant's
// or not eligible is refused with its reason, and a list with nothing but empty ids is refused whole (422).
public sealed record StockResendRequest(IReadOnlyList<Guid>? ProductIds, bool AcknowledgeRideAlong = false, bool IncludePrice = false, IReadOnlyList<Guid>? ConnectionIds = null, string? Kind = null);

// Quantity: the stock the request writes; null on a sent line whose stock does not go (an n11depom SKU with a price, or
// "Fiyat" on Trendyol: the price alone is sent).
// SalePrice/ListPrice: the price the request writes (PTT AVM, or every marketplace when the kind carries the price; null
// where no price goes). PriceNote: why a sent line carries no price (a Trendyol price refusal, no price in force).
// LastSent*: the panel's own send marks (the baseline of 30 Nov 2026 marked offers as sent without a request, so they are not
// what the marketplace holds; the window does not show them). CardStatus: the colour card's status (ARCHIVED is sent too,
// as the automatic path does).
// Market*: what the marketplace is last KNOWN to hold ("Pazaryerinde Şu An", owner 18 Dec 2026): the newest of a send the
// marketplace confirmed, the nightly read and the owner's Pazaryeri Karşılaştırması, with its time and source
// (StockResendKnownSources). Null: never read or confirmed, unknown; nothing is assumed (not the send marks, not 0).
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
    string? PriceNote = null,
    decimal? MarketQuantity = null,
    DateTimeOffset? MarketQuantityAt = null,
    string? MarketQuantitySource = null,
    decimal? MarketSalePrice = null,
    DateTimeOffset? MarketPriceAt = null,
    string? MarketPriceSource = null);

// A card the owner did not select that goes with a selected one because PTT AVM keeps both as one product.
public sealed record StockResendRideAlongCard(Guid ProductId, string Title, string? BrandName, bool OtherBrand, string? CardStatus, IReadOnlyList<StockResendVariantRow> Variants);

// A marketplace of the window. Eligible false: skipped, SkipReason says why (passive, writes off, automatic writes off).
// SendCount counts every line that goes, the ride-along cards' too. WritesStock/WritesPrice: what this marketplace's lines
// carry for the chosen kind (StockResendPolicy.WritesStock/WritesPrice); the window shows a pair of columns for each.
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
    int PriceCount = 0,
    bool WritesStock = true,
    bool WritesPrice = false);

// Kind: the kind the server read (StockResendKinds); the window opens Gönder only when it echoes the choice. IncludePrice:
// whether that kind carries the price (what an older web reads).
public sealed record StockResendPreview(
    int ModelCount,
    int CardCount,
    int VariantCount,
    int MaxModels,
    string Warning,
    string PriceNote,
    IReadOnlyList<StockResendConnectionPreview> Connections,
    bool RequiresRideAlongAcknowledgement = false,
    bool IncludePrice = false,
    string Kind = StockResendKinds.Stock);

public sealed record StockResendBuildOptions(bool HoldPrice, bool HoldStock, bool ResendPrice);

public sealed record StockResendQueuedJob(Guid ConnectionId, string PlatformCode, string DisplayName, Guid JobId, int LineCount);

public sealed record StockResendSkippedConnection(Guid ConnectionId, string PlatformCode, string DisplayName, string Reason);

public sealed record StockResendQueued(int ModelCount, IReadOnlyList<StockResendQueuedJob> Jobs, IReadOnlyList<StockResendSkippedConnection> Skipped, bool Replayed);
