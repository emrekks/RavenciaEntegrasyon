using System.Globalization;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Imports;

public enum ProductTransferValueKind { Empty, Set, Clear, Invalid }

// What a cell asks for: nothing (Empty), a value (Set: Amount rounded to two decimals, or Text for a text field),
// removing the stored value (Clear) or a value that cannot be used (Invalid, Error says why).
public readonly record struct ProductTransferValue(ProductTransferValueKind Kind, decimal? Amount, string? Error, string? Text = null)
{
    public static ProductTransferValue Empty => new(ProductTransferValueKind.Empty, null, null);
    public static ProductTransferValue Clear => new(ProductTransferValueKind.Clear, null, null);
    public static ProductTransferValue Set(decimal amount) => new(ProductTransferValueKind.Set, amount, null);
    public static ProductTransferValue SetText(string text) => new(ProductTransferValueKind.Set, null, null, text);
    public static ProductTransferValue Invalid(string error) => new(ProductTransferValueKind.Invalid, null, error);
}

// One store's two price cells on a row.
public sealed record ProductTransferStorePrice(Guid ConnectionId, ProductTransferValue Sale, ProductTransferValue List);

// CodeError: the row's stock code or barcode cannot be read (a formula), so the row is an error whatever it asks for.
// Barcode is the code the row is matched by; NewBarcode is the same cell read as a value to write (BARCODE field).
public sealed record ProductTransferFileRow(
    int RowNumber,
    string? Sku,
    string? Barcode,
    ProductTransferValue Cost,
    ProductTransferValue Desi,
    ProductTransferValue Stock = default,
    IReadOnlyList<ProductTransferStorePrice>? Prices = null,
    string? CodeError = null,
    ProductTransferValue Title = default,
    ProductTransferValue NewBarcode = default,
    ProductTransferValue ModelCode = default,
    ProductTransferValue PanelSale = default,
    ProductTransferValue PanelList = default,
    ProductTransferValue Vat = default,
    ProductTransferValue Brand = default,
    ProductTransferValue Description = default,
    // The stock the export read (ProductTransferDownloadedStock); a value it cannot read counts as none, never as a row error.
    ProductTransferValue DownloadedStock = default)
{
    public IReadOnlyList<ProductTransferStorePrice> StorePrices => Prices ?? [];
}

// The rows of an uploaded file and the fields (ProductTransferFields) it has columns for.
public sealed record ProductTransferFile(IReadOnlyList<ProductTransferFileRow> Rows, IReadOnlyList<string> AvailableFields);

// A store's offer for a variant, as the catalog holds it now.
public sealed record ProductTransferOffer(Guid ConnectionId, Guid OfferId, long Version, decimal SalePrice, decimal ListPrice);

// A variant the uploaded rows can name, as the catalog holds it now. OnHand is null when it has no main stock record.
// PanelSalePrice / PanelListPrice are the variant's default prices, else its product's (what the panel price shows).
public sealed record ProductTransferCandidate(
    Guid VariantId,
    Guid ProductId,
    long Version,
    string Sku,
    string? Barcode,
    string ProductTitle,
    string? VariantLabel,
    decimal? CostPrice,
    decimal? Desi,
    decimal? OnHand = null,
    IReadOnlyList<ProductTransferOffer>? Offers = null,
    long ProductVersion = 1,
    string? ModelCode = null,
    decimal? PanelSalePrice = null,
    decimal? PanelListPrice = null,
    decimal? VatRate = null,
    string? BrandName = null,
    bool ProductDraft = false,
    string? Description = null,
    bool ProductArchived = false)
{
    public IReadOnlyList<ProductTransferOffer> StoreOffers => Offers ?? [];
}

// Reads the product export back (the .xlsx it was downloaded as, or a CSV saved from it), and the cost template of the
// earlier "Maliyet Excel". Columns are found by their header text, whatever the order: at least one of "Stok Kodu" and
// "Barkod", and at least one writable column (ProductTransferFields). Every other column is ignored.
public static partial class ProductTransferFileParser
{
    public const int MaximumRows = 20_000;
    public const decimal MaximumCost = 10_000_000m;
    public const decimal MaximumDesi = ProductDesi.Maximum;
    public const decimal MaximumStock = 1_000_000_000m;
    public const decimal MaximumPrice = 10_000_000m;
    public const int MaximumTitleLength = 320;
    public const int MaximumCodeLength = 160;
    public const string PanelSaleHeader = "Panel Satış Fiyatı";
    public const string PanelListHeader = "Panel Liste Fiyatı";

    private static readonly string[] TitleHeaders = ["URUNADI"];
    private static readonly string[] DescriptionHeaders = ["ACIKLAMA", "URUNACIKLAMASI"];
    private static readonly string[] BrandHeaders = ["MARKA"];
    private static readonly string[] ModelCodeHeaders = ["MODELKODU"];
    private static readonly string[] PanelSaleHeaders = ["PANELSATISFIYATI"];
    private static readonly string[] PanelListHeaders = ["PANELLISTEFIYATI"];
    private static readonly string[] VatHeaders = ["KDVORANI", "KDV"];

    private static readonly string[] SkuHeaders = ["STOKKODU", "SKU", "STOKKODUSKU", "SATICISTOKKODU", "URUNSTOKKODU"];
    private static readonly string[] BarcodeHeaders = ["BARKOD", "BARCODE", "URUNBARKODU"];
    // The old cost template had "Güncel Maliyet" (never read) beside "Yeni Maliyet"; the export has a single "Maliyet".
    private static readonly string[] NewCostHeaders = ["YENIMALIYET", "YENIMALIYETTL"];
    private static readonly string[] CostHeaders = ["MALIYET", "MALIYETTL", "BIRIMMALIYET"];
    private static readonly string[] NewDesiHeaders = ["YENIDESI"];
    private static readonly string[] DesiHeaders = ["DESI"];
    private static readonly string[] StockHeaders = ["STOK", "STOKADEDI", "STOKMIKTARI", "ELDEKISTOK"];

    // The two price columns of a store, as the export names them.
    public static (string Sale, string List) StorePriceHeaders(string storeName) => ($"{storeName} Satış Fiyatı", $"{storeName} Liste Fiyatı");

    public static ProductTransferFile ParseXlsx(Stream stream, long maximumExpandedBytes, IReadOnlyList<ProductTransferStoreView>? stores = null)
    {
        var table = ImportFileReader.ReadXlsxTable(stream, maximumExpandedBytes);
        return Parse(table.Headers, table.Rows.Select(row => (row.RowNumber, row.Cells, (IReadOnlyCollection<int>)row.FormulaColumns)), fromCsv: false, stores ?? []);
    }

    public static ProductTransferFile ParseCsv(Stream stream, IReadOnlyList<ProductTransferStoreView>? stores = null)
    {
        var text = ImportFileReader.DecodeCsv(stream);
        using var records = ImportFileReader.ParseCsvRecords(text, ImportFileReader.SniffDelimiter(text)).GetEnumerator();
        if (!records.MoveNext()) throw new InvalidDataException("Dosyada başlık satırı yok.");
        var headers = records.Current.Cells;
        return Parse(headers, Rest(records), fromCsv: true, stores ?? []);

        static IEnumerable<(int, IReadOnlyList<string>, IReadOnlyCollection<int>)> Rest(IEnumerator<(int RowNumber, List<string> Cells)> records)
        {
            while (records.MoveNext())
            {
                if (records.Current.Cells.All(string.IsNullOrWhiteSpace)) continue;
                yield return (records.Current.RowNumber, records.Current.Cells, Array.Empty<int>());
            }
        }
    }

