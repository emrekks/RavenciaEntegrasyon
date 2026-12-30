namespace MarketplaceHub.Application;

// Marketplace commission tariffs the seller uploads (Trendyol's weekly "komisyon tarifesi" export): the price bands and
// the commission rate of each band for a period. They tell which rate a sale pays when the order itself does not say,
// and which price earns a lower rate. Nothing is sent to the marketplace.
public static class CommissionTariffPlatforms
{
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PlatformCodes.Trendyol };
    public static bool Supports(string? platformCode) => platformCode is not null && Supported.Contains(platformCode);
}

public sealed record CommissionTariffView(
    Guid Id,
    string PlatformCode,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    string PeriodText,
    string FileName,
    DateTimeOffset UploadedAt,
    int RowCount,
    int MatchedRowCount,
    bool IsCurrent,
    // The file's name for the period ("3 Gün"; null when it names none) and the file the period came from: the periods
    // of one file (Trendyol's "3 Gün" and "4 Gün" of a week) share a GroupId, the Id of the file's first period.
    string? PeriodLabel = null,
    Guid? GroupId = null,
    // The period as the file itself gives it ("15 Aralık 08.00-18 Aralık 07.59", end exclusive), null when its text does
    // not read. PeriodStart/PeriodEnd are the validity the seller picked, which every calculation uses; the panel warns
    // when the two differ.
    DateTimeOffset? FilePeriodStart = null,
    DateTimeOffset? FilePeriodEnd = null);

public sealed record CommissionTariffUploadResult(IReadOnlyList<CommissionTariffView> Tariffs, int ImportedRows, int SkippedRows, bool AlreadyUploaded, IReadOnlyList<string> Warnings);

public sealed record CommissionBandView(int Tier, decimal? Min, decimal? Max, decimal Rate);

// CurrentTier / CurrentBandRate: the band the row's commission-basis price falls in by the tariff's own limits (null when
// it falls in none). NextLowerBand: the nearest band with a lower rate and the highest price that still earns it.
public sealed record CommissionTariffRowView(
    Guid Id,
    string Barcode,
    string? SellerSku,
    string? ModelCode,
    string? ProductName,
    string? Size,
    decimal? BasisPrice,
    decimal? CurrentSalePrice,
    decimal? CurrentRate,
    int? CurrentTier,
    decimal? CurrentBandRate,
    IReadOnlyList<CommissionBandView> Bands,
    CommissionBandView? NextLowerBand,
    bool MatchesPanel,
    decimal? CostPrice = null,
    IReadOnlyList<CommissionChoiceView>? Choices = null,
    int? RecommendedTier = null,
    string? ImageUrl = null,
    // The colour of the panel variant with the row's barcode (else seller SKU), from its options ("Renk: Bej"); the table
    // groups a model's rows by it.
    string? Color = null,
    // The stock the file gives (STOK); null in a tariff uploaded before it was read.
    decimal? Stock = null);

// What one unit sold at a price pays besides its commission, costed as the order profit report costs an order Trendyol
// has not settled yet: the product cost, the store's cargo and service fee (typed for the store, else the panel's estimate), the withholding tax (1 % of
// the VAT-free price) and the net VAT (the sale's VAT less the VAT in the cost, the commission, the cargo and the fee;
// negative when the expenses carry more). VatRate: the product's VAT rate the sale and the cost are taken at.
public sealed record UnitProfitCostsView(decimal Cost, decimal Cargo, decimal ServiceFee, decimal Stoppage, decimal NetVat, decimal VatRate);

// One band as a price the seller can pick (CommissionTariffBands.TargetPrice), its commission and the profit the price
// leaves after the commission and Costs (null without a cost, the product's VAT rate or a known cargo).
// RecommendedTier: the band that leaves the most.
public sealed record CommissionChoiceView(int Tier, decimal Price, decimal Rate, decimal Commission, decimal? Remaining, UnitProfitCostsView? Costs = null);

// The seller's picks for a tariff's Excel: a pick for every row, and row by row picks over it (a band, a price of their
// own, or neither: that row left out). The pick for every row is one band ("tier" with Tier), or the band leaving the
// most ("amount") or the largest profit on its cost ("rate"); with MinRate (per cent of the cost) or MinAmount (lira)
// a row whose pick leaves less is left out, with MaxRate or MaxAmount one whose pick leaves more.
public sealed record CommissionTariffExportRequest(string? Bulk, int? Tier, IReadOnlyList<CommissionTariffChoice>? Choices, decimal? MinRate = null, decimal? MinAmount = null,
    decimal? MaxRate = null, decimal? MaxAmount = null);

// Which rows a page lists: by the band their price is in now (1-4), whether the panel has their cost, and by the file's
// own name, barcode (or seller SKU), model code, stock range, category and brand. Sort orders the models by their name
// ("name"), their lowest current price ("price") or the most a band leaves after commission and cost ("tier1"-"tier4");
// without it the models run by name as before. ProfitTier with a least or most profit (lira) or profit on cost (per
// cent) keeps the variants whose price in that band leaves that much (Fiyat Aralığı). Barcodes keeps exactly those
// rows: the 7-day view reads the other period's rows of the products on its page.
public sealed record CommissionTariffRowFilter(int? Tier, bool? HasCost, string? Name = null, string? Barcode = null, string? ModelCode = null,
    decimal? MinStock = null, decimal? MaxStock = null, string? Category = null, string? Brand = null, string? Sort = null, bool Descending = false,
    int? ProfitTier = null, decimal? MinProfit = null, decimal? MaxProfit = null, decimal? MinShare = null, decimal? MaxShare = null,
    IReadOnlyList<string>? Barcodes = null)
{
    public bool FiltersProfit => ProfitTier is not null && (MinProfit ?? MaxProfit ?? MinShare ?? MaxShare) is not null;
}

