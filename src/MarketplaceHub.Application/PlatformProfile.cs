namespace MarketplaceHub.Application;

/// <summary>
/// The stored upper-case platform codes (the value of ConnectionProfile.PlatformCode and of every JSON, database and
/// marketplace contract that carries one). A code is written here and nowhere else in the application layers, so a
/// misspelt literal is a compile error instead of a silently dead branch; the architecture test
/// PlatformCodeLiteralArchitectureTests only lets the number of raw code literals shrink.
/// </summary>
public static class PlatformCodes
{
    public const string Trendyol = "TRENDYOL";
    public const string Hepsiburada = "HEPSIBURADA";
    public const string N11 = "N11";
    public const string Pazarama = "PAZARAMA";
    public const string PttAvm = "PTTAVM";
    public const string Shopify = "SHOPIFY";

    /// <summary>The e-invoice provider connection: it is an integration, not a marketplace, so it has no profile.</summary>
    public const string TrendyolEFaturam = "TRENDYOL_EFATURAM";
}

/// <summary>
/// The one in-code table of what differs per marketplace as plain data (audit 2026-12-06, big job 8, phase F1). It is
/// code, not a database table: a platform's working numbers belong to its release. Only values a decision reads live
/// here; algorithms that differ (composers, adapters, history policies) stay with their platform. Every value is the one
/// the scattered branch it replaced answered for that platform; the characterization test PlatformProfileTests pins them.
/// </summary>
public sealed record PlatformProfile
{
    public required string Code { get; init; }

    /// <summary>The name shown to the owner (a text that names the marketplace).</summary>
    public required string DisplayName { get; init; }

    /// <summary>Offers in one batch of a Stok ve Fiyat Kontrolü round (PTT AVM: products, each with all its variants).</summary>
    public required int ReconcileBatchSize { get; init; }

    /// <summary>The shortest wait between two batches of one run.</summary>
    public required int ReconcileMinGapSeconds { get; init; }

    /// <summary>The cap of batches a run sends in one hour.</summary>
    public required int ReconcileMaxBatchesPerHour { get; init; }

    /// <summary>The default start of the daily run, Istanbul local time (staggered in the quiet hours).</summary>
    public required int ReconcileStartHour { get; init; }

    public required int ReconcileStartMinute { get; init; }

    /// <summary>
    /// Whether the marketplace's read gives stock and price per colour and size combination. False (PTT AVM): a read cannot
    /// see a combination's difference, so only whole-product full sends run and no hourly cycle is allowed.
    /// </summary>
    public required bool ReadsStockPerVariant { get; init; }

    /// <summary>
    /// Whether an invoice's marketplace delivery always carries the panel's public link (the marketplace wants a path
    /// ending in a document extension, which the provider's permanent URL has none of); false: the provider's permanent URL.
    /// </summary>
    public required bool InvoiceLinkPanelOnly { get; init; }

    /// <summary>
    /// Whether the panel keeps the listing's last known title, description and desi (MarketplaceKnownListingValueStore, from a
    /// product read and from an accepted update), so the "Platformlarda Güncelle" summary compares the card with them. False:
    /// nothing is kept and the summary lists only the fields that would be sent.
    /// </summary>
    public required bool KeepsKnownListingValues { get; init; }

    /// <summary>How the panel reads the marketplace's customer questions; null when it reads none (no question service).</summary>
    public required QuestionReadProfile? Questions { get; init; }

    /// <summary>Whether the marketplace has a brand list the panel keeps a copy of (ConnectionReferencePlan); n11's brand is a category field.</summary>
    public required bool ReadsBrandList { get; init; }

    /// <summary>
    /// Whether the panel reads the field lists of the categories mapped on a connection (ConnectionReferencePlan): PTT AVM answers
    /// an empty list without a call and Shopify refuses one.
    /// </summary>
    public required bool ReadsCategoryAttributes { get; init; }

