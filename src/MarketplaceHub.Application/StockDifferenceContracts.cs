namespace MarketplaceHub.Application;

// İşlem Takibi › Stok Farkları (phase A, read only): what the last stock check (STOCK_CHECK) found per marketplace.

// One connection's card. Compared = MATCH + PENDING + DIFFERENT; Different counts the confirmed differences (two reads in
// a row), split by direction; Pending were seen once; Held could not be compared at this read; NotComparable cannot be
// compared at all (no stock in the answer, stock kept by the marketplace, several locations, no active offer).
public sealed record StockDifferenceSummaryView(
    Guid ConnectionId,
    string ConnectionName,
    string PlatformCode,
    bool Supported,
    int Compared,
    int Matching,
    int Different,
    int MarketplaceHigher,
    int MarketplaceLower,
    int Passive,
    int Pending,
    int Held,
    int NotComparable,
    int Unmatched,
    DateTimeOffset? LastReadAt,
    bool Running);

public sealed record StockDifferenceRowView(
    Guid ConnectionId,
    string ConnectionName,
    string PlatformCode,
    Guid VariantId,
    Guid ProductId,
    string? ModelCode,
    string Sku,
    string? Barcode,
    string Title,
    string? OptionSignature,
    string State,
    string StateLabel,
    string? Direction,
    string? DirectionLabel,
    string? Reason,
    string? ReasonLabel,
    decimal? MarketplaceQuantity,
    decimal? PanelQuantity,
    decimal? Difference,
    DateTimeOffset? DifferentSince,
    DateTimeOffset ObservedAt,
    DateTimeOffset? LastSentAt,
    decimal? LastSentQuantity,
    string? ExternalCode);

public sealed record StockUnmatchedListingView(
    Guid ConnectionId,
    string ConnectionName,
    string PlatformCode,
    string ExternalCode,
    string? Barcode,
    string? Sku,
    string? Title,
    decimal? Quantity,
    string Reason,
    DateTimeOffset ObservedAt);

// The list's filters. States: a comma list of StockCheckStates (default: DIFFERENT and PENDING, the differences);
// Directions: a comma list of StockCheckDirections; Search: model code, stock code, barcode or title.
public sealed record StockDifferenceQuery(
    Guid? ConnectionId = null,
    IReadOnlyList<string>? Platforms = null,
    IReadOnlyList<string>? States = null,
    IReadOnlyList<string>? Directions = null,
    string? Search = null);

public sealed record StockDifferencePage<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public sealed record StockDifferenceExport(byte[] Content, string FileName);

public interface IStockDifferenceService
{
    Task<IReadOnlyList<StockDifferenceSummaryView>> SummaryAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<StockDifferencePage<StockDifferenceRowView>> ListAsync(Guid tenantId, StockDifferenceQuery query, int page, int pageSize, CancellationToken cancellationToken);
    Task<StockDifferencePage<StockUnmatchedListingView>> UnmatchedAsync(Guid tenantId, Guid? connectionId, int page, int pageSize, CancellationToken cancellationToken);
    // The list under the same filters as one workbook (at most MaximumExportRows rows), with the unmatched listings on a second sheet.
    Task<StockDifferenceExport> ExportAsync(Guid tenantId, StockDifferenceQuery query, CancellationToken cancellationToken);
}

public static class StockDifferenceLimits
{
    public const int MaximumExportRows = 50_000;
}
