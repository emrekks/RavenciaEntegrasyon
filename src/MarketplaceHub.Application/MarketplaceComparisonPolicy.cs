namespace MarketplaceHub.Application;

// Pazaryeri Karşılaştırması (owner, 30 Nov 2026): a comparison the owner starts by hand. It reads a marketplace's catalog
// once through the adapter read the imports use (IProductPort.ListCatalogAsync) and compares each linked variant's
// chosen fields with the panel. Never scheduled, never automatic, never a write: the result is a stored snapshot the owner
// reads and acts on with the existing actions. Slice 1: the stock (Stok) on Trendyol; the structure takes more fields and
// marketplaces (MarketplaceComparisonFields.Available is the one table of what a marketplace's read gives).
public static class MarketplaceComparisonPolicy
{
    // The job's TriggerType (IntegrationJobMetadataPolicy): the owner started it, but it is a long background read that must
    // leave the quota to new orders and user work (QuotaAwareWork's background share applies; "user" would take it out).
    public const string Trigger = "manual";
    public const string ScopeAll = "ALL";
    public const string ScopeModels = "MODELS";
    // A start for chosen models takes at most this many.
    public const int MaxScopeModels = 500;
    // An order or cancellation of the variant on this marketplace from this long before the run started on: the stock
    // difference may be only the order the panel read after (or before) the marketplace counted it.
    public static readonly TimeSpan OrderActivityMargin = TimeSpan.FromMinutes(2);

    public static string StatusLabel(string? status) => status switch
    {
        MarketplaceComparisonStatuses.Pending => "Sırada",
        MarketplaceComparisonStatuses.Running => "Okunuyor",
        MarketplaceComparisonStatuses.Completed => "Tamamlandı",
        MarketplaceComparisonStatuses.Failed => "Okunamadı",
        MarketplaceComparisonStatuses.Cancelled => "Durduruldu",
        _ => "Bilinmiyor"
    };

    public static string OutcomeLabel(string? outcome) => outcome switch
    {
        MarketplaceComparisonOutcomes.Same => "Aynı",
        MarketplaceComparisonOutcomes.Different => "Farklı",
        MarketplaceComparisonOutcomes.Skipped => "Farklı, Gönderim Atlıyor",
        MarketplaceComparisonOutcomes.Unreadable => "Okunamadı",
        MarketplaceComparisonOutcomes.PassiveOffer => "Pasif Teklif",
        MarketplaceComparisonOutcomes.SecondListing => "İkinci İlan",
        MarketplaceComparisonOutcomes.NotApproved => "Pazaryerinde Onaylanmamış",
        MarketplaceComparisonOutcomes.Unmatched => "Pazaryerinde Var, Panelde Eşleşme Yok",
        MarketplaceComparisonOutcomes.Missing => "Panelde Var, Pazaryerinde Yok",
        _ => ""
    };

    // One stock cell: the quantity the panel would send (null: it cannot say) against the listing's (null: the answer
    // carries none). An unknown side is "Okunamadı" with its reason, never read as 0.
    public static StockCellOutcome CompareStock(decimal? panel, decimal? marketplace, string? unreadableNote)
    {
        if (unreadableNote is not null) return new(MarketplaceComparisonOutcomes.Unreadable, null, null, unreadableNote);
        if (marketplace is null) return new(MarketplaceComparisonOutcomes.Unreadable, null, null, MarketplaceComparisonNotes.NoStockInAnswer);
        if (panel is null) return new(MarketplaceComparisonOutcomes.Unreadable, null, null, MarketplaceComparisonNotes.NoInventory);
        var difference = marketplace.Value - panel.Value;
        if (difference == 0) return new(MarketplaceComparisonOutcomes.Same, null, 0, null);
        return new(MarketplaceComparisonOutcomes.Different, difference > 0 ? MarketplaceComparisonDirections.MarketplaceHigher : MarketplaceComparisonDirections.MarketplaceLower, difference, null);
    }