    /// <summary>
    /// Where the reports read an order's real commission from (the marketplace's own finance records, ReportMarketplaceCommissions),
    /// as the order's profit names it; null where the reports keep the estimate from the order lines.
    /// </summary>
    public required string? OrderCommissionSource { get; init; }

    /// <summary>
    /// Whether the connection's store id names the store at the marketplace: the id its own services are called with, or the one the
    /// connection test wrote there. False (n11, Pazarama): it is only a name typed here, and the account is known by its key (StoreClaims).
    /// </summary>
    public bool StoreIdNamesStore { get; init; } = true;

    /// <summary>
    /// Whether a connection test answers the store's own number once the store has a product (n11): StoreClaims asks for it again until it is known.
    /// </summary>
    public bool TestAnswersStoreNumber { get; init; }

    /// <summary>
    /// Whether every request signs in with the store id beside the keys, so its refusal may mean either (ConnectionCheckFields). False: the keys
    /// alone sign in, and the store id is checked after them.
    /// </summary>
    public bool StoreIdSignsIn { get; init; }

    /// <summary>What the connection test must have proven before the store's writes may be on (NewStoreWrites); empty: a passed test is enough.</summary>
    public IReadOnlyList<string> WriteEvidence { get; init; } = [];

    /// <summary>
    /// Whether a new store's order webhook opens with the store (NewStoreWebhook; owner's project, 31 Dec 2026). Trendyol: registered by one
    /// call. Hepsiburada's is set up by hand; Shopify's is left to Webhook'u Aç, which takes the app's client secret.
    /// </summary>
    public bool OpensWebhookWithStore { get; init; }

    /// <summary>Whether its order address carries the country as a name (Shopify's "Germany"), not only as a code.</summary>
    public bool AddressNamesCountry { get; init; }

    /// <summary>Whether the marketplace's adapter looks a product photo up by barcode live (IProductVisualLookupPort).</summary>
    public required bool LooksUpProductImageByBarcode { get; init; }

    /// <summary>Whether an order read carries the order's own total; false (PTT AVM): the amount is the sum of the lines read.</summary>
    public required bool SendsOrderTotal { get; init; }

    /// <summary>Whether a return approval names a refund or an exchange (Hepsiburada FinalizedWith): without one it is refused.</summary>
    public bool ReturnApprovalChoosesRefundOrExchange { get; init; }

    /// <summary>Whether a paid return comes without an approval date (Hepsiburada Refunded): one the panel read undecided that same day was approved that day.</summary>
    public bool PaidReturnApprovedOnUndecidedDay { get; init; }

    /// <summary>
    /// Whether the panel's price/stock send may carry the price without the stock (StockResendPolicy.TakesPriceAlone,
    /// PriceStockParts; owner 18 Dec 2026). Trendyol only: "Sadece stok veya fiyat bilgilerinden biri güncelleneceği zaman
    /// diğer alanın gönderilmesi zorunlu değildir" (offline trendyol-api-son.md ~2732). Hepsiburada has a documented
    /// price-only endpoint (price-uploads, offline hepsiburada-api-son.md :5313, :6688-6710), but the adapter writes price and
    /// stock through inventory-uploads, which requires both (:3805, :6380-6384); so the stock goes with the price there because
    /// of the adapter, not of Hepsiburada. n11, PTT AVM and Shopify lines carry both; a Pazarama request is built whole.
    /// </summary>
    public bool TakesPriceWithoutStock { get; init; }

    /// <summary>
    /// Whether the catalog list names each variant's own sale state under the link's code (Trendyol onSale, Hepsiburada isSalable,
    /// n11 saleStatus, Pazarama productStatus, Shopify's product status with its Online Store publication: ShopifyCatalogSaleState):
    /// then a comparison's read records it on the links as the nightly verification does (MarketplaceComparisonPolicy.RecordsSaleState).
    /// Not PTT AVM (a model's state, matched by colour and size in the verification only).
    /// </summary>
    public bool ListsVariantSaleState { get; init; }