    internal static ProductTransferFile Parse(IReadOnlyList<string> headers, IEnumerable<(int RowNumber, IReadOnlyList<string> Cells, IReadOnlyCollection<int> FormulaColumns)> rows, bool fromCsv, IReadOnlyList<ProductTransferStoreView> stores)
    {
        var keys = headers.Select(HeaderKey).ToArray();
        var sku = Column(keys, SkuHeaders);
        var barcode = Column(keys, BarcodeHeaders);
        var cost = Column(keys, NewCostHeaders);
        if (cost < 0) cost = Column(keys, CostHeaders);
        var desi = Column(keys, NewDesiHeaders);
        if (desi < 0) desi = Column(keys, DesiHeaders);
        var stock = Column(keys, StockHeaders);
        var downloadedStock = Column(keys, ProductTransferDownloadedStock.HeaderKeys);
        var title = Column(keys, TitleHeaders);
        var description = Column(keys, DescriptionHeaders);
        var brand = Column(keys, BrandHeaders);
        var modelCode = Column(keys, ModelCodeHeaders);
        var panelSale = Column(keys, PanelSaleHeaders);
        var panelList = Column(keys, PanelListHeaders);
        var vat = Column(keys, VatHeaders);
        var storeColumns = stores
            .Select(store => (store.ConnectionId, Headers: StorePriceHeaders(store.Name)))
            .Select(store => (store.ConnectionId, Sale: Column(keys, [HeaderKey(store.Headers.Sale)]), List: Column(keys, [HeaderKey(store.Headers.List)])))
            .Where(store => store.Sale >= 0 || store.List >= 0)
            .ToList();
        var present = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            [ProductTransferFields.Title] = title >= 0,
            [ProductTransferFields.Description] = description >= 0,
            [ProductTransferFields.Brand] = brand >= 0,
            [ProductTransferFields.Barcode] = barcode >= 0,
            [ProductTransferFields.ModelCode] = modelCode >= 0,
            [ProductTransferFields.PanelPrices] = panelSale >= 0 || panelList >= 0,
            [ProductTransferFields.Vat] = vat >= 0,
            [ProductTransferFields.Stock] = stock >= 0,
            [ProductTransferFields.Desi] = desi >= 0,
            [ProductTransferFields.Cost] = cost >= 0,
            [ProductTransferFields.Prices] = storeColumns.Count > 0
        };
        var available = ProductTransferFields.All.Where(field => present[field]).ToList();
        if (sku < 0 && barcode < 0) throw new InvalidDataException("\"Stok Kodu\" ya da \"Barkod\" sütunu bulunamadı; Ravencia'dan indirilen ürün dosyasını kullanın.");
        // A barcode column is writable only beside a stock code column (a written barcode is matched by stock code).
        if (available.Count == 0 || available is [ProductTransferFields.Barcode]
            && sku < 0) throw new InvalidDataException("Aktarılabilecek bir sütun (ürün adı, açıklama, marka, model kodu, fiyat, KDV, stok, maliyet, desi ya da mağaza fiyatı) bulunamadı; Ravencia'dan indirilen ürün dosyasını kullanın.");