// The categories and brands a tariff's rows carry, for the list's filters.
public sealed record CommissionTariffFacets(IReadOnlyList<string> Categories, IReadOnlyList<string> Brands);
public sealed record CommissionTariffChoice(Guid RowId, int? Tier, decimal? Price);
// The Excel of the picks: Trendyol's own tariff workbook with each picked row's price in "YENİ TSF (FİYAT GÜNCELLE)" and
// its period in "Tarife Seçimi". FromSourceFile: false when the uploaded file is not kept (a tariff uploaded before
// files were kept) and the workbook is written again from the stored rows. The file carries the picks of every period
// of the tariff's file; Conflicts counts the rows picked at different prices in two periods, where the file (one price
// per row) took the exported period's pick.
public sealed record CommissionTariffExportFile(byte[] Content, string FileName, int Rows, bool FromSourceFile = true, int Conflicts = 0);

// The seller's saved picks on a tariff (as the export request carries them) and when they were last saved.
public sealed record CommissionTariffSelectionView(string? Bulk, int? Tier, decimal? MinRate, decimal? MinAmount, decimal? MaxRate, decimal? MaxAmount,
    IReadOnlyList<CommissionTariffChoice> Choices, DateTimeOffset? UpdatedAt);

// A page of models: Items are every variant of the page's models; TotalCount and PageSize count models.
public sealed record CommissionTariffRowPage(IReadOnlyList<CommissionTariffRowView> Items, int TotalCount, int Page, int PageSize)
{
    /// <summary>Unified paging (API-GUVENLIK-8): the cursor of the next page, null on the last page or where the order is not total.</summary>
    public string? NextCursor { get; init; }

    /// <summary>Unified paging: whether a page follows this one.</summary>
    public bool HasMore { get; init; }
}

// The days a tariff is valid for, picked by the seller: whole Istanbul calendar days, From and To both included.
public sealed record CommissionTariffValidDays(DateOnly From, DateOnly To);

// PUT …/commission-tariffs/{id}/period: the tariff's new validity days. WholeFile moves the outer bounds of every period
// of the tariff's file (its first period's start and its last one's end, as an upload with dates does); without it only
// this period moves, and it may not overlap the file's other periods.
public sealed record CommissionTariffPeriodRequest(DateOnly? ValidFrom, DateOnly? ValidTo, bool WholeFile = false);


public interface ICommissionTariffService
{
    // With validDays the file's periods cover those days (the outer bounds of a file with several periods) instead of
    // the dates the file gives; the same file uploaded again with days moves the stored tariff to them.
    Task<ServiceResult<CommissionTariffUploadResult>> UploadAsync(Guid tenantId, Guid? userId, Guid connectionId, string fileName, Stream content, CommissionTariffValidDays? validDays, string correlationId, CancellationToken cancellationToken);
    // Moves the tariff (or with wholeFile its file's outer bounds) to the picked days; answers the file's periods.
    Task<ServiceResult<IReadOnlyList<CommissionTariffView>>> UpdatePeriodAsync(Guid tenantId, Guid? userId, Guid connectionId, Guid tariffId,
        CommissionTariffValidDays validDays, bool wholeFile, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<IReadOnlyList<CommissionTariffView>>> ListAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken);
    Task<ServiceResult<CommissionTariffRowPage>> RowsAsync(Guid tenantId, Guid connectionId, Guid tariffId, string? search, int page, int pageSize, CommissionTariffRowFilter filter, CancellationToken cancellationToken);
    // Deletes the tariff with every other period of its file.
    Task<ServiceResult<bool>> DeleteAsync(Guid tenantId, Guid? userId, Guid connectionId, Guid tariffId, string correlationId, CancellationToken cancellationToken);
    Task<ServiceResult<CommissionTariffFacets>> FacetsAsync(Guid tenantId, Guid connectionId, Guid tariffId, CancellationToken cancellationToken);
    // Without picks in the request (no Bulk and no Choices) the saved picks are written.
    Task<ServiceResult<CommissionTariffExportFile>> ExportAsync(Guid tenantId, Guid connectionId, Guid tariffId, CommissionTariffExportRequest request, CancellationToken cancellationToken);
    Task<ServiceResult<CommissionTariffSelectionView>> SelectionAsync(Guid tenantId, Guid connectionId, Guid tariffId, CancellationToken cancellationToken);
    // Replaces the saved picks with the request's (rows not in the tariff are dropped); no Bulk and no Choices clears them.
    Task<ServiceResult<CommissionTariffSelectionView>> SaveSelectionAsync(Guid tenantId, Guid? userId, Guid connectionId, Guid tariffId, CommissionTariffExportRequest request, CancellationToken cancellationToken);
}

