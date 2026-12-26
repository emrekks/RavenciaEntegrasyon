namespace MarketplaceHub.Application;

// Products exported to a spreadsheet and imported back: one row per variant, with the catalog's codes and names and the
// fields an upload can write. The seller picks which of them an upload writes; the others are ignored even when the
// file has them. An upload is first previewed and only applied when the seller confirms.
//
// Rows are matched by "Stok Kodu" (the variant SKU), else by "Barkod". The stock code is the match key and is never
// written. When the barcode itself is picked to be written, a row is matched by its stock code only (a changed barcode
// cannot find its own variant) and a row without a stock code is refused, so a barcode is only ever changed on the
// variant the row names by its stock code.
//
// Writable fields:
//  - Ürün Bilgileri: product title (Product.Title, the same on every row of a product), description (the model's: the same on
//    every row of the model, HTML cleaned as file imports clean it, given to the model and every colour; an empty cell
//    changes nothing and it cannot be removed; one longer than an Excel cell holds is not exported), brand (the model's: the same on
//    every row of the model, found or opened by name with PanelBrandByName as the imports do, and written to every colour
//    card of the model like Toplu Değer Ata; it cannot be removed), barcode (unique in the tenant, cannot be removed) and
//    model code ("-" removes it). Written to the panel only; the product's marketplace links are marked as carrying
//    local changes, as an editor save does, and nothing is sent.
//  - Fiyat ve Vergi: the panel price ("Panel Satış Fiyatı" / "Panel Liste Fiyatı": the variant default prices the quick
//    edit's "Panel Ana Fiyatı" writes; offers that follow the panel price are not changed) and the product card's VAT
//    rate (Product.VatRate, the same on every row of a product). Neither starts a price send.
//  - Stok ve Lojistik: stock (the main location's on-hand stock, written the way the product editor writes it, so it
//    is projected to the stores with external writes on) and desi (ProductVariant.Desi).
//  - Maliyet: ProductVariant.CostPrice.
//  - Mağaza Fiyatları: each store's offer sale and list price, queued like a panel price edit (sent only where the
//    connection's price writes are on).
// The variant, category and status columns are for reading only: a category is a managed tree, not a name a row may
// open, and a status change starts or stops sales.
//
// A row that would remove a desi is refused on every card (the desi is the model's, no save empties it), one that would
// remove the model code of a card that is not a draft too (ProductRequiredFields).
//
// Cell semantics, unchanged for the original fields: an empty cell changes nothing; "-" or "sil" removes a removable
// value (cost, model code); a value that cannot be removed (desi, stock, prices, VAT, title, barcode) refuses "-".
public sealed record ProductTransferSummaryView(int VariantCount, int MissingCostCount, int MissingDesiCount);

// The fields an upload can write.
public static class ProductTransferFields
{
    public const string Title = "TITLE";
    // The model's description (KATALOG-14 phase D5b, owner 17 Nov 2026): written to the model and every colour.
    public const string Description = "DESCRIPTION";
    public const string Brand = "BRAND";
    public const string Barcode = "BARCODE";
    public const string ModelCode = "MODEL_CODE";
    public const string PanelPrices = "PANEL_PRICES";
    public const string Vat = "VAT";
    public const string Cost = "COST";
    public const string Desi = "DESI";
    public const string Stock = "STOCK";
    public const string Prices = "PRICES";
    public static readonly IReadOnlyList<string> All = [Title, Description, Brand, Barcode, ModelCode, PanelPrices, Vat, Cost, Desi, Stock, Prices];
}

// What an upload does to one field of a variant: SET writes the new value, CLEAR removes the stored one.
public static class ProductTransferFieldChange
{
    public const string Set = "SET";
    public const string Clear = "CLEAR";
}

// A store whose prices the export has as two columns ("<store> Satış Fiyatı", "<store> Liste Fiyatı").
public sealed record ProductTransferStoreView(Guid ConnectionId, string Name);

// One store's price change on a row.
public sealed record ProductTransferPriceView(Guid ConnectionId, string StoreName, decimal OldSalePrice, decimal NewSalePrice, decimal OldListPrice, decimal NewListPrice);