    /// <summary>
    /// Whether the approved catalog list carries each card's attribute ids and value ids (Trendyol v2 /products/approved:
    /// attributes[].attributeId, attributeValueId): its reads then record them on the listing profile (CardAttributeReads), which
    /// tells whether a send without an unmapped value would delete one there (PublicationLeftOutHistory).
    /// </summary>
    public bool ReadsCardAttributes { get; init; }

    /// <summary>
    /// Whether the catalog list names, per imported product, that the marketplace still reviews or refused it (Trendyol v2
    /// /products/unapproved): the nightly verification then ends the wait of an imported card (ImportedApprovalStates.SettleWaitingAsync).
    /// </summary>
    public bool ListsImportedApprovalState { get; init; }

    /// <summary>
    /// Whether a listing read links a listing the panel created itself whose approval was never read, when the merchant's listing
    /// shows exactly the stock code it was created with (OwnCreatedListingLinks). Hepsiburada (owner, 21 Dec 2026): its create status
    /// can name the hbSku with an empty productStatus, so the approval check never links it (live 1 Dec 2026, RYP003T 2XL sizes).
    /// </summary>
    public bool LinksOwnCreatedListingsOnRead { get; init; }

    /// <summary>
    /// Whether a listing opened again keeps the seller's stock code under a new marketplace id (Hepsiburada: a new hbSku). "Not held" for
    /// a link's id then says nothing until its stock code was asked too (ListingVerificationPolicy.StockCodeLookup).
    /// </summary>
    public bool RelistsUnderNewId { get; init; }

    /// <summary>
    /// The sale-state reasons (ListingSaleState) a catalog read names for which the marketplace refuses every price and stock write
    /// of the listing, so no send carries it while its link reads so (SaleClosedPriceStock). Trendyol: a blacklisted listing. Live
    /// 13-19 Dec 2026 (integration.price_stock_send_log, 7 days): BLACKLISTED 8 of 8 sends REJECTED with "Satışa kapatılan ürünlerin
    /// fiyat stoğu güncellenemez.", stock alone too; ARCHIVED 55 of 55 and STOCK_ZERO 1,423 of 1,423 APPLIED, so those are not refusals (an archived listing is held all the same
    /// since 21 Dec 2026: SaleReasonsNotSent).
    /// </summary>
    public IReadOnlyList<string> SaleReasonsRefusingPriceStock { get; init; } = [];

    /// <summary>
    /// The further sale-state reasons a catalog read names for which no send carries the listing (ListingSendHold), though the
    /// marketplace may still take a write. Trendyol: an archived listing (owner, 21 Dec 2026; live 20 Dec 2026 21:02 UTC the
    /// nightly reconcile sent 24 archived MZ048 variants and Trendyol answered "ürün bulunamadı" for each; it also refuses an
    /// archived listing's price: "Ürün arşivde olduğu için fiyat güncellenemez.").
    /// </summary>
    public IReadOnlyList<string> SaleReasonsNotSent { get; init; } = [];

    /// <summary>
    /// Whether a price/stock send carries a variant only while its link is confirmed (ListingSendHold): a link row an import or a
    /// read made or confirmed (not UNVERIFIED), not removed by the owner, not answered "not found" since it was last seen. Trendyol (owner, 21 Dec 2026): its links
    /// are made and kept by its own catalog reads, so a variant without such a link is one Trendyol does not know as the panel's.
    /// </summary>
    public bool SendsOnlyConfirmedLinks { get; init; }

    /// <summary>
    /// Whether the catalog read's sale price may be one the marketplace shows below the seller's own (a campaign or discount),
    /// with no field for the seller's own price beside it (MarketplaceComparisonPolicy.DiscountShown). n11: ms/product-query names
    /// only salePrice ("Satış Fiyatı") and listPrice ("Liste Fiyatı") (developer.n11.com Satıcı Ürün Sorgulama, read 20 Dec 2026),
    /// yet live 18-19 Dec 2026 nine listings the panel sent at 725/725 (825, 799, 1,275), applied by n11 every hour, read back at
    /// 656.02 (727.07, 733.61, 1,165.32) with the list price as sent.
    /// </summary>
    public bool SalePriceReadMayShowDiscount { get; init; }