        var result = new List<ProductTransferFileRow>();
        foreach (var (rowNumber, cells, formulas) in rows)
        {
            if (result.Count >= MaximumRows) throw new InvalidDataException($"Dosyada en fazla {MarketplaceHub.Application.TurkishNumber.Count(MaximumRows)} satır olabilir; dosyayı bölerek yükleyin.");
            var skuText = Cell(cells, sku);
            var barcodeText = Cell(cells, barcode);
            // A formula's result is not read back (the reader never evaluates one): the seller pastes values instead.
            var codeFormula = sku >= 0 && formulas.Contains(sku) || barcode >= 0 && formulas.Contains(barcode);
            var costValue = Read(cost, ParseCost);
            var desiValue = Read(desi, ParseDesi);
            var stockValue = Read(stock, ParseStock);
            var prices = storeColumns
                .Select(store => new ProductTransferStorePrice(store.ConnectionId, Read(store.Sale, ParsePrice), Read(store.List, ParsePrice)))
                .Where(price => price.Sale.Kind != ProductTransferValueKind.Empty || price.List.Kind != ProductTransferValueKind.Empty)
                .ToList();
            var titleValue = Read(title, ParseTitle);
            var barcodeValue = Read(barcode, ParseBarcode);
            var modelCodeValue = Read(modelCode, ParseModelCode);
            var panelSaleValue = Read(panelSale, ParsePanelPrice);
            var panelListValue = Read(panelList, ParsePanelPrice);
            var vatValue = Read(vat, ParseVat);
            var brandValue = Read(brand, ParseBrand);
            var descriptionValue = Read(description, ParseDescription);
            ProductTransferValue[] values = [costValue, desiValue, stockValue, titleValue, modelCodeValue, panelSaleValue, panelListValue, vatValue, brandValue, descriptionValue];
            if (skuText is null && barcodeText is null && values.All(value => value.Kind == ProductTransferValueKind.Empty) && prices.Count == 0) continue;
            result.Add(new ProductTransferFileRow(rowNumber, skuText, barcodeText, costValue, desiValue, stockValue, prices, codeFormula ? FormulaError.Error : null,
                titleValue, barcodeValue, modelCodeValue, panelSaleValue, panelListValue, vatValue, brandValue, descriptionValue, Read(downloadedStock, ParseStock)));

            ProductTransferValue Read(int column, Func<string, bool, ProductTransferValue> parse) =>
                column < 0 ? ProductTransferValue.Empty
                : formulas.Contains(column) ? FormulaError
                : parse(Cell(cells, column) ?? string.Empty, fromCsv);
        }
        return new ProductTransferFile(result, available);
    }

    private static ProductTransferValue FormulaError => ProductTransferValue.Invalid("Formül içeren hücre okunmaz; değerleri \"Değerleri Yapıştır\" ile yazın.");

    // Cost in TL. K3 (owner decision 2026-11-06): a cost of 0 means "not entered", so a 0 removes the stored cost like
    // "-" does and is never stored; the reports and the missing-cost template read 0 as missing too.
    public static ProductTransferValue ParseCost(string text, bool fromCsv)
    {
        var value = ParseNumber(text, fromCsv, "Maliyet", MaximumCost, "10.000.000 ₺", zeroAllowed: true);
        return value is { Kind: ProductTransferValueKind.Set, Amount: 0m } ? ProductTransferValue.Clear : value;
    }

    // Desi (volumetric weight); 0 is not one, as the product editor stores 0 as "no desi".
    public static ProductTransferValue ParseDesi(string text, bool fromCsv) =>
        ParseNumber(text, fromCsv, "Desi", MaximumDesi, ProductDesi.MaximumText, zeroAllowed: false);

    // On-hand stock: a whole number, 0 included; it cannot be removed.
    public static ProductTransferValue ParseStock(string text, bool fromCsv)
    {
        var value = ParseNumber(text, fromCsv, "Stok", MaximumStock, "1.000.000.000", zeroAllowed: true);
        if (value.Kind == ProductTransferValueKind.Clear) return ProductTransferValue.Invalid("Stok silinemez; stok yoksa 0 yazın.");
        if (value.Amount is decimal amount && amount != decimal.Truncate(amount)) return ProductTransferValue.Invalid("Stok tam sayı olmalıdır.");
        return value;
    }

    // A store's sale or list price in TL: above 0; it cannot be removed.
    public static ProductTransferValue ParsePrice(string text, bool fromCsv)
    {
        var value = ParseNumber(text, fromCsv, "Fiyat", MaximumPrice, "10.000.000 ₺", zeroAllowed: false);
        return value.Kind == ProductTransferValueKind.Clear ? ProductTransferValue.Invalid("Mağaza fiyatı silinemez; hücreyi boş bırakırsanız fiyat değişmez.") : value;
    }

    // The panel sale or list price in TL: above 0; it cannot be removed.
    public static ProductTransferValue ParsePanelPrice(string text, bool fromCsv)
    {
        var value = ParseNumber(text, fromCsv, "Panel fiyatı", MaximumPrice, "10.000.000 ₺", zeroAllowed: false);
        return value.Kind == ProductTransferValueKind.Clear ? ProductTransferValue.Invalid("Panel fiyatı silinemez; hücreyi boş bırakırsanız fiyat değişmez.") : value;
    }

    // The product card's VAT rate, as the export writes it ("%10") or a plain number; it cannot be removed. Scan C-10
    // (13 Nov 2026): a cell Excel formats as a percentage holds the fraction (%10 is stored 0.1), which was taken as a
    // rate of 0.1 %: a value between 0 and 1 without a % sign is read as that fraction of 100. The result must be one of
    // the rates the panel takes (BulkProductFields.VatRates: 0, 1, 8, 10, 20; 8 by the owner, 13 Nov 2026).
    public static ProductTransferValue ParseVat(string text, bool fromCsv)
    {
        var trimmed = text.Trim();
        var percentSign = trimmed.StartsWith('%') || trimmed.EndsWith('%');
        var number = trimmed.StartsWith('%') ? trimmed[1..] : trimmed.EndsWith('%') ? trimmed[..^1] : trimmed;
        if (trimmed.Length > 0 && number.Trim().Length == 0) return ProductTransferValue.Invalid("KDV oranı için bir sayı yazın.");
        var value = ParseNumber(number, fromCsv, "KDV oranı", 100m, "100", zeroAllowed: true);
        if (value.Kind == ProductTransferValueKind.Clear) return ProductTransferValue.Invalid("KDV oranı silinemez; hücreyi boş bırakırsanız değişmez.");
        if (value.Kind != ProductTransferValueKind.Set || value.Amount is not decimal amount) return value;
        var rate = !percentSign && amount > 0m && amount < 1m ? decimal.Round(amount * 100m, 4, MidpointRounding.ToEven) : amount;
        return BulkProductFields.VatRates.Contains(rate)
            ? ProductTransferValue.Set(rate)
            : ProductTransferValue.Invalid($"KDV oranı 0, 1, 8, 10 veya 20 olmalıdır; dosyada {trimmed} yazıyor.");
    }

    // The product title: text up to 320 characters; it cannot be removed.
    public static ProductTransferValue ParseTitle(string text, bool fromCsv) =>
        ParseText(text, "Ürün adı", MaximumTitleLength, clearable: false, requireKey: false, deferFormula: true);

    // The model's description, read as written (HTML allowed; it is cleaned and checked by the editor's rules when it
    // changes, ProductTransferImportPlanner): an empty cell changes nothing and it cannot be removed (an export leaves a
    // description longer than an Excel cell holds empty, and that empty cell must not delete it); a value starting like
    // a formula is refused only when it changes the description (deferFormula). Excel's cell limit is the upper bound here.
    public static ProductTransferValue ParseDescription(string text, bool fromCsv) =>
        ParseText(text, "Açıklama", MaximumDescriptionCell, clearable: false, requireKey: false, deferFormula: true);

    // The most characters one Excel cell holds.
    public const int MaximumDescriptionCell = 32_767;

    // The model's brand by name (PanelBrandByName finds or opens it): up to 160 characters; it cannot be removed.
    public static ProductTransferValue ParseBrand(string text, bool fromCsv) =>
        ParseText(text, "Marka", Persistence.PanelBrandByName.MaximumNameLength, clearable: false, requireKey: true);

    // A barcode to write: up to 160 characters with at least one letter or digit; it cannot be removed.
    public static ProductTransferValue ParseBarcode(string text, bool fromCsv) =>
        ParseText(text, "Barkod", MaximumCodeLength, clearable: false, requireKey: true);

    // A model code: up to 160 characters; "-" or "sil" removes it.
    public static ProductTransferValue ParseModelCode(string text, bool fromCsv) =>
        ParseText(text, "Model kodu", MaximumCodeLength, clearable: true, requireKey: true);

    // Text that starts like a formula is refused in .xlsx too: the value would turn into one in a later CSV export.
    // deferFormula (the name and the description): a text the panel already holds may start so ("- %100 pamuk", "+90 …"),
    // and the export writes it back as it is; it is read as a value carrying the refusal in Error, and the planner refuses
    // it only when it changes the stored value (an unchanged one is no change, ProductTransferImportPlanner).
    private static ProductTransferValue ParseText(string text, string label, int maximum, bool clearable, bool requireKey, bool deferFormula = false)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return ProductTransferValue.Empty;
        if (trimmed is "-" or "–" or "—" || CatalogKeyNormalizer.Key(trimmed) == "SIL")
            return clearable ? ProductTransferValue.Clear : ProductTransferValue.Invalid($"{label} silinemez; hücreyi boş bırakırsanız değişmez.");
        if (trimmed.Length > maximum) return ProductTransferValue.Invalid($"{label} en fazla {maximum} karakter olabilir.");
        if (ImportFileReader.LooksLikeFormula(trimmed))
            return deferFormula ? new ProductTransferValue(ProductTransferValueKind.Set, null, $"{label}: formül benzeri içerik kabul edilmez.", trimmed) : ProductTransferValue.Invalid($"{label}: formül benzeri içerik kabul edilmez.");
        if (requireKey && CatalogKeyNormalizer.Key(trimmed).Length == 0) return ProductTransferValue.Invalid($"{label} en az bir harf ya da rakam içermelidir.");
        return ProductTransferValue.SetText(trimmed);
    }

    // "123,45", "123.45", "1.234,56", "1234", "₺ 99,90", "99,90 TL" are numbers; "-" or "sil" removes the value; an empty
    // cell asks for nothing. "1.234" alone is refused: in Turkish it is one thousand two hundred thirty-four, elsewhere a
    // little over one, and a guess either way writes a wrong value.
    private static ProductTransferValue ParseNumber(string text, bool fromCsv, string label, decimal maximum, string maximumText, bool zeroAllowed)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return ProductTransferValue.Empty;
        if (trimmed is "-" or "–" or "—" || CatalogKeyNormalizer.Key(trimmed) == "SIL") return ProductTransferValue.Clear;
        if (fromCsv && ImportFileReader.LooksLikeFormula(trimmed)) return ProductTransferValue.Invalid("Formül benzeri içerik kabul edilmez.");

        var cleaned = trimmed.Replace("₺", string.Empty, StringComparison.Ordinal);
        if (cleaned.EndsWith("TL", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[..^2];
        cleaned = string.Concat(cleaned.Where(character => !char.IsWhiteSpace(character)));
        decimal amount;
        if (TurkishNumber().IsMatch(cleaned))
            amount = decimal.Parse(cleaned.Replace(".", string.Empty, StringComparison.Ordinal).Replace(',', '.'), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        else if (AmbiguousThousands().IsMatch(cleaned))
            return ProductTransferValue.Invalid($"\"{trimmed}\" belirsiz: {AmbiguousThousandsAdvice}");
        else if (PlainNumber().IsMatch(cleaned))
            amount = decimal.Parse(cleaned, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        // A number cell Excel stores in exponent form (1E-3) never comes from a CSV.
        else if (!fromCsv && ExponentNumber().IsMatch(cleaned) && decimal.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var exponent))
            amount = exponent;
        else
            return ProductTransferValue.Invalid($"{label} için \"{Short(trimmed)}\" bir sayı değil.");

        if (amount < 0) return ProductTransferValue.Invalid($"{label} negatif olamaz.");
        amount = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        if (amount > maximum) return ProductTransferValue.Invalid($"{label} {maximumText} değerini aşamaz.");
        if (amount == 0 && !zeroAllowed) return ProductTransferValue.Invalid($"{label} 0'dan büyük olmalıdır.");
        return ProductTransferValue.Set(amount);
    }

    // Upper case, Turkish letters folded, only letters and digits: "Stok Kodu (SKU)" → STOKKODUSKU, "Yeni Maliyet (₺)" → YENIMALIYET.
    internal static string HeaderKey(string header) => CatalogKeyNormalizer.Key(header, 320).Replace("-", string.Empty, StringComparison.Ordinal);

    private static int Column(string[] keys, string[] names)
    {
        foreach (var name in names)
        {
            var index = Array.IndexOf(keys, name);
            if (index >= 0) return index;
        }
        return -1;
    }

    private static string? Cell(IReadOnlyList<string> cells, int column) =>
        column >= 0 && column < cells.Count && !string.IsNullOrWhiteSpace(cells[column]) ? cells[column].Trim() : null;

    private static string Short(string value) => value.Length <= 40 ? value : value[..40] + "…";

    // 1.234,56 / 1234,56 / -12,5
    [GeneratedRegex(@"^-?(\d{1,3}(\.\d{3})+|\d+),\d+$")]
    private static partial Regex TurkishNumber();

    // 1.234 / 12.345.678: dots that can only be thousands, or a decimal point with exactly three digits after it.
    [GeneratedRegex(@"^-?\d{1,3}(\.\d{3})+$")]
    private static partial Regex AmbiguousThousands();

    // The same refusal for the tariff and promotion files (XlsxTableRow.AmbiguousNumber); text is the cell without spaces. "0.125"
    // has no thousands and is read there; this file's own number columns (ParseNumber) keep refusing it.
    internal static bool IsAmbiguousThousands(string text) => AmbiguousThousands().IsMatch(text) && text.TrimStart('-')[0] != '0';

    internal const string AmbiguousThousandsAdvice = "binlik ayıracı mı, ondalık mı? Binlik için 1234, ondalık için 1,234 yazın.";

    [GeneratedRegex(@"^-?(\d+(\.\d+)?|\.\d+)$")]
    private static partial Regex PlainNumber();

    [GeneratedRegex(@"^-?\d+(\.\d+)?[eE][-+]?\d+$")]
    private static partial Regex ExponentNumber();
}

/// Turns the parsed rows into the preview: which variant each row names (stock code first, then barcode; stock code
// only while the barcode is being written), what changes in the fields the seller picked, and why a row is left out.
// Pure, so the same rules hold in tests and on the server.
public static class ProductTransferImportPlanner
{
    public const int PreviewRowLimit = 200;

    private readonly record struct FieldPlan(string? Change, decimal? Value);
    private readonly record struct TextPlan(string? Change, string? Value);
    private readonly record struct PanelPlan(string? Change, decimal? Sale, decimal? List);

    private sealed record RowPlan(FieldPlan Cost, FieldPlan Desi, FieldPlan Stock, IReadOnlyList<ProductTransferPriceView> PriceViews, IReadOnlyList<ProductTransferPriceChange> PriceChanges, string? Error,
        TextPlan Title = default, TextPlan Barcode = default, TextPlan ModelCode = default, PanelPlan Panel = default, FieldPlan Vat = default, TextPlan Brand = default, TextPlan Description = default)
    {
        public static readonly RowPlan None = new(default, default, default, [], [], null);
        public bool ChangesVariant => Cost.Change is not null || Desi.Change is not null || Stock.Change is not null || PriceChanges.Count > 0 || Barcode.Change is not null || ModelCode.Change is not null || Panel.Change is not null;
        public bool Changes => ChangesVariant || Title.Change is not null || Vat.Change is not null || Brand.Change is not null || Description.Change is not null;
    }

    // Rows of one product that ask for different product-level values (title, VAT), and rows of one model asking for
    // different brands: the products and the message their rows get.
    private sealed record ProductConflicts(Dictionary<Guid, string> Title, Dictionary<Guid, string> Vat, Dictionary<Guid, string> Brand, Dictionary<Guid, string> ModelCode, Dictionary<Guid, string> Desi, Dictionary<Guid, string> Description,
        Dictionary<Guid, string> Split);

    public static ProductTransferImportPreview Plan(string fileName, IReadOnlyList<ProductTransferFileRow> rows,
        IReadOnlyList<ProductTransferCandidate> variants, IReadOnlyCollection<string>? fields = null,
        IReadOnlyList<ProductTransferStoreView>? stores = null, IReadOnlyList<string>? availableFields = null,
        IReadOnlyCollection<string>? switchedOffBrandKeys = null)
    {
        var switchedOff = (switchedOffBrandKeys ?? []).ToHashSet(StringComparer.Ordinal);
        var picked = (fields ?? [ProductTransferFields.Cost, ProductTransferFields.Desi]).ToHashSet(StringComparer.Ordinal);
        var storeNames = (stores ?? []).ToDictionary(store => store.ConnectionId, store => store.Name);
        var barcodePicked = picked.Contains(ProductTransferFields.Barcode);
        // A field the seller did not pick is read as if its column were empty.
        var masked = rows.Select(row => row with
        {
            Cost = picked.Contains(ProductTransferFields.Cost) ? row.Cost : ProductTransferValue.Empty,
            Desi = picked.Contains(ProductTransferFields.Desi) ? row.Desi : ProductTransferValue.Empty,
            Stock = picked.Contains(ProductTransferFields.Stock) ? row.Stock : ProductTransferValue.Empty,
            Prices = picked.Contains(ProductTransferFields.Prices) ? row.StorePrices : [],
            Title = picked.Contains(ProductTransferFields.Title) ? row.Title : ProductTransferValue.Empty,
            NewBarcode = barcodePicked ? row.NewBarcode : ProductTransferValue.Empty,
            ModelCode = picked.Contains(ProductTransferFields.ModelCode) ? row.ModelCode : ProductTransferValue.Empty,
            PanelSale = picked.Contains(ProductTransferFields.PanelPrices) ? row.PanelSale : ProductTransferValue.Empty,
            PanelList = picked.Contains(ProductTransferFields.PanelPrices) ? row.PanelList : ProductTransferValue.Empty,
            Vat = picked.Contains(ProductTransferFields.Vat) ? row.Vat : ProductTransferValue.Empty,
            Brand = picked.Contains(ProductTransferFields.Brand) ? row.Brand : ProductTransferValue.Empty,
            Description = picked.Contains(ProductTransferFields.Description) ? row.Description : ProductTransferValue.Empty
        }).ToList();
        // A changed description cleaned and checked once per text (the rows of a model carry the same one).
        var cleanedDescriptions = new Dictionary<string, (string? Value, string? Error)>(StringComparer.Ordinal);
        (string? Value, string? Error) Clean(string raw) => cleanedDescriptions.TryGetValue(raw, out var known) ? known : cleanedDescriptions[raw] = CleanDescription(raw);

        var bySku = variants.GroupBy(variant => CatalogKeyNormalizer.Key(variant.Sku)).Where(group => group.Key.Length > 0).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var byBarcode = variants.Where(variant => !string.IsNullOrWhiteSpace(variant.Barcode))
            .GroupBy(variant => CatalogKeyNormalizer.Key(variant.Barcode)).Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

        var resolved = new List<(ProductTransferFileRow Row, ProductTransferCandidate? Variant, string Outcome, string? Message)>(masked.Count);
        var skipped = 0;
        var stockSkips = new List<ProductTransferStockSkip>();
        var uncompared = 0;
        foreach (var row in masked)
        {
            if (IsEmpty(row)) { skipped++; continue; }
            var (variant, outcome, message) = Match(row, bySku, byBarcode, barcodePicked);
            if (variant is not null && InvalidMessage(row) is { } error) (outcome, message) = ("ERROR", error);
            if (outcome is null && variant is not null && ProductTransferDownloadedStock.Skip(row, variant) is { } moved)
            {
                stockSkips.Add(moved);
                (outcome, message) = ("SKIPPED", ProductTransferDownloadedStock.Message(moved));
            }
            resolved.Add((row, variant, outcome ?? "PENDING", message));
        }

        var pendingRows = resolved.Where(item => item.Outcome == "PENDING").Select(item => (item.Row, Variant: item.Variant!)).ToList();
        static bool TitleChanges((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => TextChanged(item.Row.Title.Text, item.Variant.ProductTitle);
        static bool VatChanges((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => item.Variant.VatRate is not decimal storedVat || Rounded(storedVat) != item.Row.Vat.Amount;
        static bool DescriptionChanges((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => DescriptionChanged(item.Row.Description.Text, item.Variant.Description);
        static bool DesiChanges((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => item.Variant.Desi is not decimal storedDesi || Rounded(storedDesi) != item.Row.Desi.Amount;
        static bool BrandChanges((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => Persistence.PanelBrandByName.Key(item.Row.Brand.Text) != Persistence.PanelBrandByName.Key(item.Variant.BrandName);
        // The model's fields a file can write, in the order of its columns (category, delivery days and warranty have no column to
        // write; a desi cannot be removed).
        static List<string> ModelFieldsChanged((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) =>
            [.. new (string Label, ProductTransferValue Value, Func<(ProductTransferFileRow Row, ProductTransferCandidate Variant), bool> Changes)[]
        {
            (Persistence.ProductTransferModelSplit.TitleLabel, item.Row.Title, TitleChanges),
            (Persistence.ProductTransferModelSplit.BrandLabel, item.Row.Brand, BrandChanges), (Persistence.ProductTransferModelSplit.VatLabel, item.Row.Vat, VatChanges),
            (Persistence.ProductTransferModelSplit.DesiLabel, item.Row.Desi, DesiChanges), (Persistence.ProductTransferModelSplit.DescriptionLabel, item.Row.Description, DescriptionChanges)
        }.Where(field => field.Value.Kind == ProductTransferValueKind.Set && field.Changes(item)).Select(field => field.Label)];
        var conflicts = new ProductConflicts(
            Disagreements(pendingRows, item => item.Row.Title, TitleKey, "ürün adı", TitleChanges),
            Disagreements(pendingRows, item => item.Row.Vat, item => Key(item.Row.Vat), "KDV oranı", VatChanges),
            BrandDisagreements(pendingRows),
            ModelCodeDisagreements(pendingRows, variants),
            // KATALOG-14 phase D5b: the desi is the model's too, one value on every size of every colour.
            Disagreements(pendingRows, item => item.Row.Desi, item => Key(item.Row.Desi), "desi", DesiChanges),
            // KATALOG-14 phase D5b (owner, 17 Nov 2026): the description is the model's, compared as it would be saved.
            Disagreements(pendingRows, item => item.Row.Description, item => Clean(item.Row.Description.Text!).Value ?? item.Row.Description.Text!, "açıklama", DescriptionChanges),
            []);
        // A barcode asked for by more than one variant in the file cannot be given to any of them.
        var barcodeClaims = pendingRows
            .Where(item => item.Row.NewBarcode.Kind == ProductTransferValueKind.Set && !string.Equals(item.Row.NewBarcode.Text, item.Variant.Barcode?.Trim(), StringComparison.Ordinal))
            .GroupBy(item => CatalogKeyNormalizer.Key(item.Row.NewBarcode.Text))
            .Where(group => group.Select(item => item.Variant.VariantId).Distinct().Count() > 1)
            .ToDictionary(group => group.Key, group => string.Join(", ", group.Select(item => item.Row.RowNumber)), StringComparer.Ordinal);

        bool Fails(IReadOnlyList<(ProductTransferFileRow Row, ProductTransferCandidate? Variant, string Outcome, string? Message)> group) =>
            group.Any(item => item.Outcome != "PENDING") || group.Select(item => Signature(item.Row)).Distinct(StringComparer.Ordinal).Count() > 1
            || PlanRow(group[0].Row, group[0].Variant!, storeNames, byBarcode, barcodeClaims, conflicts, switchedOff, Clean).Error is not null;
        var broken = SplitsWithErrors(resolved.Where(item => item.Variant is not null).GroupBy(item => item.Variant!.VariantId)
            .SelectMany(group => group.Select(item => (item.Row, Variant: item.Variant!, Group: group.ToList()))).ToList(), Fails);
        foreach (var (variantId, message) in ModelSplits(pendingRows.Where(item => !broken.Models.Contains(ModelOf(item.Variant))).ToList(), variants, ModelFieldsChanged).Concat(broken.Rows))
            conflicts.Split[variantId] = message;

        // A variant named by more than one row is written only when every row asks for the same thing; otherwise none
        // of its rows is used, since which one the seller meant cannot be told.
        var views = new List<ProductTransferRowView>(resolved.Count);
        var changes = new List<ProductTransferChange>();
        var productChanges = new Dictionary<Guid, ProductTransferProductChange>();
        foreach (var group in resolved.GroupBy(item => item.Variant?.VariantId ?? Guid.Empty))
        {
            var items = group.ToList();
            if (group.Key == Guid.Empty || items.All(item => item.Outcome != "PENDING"))
            {
                views.AddRange(items.Select(item => View(item.Row, item.Variant, item.Outcome, item.Message, RowPlan.None)));
                continue;
            }
            var pending = items.Where(item => item.Outcome == "PENDING").ToList();
            var lines = string.Join(", ", items.Select(item => item.Row.RowNumber));
            var distinct = pending.Select(item => Signature(item.Row)).Distinct(StringComparer.Ordinal).Count();
            if (items.Count > 1 && (distinct > 1 || pending.Count != items.Count))
            {
                views.AddRange(items.Select(item => View(item.Row, item.Variant, "ERROR", item.Outcome == "ERROR" ? item.Message : $"Bu varyant dosyada birden çok satırda farklı değerle var (satır {lines}).", RowPlan.None)));
                continue;
            }
            var first = pending[0];
            var variant = first.Variant!;
            var plan = PlanRow(first.Row, variant, storeNames, byBarcode, barcodeClaims, conflicts, switchedOff, Clean);
            if (plan.Error is not null) views.Add(View(first.Row, variant, "ERROR", plan.Error, RowPlan.None));
            else if (!plan.Changes) views.Add(View(first.Row, variant, "UNCHANGED", null, plan));
            else
            {
                views.Add(View(first.Row, variant, "UPDATE", null, plan));
                if (ProductTransferDownloadedStock.Uncompared(first.Row, plan.Stock.Change)) uncompared++;
                if (plan.ChangesVariant)
                    changes.Add(new ProductTransferChange(
                        variant.VariantId,
                        variant.Version,
                        plan.Cost.Change is not null,
                        plan.Cost.Value,
                        plan.Desi.Change is not null,
                        plan.Desi.Value,
                        plan.Stock.Change is null ? null : new ProductTransferStockChange(variant.OnHand!.Value, plan.Stock.Value!.Value),
                        plan.PriceChanges.Count == 0 ? null : plan.PriceChanges,
                        plan.Barcode.Value,
                        plan.ModelCode.Change is not null,
                        plan.ModelCode.Value,
                        plan.Panel.Change is null ? null : new ProductTransferPanelPriceChange(plan.Panel.Sale!.Value, plan.Panel.List!.Value)));
                if (plan.Title.Change is not null || plan.Vat.Change is not null || plan.Brand.Change is not null || plan.Description.Change is not null)
                {
                    var known = productChanges.GetValueOrDefault(variant.ProductId) ?? new ProductTransferProductChange(variant.ProductId, variant.ProductVersion, null, null);
                    productChanges[variant.ProductId] = known with
                    {
                        Title = plan.Title.Value ?? known.Title,
                        VatRate = plan.Vat.Value
                        ?? known.VatRate,
                        Brand = plan.Brand.Value ?? known.Brand,
                        Description = plan.Description.Value ?? known.Description
                    };
                }
            }
            foreach (var repeat in pending.Skip(1))
                views.Add(View(repeat.Row, variant, "SKIPPED", $"Aynı varyant {first.Row.RowNumber}. satırda aynı değerle var.", RowPlan.None));
        }

        int Count(string outcome) => views.Count(view => view.Outcome == outcome);
        var ordered = views.OrderBy(view => OutcomeRank(view.Outcome)).ThenBy(view => view.RowNumber).ToList();
        return new ProductTransferImportPreview(
            fileName,
            availableFields ?? ProductTransferFields.All,
            ProductTransferFields.All.Where(picked.Contains).ToList(),
            stores ?? [],
            rows.Count,
            Count("UPDATE"),
            views.Count(view => view.CostChange == ProductTransferFieldChange.Set),
            views.Count(view => view.CostChange == ProductTransferFieldChange.Clear),
            views.Count(view => view.DesiChange == ProductTransferFieldChange.Set),
            views.Count(view => view.StockChange == ProductTransferFieldChange.Set),
            views.Sum(view => view.Prices.Count),
            Count("UNCHANGED"),
            skipped + Count("SKIPPED"),
            Count("UNMATCHED"),
            Count("AMBIGUOUS"),
            Count("ERROR"),
            ordered.Take(PreviewRowLimit).ToList(),
            ordered.Count > PreviewRowLimit,
            changes,
            productChanges.Values.ToList(),
            productChanges.Values.Count(change => change.Title is not null),
            changes.Count(change => change.Barcode is not null),
            changes.Count(change => change.SetModelCode && change.ModelCode is not null),
            changes.Count(change => change.SetModelCode && change.ModelCode is null),
            changes.Count(change => change.PanelPrice is not null),
            productChanges.Values.Count(change => change.VatRate is not null),
            productChanges.Values.Count(change => change.Brand is not null),
            productChanges.Values.Count(change => change.Description is not null),
            StockSkips: stockSkips,
            StockUncompared: uncompared);
    }

    // The brand belongs to the model (the cards sharing the model code; a card without one is a model of its own): rows of
    // one model naming different brands cannot say which one the seller meant.
    private static Dictionary<Guid, string> BrandDisagreements(IEnumerable<(ProductTransferFileRow Row, ProductTransferCandidate Variant)> rows)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var model in rows.Where(item => item.Row.Brand.Kind == ProductTransferValueKind.Set)
                     .GroupBy(ModelOf, StringComparer.Ordinal))
        {
            if (model.Select(item => Persistence.PanelBrandByName.Key(item.Row.Brand.Text)).Distinct(StringComparer.Ordinal).Count() < 2) continue;
            var message = $"Aynı modelin ({ModelName(model.First())}) satırlarında farklı marka var (satır {string.Join(", ", model.Select(item => item.Row.RowNumber))}); marka modelin tüm renklerinde aynıdır, tüm satırlara aynı markayı yazın.";
            foreach (var item in model) result[item.Variant.ProductId] = message;
        }
        return result;
    }

    // KATALOG-1: the model code is the model's, one value on every row of a card. A card whose rows the file gives another
    // code would, after the upload, hold more than one code (a row left out of the file, or rows naming different codes;
    // blank codes are not counted): its code-changing rows are refused. A card whose rows ask for no new code is not checked (a legacy mix stays as it is).
    private static Dictionary<Guid, string> ModelCodeDisagreements(IReadOnlyList<(ProductTransferFileRow Row, ProductTransferCandidate Variant)> rows, IReadOnlyList<ProductTransferCandidate> variants)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var (card, _) in CodesAfterUpload(rows, variants).Where(card => card.Value.Length > 1))
        {
            var lines = string.Join(", ", rows.Where(item => item.Variant.ProductId == card && item.Row.ModelCode.Kind is ProductTransferValueKind.Set or ProductTransferValueKind.Clear)
                .DistinctBy(item => item.Variant.VariantId).Select(item => item.Row.RowNumber).Order());
            result[card] = $"Model kodu kartın tüm satırlarında birlikte değişir (satır {lines}); ürünün tüm satırlarına aynı model kodunu yazın.";
        }
        return result;
    }

    // The cards whose model code the file changes, each with the model-code keys it holds after the upload (blank codes not counted).
    private static Dictionary<Guid, string[]> CodesAfterUpload(IReadOnlyList<(ProductTransferFileRow Row, ProductTransferCandidate Variant)> rows, IReadOnlyList<ProductTransferCandidate> variants)
    {
        var asked = rows.Where(item => item.Row.ModelCode.Kind is ProductTransferValueKind.Set or ProductTransferValueKind.Clear)
            .GroupBy(item => item.Variant.VariantId).ToDictionary(group => group.Key, group => group.First());
        var changing = asked.Values.Where(ChangesModelCode).Select(item => item.Variant.ProductId).ToHashSet();
        return variants.Where(variant => changing.Contains(variant.ProductId)).GroupBy(variant => variant.ProductId).ToDictionary(card => card.Key,
            card => card.Select(variant => ProductFamilyKeyPolicy.ModelCodeKey(asked.TryGetValue(variant.VariantId, out var item) ? AskedCode(item.Row) : variant.ModelCode))
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray());
    }

    private static string? AskedCode(ProductTransferFileRow row) => row.ModelCode.Kind == ProductTransferValueKind.Set ? row.ModelCode.Text : null;

    private static bool ChangesModelCode((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => item.Row.ModelCode.Kind is ProductTransferValueKind.Set or ProductTransferValueKind.Clear
        && ProductFamilyKeyPolicy.ModelCodeKey(AskedCode(item.Row)) != ProductFamilyKeyPolicy.ModelCodeKey(item.Variant.ModelCode);

    // 21-4: a file that parts a model's colours while one of the rows changing a code is in error (at reading or against the
    // catalogue): that row is not saved, so the apply would see the other codes only and move its colour to one of them. Every
    // code change of the model is refused: the models, and their code-changing rows (by variant) with the message; a row in
    // error keeps its own. A code cell that cannot be read counts as a code of its own.
    private static (HashSet<string> Models, Dictionary<Guid, string> Rows) SplitsWithErrors<TGroup>(
        IReadOnlyList<(ProductTransferFileRow Row, ProductTransferCandidate Variant, TGroup Group)> rows, Func<TGroup, bool> fails)
    {
        var (models, result) = (new HashSet<string>(StringComparer.Ordinal), new Dictionary<Guid, string>());
        foreach (var model in rows.Where(item => item.Row.ModelCode.Kind == ProductTransferValueKind.Invalid || ChangesModelCode((item.Row, item.Variant)))
                     .GroupBy(item => ModelOf(item.Variant), StringComparer.Ordinal))
        {
            var codes = model.Select(item => item.Row.ModelCode.Kind == ProductTransferValueKind.Invalid ? "?" : ProductFamilyKeyPolicy.ModelCodeKey(AskedCode(item.Row)));
            if (codes.Distinct(StringComparer.Ordinal).Count() < 2 || model.Select(item => item.Variant.ProductId).Distinct().Count() < 2) continue;
            var failed = model.Where(item => fails(item.Group)).ToList();
            if (failed.Count == 0) continue;
            models.Add(model.Key);
            static string Lines(IEnumerable<(ProductTransferFileRow Row, ProductTransferCandidate Variant, TGroup Group)> items) => $" (satır {string.Join(", ", items.Select(item => item.Row.RowNumber))})";
            var first = model.First();
            var message = Persistence.ProductTransferModelSplit.ErrorsMessage(ModelName((first.Row, first.Variant)), Lines(model), Lines(failed));
            foreach (var item in model.Except(failed)) result[item.Variant.VariantId] = message;
        }
        return (models, result);
    }

    // 21-4: the rows of a model the file parts (ProductTransferModelSplit) that change its code or a field of the model, by variant,
    // when a colour has no new code beside two outcomes or a field changes too. A card on sale or closed keeps its code,
    // so its removal parts nothing; an archived colour is not asked for (the export leaves it out).
    private static Dictionary<Guid, string> ModelSplits(IReadOnlyList<(ProductTransferFileRow Row, ProductTransferCandidate Variant)> rows, IReadOnlyList<ProductTransferCandidate> variants,
        Func<(ProductTransferFileRow Row, ProductTransferCandidate Variant), List<string>> fieldsChanged)
    {
        var result = new Dictionary<Guid, string>();
        var codesAfter = CodesAfterUpload(rows, variants);
        if (codesAfter.Count == 0) return result;
        var coloursOf = variants.Where(variant => !variant.ProductArchived).ToLookup(ModelOf, StringComparer.Ordinal);
        foreach (var model in rows.GroupBy(item => ModelOf(item.Variant), StringComparer.Ordinal))
        {
            var oldKey = ProductFamilyKeyPolicy.ModelCodeKey(model.First().Variant.ModelCode);
            // The cards the file re-codes; one asked for two codes is refused on its own (ModelCodeDisagreements), beside another
            // re-coded card with every code of the model (SplitsWithErrors).
            var recoded = model.Select(item => item.Variant).DistinctBy(variant => variant.ProductId)
                .Where(variant => codesAfter.TryGetValue(variant.ProductId, out var codes) && (codes.Length == 0 ? variant.ProductDraft : codes.Length == 1 && codes[0] != oldKey))
                .ToDictionary(variant => variant.ProductId, variant => codesAfter[variant.ProductId].FirstOrDefault());
            var colours = coloursOf[model.Key].DistinctBy(variant => variant.ProductId).ToList();
            var (leftIds, parts) = Persistence.ProductTransferModelSplit.Of([.. colours.Select(variant => variant.ProductId)], recoded);
            var left = colours.Where(variant => leftIds.Contains(variant.ProductId))
                .Select(variant => Persistence.ProductTransferModelSplit.ColourName(variant.VariantLabel, variant.ProductTitle)).ToList();
            var fields = model.SelectMany(fieldsChanged).ToHashSet(StringComparer.Ordinal);
            if (left.Count == 0 && !(parts && fields.Count > 0)) continue;
            var refused = model.Where(item => ChangesModelCode(item) || fieldsChanged(item).Count > 0).ToList();
            var lines = $" (satır {string.Join(", ", refused.Select(item => item.Row.RowNumber))})";
            var message = left.Count > 0 ? Persistence.ProductTransferModelSplit.ColoursMessage(ModelName(model.First()), left, lines)
                : Persistence.ProductTransferModelSplit.FieldsMessage(ModelName(model.First()), fields, lines);
            foreach (var item in refused) result[item.Variant.VariantId] = message;
        }
        return result;
    }

    // KATALOG-3: the name and the VAT are the model's (the cards sharing the model code; a card without one is a model of its
    // own), as the editor and Toplu Değer Ata keep them: the products of a model whose rows ask for more than one value, with
    // the message their rows get. A name is compared without its row's colour word (each colour card names its own colour).
    // KATALOG-14 phase D5b review 6b: only the rows that CHANGE the field are compared (changes): a file exported and loaded
    // back with another column changed is no conflict though its rows carry the colours' differing values, and a row
    // changed alone gives its value to the model while the rows that keep the old value count as unchanged.
    private static Dictionary<Guid,
        string> Disagreements(IEnumerable<(ProductTransferFileRow Row, ProductTransferCandidate Variant)> rows,
            Func<(ProductTransferFileRow Row, ProductTransferCandidate Variant), ProductTransferValue> value,
            Func<(ProductTransferFileRow Row, ProductTransferCandidate Variant), string> key, string label,
            Func<(ProductTransferFileRow Row, ProductTransferCandidate Variant), bool> changes)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var model in rows.Where(item => value(item).Kind == ProductTransferValueKind.Set && changes(item))
                     .GroupBy(ModelOf, StringComparer.Ordinal))
        {
            if (model.Select(key).Distinct(StringComparer.Ordinal).Count() < 2) continue;
            var message = $"Aynı modelin ({ModelName(model.First())}) satırlarında farklı {label} var (satır {string.Join(", ", model.Select(item => item.Row.RowNumber))}); {label} modelin tüm renklerinde aynıdır, tüm satırlara aynı değeri yazın.";
            foreach (var item in model) result[item.Variant.ProductId] = message;
        }
        return result;
    }

    // The model a row's variant belongs to: its brand and its model code (owner, 17 Nov 2026: the same code under another
    // brand is another model); a card without a model code is a model of its own.
    private static string ModelOf((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) => ModelOf(item.Variant);
    private static string ModelOf(ProductTransferCandidate variant) =>
        ProductFamilyKeyPolicy.ModelCodeKey(variant.ModelCode) is { } key ? $"{Persistence.PanelBrandByName.Key(variant.BrandName)}|{key}" : variant.ProductId.ToString("N");

    // The model a refused row belongs to, as the owner knows it: its model code, else its card's name.
    private static string ModelName((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) =>
        string.IsNullOrWhiteSpace(item.Variant.ModelCode) ? item.Variant.ProductTitle.Trim() : item.Variant.ModelCode.Trim();

    private static string TitleKey((ProductTransferFileRow Row, ProductTransferCandidate Variant) item) =>
        ModelTitleKey(item.Row.Title.Text, ProductFamilyColorOrder.ColorOf(item.Variant.VariantLabel));

    // A model's name as rows of its colour cards are compared: without the card's own colour word.
    internal static string ModelTitleKey(string? title, string? color)
    {
        var trimmed = title?.Trim() ?? "";
        return ProductFamilyNewColorCard.HasColorWord(trimmed, color) ? ProductFamilyNewColorCard.Title(trimmed, color, "\u0001") : trimmed;
    }

    private static bool IsEmpty(ProductTransferFileRow row) =>
        new[] { row.Cost, row.Desi, row.Stock, row.Title, row.NewBarcode, row.ModelCode, row.PanelSale, row.PanelList, row.Vat, row.Brand, row.Description }.All(value => value.Kind == ProductTransferValueKind.Empty) && row.StorePrices.Count == 0;

    private static string Signature(ProductTransferFileRow row) =>
        string.Join("|",
            new[] { row.Cost, row.Desi, row.Stock, row.Title, row.NewBarcode, row.ModelCode, row.PanelSale, row.PanelList, row.Vat, row.Brand,
                row.Description }.Select(Key)
                .Concat(row.StorePrices.OrderBy(price => price.ConnectionId)
                    .Select(price => $"{price.ConnectionId:N}:{Key(price.Sale)}:{Key(price.List)}")));

    private static string Key(ProductTransferValue value) => $"{value.Kind}:{value.Amount?.ToString("0.##", CultureInfo.InvariantCulture)}:{value.Text}";

    private static RowPlan PlanRow(ProductTransferFileRow row, ProductTransferCandidate variant, IReadOnlyDictionary<Guid, string> storeNames,
        Dictionary<string, ProductTransferCandidate[]> byBarcode, Dictionary<string, string> barcodeClaims, ProductConflicts conflicts,
        HashSet<string> switchedOffBrands, Func<string, (string? Value, string? Error)> clean)
    {
        var cost = PlanField(row.Cost, variant.CostPrice);
        var desi = PlanField(row.Desi, variant.Desi);
        // The desi is the model's and an empty one never moves the model (ModelMirror), a draft's neither: its removal is refused.
        if (desi.Change == ProductTransferFieldChange.Clear) return RowPlan.None with { Error = ProductRequiredFields.DesiNotRemovable };
        FieldPlan stock = default;
        if (row.Stock.Kind == ProductTransferValueKind.Set)
        {
            if (variant.OnHand is not decimal onHand) return RowPlan.None with { Error = "Bu varyantın stok kaydı yok; stoğu ürün sayfasından girin." };
            if (ProductTransferDownloadedStock.Changes(row, onHand)) stock = new(ProductTransferFieldChange.Set, row.Stock.Amount);
        }
        var priceViews = new List<ProductTransferPriceView>();
        var priceChanges = new List<ProductTransferPriceChange>();
        foreach (var price in row.StorePrices)
        {
            var store = storeNames.GetValueOrDefault(price.ConnectionId) ?? "Mağaza";
            var offer = variant.StoreOffers.FirstOrDefault(item => item.ConnectionId == price.ConnectionId);
            if (offer is null) return RowPlan.None with { Error = $"{store} mağazasında bu varyantın fiyat kaydı yok; fiyatı ürün sayfasından ekleyin." };
            var sale = price.Sale.Amount ?? offer.SalePrice;
            var list = price.List.Amount ?? offer.ListPrice;
            if (list < sale) return RowPlan.None with { Error = $"{store}: liste fiyatı satış fiyatından küçük olamaz." };
            if (Rounded(offer.SalePrice) == sale && Rounded(offer.ListPrice) == list) continue;
            priceViews.Add(new ProductTransferPriceView(price.ConnectionId, store, offer.SalePrice, sale, offer.ListPrice, list));
            priceChanges.Add(new ProductTransferPriceChange(offer.OfferId, offer.Version, sale, list));
        }

        if (conflicts.Split.TryGetValue(variant.VariantId, out var splitConflict)) return RowPlan.None with { Error = splitConflict };
        // Product-level fields: every row of the product must ask for the same value.
        if (row.Title.Kind == ProductTransferValueKind.Set && conflicts.Title.TryGetValue(variant.ProductId, out var titleConflict)) return RowPlan.None with { Error = titleConflict };
        if (row.Vat.Kind == ProductTransferValueKind.Set && conflicts.Vat.TryGetValue(variant.ProductId, out var vatConflict)) return RowPlan.None with { Error = vatConflict };
        if (row.Desi.Kind == ProductTransferValueKind.Set && conflicts.Desi.TryGetValue(variant.ProductId, out var desiConflict)) return RowPlan.None with { Error = desiConflict };
        var titleChanged = row.Title.Kind == ProductTransferValueKind.Set && TextChanged(row.Title.Text, variant.ProductTitle);
        // A name refused at reading (it starts like a formula) is refused only when it changes the stored one.
        if (titleChanged && row.Title.Error is { } titleRefusal) return RowPlan.None with { Error = titleRefusal };
        var title = titleChanged ? new TextPlan(ProductTransferFieldChange.Set, row.Title.Text) : default;
        var vat = row.Vat.Kind == ProductTransferValueKind.Set && (variant.VatRate is not decimal storedVat || Rounded(storedVat) != row.Vat.Amount)
            ? new FieldPlan(ProductTransferFieldChange.Set, row.Vat.Amount) : default;
        TextPlan brand = default;
        if (row.Brand.Kind == ProductTransferValueKind.Set)
        {
            if (conflicts.Brand.TryGetValue(variant.ProductId, out var brandConflict)) return RowPlan.None with { Error = brandConflict };
            var brandKey = Persistence.PanelBrandByName.Key(row.Brand.Text);
            if (brandKey != Persistence.PanelBrandByName.Key(variant.BrandName))
            {
                if (switchedOffBrands.Contains(brandKey)) return RowPlan.None with { Error = $"«{row.Brand.Text}» markası panelde kapalı; Eşleştirmeler › Marka Eşleme'den açın ya da başka bir marka yazın." };
                brand = new TextPlan(ProductTransferFieldChange.Set, row.Brand.Text);
            }
        }

        // The description (the model's): a row carrying the stored text (an export loaded back) changes nothing; a changed one
        // is cleaned and checked as the editor and Toplu Değer Ata check it.
        TextPlan description = default;
        if (row.Description.Kind == ProductTransferValueKind.Set)
        {
            if (conflicts.Description.TryGetValue(variant.ProductId, out var descriptionConflict)) return RowPlan.None with { Error = descriptionConflict };
            if (DescriptionChanged(row.Description.Text, variant.Description))
            {
                if (row.Description.Error is { } descriptionRefusal) return RowPlan.None with { Error = descriptionRefusal };
                var (cleaned, descriptionError) = clean(row.Description.Text!);
                if (descriptionError is not null) return RowPlan.None with { Error = descriptionError };
                if (DescriptionChanged(cleaned, variant.Description)) description = new TextPlan(ProductTransferFieldChange.Set, cleaned);
            }
        }

        TextPlan barcode = default;
        if (row.NewBarcode.Kind == ProductTransferValueKind.Set && !string.Equals(row.NewBarcode.Text, variant.Barcode?.Trim(), StringComparison.Ordinal))
        {
            var key = CatalogKeyNormalizer.Key(row.NewBarcode.Text);
            if (barcodeClaims.TryGetValue(key, out var claimRows)) return RowPlan.None with { Error = $"\"{row.NewBarcode.Text}\" barkodu dosyada birden çok varyanta yazılmış (satır {claimRows})." };
            if (byBarcode.TryGetValue(key, out var holders) && holders.FirstOrDefault(holder => holder.VariantId != variant.VariantId) is { } holder)
                return RowPlan.None with { Error = $"\"{row.NewBarcode.Text}\" barkodu başka bir varyantta ({holder.Sku}) kayıtlı; bir barkod tek varyantta olabilir." };
            barcode = new TextPlan(ProductTransferFieldChange.Set, row.NewBarcode.Text);
        }
        var modelCode = row.ModelCode.Kind switch
        {
            ProductTransferValueKind.Set when !string.Equals(row.ModelCode.Text, variant.ModelCode?.Trim(), StringComparison.Ordinal) => new TextPlan(ProductTransferFieldChange.Set, row.ModelCode.Text),
            ProductTransferValueKind.Clear when !string.IsNullOrWhiteSpace(variant.ModelCode) => new TextPlan(ProductTransferFieldChange.Clear, null),
            _ => default
        };
        if (modelCode.Change == ProductTransferFieldChange.Clear && !variant.ProductDraft) return RowPlan.None with { Error = ProductRequiredFields.CannotEmpty(ProductRequiredFields.ModelCode) };
        if (modelCode.Change is not null && conflicts.ModelCode.TryGetValue(variant.ProductId, out var modelCodeConflict)) return RowPlan.None with { Error = modelCodeConflict };

        PanelPlan panel = default;
        if (row.PanelSale.Kind == ProductTransferValueKind.Set || row.PanelList.Kind == ProductTransferValueKind.Set)
        {
            var sale = row.PanelSale.Amount ?? (variant.PanelSalePrice is decimal storedSale ? Rounded(storedSale) : null);
            if (sale is not decimal newSale) return RowPlan.None with { Error = "Bu varyantın panel satış fiyatı yok; \"Panel Satış Fiyatı\" hücresini de doldurun." };
            // No list price stored or given: the list price is the sale price (shown in the preview before saving).
            var list = row.PanelList.Amount ?? (variant.PanelListPrice is decimal storedList ? Rounded(storedList) : newSale);
            if (list < newSale) return RowPlan.None with { Error = "Panel liste fiyatı panel satış fiyatından küçük olamaz." };
            var same = variant.PanelSalePrice is decimal currentSale && Rounded(currentSale) == newSale && variant.PanelListPrice is decimal currentList && Rounded(currentList) == list;
            if (!same) panel = new PanelPlan(ProductTransferFieldChange.Set, newSale, list);
        }
        return new RowPlan(cost, desi, stock, priceViews, priceChanges, null, title, barcode, modelCode, panel, vat, brand, description);
    }

    // A stored value with more than two decimals (the product editor keeps four) is the same as the file's value when it
    // rounds to it: the export writes it rounded, and reading it back must not propose a change.
    private static FieldPlan PlanField(ProductTransferValue value, decimal? stored) => value.Kind switch
    {
        ProductTransferValueKind.Set when stored is not decimal current || Rounded(current) != value.Amount => new(ProductTransferFieldChange.Set, value.Amount),
        ProductTransferValueKind.Clear when stored is not null => new(ProductTransferFieldChange.Clear, null),
        _ => default
    };

    // A description as a file holds it against the stored one: line ends and the ends of the text aside, the same text.
    // (a carriage return or another control character Excel or a CSV adds or drops is no change either).
    internal static bool DescriptionChanged(string? fileText, string? stored) => TextChanged(fileText, stored);

    // The name or the description of a row against the stored one, compared as the export wrote it.
    internal static bool TextChanged(string? fileText, string? stored) =>
        !string.Equals(NormalizeText(fileText), NormalizeText(stored), StringComparison.Ordinal);

    // A carriage return reads back as a line end (XML normalises it), so line ends are compared as one; other control
    // characters are dropped.
    private static string NormalizeText(string? text) =>
        string.Concat((text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Where(character => !char.IsControl(character) || character is '\n' or '\t')).Trim();

    // The description a file asks for as it would be saved: its HTML cleaned as every file import cleans it
    // (ImportedHtmlSanitizer, the allowlist of the rich-text renderer), then checked by the editor's and Toplu Değer Ata's
    // rules (BulkProductFields: at most 60.000 characters, not empty); the error is theirs.
    internal static (string? Value, string? Error) CleanDescription(string raw)
    {
        var cleaned = ImportedHtmlSanitizer.Sanitize(raw).Trim();
        var parsed = BulkProductFields.Parse(BulkProductFields.Description, cleaned);
        return parsed.Value is { Text: { } text } ? (text, null) : (null, parsed.Error);
    }

    private static decimal Rounded(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string? InvalidMessage(ProductTransferFileRow row)
    {
        var values = new[] { row.Cost, row.Desi, row.Stock, row.Title, row.NewBarcode, row.ModelCode, row.PanelSale, row.PanelList, row.Vat, row.Brand, row.Description }.Concat(row.StorePrices.SelectMany(price => new[] { price.Sale, price.List }));
        var errors = values.Where(value => value.Kind == ProductTransferValueKind.Invalid).Select(value => value.Error).Distinct().ToList();
        return errors.Count == 0 ? null : string.Join(" ", errors);
    }

    private static (ProductTransferCandidate? Variant, string? Outcome, string? Message) Match(ProductTransferFileRow row, Dictionary<string, ProductTransferCandidate[]> bySku, Dictionary<string, ProductTransferCandidate[]> byBarcode, bool skuOnly)
    {
        var skuKey = CatalogKeyNormalizer.Key(row.Sku);
        var barcodeKey = CatalogKeyNormalizer.Key(row.Barcode);
        if (row.CodeError is not null) return (null, "ERROR", row.CodeError);
        // The barcode is being written: it is a new value, not a code that names the variant.
        if (skuOnly)
        {
            if (skuKey.Length == 0) return (null, "ERROR", "Barkod aktarılırken satır Stok Kodu ile eşleştirilir; bu satırda stok kodu yok.");
            var matches = bySku.TryGetValue(skuKey, out var found) ? found : [];
            if (matches.Length > 1) return (null, "AMBIGUOUS", $"\"{row.Sku}\" stok kodu {matches.Length} varyantta var.");
            return matches.Length == 1 ? (matches[0], null, null) : (null, "UNMATCHED", "Stok kodu katalogda yok.");
        }
        if (skuKey.Length == 0 && barcodeKey.Length == 0) return (null, "ERROR", "Stok kodu ya da barkod yok.");
        var skuMatches = skuKey.Length > 0 && bySku.TryGetValue(skuKey, out var foundBySku) ? foundBySku : [];
        var barcodeMatches = barcodeKey.Length > 0 && byBarcode.TryGetValue(barcodeKey, out var foundByBarcode) ? foundByBarcode : [];
        if (skuMatches.Length > 1) return (null, "AMBIGUOUS", $"\"{row.Sku}\" stok kodu {skuMatches.Length} varyantta var.");
        if (skuMatches.Length == 1)
        {
            // Both codes given and both found, but on different variants: the row cannot say which one it means.
            if (barcodeMatches.Length == 1 && barcodeMatches[0].VariantId != skuMatches[0].VariantId)
                return (null, "ERROR", "Stok kodu ile barkod farklı varyantları gösteriyor.");
            return (skuMatches[0], null, null);
        }
        if (barcodeMatches.Length > 1) return (null, "AMBIGUOUS", $"\"{row.Barcode}\" barkodu {barcodeMatches.Length} varyantta var.");
        if (barcodeMatches.Length == 1) return (barcodeMatches[0], null, null);
        return (null, "UNMATCHED", skuKey.Length > 0 && barcodeKey.Length > 0 ? "Stok kodu ve barkod katalogda yok." : skuKey.Length > 0 ? "Stok kodu katalogda yok." : "Barkod katalogda yok.");
    }

    private static ProductTransferRowView View(ProductTransferFileRow row, ProductTransferCandidate? variant, string outcome, string? message, RowPlan plan) => new(
        row.RowNumber,
        row.Sku,
        row.Barcode,
        variant?.VariantId,
        variant?.ProductTitle,
        variant?.VariantLabel,
        variant?.CostPrice,
        row.Cost.Kind == ProductTransferValueKind.Set ? row.Cost.Amount : null,
        plan.Cost.Change,
        variant?.Desi,
        row.Desi.Kind == ProductTransferValueKind.Set ? row.Desi.Amount : null,
        plan.Desi.Change,
        variant?.OnHand,
        row.Stock.Kind == ProductTransferValueKind.Set ? row.Stock.Amount : null,
        plan.Stock.Change,
        plan.PriceViews,
        outcome,
        message,
        row.Title.Kind == ProductTransferValueKind.Set ? row.Title.Text : null,
        plan.Title.Change,
        variant?.Barcode,
        row.NewBarcode.Kind == ProductTransferValueKind.Set ? row.NewBarcode.Text : null,
        plan.Barcode.Change,
        variant?.ModelCode,
        row.ModelCode.Kind == ProductTransferValueKind.Set ? row.ModelCode.Text : null,
        plan.ModelCode.Change,
        variant?.PanelSalePrice,
        plan.Panel.Change is null ? row.PanelSale.Amount : plan.Panel.Sale,
        variant?.PanelListPrice,
        plan.Panel.Change is null ? row.PanelList.Amount : plan.Panel.List,
        plan.Panel.Change,
        variant?.VatRate,
        row.Vat.Kind == ProductTransferValueKind.Set ? row.Vat.Amount : null,
        plan.Vat.Change,
        variant?.BrandName,
        row.Brand.Kind == ProductTransferValueKind.Set ? row.Brand.Text : null,
        plan.Brand.Change,
        plan.Description.Change,
        plan.Description.Value?.Length);

    // Problems first so the seller sees them within the shown rows, then what will be written.
    private static int OutcomeRank(string outcome) => outcome switch
    {
        "ERROR" => 0,
        "AMBIGUOUS" => 1,
        "UNMATCHED" => 2,
        "UPDATE" => 3,
        "UNCHANGED" => 4,
        _ => 5
    };
}