// Outcome of one uploaded row: UPDATE (a field changes; the *Change fields and Prices say which), UNCHANGED, SKIPPED
// (nothing new written), UNMATCHED (no variant has the code), AMBIGUOUS (the code names several variants) or ERROR (a
// value or the row cannot be used; Message says why). ProductTitle is the stored title, NewTitle the file's.
public sealed record ProductTransferRowView(
    int RowNumber,
    string? Sku,
    string? Barcode,
    Guid? VariantId,
    string? ProductTitle,
    string? VariantLabel,
    decimal? OldCost,
    decimal? NewCost,
    string? CostChange,
    decimal? OldDesi,
    decimal? NewDesi,
    string? DesiChange,
    decimal? OldStock,
    decimal? NewStock,
    string? StockChange,
    IReadOnlyList<ProductTransferPriceView> Prices,
    string Outcome,
    string? Message,
    string? NewTitle = null,
    string? TitleChange = null,
    string? OldBarcode = null,
    string? NewBarcode = null,
    string? BarcodeChange = null,
    string? OldModelCode = null,
    string? NewModelCode = null,
    string? ModelCodeChange = null,
    decimal? OldPanelSalePrice = null,
    decimal? NewPanelSalePrice = null,
    decimal? OldPanelListPrice = null,
    decimal? NewPanelListPrice = null,
    string? PanelPriceChange = null,
    decimal? OldVatRate = null,
    decimal? NewVatRate = null,
    string? VatChange = null,
    string? OldBrand = null,
    string? NewBrand = null,
    string? BrandChange = null,
    // The description is shown by its length only ("Açıklama Değişti (N Karakter)"), never as HTML in the table.
    string? DescriptionChange = null,
    int? NewDescriptionLength = null);

// A stock change against the on-hand stock the preview read.
public sealed record ProductTransferStockChange(decimal ExpectedOnHand, decimal OnHand);

// A store price change against the offer version the preview read.
public sealed record ProductTransferPriceChange(Guid OfferId, long Version, decimal SalePrice, decimal ListPrice);

// The panel price (variant default sale and list price) a change writes.
public sealed record ProductTransferPanelPriceChange(decimal SalePrice, decimal ListPrice);

// A change the preview proposes. Cost, desi, barcode, model code and panel price carry the variant version they were
// read at, stock the on-hand stock and a price its offer version: applying checks each, so a value changed meanwhile
// (product editor, another upload, an order) is never overwritten. Cost, desi and model code are written only when
// their Set flag is true; then null clears them. A barcode is written when Barcode is not null.
public sealed record ProductTransferChange(
    Guid VariantId,
    long Version,
    bool SetCost,
    decimal? Cost,
    bool SetDesi,
    decimal? Desi,
    ProductTransferStockChange? Stock = null,
    IReadOnlyList<ProductTransferPriceChange>? Prices = null,
    string? Barcode = null,
    bool SetModelCode = false,
    string? ModelCode = null,
    ProductTransferPanelPriceChange? PanelPrice = null)
{
    public bool WritesVariant() => SetCost || SetDesi || Barcode is not null || SetModelCode || PanelPrice is not null;
}

// A product-level change (title, VAT rate, brand name) against the product version the preview read. Null leaves a
// field alone.
public sealed record ProductTransferProductChange(Guid ProductId, long Version, string? Title, decimal? VatRate, string? Brand = null, string? Description = null);

public sealed record ProductTransferImportPreview(
    string FileName,
    IReadOnlyList<string> AvailableFields,
    IReadOnlyList<string> Fields,
    IReadOnlyList<ProductTransferStoreView> Stores,
    int TotalRows,
    int Updates,
    int CostUpdates,
    int CostClears,
    int DesiUpdates,
    int StockUpdates,
    int PriceUpdates,
    int Unchanged,
    int Skipped,
    int Unmatched,
    int Ambiguous,
    int Errors,
    IReadOnlyList<ProductTransferRowView> Rows,
    bool RowsTruncated,
    IReadOnlyList<ProductTransferChange> Changes,
    IReadOnlyList<ProductTransferProductChange>? ProductChanges = null,
    int TitleUpdates = 0,
    int BarcodeUpdates = 0,
    int ModelCodeUpdates = 0,
    int ModelCodeClears = 0,
    int PanelPriceUpdates = 0,
    int VatUpdates = 0,
    int BrandUpdates = 0,
    int DescriptionUpdates = 0,
    // SEC-003: the nightly check's price guard applied to the file (ProductTransferPriceGuard): how many store and panel
    // prices change, the largest change as a share of the old price, and whether apply needs ConfirmLargePriceChange.
    bool PriceGuardTripped = false,
    int PriceGuardChanges = 0,
    double PriceGuardLargestShare = 0,
    // L43-5: the rows left out because the panel's stock moved after the file was downloaded, and the number of rows whose
    // stock is written though it could not be compared (a file without the "İndirilen Stok" column, or an empty cell of it).
    IReadOnlyList<ProductTransferStockSkip>? StockSkips = null,
    int StockUncompared = 0);

// A row left out: the stock when the file was downloaded, the one the file asks for and the panel's now.
public sealed record ProductTransferStockSkip(int RowNumber, string Sku, string ProductTitle, string? VariantLabel, decimal DownloadedStock, decimal FileStock, decimal CurrentStock);

// ConfirmLargePriceChange: the user saw the preview's price guard warning and confirms it (ProductTransferPriceGuard).
public sealed record ApplyProductTransferCommand(IReadOnlyList<ProductTransferChange>? Changes, IReadOnlyList<ProductTransferProductChange>? ProductChanges = null, bool ConfirmLargePriceChange = false);

