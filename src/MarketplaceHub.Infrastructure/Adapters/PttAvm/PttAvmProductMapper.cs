using System.Text.Json.Nodes;
using System.Xml.Linq;
using MarketplaceHub.Application;
using ListingSaleState = MarketplaceHub.Domain.ListingSaleState;

namespace MarketplaceHub.Infrastructure.Adapters.PttAvm;

// Maps PTT AVM's product list (SOAP StokKontrolListesi, StokKontrolDetay rows) to the catalog shape every import
// reads. The barcode is the match key (the user's choice, and PTT AVM's own key for price and stock). A product
// without variants is one variant carrying the product's barcode, price and stock; a product with a VariantListesi
// becomes one variant per entry. The documentation leaves the shape of VariantListesi open (the sample answers nil),
// so its entries are read by the names PTT AVM uses on the write side (VariantBarcode, Quantity, Price,
// Attributes/Definition/Value) and their Turkish read-side spellings; an entry without a barcode is reported.
public static class PttAvmProductMapper
{
    public static (IReadOnlyList<RemoteCatalogProduct> Products, int? TotalCount, IReadOnlyList<AdapterPageIssue> Issues) Page(XElement result, IReadOnlyDictionary<string, IReadOnlyList<XElement>>? variantsByProductBarcode = null)
    {
        var products = new List<RemoteCatalogProduct>();
        var issues = new List<AdapterPageIssue>();
        int? total = null;
        foreach (var row in PttAvmHttpClient.ContractItems(result, "StokKontrolDetay"))
        {
            if (Number(row, "RowCount") is { } count && count >= 0) total ??= (int)Math.Min(count, int.MaxValue);
            if (Product(row, issues, variantsByProductBarcode) is { } product) products.Add(product);
        }
        return (products, total, issues);
    }

    internal static RemoteCatalogProduct? Product(XElement row, List<AdapterPageIssue> issues, IReadOnlyDictionary<string, IReadOnlyList<XElement>>? variantsByProductBarcode = null)
    {
        var productId = Value(row, "UrunId");
        var barcode = Value(row, "Barkod");
        if (productId is null || barcode is null)
        {
            issues.Add(new("PRODUCT_INVALID", productId ?? barcode ?? "unknown", "PttAVM ürünü içeri alınmadı: ürün kimliği veya barkodu yok."));
            return null;
        }
        var title = Value(row, "UrunAdi") ?? barcode;
        var vatRate = Number(row, "KDVOran");
        var price = SalePrice(row, vatRate);
        var activeFlag = Bool(row, "Aktif");
        var active = activeFlag ?? true;
        var images = Images(row);
        var desi = Number(row, "Desi");
        var variants = new List<RemoteCatalogVariant>();
        // The product's own VariantListesi, or else the GetProductsWithVariants entries of its barcode.
        var variantList = row.Elements().FirstOrDefault(x => x.Name.LocalName == "VariantListesi");
        IReadOnlyList<XElement> entries = variantList is not null && !PttAvmHttpClient.IsNil(variantList) && variantList.HasElements
            ? variantList.Elements().ToList()
            : variantsByProductBarcode?.GetValueOrDefault(barcode) ?? [];
        foreach (var entry in entries)
        {
            var reads = PttAvmVariantMapper.Read(entry);
            if (reads.Count == 0)
            {
                issues.Add(new("PRODUCT_VARIANT_INVALID", $"{barcode}:{PttAvmVariantMapper.Shape(entry)}", $"PttAVM ürünü {barcode} için bir varyantın barkodu veya kimliği okunamadı ({PttAvmVariantMapper.Shape(entry)}); varyant içeri alınmadı."));
                continue;
            }
            // The product barcode is the variants' model code. A variant without a barcode is named under its
            // model ("FK4530/1234"), and its stock code is the model and its name ("FK4530-S").
            foreach (var read in reads)
                variants.Add(new(read.Barcode ?? PttAvmVariantMapper.ModelVariantId(barcode, read.VariantId!), read.Barcode ?? $"{barcode}-{read.Options[PttAvmVariantMapper.VariantNameOption]}", read.Barcode, barcode,
                    read.Options, !active || read.Active == false,
                    PttAvmVariantMapper.SalePrice(read, price), null, vatRate, read.Quantity, "TRY", Snapshot(read.Source).ToJsonString(), images, Desi: desi,
                    SaleState: SaleState(activeFlag, read.Active)));
        }
        // The product's stock code is UrunKodu; the documentation says the barcode replaced it, so it falls back to the barcode.
        if (variants.Count == 0)
            variants.Add(new(barcode, Value(row, "UrunKodu") ?? barcode, barcode, null, new Dictionary<string, string>(), !active,
                price, null, vatRate, Number(row, "Miktar"), "TRY", "{}", images, Desi: desi, SaleState: SaleState(activeFlag, null)));
        // The product barcode groups the variants (for a model it is the model code).
        return new(productId, barcode, title, Value(row, "UzunAciklama") ?? Value(row, "Aciklama") ?? "", null, null,
            Value(row, "YeniKategoriId") is { } category && category != "0" ? category : null, null, images, variants, Snapshot(row).ToJsonString());
    }