    // Why the stock send skips this listing (MarketplaceVariantLinkHealth.SkipsPush for automatic sends; an archived or
    // closed listing does not sell what it holds); null when the send reaches it.
    public static string? SendSkipNote(bool linkSkipped, bool listingArchived, bool listingClosed) =>
        linkSkipped ? MarketplaceComparisonNotes.LinkSkipped
        : listingArchived ? MarketplaceComparisonNotes.ListingArchived
        : listingClosed ? MarketplaceComparisonNotes.ListingClosed
        : null;

    // A stock cell on a listing the send skips: a difference there is its own group, never a plain "Farklı".
    public static StockCellOutcome SkippedBySend(StockCellOutcome cell, string? skipNote) =>
        skipNote is not null && cell.Outcome == MarketplaceComparisonOutcomes.Different ? cell with { Outcome = MarketplaceComparisonOutcomes.Skipped, Note = skipNote } : cell;

    // A sale price the marketplace shows below the seller's own (PlatformProfile.SalePriceReadMayShowDiscount: n11 names no field for
    // the seller's price beside the one it shows; owner, 20 Dec 2026). The read's sale price is lower than the panel's, the read's list
    // price is the panel's, and the marketplace confirmed both panel prices at this listing (the last send it applied carried them):
    // the price was taken and is shown discounted, so the seller's own price cannot be read. Then the cell is unknown
    // (MarketplaceComparisonNotes.MarketplaceDiscountShown, not sendable): no difference, no send again. Any part unknown, a higher
    // price, another list price, or a panel price the marketplace never confirmed there is no such case: the cell stays as compared
    // (a new panel price goes once, then reads as shown again). No rate or guess: two-decimal values only.
    public static bool DiscountShown(decimal? panelSale, decimal? panelList, decimal? marketSale, decimal? marketList, decimal? confirmedSale, decimal? confirmedList)
    {
        static decimal Price(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
        return panelSale is { } sale && panelList is { } list && marketSale is { } shown && marketList is { } shownList && confirmedSale is { } takenSale && confirmedList is { } takenList
            && shown > 0 && Price(shown) < Price(sale) && Price(shown) < Price(shownList) && Price(shownList) == Price(list) && Price(takenSale) == Price(sale) && Price(takenList) == Price(list);
    }

    // A stock cell on a listing whose panel offer is not active (or missing): both values, its own group, never "Okunamadı".
    public static StockCellOutcome PassiveOfferCell(decimal? panel, decimal? marketplace, bool offerExists) =>
        new(MarketplaceComparisonOutcomes.PassiveOffer, null, panel is { } p && marketplace is { } m ? m - p : null, offerExists ? MarketplaceComparisonNotes.PassiveOfferNote : MarketplaceComparisonNotes.NoOfferNote);

    // The colour and the rest (sizes) of a variant's option values ("Renk: Siyah | Beden: M"); null when it names none.
    public static (string? Colour, string? Size) ColourAndSize(IEnumerable<KeyValuePair<string, string>> options)
    {
        string? colour = null;
        var rest = new List<string>();
        foreach (var (key, value) in options)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            var name = key.Trim().ToLowerInvariant();
            if (colour is null && (name is "renk" or "color" or "colour" or "web color" or "web rengi" || name.Contains("renk", StringComparison.Ordinal))) colour = value.Trim();
            else rest.Add(value.Trim());
        }
        return (colour, rest.Count == 0 ? null : string.Join(" / ", rest));
    }

    public static (string? Colour, string? Size) ColourAndSize(string? signature) => ColourAndSize(
        (signature ?? "").Split(" | ", StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split(": ", 2))
            .Where(part => part.Length == 2)
            .Select(part => new KeyValuePair<string, string>(part[0], part[1])));

    // A complete read that found under a fifth of the linked variants (at least 20 linked): its result is not to be
    // trusted (a read or matching fault, never thousands of quietly "missing" listings). Null when the share is plausible.
    public const int LowMatchMinimumLinked = 20;
    public const decimal LowMatchShare = 0.2m;