    /// <summary>
    /// Whether the product approval check asks by stock code (the listing SKU), and so which key the owner looks the product up
    /// with; false: by barcode.
    /// </summary>
    public bool ApprovalChecksByStockCode { get; init; }

    /// <summary>The screen where the owner looks an unsettled product up ("…'den"); null: the marketplace's seller panel.</summary>
    public string? ApprovalLookupScreen { get; init; }

    /// <summary>Whether Ürün Eşleme can be run as a summary that writes nothing (PTT AVM: PttAvmProductMapping).</summary>
    public bool PreviewsMapping { get; init; }

    // How many of the store's waiting price edits and increases may go together in one send (PriceSendGathering, behind its settings); 0:
    // each goes by itself. The marketplace's build has to read BuildOptions.VariantIds. Shopify's is small: it takes its lines one by one,
    // and a sale waits while a send of its store runs. PTT AVM's build already carries a product's other changed variants.
    public int PriceSendGatherLimit { get; init; }

    /// <summary>
    /// Whether Ürün Eşleme takes the listings as a flat list: a stock code may be the other side's barcode, a listing without a panel
    /// variant is reported, and a new link opens its offer.
    /// </summary>
    public bool FlatCatalog { get; init; }

    /// <summary>Whether Ürün Eşleme takes the barcode first and a stock code that is a model code (Shopify, whose products name no model).</summary>
    public bool MapsByBarcodeFirst { get; init; }

    /// <summary>
    /// Whether the shop enters what an order costs it (cargo, card and platform fee): its own store, which no marketplace bills
    /// (Shopify; StoreOrderCosts, the Masraflar tab of the connection).
    /// </summary>
    public bool ShopEntersOrderCosts { get; init; }

    /// <summary>
    /// Whether the service fee of an order without its record is estimated from the share the store's own records show
    /// (ReportLearnedFees): Hepsiburada, whose records name what the customer paid beside each fee.
    /// </summary>
    public bool LearnsServiceFeeShare { get; init; }

    /// <summary>How "Eşleştirmeyi Dene" asks for one unmatched panel model without reading the catalog (ModelListingReader).</summary>
    public required ModelLookupProfile ModelLookup { get; init; }