    // The product row's Aktif ("Ürünün aktiflik bilgisi", set by Aktif Yap) and a variant entry's own Aktif as the shared
    // sale state: either one false closes the variant; an active product whose variant does not say is on sale. A row
    // without Aktif says nothing.
    internal static string? SaleState(bool? productActive, bool? variantActive) =>
        productActive == false || variantActive == false ? ListingSaleState.OffSale
        : productActive == true ? ListingSaleState.OnSale
        : null;

    // KDVli is the VAT-inclusive price; when PTT AVM answers 0 there it is worked out from KDVsiz and the VAT rate.
    internal static decimal? SalePrice(XElement row, decimal? vatRate)
    {
        if (Number(row, "KDVli") is { } withVat && withVat > 0) return withVat;
        if (Number(row, "KDVsiz") is { } withoutVat && withoutVat > 0 && vatRate is { } rate) return PttAvmPriceInventoryRules.Price(withoutVat * (1 + rate / 100m)); // no VAT rate: the VAT-exclusive price is no sale price, it stays unknown
        return null;
    }

    private static IReadOnlyList<string> Images(XElement row)
    {
        var urls = new List<string>();
        foreach (var name in new[] { "Resim1Url", "Resim2Url", "Resim3Url" })
            if (Value(row, name) is { } url) urls.Add(url);
        var list = row.Elements().FirstOrDefault(x => x.Name.LocalName == "ResimListesi");
        if (list is not null && !PttAvmHttpClient.IsNil(list))
            foreach (var item in list.Elements())
                if ((item.HasElements ? FirstValue(item, "Url", "ResimUrl", "url") : item.Value.Trim()) is { Length: > 0 } url) urls.Add(url);
        return urls.Where(url => Uri.TryCreate(url, UriKind.Absolute, out var address) && address.Scheme is "http" or "https").Distinct(StringComparer.Ordinal).ToList();
    }

    // Every non-nil field as JSON (nested lists keep their own fields), never the image streams.
    internal static JsonObject Snapshot(XElement element)
    {
        var snapshot = new JsonObject();
        foreach (var field in element.Elements())
        {
            var name = field.Name.LocalName;
            if (PttAvmHttpClient.IsNil(field) || name.EndsWith("Stream", StringComparison.Ordinal)) continue;
            if (field.HasElements) snapshot[name] = new JsonArray([.. field.Elements().Select(x => (JsonNode)(x.HasElements ? Snapshot(x) : JsonValue.Create(x.Value.Trim())))]);
            else if (field.Value.Trim() is { Length: > 0 } text) snapshot[name] = text;
        }
        return snapshot;
    }

    // The product a BarkodKontrol answer names: its fields under the result element, or under a StokKontrolDetay in it.
    internal static RemoteProduct? CodeCheckProduct(string code, XElement result)
    {
        if (PttAvmHttpClient.IsNil(result)) return null;
        var row = result.Elements().Any(x => x.Name.LocalName == "UrunId") ? result : result.Descendants().FirstOrDefault(x => x.Name.LocalName == "StokKontrolDetay");
        var productId = PttAvmHttpClient.ContractValue(row, "UrunId");
        if (row is null || productId is null || productId == "0") return null;
        return new(productId, code, PttAvmHttpClient.ContractValue(row, "Barkod"), PttAvmHttpClient.ContractValue(row, "UrunKodu"), Snapshot(row).ToJsonString());
    }

    // For each barcode the products of GetProductsWithVariants (by product code) whose variants hold it.
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> ProductsHolding(IReadOnlyDictionary<string, IReadOnlyList<XElement>> variantList, IReadOnlyList<string> barcodes) =>
        barcodes.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(code => code, IReadOnlyList<string> (code) => [.. variantList
            .Where(product => product.Value.SelectMany(PttAvmVariantMapper.Read).Any(variant => CatalogKeyNormalizer.SameKey(code, variant.Barcode))).Select(product => product.Key)], StringComparer.OrdinalIgnoreCase);

    private static string? Value(XElement element, string name) => PttAvmHttpClient.ContractValue(element, name);

    private static string? FirstValue(XElement element, params string[] names) => names.Select(name => Value(element, name)).FirstOrDefault(x => x is not null);

    // O5: xs:decimal is dot-decimal; a comma value stays unknown instead of being read as a hundred times itself.
    private static decimal? Number(XElement element, string name) => RemoteJson.ParseDecimal(Value(element, name));

    private static bool? Bool(XElement element, string name) => bool.TryParse(Value(element, name), out var value) ? value : null;
}