    public static string? LowMatchWarning(int found, int linked) =>
        linked >= LowMatchMinimumLinked && found < linked * LowMatchShare
            ? $"Sonuç güvenilir değil: bağlı {TurkishNumber.Count(linked)} varyantın yalnız {TurkishNumber.Count(Math.Max(found, 0))} tanesi okumada bulundu (%{Math.Round(100m * Math.Max(found, 0) / linked):0}). Eşleştirme ya da okuma hatası olabilir; \"Pazaryerinde Yok\" satırlarını bu yüzden düzeltmeyin."
            : null;

    // A list read by position (offset or page number) with no stable order the marketplace documents: Hepsiburada's
    // listings (offset/limit only), n11's product query, Trendyol's catalog pages and PTT AVM's product list (page numbers).
    // Such a list can move under a read: a listing read twice while another is never read (Hepsiburada, 8 Dec 2026). Not
    // Shopify (cursor) or Pazarama's approved list (the marketplace's own cursor).
    public static bool ReadByPosition(string platformCode) => platformCode is PlatformCodes.Hepsiburada or PlatformCodes.N11 or PlatformCodes.Trendyol or PlatformCodes.PttAvm;

    // A listing code that names one listing, so a code read again in one run is the same listing read again, never a
    // second listing: Shopify's variant id and Hepsiburada's hepsiburadaSku ("Listinglerin Hepsiburada tarafındaki uniqueId
    // değeridir", Listing Bilgilerini Çekme). Elsewhere two listings may carry one code (live, every Trendyol read of 1-8 Dec
    // 2026 gave the same 198 codes twice, a steady count, not a moving list) and stay two listings.
    public static bool OneListingPerCode(string platformCode) => platformCode is PlatformCodes.Shopify or PlatformCodes.Hepsiburada;

    // Where a comparison's read records the sale state of the links it names (VariantLinkBookkeeping.RecordSaleStatesOnly): the
    // marketplaces whose list names each variant's own sale state under the link's code (PlatformProfile.ListsVariantSaleState).
    public static bool RecordsSaleState(string platformCode) => PlatformProfile.TryOf(platformCode)?.ListsVariantSaleState == true;

    // Whether a read by position saw its list move between two pages: the marketplace named another total than the page
    // before (a listing added or removed meanwhile shifts every later position).
    public static bool TotalMoved(int pagesRead, int? totalBefore, int? totalNow) =>
        pagesRead > 0 && totalBefore is { } before && totalNow is { } now && before != now;

    // The state of a variant whose only listing is not live: the approval state the marketplace named, never a guess.
    public static string NotApprovedNote(string? approvalStatus, string? rejectionReason) => approvalStatus switch
    {
        "REJECTED" => string.IsNullOrWhiteSpace(rejectionReason) ? MarketplaceComparisonNotes.Rejected : $"{MarketplaceComparisonNotes.Rejected}: {rejectionReason.Trim()}",
        "PENDING_APPROVAL" => MarketplaceComparisonNotes.PendingApproval,
        _ => MarketplaceComparisonNotes.ApprovalUnknown
    };

    // What may make a stock difference only momentary, written beside it (the row is kept as read, never hidden).
    public static string? StockNote(bool sendInFlight, bool sendPending, DateTimeOffset? lastSentAt, DateTimeOffset? lastOrderActivityAt, DateTimeOffset runStartedAt, bool unsendable = false)
    {
        var notes = new List<string>();
        if (sendInFlight) notes.Add("Fiyat-stok gönderimi yolda");
        // The offer cannot go until the owner fixes it: nothing waits, and Sorunlar says why.
        else if (unsendable) notes.Add("Bu teklif gönderilemiyor, nedeni Sorunlar'da");
        else if (sendPending) notes.Add("Panel stoğu değişti, gönderim bekliyor");
        if (lastSentAt is { } sent && sent >= runStartedAt) notes.Add("Okuma sırasında stok gönderildi");
        if (lastOrderActivityAt is { } activity && activity >= runStartedAt - OrderActivityMargin) notes.Add("Okuma sırasında sipariş veya iptal var: fark geçici olabilir");
        return notes.Count == 0 ? null : string.Join("; ", notes);
    }
}