    /// <summary>The six marketplaces in the order the panel lists them.</summary>
    public static IReadOnlyList<PlatformProfile> All { get; } =
    [
        new()
        {
            Code = PlatformCodes.Trendyol, DisplayName = "Trendyol", StoreIdSignsIn = true, OpensWebhookWithStore = true, ReconcileBatchSize = 500, ReconcileMinGapSeconds = 30,
            ReconcileMaxBatchesPerHour = 120, ReconcileStartHour = 1, ReconcileStartMinute = 10, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = false,
            KeepsKnownListingValues = true, ReadsBrandList = true, ReadsCategoryAttributes = true, OrderCommissionSource = null, LooksUpProductImageByBarcode = true,
            SendsOrderTotal = true, TakesPriceWithoutStock = true, ListsVariantSaleState = true, ReadsCardAttributes = true, ListsImportedApprovalState = true,
            SaleReasonsRefusingPriceStock = [Domain.ListingSaleState.Blacklisted], SaleReasonsNotSent = [Domain.ListingSaleState.Archived],
            SendsOnlyConfirmedLinks = true, PriceSendGatherLimit = 500,
            ModelLookup = new() { ModelCode = ProductLookupSlot.Model, RetriesModelInUpperCase = true, BarcodesPerRead = SaleStatusPlatforms.TrendyolReadBatch },
            Questions = new()
            {
                Kinds = ["PRODUCT"], Statuses = ["WAITING_FOR_ANSWER", "ANSWERED", "REPORTED", "REJECTED", "WAITING_FOR_APPROVE"], LiveDays = 14, FirstPage = 0,
                PageSize = 50, LiveBatches = 6, HistoryBatches = 3, WindowDays = 14, RechecksWaiting = true
            }
        },
        new()
        {
            Code = PlatformCodes.Hepsiburada, DisplayName = "Hepsiburada", StoreIdSignsIn = true,
            WriteEvidence = [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.ReturnWrite],
            ReconcileBatchSize = 500, PriceSendGatherLimit = 500, ReconcileMinGapSeconds = 60,
            ReconcileMaxBatchesPerHour = 60, ReconcileStartHour = 1, ReconcileStartMinute = 25, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = false,
            KeepsKnownListingValues = true, ReadsBrandList = false, ReadsCategoryAttributes = true, LooksUpProductImageByBarcode = true, SendsOrderTotal = true,
            ReturnApprovalChoosesRefundOrExchange = true, PaidReturnApprovedOnUndecidedDay = true, ListsVariantSaleState = true, LinksOwnCreatedListingsOnRead = true, RelistsUnderNewId = true, LearnsServiceFeeShare = true,
            ApprovalChecksByStockCode = true, ApprovalLookupScreen = "Merchant Panel > Aksiyon Bekleyen Ürünler'den",
            OrderCommissionSource = "Hepsiburada muhasebe kayıtlarından (komisyon faturası, iadesi ve düzeltmesi)",
            ModelLookup = new() { AsksBarcode = false, StockCode = ProductLookupSlot.StockCode, LinksByOwnCodeOnly = true },
            Questions = new()
            {
                Kinds = ["PRODUCT", "ORDER"], Statuses = ["WAITING_FOR_ANSWER", "ANSWERED", "REJECTED", "EXPIRED"], LiveDays = 7, FirstPage = 1,
                PageSize = 25, LiveBatches = 6, HistoryBatches = 3, WindowDays = null
            }
        },
        new()
        {
            Code = PlatformCodes.N11, DisplayName = "N11", StoreIdNamesStore = false, TestAnswersStoreNumber = true, ReconcileBatchSize = 500, ReconcileMinGapSeconds = 60,
            ReconcileMaxBatchesPerHour = 60, ReconcileStartHour = 1, ReconcileStartMinute = 40, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = true,
            KeepsKnownListingValues = false, ReadsBrandList = false, ReadsCategoryAttributes = true, LooksUpProductImageByBarcode = false, SendsOrderTotal = true,
            OrderCommissionSource = "N11 hakediş kaydındaki oran ve tahsil edilen tutardan", ListsVariantSaleState = true, SalePriceReadMayShowDiscount = true,
            ApprovalChecksByStockCode = true, FlatCatalog = true, PriceSendGatherLimit = 500, ModelLookup = new() { ModelCode = ProductLookupSlot.Model, StockCode = ProductLookupSlot.Barcode },
            Questions = new()
            {
                Kinds = ["PRODUCT"], Statuses = ["WAITING_FOR_ANSWER", "ANSWERED"], LiveDays = 14, FirstPage = 0,
                PageSize = 50, LiveBatches = 1, HistoryBatches = 1, WindowDays = null
            }
        },
        new()
        {
            Code = PlatformCodes.Pazarama, DisplayName = "Pazarama", StoreIdNamesStore = false, ReconcileBatchSize = 1000, ReconcileMinGapSeconds = 60,
            ReconcileMaxBatchesPerHour = 60, ReconcileStartHour = 1, ReconcileStartMinute = 55, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = true,
            KeepsKnownListingValues = false, ReadsBrandList = true, ReadsCategoryAttributes = true, LooksUpProductImageByBarcode = false, SendsOrderTotal = true,
            OrderCommissionSource = "Pazarama finans hareketlerinden", ListsVariantSaleState = true, PriceSendGatherLimit = 500, FlatCatalog = true,
            ModelLookup = new() { StockCode = ProductLookupSlot.Barcode, IncludesPending = true },
            Questions = new()
            {
                Kinds = ["PRODUCT"], Statuses = ["WAITING_FOR_ANSWER", "ANSWERED", "REJECTED"], LiveDays = 14, FirstPage = 1,
                PageSize = 50, LiveBatches = 3, HistoryBatches = 2, WindowDays = null
            }
        },
        new()
        {
            Code = PlatformCodes.PttAvm, DisplayName = "PttAVM", ReconcileBatchSize = 200, ReconcileMinGapSeconds = 120,
            ReconcileMaxBatchesPerHour = 30, ReconcileStartHour = 2, ReconcileStartMinute = 10, ReadsStockPerVariant = false, InvoiceLinkPanelOnly = true,
            KeepsKnownListingValues = false, Questions = null, ReadsBrandList = false, ReadsCategoryAttributes = false, OrderCommissionSource = null,
            LooksUpProductImageByBarcode = true, SendsOrderTotal = false, PreviewsMapping = true, FlatCatalog = true,
            ModelLookup = new() { ModelCode = ProductLookupSlot.Model, StockCode = ProductLookupSlot.Barcode, NamesProductsHoldingABarcode = true, TakesArchived = true }
        },
        new()
        {
            Code = PlatformCodes.Shopify, DisplayName = "Shopify", StoreIdSignsIn = true,
            WriteEvidence =
            [
                MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.ProductWrite,
                MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite
            ],
            AddressNamesCountry = true, ReconcileBatchSize = 250, PriceSendGatherLimit = 25, ReconcileMinGapSeconds = 180,
            ReconcileMaxBatchesPerHour = 20, ReconcileStartHour = 2, ReconcileStartMinute = 25, ReadsStockPerVariant = true, InvoiceLinkPanelOnly = false,
            KeepsKnownListingValues = false, Questions = null, ReadsBrandList = false, ReadsCategoryAttributes = false, OrderCommissionSource = null,
            LooksUpProductImageByBarcode = true, SendsOrderTotal = true, ListsVariantSaleState = true, ApprovalChecksByStockCode = true, MapsByBarcodeFirst = true, ShopEntersOrderCosts = true,
            ModelLookup = new() { ModelCode = ProductLookupSlot.StockCode, StockCode = ProductLookupSlot.StockCode }
        }
    ];

