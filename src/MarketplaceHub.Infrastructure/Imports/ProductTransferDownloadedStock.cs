using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Imports;

// L43-5 (owner, 24 Dec 2026, "Değişen Satırlar Atlansın"): the stock a file writes is an absolute count, so a file downloaded in
// the morning and loaded in the evening put the units sold in between back. The export writes the stock it read into a column of
// its own ("İndirilen Stok"); on the way back a row is compared with it:
//  - the Stok cell still holds the downloaded stock: the seller did not change it and no stock is written;
//  - the seller changed it and the panel's stock moved since the download: the whole row is skipped and listed;
//  - no downloaded stock (an older file, a file of the seller's own, a cell emptied): unknown, the row is written as before and
//    counted, and the window says that these rows could not be compared.
internal static class ProductTransferDownloadedStock
{
    public const string Header = "İndirilen Stok";
    internal static readonly string[] HeaderKeys = ["INDIRILENSTOK"];

    private static decimal? Of(ProductTransferFileRow row) => row.DownloadedStock.Kind == ProductTransferValueKind.Set ? row.DownloadedStock.Amount : null;

    // The stock the row asks for: none when its cell is the downloaded one or the panel already holds it.
    public static bool Changes(ProductTransferFileRow row, decimal onHand) =>
        row.Stock.Kind == ProductTransferValueKind.Set && row.Stock.Amount != onHand && row.Stock.Amount != Of(row);

    public static ProductTransferStockSkip? Skip(ProductTransferFileRow row, ProductTransferCandidate variant) =>
        variant.OnHand is { } onHand && Of(row) is { } downloaded && downloaded != onHand && Changes(row, onHand)
            ? new(row.RowNumber, variant.Sku, variant.ProductTitle, variant.VariantLabel, downloaded, row.Stock.Amount!.Value, onHand)
            : null;

    public static string Message(ProductTransferStockSkip skip) =>
        $"Stok, dosya indirildikten sonra değişti (indirirken {skip.DownloadedStock:0.##}, şimdi {skip.CurrentStock:0.##}); satır atlandı.";

    // A row that writes a stock nothing could be compared with.
    public static bool Uncompared(ProductTransferFileRow row, string? stockChange) => stockChange is not null && Of(row) is null;
}