public sealed record StockCellOutcome(string Outcome, string? Direction, decimal? Difference, string? Note);

// One compared field of a variant row (stored as JSON beside the row): its outcome (SAME, DIFFERENT or UNREADABLE), the
// panel's value as the send would carry it, the marketplace's as read, and why it is unreadable when it is.
public sealed record MarketplaceComparisonCell(string Field, string Outcome, string? Panel, string? Marketplace, string? Note);

public sealed record MarketplaceComparisonCellView(string Field, string FieldLabel, string Outcome, string? Panel, string? Marketplace, string? Note);

public static class MarketplaceComparisonFields
{
    public const string Stock = "STOCK";
    public const string SalePrice = "SALE_PRICE";
    public const string ListPrice = "LIST_PRICE";
    public const string Barcode = "BARCODE";
    public const string StockCode = "STOCK_CODE";
    public const string SaleState = "SALE_STATE";
    public const string Title = "TITLE";
    public const string Vat = "VAT";
    public const string Brand = "BRAND";
    public const string Category = "CATEGORY";
    public const string VariantValues = "VARIANT_VALUES";
    public const string ImageCount = "IMAGE_COUNT";
    public const string Desi = "DESI";
    public const string Description = "DESCRIPTION";

    // The order of the start window, the chips and the Excel columns.
    public static readonly IReadOnlyList<string> All = [Stock, SalePrice, ListPrice, Barcode, StockCode, SaleState, Title, Vat, Brand, Category, VariantValues, ImageCount, Desi, Description];

    public static string Label(string field) => field switch
    {
        Stock => "Stok",
        SalePrice => "Satış Fiyatı",
        ListPrice => "Liste Fiyatı",
        Barcode => "Barkod",
        StockCode => "Stok Kodu",
        SaleState => "Satış Durumu",
        Title => "Ürün Adı",
        Vat => "KDV",
        Brand => "Marka",
        Category => "Kategori",
        VariantValues => "Varyant Değerleri",
        ImageCount => "Görsel Sayısı",
        Desi => "Desi",
        Description => "Açıklama",
        _ => field
    };

    private static readonly string[] Platforms = [PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify];

    // The one table of what each marketplace's catalog read gives (the adapters' ListCatalogAsync mappers, 2 Dec 2026):
    // null when the field compares there, else why not. Stock: Trendyol quantity, Hepsiburada availableStock, n11 quantity,
    // Pazarama stockCount, PTT AVM Miktar, Shopify the "available" quantity of the variant's one active location (read per
    // variant beside the catalog page, the location the stock send writes to).
    public static string? Unavailable(string? platformCode, string field)
    {
        if (platformCode is null || !Platforms.Contains(platformCode) || !All.Contains(field)) return UnavailableText;
        return (platformCode, field) switch
        {
            (PlatformCodes.PttAvm, ListPrice) => "PTT AVM tek fiyat tutar; okumada liste fiyatı yok.",
            (PlatformCodes.Shopify, SaleState) => "Shopify okuması etkin ürünün satış kanalında yayında olup olmadığını vermiyor.",
            (PlatformCodes.Shopify, Vat) => "Shopify okumasında KDV oranı yok.",
            (PlatformCodes.PttAvm, Brand) => "PTT AVM okumasında marka yok.",
            (PlatformCodes.Shopify, Category) => "Shopify kategorisi panel kategori eşlemesinden gönderilmiyor.",
            (PlatformCodes.Shopify, Desi) => "Shopify okumasında desi yok.",
            _ => null
        };
    }

    public static bool Available(string? platformCode, string field) => Unavailable(platformCode, field) is null;

    public const string UnavailableText = "Bu pazaryeri bu alan için henüz karşılaştırılamıyor.";
}
public static class MarketplaceComparisonStatuses
{
    public const string Pending = "PENDING";
    public const string Running = "RUNNING";
    public const string Completed = "COMPLETED";
    public const string Failed = "FAILED";
    public const string Cancelled = "CANCELLED";