    /// <summary>The six marketplace codes in panel order (an array, so a query can take it: Contains is the old chain of ==).</summary>
    public static string[] MarketplaceCodes => [.. All.Select(profile => profile.Code)];

    /// <summary>The codes of every connection the panel lists: the six marketplaces and the e-invoice provider.</summary>
    public static string[] ConnectionCodes => [.. MarketplaceCodes, PlatformCodes.TrendyolEFaturam];

    /// <summary>A marketplace's place in the panel order (its index in All); an unknown or not exactly stored code goes last.</summary>
    public static int PanelOrder(string? platformCode) => TryOf(platformCode) is { } profile ? IndexOfCode[profile.Code] : int.MaxValue;

    /// <summary>The marketplaces whose customer questions the panel reads, in panel order (an array, so a query can take it).</summary>
    public static string[] QuestionPlatformCodes => [.. All.Where(profile => profile.Questions is not null).Select(profile => profile.Code)];

    private static readonly Dictionary<string, PlatformProfile> ByCode = All.ToDictionary(profile => profile.Code, StringComparer.Ordinal);
    private static readonly Dictionary<string, int> IndexOfCode = All.Select((profile, index) => (profile.Code, index)).ToDictionary(x => x.Code, x => x.index, StringComparer.Ordinal);
    private static readonly Dictionary<string, PlatformProfile> ByCodeIgnoreCase = All.ToDictionary(profile => profile.Code, StringComparer.OrdinalIgnoreCase);

    /// <summary>The profile of an exact stored code (Ordinal, no trimming), or null when it is not one of the six marketplaces.</summary>
    public static PlatformProfile? TryOf(string? platformCode) => platformCode is not null && ByCode.TryGetValue(platformCode, out var profile) ? profile : null;

    /// <summary>The same for a caller that always compared the code ignoring case (OrdinalIgnoreCase), still without trimming.</summary>
    public static PlatformProfile? TryOfIgnoreCase(string? platformCode) => platformCode is not null && ByCodeIgnoreCase.TryGetValue(platformCode, out var profile) ? profile : null;

