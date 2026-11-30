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
    // The runs a connection keeps; a new start removes the older ones.
    public const int RunsKept = 5;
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

    // What may make a stock difference only momentary, written beside it (the row is kept as read, never hidden).
    public static string? StockNote(bool sendInFlight, bool sendPending, DateTimeOffset? lastSentAt, DateTimeOffset? lastOrderActivityAt, DateTimeOffset runStartedAt)
    {
        var notes = new List<string>();
        if (sendInFlight) notes.Add("Fiyat-stok gönderimi yolda");
        if (sendPending) notes.Add("Panel stoğu değişti, gönderim bekliyor");
        if (lastSentAt is { } sent && sent >= runStartedAt) notes.Add("Okuma sırasında stok gönderildi");
        if (lastOrderActivityAt is { } activity && activity >= runStartedAt - OrderActivityMargin) notes.Add("Okuma sırasında sipariş veya iptal var: fark geçici olabilir");
        return notes.Count == 0 ? null : string.Join(" · ", notes);
    }
}

public sealed record StockCellOutcome(string Outcome, string? Direction, decimal? Difference, string? Note);

public static class MarketplaceComparisonFields
{
    public const string Stock = "STOCK";

    public static readonly IReadOnlyList<string> All = [Stock];

    public static string Label(string field) => field switch
    {
        Stock => "Stok",
        _ => field
    };

    // Slice 1 (owner, 30 Nov 2026: "İlk Trendyol ile panel stoğunu kıyasla"): the stock on Trendyol. The other marketplaces'
    // reads carry the stock too (Hepsiburada availableStock, n11 quantity, Pazarama stockCount, PTT AVM Miktar, Shopify
    // inventoryQuantity) and follow in the next slice with the other fields.
    public static bool Available(string? platformCode, string field) => field == Stock && platformCode == "TRENDYOL";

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

public static class MarketplaceComparisonOutcomes
{
    public const string Same = "SAME";
    public const string Different = "DIFFERENT";
    // A difference on a listing the stock send skips: sending again would not change it.
    public const string Skipped = "SKIPPED";
    public const string Unreadable = "UNREADABLE";
    public const string Unmatched = "UNMATCHED";
    public const string Missing = "MISSING";
}

public static class MarketplaceComparisonDirections
{
    // The marketplace shows more than the panel would send: it can sell what is not there.
    public const string MarketplaceHigher = "MARKETPLACE_HIGHER";
    public const string MarketplaceLower = "MARKETPLACE_LOWER";
}

public static class MarketplaceComparisonNotes
{
    public const string NoStockInAnswer = "Pazaryeri yanıtında stok yok";
    public const string NoInventory = "Panelde stok kaydı yok";
    public const string NoActiveOffer = "Bu pazaryerinde aktif teklif yok";
    public const string MarketplaceFulfilled = "Stok pazaryeri deposunda";
    public const string MultiLocation = "Pazaryerinde birden çok stok konumu var";
    public const string Ambiguous = "Birden çok panel varyantına uyuyor";
    public const string Duplicate = "Aynı varyantın ikinci ilanı";
    public const string NoLink = "Panelde eşleşen varyant yok";
    public const string NotListed = "Bağlı, ama okumada pazaryerinde görülmedi";
    public const string LinkSkipped = "Bağ pazaryerinde bulunamadı/reddedildi: stok gönderimi bu ilanı atlıyor";
    public const string ListingArchived = "İlan pazaryerinde arşivde: stok gönderimi satışı açmaz";
    public const string ListingClosed = "İlan pazaryerinde satışa kapalı: stok gönderimi satışı açmaz";
}

// İşlem Takibi › Pazaryeri Karşılaştırması: the start window, the runs and a run's result.
public sealed record MarketplaceComparisonFieldOption(string Field, string Label, bool Available, string? UnavailableText);

public sealed record MarketplaceComparisonConnectionOption(Guid ConnectionId, string ConnectionName, string PlatformCode, IReadOnlyList<MarketplaceComparisonFieldOption> Fields, bool Running);

public sealed record StartMarketplaceComparisonCommand(IReadOnlyList<Guid> ConnectionIds, IReadOnlyList<string> Fields);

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
    string? Error,
    bool CancelRequested,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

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
    string? ExternalCode);

// The rows' filters: Outcomes a comma list of MarketplaceComparisonOutcomes (none: every outcome but SAME), Direction a
// MarketplaceComparisonDirections value, Search a model code, stock code, barcode or title.
public sealed record MarketplaceComparisonRowQuery(IReadOnlyList<string>? Outcomes = null, string? Direction = null, string? Search = null);

public sealed record MarketplaceComparisonRowPage(IReadOnlyList<MarketplaceComparisonRowView> Items, int Page, int PageSize, int TotalCount);

public sealed record MarketplaceComparisonExport(byte[] Content, string FileName);

public interface IMarketplaceComparisonService
{
    Task<IReadOnlyList<MarketplaceComparisonConnectionOption>> OptionsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonStarted>> StartAsync(Guid tenantId, Guid? userId, StartMarketplaceComparisonCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MarketplaceComparisonRunView>> RunsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonRunView>> RunAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonRunView>> CancelAsync(Guid tenantId, Guid runId, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonRowPage>> RowsAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, int page, int pageSize, CancellationToken cancellationToken);
    Task<ServiceResult<MarketplaceComparisonExport>> ExportAsync(Guid tenantId, Guid runId, MarketplaceComparisonRowQuery query, CancellationToken cancellationToken);
}