    public static bool Open(string status) => status is Pending or Running;
}

// Why a comparison run was made (MarketplaceComparisonRun.Purpose): null is one the owner started by hand; the nightly
// reconciliation's read and proof, and the price read before many late offers are opened (LateOfferPrices), keep their own
// history (MarketplaceComparisonRetention).
public static class MarketplaceComparisonPurposes
{
    public const string Manual = "MANUAL";
    public const string NightlyRead = "NIGHTLY_READ";
    public const string NightlyVerify = "NIGHTLY_VERIFY";
    public const string OfferPrices = "OFFER_PRICES";

    // The retention group of a stored purpose: null and anything unknown count as the owner's own.
    public static string Group(string? purpose) => purpose is NightlyRead or NightlyVerify or OfferPrices ? purpose : Manual;
}

public static class MarketplaceComparisonOutcomes
{
    public const string Same = "SAME";
    public const string Different = "DIFFERENT";
    // A difference on a listing the stock send skips: sending again would not change it.
    public const string Skipped = "SKIPPED";
    public const string Unreadable = "UNREADABLE";
    // The panel's offer on this marketplace is not active (or there is none): the send puts nothing there; both values shown.
    public const string PassiveOffer = "PASSIVE_OFFER";
    // A further listing of a variant whose first listing was compared: named beside it with that listing's code.
    public const string SecondListing = "SECOND_LISTING";
    // A linked variant whose listing is awaiting approval or was rejected (and none of its listings is live): its state is
    // named; it is not missing on the marketplace (scan O-4).
    public const string NotApproved = "NOT_APPROVED";
    public const string Unmatched = "UNMATCHED";
    public const string Missing = "MISSING";
}

public static class MarketplaceComparisonDirections
{
    // The marketplace shows more than the panel would send: it can sell what is not there.
    public const string MarketplaceHigher = "MARKETPLACE_HIGHER";
    public const string MarketplaceLower = "MARKETPLACE_LOWER";
    // A listing no panel variant carries that holds stock: the marketplace sells what the panel does not know.
    public const string MarketplaceOnSale = "MARKETPLACE_ON_SALE";
}