    /// <summary>The profile of an exact stored code; an unknown code stops loudly instead of taking another platform's behaviour.</summary>
    public static PlatformProfile Of(string? platformCode) =>
        TryOf(platformCode) ?? throw new InvalidOperationException($"'{platformCode}' is not a marketplace platform code.");
}

/// <summary>The ProductReadFilter field a code goes in.</summary>
public enum ProductLookupSlot { Model, Barcode, StockCode }

/// <summary>The questions one panel model is looked for by on a marketplace, in this order: model code, barcode, stock code.</summary>
public sealed record ModelLookupProfile
{
    /// <summary>The field the model code is asked in; null: no such question (Pazarama, Hepsiburada).</summary>
    public ProductLookupSlot? ModelCode { get; init; }

    /// <summary>The model code is compared letter by letter there: asked again in upper case when nothing answers.</summary>
    public bool RetriesModelInUpperCase { get; init; }

    public bool AsksBarcode { get; init; } = true;

    /// <summary>Barcodes one read takes.</summary>
    public int BarcodesPerRead { get; init; } = 1;

    /// <summary>The field a stock code is asked in (n11's Barcode field is its stockCode query); null: not asked.</summary>
    public ProductLookupSlot? StockCode { get; init; }

    /// <summary>Whether a question also asks the list of products waiting for approval.</summary>
    public bool IncludesPending { get; init; }

    /// <summary>
    /// Whether a listing the marketplace keeps closed or archived is matched. Only PTT AVM: "archived" there is a product closed for sale,
    /// matched by barcode and never by colour and size, and its offer opens paused; elsewhere it is what Ürün Eşleme leaves out unless
    /// "Arşiv Ürünlerini Dahil Et" is ticked.
    /// </summary>
    public bool TakesArchived { get; init; }

    /// <summary>
    /// Whether a variant is linked only to a listing that carries its own code, and without a product link (Hepsiburada: every size is a
    /// product of its own there, so the panel card's one product link would leave every size but one out).
    /// </summary>
    public bool LinksByOwnCodeOnly { get; init; }

    /// <summary>PTT AVM: its variant list names every product that holds a barcode, so a barcode listed twice is told (IListingCodeCheckPort).</summary>
    public bool NamesProductsHoldingABarcode { get; init; }
}

/// <summary>
/// How MarketplaceQuestionService.SyncConnectionAsync reads one marketplace's customer questions. Every value is the one
/// its branches answered on 13 Dec 2026 (PlatformProfileTests).
/// </summary>
public sealed record QuestionReadProfile
{
    /// <summary>The question kinds asked for: Hepsiburada has its own order questions, the others only product questions.</summary>
    public required IReadOnlyList<string> Kinds { get; init; }

    /// <summary>
    /// The status filters read in turn. WAITING_FOR_APPROVE: a Trendyol answer not approved yet; Pazarama answers wait for
    /// its approval and may be rejected. New statuses go last so a history import under way keeps its saved position.
    /// </summary>
    public required IReadOnlyList<string> Statuses { get; init; }

    /// <summary>The live pass reads the questions of this many last days.</summary>
    public required int LiveDays { get; init; }

    /// <summary>The number of the first page (0 or 1).</summary>
    public required int FirstPage { get; init; }

    public required int PageSize { get; init; }

    /// <summary>Pages one live run reads (n11 allows one question list call per minute, so each run reads a single page).</summary>
    public required int LiveBatches { get; init; }

    /// <summary>Pages one run of the first history import reads.</summary>
    public required int HistoryBatches { get; init; }

    /// <summary>The longest range one history or catch-up request spans, in days; null: one range from the start to now.</summary>
    public required int? WindowDays { get; init; }

    /// <summary>
    /// A waiting question the lists stopped bringing is read by its own number (QuestionWaitingRecheck): Trendyol, whose expired
    /// questions are in none of the lists read.
    /// </summary>
    public bool RechecksWaiting { get; init; }
}