// SEC-003 (audit 6 Dec 2026). The Excel apply writes, in one request, what reaches the marketplaces: stock (projected to
// the stores with automatic sends on), store prices (sent at once where automatic sends are on), panel prices (sent for a
// linked variant without a store price) and the brand of whole models. Toplu Değer Ata, Stok ve Fiyatı Yeniden Gönder and Panel
// Fiyatı Doldur write the same kind of thing and need the owner or an administrator; so does an apply that carries any of
// these. Cost, desi, title, description, barcode, model code and VAT stay the catalogue roles' work.
// The price guard is the nightly check's (FullStockReconcilePolicy: more than 50 prices, or one by more than 30 %): a file
// past it is applied only with ConfirmLargePriceChange, after the preview showed the warning. It never changes what a
// confirmed apply writes or sends. Its scope is one request and prices only: a file split into several uploads passes it
// and stock changes are not measured, which is why these fields also take the elevated role.
public static class ProductTransferPriceGuard
{
    public static bool NeedsElevatedRole(ApplyProductTransferCommand command) =>
        (command.Changes ?? []).Any(change => change.Stock is not null || (change.Prices ?? []).Count > 0 || change.PanelPrice is not null)
        || (command.ProductChanges ?? []).Any(change => change.Brand is not null);

    // Pairs: one per changed store offer or panel price, with the old and new sale and list prices. A price that had no
    // value (or zero) before has no share and counts only towards the number: an apply is an event send, and the owner's
    // rule K1 (5 Dec 2026) keeps event sends sending a first price; only the nightly and 15-minute runs hold it.
    public static (int Changes, double LargestShare, bool Trips) Evaluate(IEnumerable<(decimal? OldSale, decimal NewSale, decimal? OldList, decimal NewList)> changed)
    {
        var count = 0;
        var largest = 0d;
        foreach (var (oldSale, newSale, oldList, newList) in changed)
        {
            count++;
            largest = Math.Max(largest, Share(oldSale, newSale));
            if (oldList != newList) largest = Math.Max(largest, Share(oldList, newList));
        }
        var trips = FullStockReconcilePolicy.PriceGuardTrips(count, largest, FullStockReconcilePolicy.DefaultScheduledPriceChangeLimit, FullStockReconcilePolicy.DefaultScheduledPriceChangeMaxShare);
        // Capped at MaximumShownShare so the preview's JSON carries a modest number for an extreme jump.
        return (count, Math.Min(largest, MaximumShownShare), trips);
    }

    public const double MaximumShownShare = 10;

    private static double Share(decimal? before, decimal after) =>
        before is not { } old || old <= 0 ? 0 : old == after ? 0 : (double)(Math.Abs(after - old) / old);

    public const string RoleRefusalCode = "PRODUCT_TRANSFER_ELEVATED_REQUIRED";
    public const string RoleRefusalMessage = "Stok, mağaza fiyatı, panel fiyatı ya da marka değiştiren bir dosyayı yalnız hesap sahibi ve yöneticiler uygulayabilir (Toplu Değer Ata gibi). Maliyet, desi, ürün adı, açıklama, barkod, model kodu ve KDV alanlarını seçerek yeniden yükleyebilirsiniz.";
    public const string GuardCode = "PRODUCT_TRANSFER_PRICE_GUARD";
}

public sealed record ProductTransferApplyResult(
    int Variants,
    int CostsUpdated,
    int CostsCleared,
    int DesiUpdated,
    int StocksUpdated,
    int PricesUpdated,
    int Products,
    int TitlesUpdated = 0,
    int BarcodesUpdated = 0,
    int ModelCodesUpdated = 0,
    int ModelCodesCleared = 0,
    int PanelPricesUpdated = 0,
    int VatUpdated = 0,
    int BrandsUpdated = 0,
    int BrandsCreated = 0,
    // KATALOG-14 phase D5b: the colour cards of the models a model field (name, VAT, brand, desi) reached: the file's own
    // and those it did not list ("Model İçindeki N Renge Uygulandı").
    int ModelColours = 0,
    int DescriptionsUpdated = 0,
    // Store prices kept as the own price of offers whose Özel Fiyat is off: the panel price goes on being sent.
    int OwnPricesKept = 0);

// Which variants an export lists: every one, or only those still missing a cost or a desi.
public enum ProductTransferExportFilter { All, MissingCost, MissingDesi }

public interface IProductTransferService
{
    Task<ServiceResult<ProductTransferSummaryView>> SummaryAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<ServiceResult<byte[]>> ExportAsync(Guid tenantId, ProductTransferExportFilter filter, Guid? brandId, Guid? categoryId, CancellationToken cancellationToken);
    Task<ServiceResult<ProductTransferImportPreview>> PreviewAsync(Guid tenantId, string fileName, Stream content, IReadOnlyCollection<string> fields, CancellationToken cancellationToken);
    Task<ServiceResult<ProductTransferApplyResult>> ApplyAsync(Guid tenantId, Guid userId, ApplyProductTransferCommand command, string correlationId, CancellationToken cancellationToken);
}