public static class MarketplaceComparisonNotes
{
    public const string NoStockInAnswer = "Pazaryeri yanıtında stok yok";
    public const string NoInventory = "Panelde stok kaydı yok";
    public const string NoActiveOffer = "Bu pazaryerinde aktif teklif yok";
    public const string PassiveOfferNote = "Paneldeki teklif pasif: stok gönderilmiyor";
    public const string NoOfferNote = "Panelde bu pazaryeri için teklif yok: stok gönderilmiyor";
    public const string OnSaleNotInPanel = "Pazaryerinde satışta, panelde yok";
    public const string MarketplaceFulfilled = "Stok pazaryeri deposunda";
    public const string MultiLocation = "Pazaryerinde birden çok stok konumu var";
    public const string ShopifyNoActiveLocation = "Shopify'da bu varyantın etkin stok konumu yok: stok gönderimi reddeder";
    public const string ShopifyNotTracked = "Shopify bu varyantın stoğunu izlemiyor: stok gönderimi reddeder";
    public const string NoPanelValue = "Panelde gönderilecek değer yok";
    public const string NoMarketplaceValue = "Pazaryeri yanıtında bu değer yok";
    public const string NoMapping = "Panelde bu pazaryeri için doğrulanmış eşleme yok";
    public const string HepsiburadaLinkUnverified = "Hepsiburada eşleşmesinde doğrulanmış merchantSku/hbSku yok: stok gönderimi bu ilanı atlıyor";
    public const string Ambiguous = "Birden çok panel varyantına uyuyor";
    public const string Duplicate = "Aynı varyantın ikinci ilanı";
    public const string NoLink = "Panelde eşleşen varyant yok";
    public const string NotListed = "Bağlı, ama okumada pazaryerinde görülmedi";
    // A linked variant a read whose list moved under it, or came with a page the adapter could not read whole, did not see (MarketplaceComparisonRun.ListShifts): unknown, never
    // "Pazaryerinde Yok"; the plans treat it as the missing one they replace (sent by the deep run, held hourly).
    public const string ListShifted = "Okunamadı: pazaryeri listesi okuma sırasında kaydı ya da eksik geldi (bir ilan iki kez geldi, ilan sayısı değişti ya da bir ürün okunamadı); bu bağlı ilan okunmamış olabilir, \"Pazaryerinde Yok\" sayılmadı";
    public const string PendingApproval = "Onay Bekliyor";
    public const string PttModelValuesOnly = "PTT AVM bu modelin renk ve bedenlerini ayrı listeliyor: model pazaryerinde var, varyant başına stok ve fiyat okunamıyor";
    public const string Rejected = "Reddedildi";
    public const string ApprovalUnknown = "Onaylanmamış ilan; pazaryeri onay durumunu belirtmedi";
    public const string LinkSkipped = "Bağ pazaryerinde bulunamadı/reddedildi: stok gönderimi bu ilanı atlıyor";
    public const string ListingArchived = "İlan pazaryerinde arşivde: stok gönderimi satışı açmaz";
    public const string ListingClosed = "İlan pazaryerinde satışa kapalı: stok gönderimi satışı açmaz";
    // SaleClosedPriceStock (owner, 20 Dec 2026): Trendyol refuses every price and stock write of a blacklisted listing.
    public const string SaleClosedRefused = "İlan pazaryerinde kara listede: pazaryeri fiyat ve stok güncellemesini reddeder, gönderilmez";
    // MarketplaceComparisonPolicy.DiscountShown (owner, 20 Dec 2026; n11): the price shown is a campaign's or a discount's.
    public const string MarketplaceDiscountShown = "Pazaryeri satış fiyatını, kabul ettiği panel fiyatının altında gösteriyor (kampanya ya da indirim): satıcı fiyatı okunamadı, yeniden gönderilmez";
}

// İşlem Takibi › Pazaryeri Karşılaştırması: the start window, the runs and a run's result.
public sealed record MarketplaceComparisonFieldOption(string Field, string Label, bool Available, string? UnavailableText);

public sealed record MarketplaceComparisonConnectionOption(Guid ConnectionId, string ConnectionName, string PlatformCode, IReadOnlyList<MarketplaceComparisonFieldOption> Fields, bool Running);

// ProductIds: Ürünler › Pazaryeriyle Karşılaştır, the chosen cards; the run compares their models (every colour of each)
// only. Null or empty: every product.
public sealed record StartMarketplaceComparisonCommand(IReadOnlyList<Guid> ConnectionIds, IReadOnlyList<string> Fields, IReadOnlyList<Guid>? ProductIds = null);

public sealed record MarketplaceComparisonRunView(
    Guid Id,
    Guid BatchId,
    Guid ConnectionId,
    string ConnectionName,
    string PlatformCode,
    string Scope,
    IReadOnlyList<string> Fields,
    string Status,
    string StatusLabel,
    Guid? JobId,
    int PagesRead,
    int? TotalListings,
    int ListingsRead,
    int Same,
    int Different,
    int Unmatched,
    int? Missing,
    int Unreadable,
    int Skipped,
    int PassiveOffer,
    int SecondListing,
    int NotApproved,
    string? Error,
    int ScopeModelCount,
    bool CancelRequested,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    // The retention removed its detailed rows; the summary figures stay.
    bool RowsPurged = false,
    // The connection's previous completed run of the same scope and fields (the card's change figures); null when none.
    MarketplaceComparisonPreviousRun? Previous = null,
    // The retention in force: the runs a connection keeps, and how many of them keep their rows.
    int RetentionRunsKept = 0,
    int RetentionRowsKept = 0,
    // An hourly check's read keeps no "same" rows (PRF-011; every other result stays listed): they are counted
    // (Same) but not listed, and a group's stock totals would miss them.
    bool SameRowsDropped = false,
    // On the list only: how many older results the connection's history holds (MarketplaceComparisonRunPage).
    int? HistoryCount = null);

