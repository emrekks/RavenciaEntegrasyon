using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// İşlem Takibi › Stok Farkları (phase A): reads what the stock checks stored (channel_stock_comparisons,
// channel_unmatched_listings, the STOCK_CHECK_STATE cursors). Read only, tenant-scoped on every query.
public sealed class StockDifferenceService(AppDbContext db) : IStockDifferenceService
{
    private static readonly string[] DefaultStates = [StockCheckStates.Different, StockCheckStates.Pending];

    public async Task<IReadOnlyList<StockDifferenceSummaryView>> SummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
            .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
            .Select(x => new { x.Id, x.DisplayName, x.PlatformCode })
            .ToListAsync(cancellationToken);
        if (connections.Count == 0) return [];
        var ids = connections.Select(x => x.Id).ToArray();
        var groups = await db.ChannelStockComparisons.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId))
            .GroupBy(x => new { x.ConnectionId, x.State, x.Direction })
            .Select(group => new { group.Key.ConnectionId, group.Key.State, group.Key.Direction, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var unmatched = await db.ChannelUnmatchedListings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId))
            .GroupBy(x => x.ConnectionId)
            .Select(group => new { ConnectionId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(x => x.ConnectionId, x => x.Count, cancellationToken);
        var states = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && x.ResourceType == StockCheckPolicy.StateCursorResource)
            .Select(x => new { x.ConnectionId, x.OpaqueCursor })
            .ToListAsync(cancellationToken);
        return connections.Select(connection =>
        {
            var rows = groups.Where(x => x.ConnectionId == connection.Id).ToList();
            int Count(string state, string? direction = null) => rows.Where(x => x.State == state && (direction is null || x.Direction == direction)).Sum(x => x.Count);
            var state = StockCheckState.Parse(states.FirstOrDefault(x => x.ConnectionId == connection.Id)?.OpaqueCursor);
            var matching = Count(StockCheckStates.Match);
            var different = Count(StockCheckStates.Different);
            var pending = Count(StockCheckStates.Pending);
            return new StockDifferenceSummaryView(connection.Id, connection.DisplayName, connection.PlatformCode, StockCheckPolicy.Supports(connection.PlatformCode),
                matching + different + pending, matching, different,
                Count(StockCheckStates.Different, StockCheckDirections.MarketplaceHigher), Count(StockCheckStates.Different, StockCheckDirections.MarketplaceLower),
                Count(StockCheckStates.Different, StockCheckDirections.Passive), pending, Count(StockCheckStates.Held), Count(StockCheckStates.NotComparable),
                unmatched.GetValueOrDefault(connection.Id), state.LastCompletedAt, state.RunJobId is not null && state.StartedAt is not null);
        }).ToList();
    }

    public async Task<StockDifferencePage<StockDifferenceRowView>> ListAsync(Guid tenantId, StockDifferenceQuery query, int page, int pageSize, CancellationToken cancellationToken)
    {
        var rows = Rows(tenantId, query);
        var total = await rows.CountAsync(cancellationToken);
        var items = await Ordered(rows).Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new(items.Select(View).ToList(), page, pageSize, total);
    }

    public async Task<StockDifferencePage<StockUnmatchedListingView>> UnmatchedAsync(Guid tenantId, Guid? connectionId, int page, int pageSize, CancellationToken cancellationToken)
    {
        var rows = Unmatched(tenantId, connectionId);
        var total = await rows.CountAsync(cancellationToken);
        var items = await rows.Skip((Math.Max(1, page) - 1) * pageSize).Take(pageSize).ToListAsync(cancellationToken);
        return new(items, page, pageSize, total);
    }

    public async Task<StockDifferenceExport> ExportAsync(Guid tenantId, StockDifferenceQuery query, CancellationToken cancellationToken)
    {
        var rows = (await Ordered(Rows(tenantId, query)).Take(StockDifferenceLimits.MaximumExportRows).ToListAsync(cancellationToken)).Select(View).ToList();
        var unmatched = await Unmatched(tenantId, query.ConnectionId).Take(StockDifferenceLimits.MaximumExportRows).ToListAsync(cancellationToken);
        var differences = new List<IReadOnlyList<object?>>
        {
            new object?[] { "Pazaryeri", "Mağaza", "Model Kodu", "Stok Kodu", "Barkod", "Ürün", "Varyant", "Durum", "Yön", "Neden", "Panel", "Pazaryeri Stoğu", "Fark", "Fark Başlangıcı", "Okuma Zamanı", "Son Gönderim", "Son Gönderilen", "Pazaryeri Kodu" }
        };
        differences.AddRange(rows.Select(row => (IReadOnlyList<object?>)new object?[]
        {
            ListingVerificationPolicy.PlatformName(row.PlatformCode), row.ConnectionName, row.ModelCode, row.Sku, row.Barcode, row.Title, row.OptionSignature,
            row.StateLabel, row.DirectionLabel, row.ReasonLabel, row.PanelQuantity, row.MarketplaceQuantity, row.Difference,
            Time(row.DifferentSince), Time(row.ObservedAt), Time(row.LastSentAt), row.LastSentQuantity, row.ExternalCode
        }));
        var unmatchedSheet = new List<IReadOnlyList<object?>> { new object?[] { "Pazaryeri", "Mağaza", "Pazaryeri Kodu", "Barkod", "Stok Kodu", "Ürün", "Pazaryeri Stoğu", "Neden", "Okuma Zamanı" } };
        unmatchedSheet.AddRange(unmatched.Select(row => (IReadOnlyList<object?>)new object?[]
        {
            ListingVerificationPolicy.PlatformName(row.PlatformCode), row.ConnectionName, row.ExternalCode, row.Barcode, row.Sku, row.Title, row.Quantity, UnmatchedReasonLabel(row.Reason), Time(row.ObservedAt)
        }));
        var content = SimpleXlsxWriter.Write([
            new SimpleXlsxSheet("Stok Farkları", differences, [14, 18, 14, 18, 16, 36, 18, 16, 16, 30, 10, 14, 10, 18, 18, 18, 14, 22]),
            new SimpleXlsxSheet("Eşleşmeyen İlanlar", unmatchedSheet, [14, 18, 22, 16, 18, 36, 14, 22, 18])
        ]);
        return new(content, "stok-farklari.xlsx");
    }

    public static string UnmatchedReasonLabel(string? reason) => reason switch
    {
        "AMBIGUOUS" => "Birden çok panel varyantına uyuyor",
        "DUPLICATE" => "Aynı varyantın ikinci ilanı",
        _ => "Panelde eşleşen varyant yok"
    };

    // Istanbul time as text: the workbook is read by people, not parsed back.
    private static string? Time(DateTimeOffset? value) => value?.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private sealed record Row(
        Guid ConnectionId, string ConnectionName, string PlatformCode, Guid VariantId, Guid ProductId, string? ModelCode, string Sku, string? Barcode, string Title, string? OptionSignature,
        string State, string? Direction, string? Reason, decimal? MarketplaceQuantity, decimal? PanelQuantity, decimal? Difference, DateTimeOffset? DifferentSince, DateTimeOffset ObservedAt,
        DateTimeOffset? LastSentAt, decimal? LastSentQuantity, string? ExternalCode);

    private IQueryable<Row> Rows(Guid tenantId, StockDifferenceQuery query)
    {
        var states = query.States is { Count: > 0 } given ? given.Select(x => x.Trim().ToUpperInvariant()).ToArray() : DefaultStates;
        var directions = query.Directions is { Count: > 0 } chosen ? chosen.Select(x => x.Trim().ToUpperInvariant()).ToArray() : null;
        var platforms = query.Platforms is { Count: > 0 } codes ? codes.Select(x => x.Trim().ToUpperInvariant()).ToArray() : null;
        var comparisons = db.ChannelStockComparisons.AsNoTracking().Where(x => x.TenantId == tenantId && states.Contains(x.State));
        if (query.ConnectionId is { } connectionId) comparisons = comparisons.Where(x => x.ConnectionId == connectionId);
        if (directions is not null) comparisons = comparisons.Where(x => x.Direction != null && directions.Contains(x.Direction));
        var rows = from comparison in comparisons
                   join connection in db.PlatformConnections.AsNoTracking() on new { comparison.TenantId, Id = comparison.ConnectionId } equals new { connection.TenantId, connection.Id }
                   join variant in db.ProductVariants.AsNoTracking() on new { comparison.TenantId, Id = comparison.VariantId } equals new { variant.TenantId, variant.Id }
                   join product in db.Products.AsNoTracking() on new { variant.TenantId, Id = variant.ProductId } equals new { product.TenantId, product.Id }
                   join offer in db.ChannelOffers.AsNoTracking() on new { comparison.TenantId, comparison.ConnectionId, comparison.VariantId } equals new { offer.TenantId, offer.ConnectionId, offer.VariantId } into offers
                   from offer in offers.DefaultIfEmpty()
                   select new Row(comparison.ConnectionId, connection.DisplayName, connection.PlatformCode, comparison.VariantId, product.Id, variant.ModelCode, variant.Sku, variant.Barcode, product.Title, variant.OptionSignature,
                       comparison.State, comparison.Direction, comparison.Reason, comparison.MarketplaceQuantity, comparison.PanelQuantity, comparison.Difference, comparison.DifferentSince, comparison.ObservedAt,
                       offer == null ? null : offer.LastSentAt, offer == null ? null : offer.LastSentQuantity, comparison.ExternalCode);
        if (platforms is not null) rows = rows.Where(x => platforms.Contains(x.PlatformCode));
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var pattern = $"%{EscapeLike(query.Search.Trim())}%";
            rows = rows.Where(x => EF.Functions.ILike(x.Sku, pattern, "\\") || x.ModelCode != null && EF.Functions.ILike(x.ModelCode, pattern, "\\")
                || x.Barcode != null && EF.Functions.ILike(x.Barcode, pattern, "\\") || EF.Functions.ILike(x.Title, pattern, "\\"));
        }
        return rows;
    }

    // The dangerous ones first: the marketplace selling more than the panel holds, then the largest differences, then a
    // stable order by connection and variant so pages never shift.
    private static IQueryable<Row> Ordered(IQueryable<Row> rows) => rows
        .OrderBy(x => x.Direction == StockCheckDirections.MarketplaceHigher ? 0 : x.Direction == StockCheckDirections.MarketplaceLower ? 1 : 2)
        .ThenByDescending(x => x.Difference == null ? 0 : x.Difference < 0 ? -x.Difference : x.Difference)
        .ThenBy(x => x.ConnectionId).ThenBy(x => x.VariantId);

    private IQueryable<StockUnmatchedListingView> Unmatched(Guid tenantId, Guid? connectionId)
    {
        var listings = db.ChannelUnmatchedListings.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (connectionId is { } id) listings = listings.Where(x => x.ConnectionId == id);
        return from listing in listings
               join connection in db.PlatformConnections.AsNoTracking() on new { listing.TenantId, Id = listing.ConnectionId } equals new { connection.TenantId, connection.Id }
               orderby connection.PlatformCode, listing.ExternalCode
               select new StockUnmatchedListingView(listing.ConnectionId, connection.DisplayName, connection.PlatformCode, listing.ExternalCode, listing.Barcode, listing.Sku, listing.Title, listing.Quantity, listing.Reason, listing.ObservedAt);
    }

    private static StockDifferenceRowView View(Row row) => new(
        row.ConnectionId, row.ConnectionName, row.PlatformCode, row.VariantId, row.ProductId, row.ModelCode, row.Sku, row.Barcode, row.Title, row.OptionSignature,
        row.State, StockCheckPolicy.StateLabel(row.State), row.Direction, row.Direction is null ? null : StockCheckPolicy.DirectionLabel(row.Direction),
        row.Reason, row.Reason is null ? null : StockCheckPolicy.ReasonLabel(row.Reason),
        row.MarketplaceQuantity, row.PanelQuantity, row.Difference, row.DifferentSince, row.ObservedAt, row.LastSentAt, row.LastSentQuantity, row.ExternalCode);

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