// One page of a connection's older results, newest first: the owner's own and the stock and price check's reads of the last days.
public sealed record MarketplaceComparisonRunPage(IReadOnlyList<MarketplaceComparisonRunView> Items, int Page, int PageSize, int TotalCount);

public sealed record MarketplaceComparisonPreviousRun(Guid Id, DateTimeOffset CreatedAt, int Same, int Different, int Skipped, int Unmatched, int? Missing, int Unreadable, int PassiveOffer, int SecondListing, int NotApproved);

public sealed record MarketplaceComparisonStarted(Guid BatchId, IReadOnlyList<MarketplaceComparisonRunView> Runs);

public sealed record MarketplaceComparisonRowView(
    Guid Id,
    string Outcome,
    string OutcomeLabel,
    string? Field,
    string? FieldLabel,
    string? Direction,
    Guid? VariantId,
    Guid? ProductId,
    string? ModelCode,
    string? Sku,
    string? Barcode,
    string? Title,
    string? PanelValue,
    string? MarketplaceValue,
    decimal? Difference,
    string? Note,
    string? ExternalCode,
    Guid? ModelId = null,
    string? Brand = null,
    string? Colour = null,
    string? Size = null,
    IReadOnlyList<MarketplaceComparisonCellView>? Cells = null,
    IReadOnlyList<string>? DifferingFields = null);

// The result grouped as the owner reads it (1 Dec 2026: "aynı model kodlarını grupla, renkleri de grupla"): models (brand +
// model code), colours inside a model, variants (sizes) under their colour. Counts and stock totals cover every row of the
// group; Rows only those the filter keeps. Groups with a difference come first and open. Listings without a panel match
// are their own section (Unmatched), grouped by the marketplace's model code and colour.
public sealed record MarketplaceComparisonCounts(int Same, int Different, int Skipped, int Unreadable, int PassiveOffer, int SecondListing, int Unmatched, int Missing, int OnSale, int NotApproved = 0);

public sealed record MarketplaceComparisonColourGroup(string Key, string? Colour, string? Title, MarketplaceComparisonCounts Counts, decimal PanelTotal, decimal MarketplaceTotal, bool HasDifference, IReadOnlyList<MarketplaceComparisonRowView> Rows);

public sealed record MarketplaceComparisonModelGroup(string Key, string? ModelCode, string? Brand, MarketplaceComparisonCounts Counts,
    decimal PanelTotal, decimal MarketplaceTotal, bool HasDifference, IReadOnlyList<MarketplaceComparisonColourGroup> Colours);

public sealed record MarketplaceComparisonGroups(IReadOnlyList<MarketplaceComparisonModelGroup> Models, IReadOnlyList<MarketplaceComparisonModelGroup> Unmatched, int RowCount, bool Truncated);

// The rows' filters: Outcomes a comma list of MarketplaceComparisonOutcomes (none: every outcome but SAME), Direction a
// MarketplaceComparisonDirections value, Search a model code, stock code, barcode or title.
// Field: only rows where that field differs.
public sealed record MarketplaceComparisonRowQuery(IReadOnlyList<string>? Outcomes = null, string? Direction = null, string? Search = null, string? Field = null);

public sealed record MarketplaceComparisonRowPage(IReadOnlyList<MarketplaceComparisonRowView> Items, int Page, int PageSize, int TotalCount);

public sealed record MarketplaceComparisonExport(byte[] Content, string FileName);

public interface IMarketplaceComparisonService
{
    Task<IReadOnlyList<MarketplaceComparisonConnectionOption>> OptionsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonStarted>> StartAsync(Guid tenantId, Guid? userId, StartMarketplaceComparisonCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MarketplaceComparisonRunView>> RunsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<MarketplaceComparisonRunPage> HistoryAsync(Guid tenantId, Guid connectionId, int page, int pageSize, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonRunView>> RunAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonRunView>> CancelAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonRowPage>> RowsAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, int page, int pageSize, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonGroups>> GroupsAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonExport>> ExportAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, CancellationToken cancellationToken);
}
