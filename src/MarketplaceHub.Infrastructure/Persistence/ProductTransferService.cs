using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The products page's export and import: every listed variant to a workbook, and the fields the seller picks back from
// it (ProductTransferContracts lists the fields). Cost and desi change the variant only. Stock is set the way the
// product editor sets it (ledger entry, projection to the stores with external writes on). A store price changes the
// existing offer and its price history, as the editor's price matrix does. A panel price reprices the offers that follow
// it (PanelPriceOffers.RepriceFollowersAsync, queued like a store price) and is what a linked variant without an offer is
// sent with (owner, 18 Nov 2026). Title, brand, barcode, model code and VAT are panel writes that queue nothing for a
// marketplace; a brand is found or opened by name (PanelBrandByName,
// the rule every import shares) and written to every colour card of the model, as Toplu Değer Ata writes it. The product's version is left alone for cost, desi, stock
// and store prices, since a version bump would read as a local content edit and keep later marketplace imports from
// refreshing the product's title and description; a title, code, panel price or VAT change bumps it as the editor does.
public sealed class ProductTransferService(AppDbContext db, TimeProvider timeProvider) : IProductTransferService
{
    public const long MaximumFileBytes = 10 * 1024 * 1024;
    public const int MaximumChanges = ProductTransferFileParser.MaximumRows;
    private const long MaximumExpandedBytes = 64 * 1024 * 1024;
    internal const int Chunk = 2_000;
    internal const string ImportReason = "Ürün dosyası içe aktarma";
    public const string ModelFieldMixedCode = "PRODUCT_TRANSFER_MODEL_FIELD_MIXED";
    public const string LockConflictCode = "PRODUCT_TRANSFER_BUSY";
    // The history note of a colour or size a value reached through its model (another colour's row changed it).
    public const string ModelAppliedNote = "Modelden uygulandı: aynı modelin başka bir rengi dosyada değişti.";

    public async Task<ServiceResult<ProductTransferSummaryView>> SummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var variants = ListedVariants(tenantId);
        var total = await variants.CountAsync(cancellationToken);
        var missingCost = await variants.CountAsync(variant => variant.CostPrice == null || variant.CostPrice <= 0, cancellationToken);
        var missingDesi = await variants.CountAsync(variant => variant.Desi == null, cancellationToken);
        return ServiceResult<ProductTransferSummaryView>.Ok(new ProductTransferSummaryView(total, missingCost, missingDesi));
    }

    public async Task<ServiceResult<byte[]>> ExportAsync(Guid tenantId, ProductTransferExportFilter filter, Guid? brandId, Guid? categoryId, CancellationToken cancellationToken)
    {
        var variants = ListedVariants(tenantId);
        if (filter == ProductTransferExportFilter.MissingCost) variants = variants.Where(variant => variant.CostPrice == null || variant.CostPrice <= 0);
        if (filter == ProductTransferExportFilter.MissingDesi) variants = variants.Where(variant => variant.Desi == null);
        // KATALOG-14 phase D5 B2: the brand, category and VAT columns (and the brand/category filters) are the model's, read
        // through EffectiveCatalog as every other reader; the card's copy columns are not read.
        var rows = await (
            from variant in variants
            join product in EffectiveCatalog.Products(db) on new { variant.TenantId, Id = variant.ProductId } equals new { product.TenantId, product.Id }
            where (brandId == null || product.BrandId == brandId) && (categoryId == null || product.CategoryId == categoryId)
            join brand in db.Brands on new { product.TenantId, Id = product.BrandId ?? Guid.Empty } equals new { brand.TenantId, brand.Id } into brands
            from brand in brands.DefaultIfEmpty()
            join category in db.Categories on new { product.TenantId, Id = product.CategoryId ?? Guid.Empty } equals new { category.TenantId, category.Id } into categories
            from category in categories.DefaultIfEmpty()
            orderby product.Title, product.Id, variant.SortOrder, variant.Sku
            select new
            {
                variant.Id,
                product.Title,
                ProductStatus = product.Status,
                variant.OptionSignature,
                variant.Sku,
                variant.Barcode,
                variant.ModelCode,
                Brand = brand == null ? null : brand.Name,
                Category = category == null ? null : category.Name,
                PanelSalePrice = variant.DefaultSalePrice ?? product.DefaultSalePrice,
                PanelListPrice = variant.DefaultListPrice ?? product.DefaultListPrice,
                product.VatRate,
                variant.CostPrice,
                variant.Desi,
                ProductId = product.Id,
                product.Description
            })
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // The panel price (the variant's default prices, else its product's) and the card's VAT: the values an upload
        // writes back, so an unedited file proposes nothing. The main location's stock and each store's own prices.
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(offer => offer.TenantId == tenantId)
            .OrderByDescending(offer => offer.Status == "ACTIVE").ThenBy(offer => offer.Id)
            // An own price waiting for Özel Fiyat is the one shown: an unedited file must not replace it with the panel price.
            .Select(offer => new { offer.VariantId, offer.ConnectionId, SalePrice = offer.OwnSalePrice ?? offer.SalePrice, ListPrice = offer.OwnListPrice ?? offer.ListPrice })
            .ToListAsync(cancellationToken);
        var offerByVariantStore = offers.GroupBy(offer => (offer.VariantId, offer.ConnectionId)).ToDictionary(group => group.Key, group => group.First());
        var stockByVariant = (await db.InventoryItems.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN")
            .Select(item => new { item.VariantId, item.OnHand })
            .ToListAsync(cancellationToken))
            .GroupBy(item => item.VariantId).ToDictionary(group => group.Key, group => group.First().OnHand);
        var stores = await StoresAsync(tenantId, cancellationToken);

        var header = new List<object?> { "Ürün Adı", "Varyant", "Stok Kodu", "Barkod", "Model Kodu", "Marka", "Kategori", "Durum", ProductTransferFileParser.PanelSaleHeader, ProductTransferFileParser.PanelListHeader, "KDV Oranı", "Stok", "Maliyet (₺)", "Desi", "Açıklama" };
        var widths = new List<double> { 48, 26, 22, 18, 18, 18, 22, 13, 18, 18, 11, 10, 14, 10, 60 };
        // KATALOG-14 phase D5b (owner, 17 Nov 2026): the model's description on every row of the model. One longer than an
        // Excel cell holds is left empty (an empty cell changes nothing on the way back) and its model is named in the notes.
        var tooLong = rows.Where(row => (row.Description ?? "").Length > ProductTransferFileParser.MaximumDescriptionCell)
            .Select(row => string.IsNullOrWhiteSpace(row.ModelCode) ? row.Title : row.ModelCode.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        foreach (var store in stores)
        {
            var (sale, list) = ProductTransferFileParser.StorePriceHeaders(store.Name);
            header.Add(sale);
            header.Add(list);
            widths.AddRange([Math.Max(18, sale.Length + 2), Math.Max(18, list.Length + 2)]);
        }
        header.Add(ProductTransferDownloadedStock.Header);
        widths.Add(16);
        var data = new List<IReadOnlyList<object?>>(rows.Count + 1) { header };
        data.AddRange(rows.Select(row =>
        {
            var cells = new List<object?>
            {
                row.Title,
                NullIfEmpty(row.OptionSignature),
                row.Sku,
                row.Barcode,
                row.ModelCode,
                row.Brand,
                row.Category,
                row.ProductStatus == ProductStatus.Draft ? "Taslak" : "Satışa Açık",
                Rounded(row.PanelSalePrice),
                Rounded(row.PanelListPrice),
                row.VatRate is decimal vat ? "%" + vat.ToString("0.##", CultureInfo.GetCultureInfo("tr-TR")) : null,
                stockByVariant.TryGetValue(row.Id, out var onHand) ? WholeStock(onHand) : null,
                Rounded(row.CostPrice),
                Rounded(row.Desi),
                string.IsNullOrEmpty(row.Description) || row.Description.Length > ProductTransferFileParser.MaximumDescriptionCell ? null : row.Description
            };
            foreach (var store in stores)
            {
                var storeOffer = offerByVariantStore.GetValueOrDefault((row.Id, store.ConnectionId));
                cells.Add(Rounded(storeOffer?.SalePrice));
                cells.Add(Rounded(storeOffer?.ListPrice));
            }
            cells.Add(stockByVariant.TryGetValue(row.Id, out var downloaded) ? WholeStock(downloaded) : null);
            return (IReadOnlyList<object?>)cells;
        }));
        var notes = new List<IReadOnlyList<object?>>
        {
            new object?[] { "Ürün dosyası nasıl düzenlenir?" },
            new object?[] { "Her satır bir varyanttır. Yüklerken hangi alanların panele yazılacağını siz seçersiniz: Ürün Adı, Açıklama, Marka, Barkod, Model Kodu, Panel Fiyatı, KDV Oranı, Stok, Desi, Maliyet ve mağaza fiyatları. Seçmediğiniz sütunlar dosyada olsa da okunmaz." },
            new object?[] { "Model, marka ile model kodudur: aynı model kodu başka bir markada o markanın ayrı modelidir. Marka değişikliği modeli bütün renkleriyle yeni markaya taşır; o markada aynı model kodlu bir model zaten varsa birleştirilmez, değişiklik reddedilir. Panelde aynı adlı marka varsa o kullanılır (büyük/küçük harf, Türkçe karakter ve boşluk farkı gözetilmez), yoksa yeni marka açılır; kapatılmış bir marka yeniden açılmaz, o satır hatalı olur. Marka silinemez." },
            new object?[] { "Varyant, Kategori ve Durum sütunları yalnız bilgi içindir; değiştirmeniz hiçbir şeyi değiştirmez. Stok Kodu satırın eşleştirme anahtarıdır ve değiştirilemez." },
            new object?[] { "Açıklama da modele aittir. HTML yazılabilir; editördeki gibi temizlenir, en fazla 60.000 karakter olur ve boş olamaz. Boş hücre açıklamayı değiştirmez, silmez." },
            new object?[] { "Ürün Adı, Açıklama, KDV Oranı, Desi ve Marka modele aittir (aynı marka ve model kodlu bütün renkler ve bedenler): bir satırdaki değişiklik modelin bütün renklerine ve bedenlerine uygulanır (ad, her rengin kendi renk adıyla). Yalnız bir satırı değiştirmeniz yeterlidir; eski değeri taşıyan diğer satırlar değişmemiş sayılır, aynı modelin satırlarına iki farklı yeni değer yazılırsa o modelin satırları reddedilir. Barkod tek bir varyantta olabilir ve silinemez; barkodu değiştirirken satır yalnız Stok Kodu ile eşleştirilir. Model kodunu silmek için - yazın; model kodu yalnız taslakta silinebilir, desi hiçbir üründe silinemez." },
            new object?[] { "Panel Satış Fiyatı ve Panel Liste Fiyatı ürünün panel ana fiyatıdır; liste fiyatı satış fiyatından küçük olamaz. Panel fiyatı değişince Özel Fiyat seçili olmayan mağaza fiyatları da ona göre güncellenir ve otomatik gönderimi açık mağazalara gider; fiyat kaydı olmayan bağlı varyant da pazaryerine panel fiyatıyla gönderilir. KDV yalnız panele kaydedilir." },
            new object?[] { "Maliyet: 1 adetin Türk lirası maliyeti, ürün kartındaki \"Maliyet\" alanıyla aynı değer. Kâr raporu bu değeri, müşterinin ödediği KDV dahil satış tutarından düşer. 0 maliyet girilmemiş sayılır: kayıtlı maliyeti siler, kâr hesaplanmaz ve varyant eksik maliyet listesinde kalır." },
            new object?[] { $"Desi: kargo hacim ağırlığı. Raporlar kargo ücretini, pazaryeri kargo tutarı gelmediğinde bu değerle tahmin eder. 0'dan büyük ve en fazla {ProductDesi.MaximumText} olmalıdır." },
            new object?[] { "Stok: ana depodaki eldeki stok, tam sayı. Ürün sayfasındaki stok değişikliği gibi kaydedilir: stok gönderimi açık mağazalara yeni stok gönderilir." },
            new object?[] { "İndirilen Stok: dosyayı indirdiğiniz andaki stok; bu sütunu değiştirmeyin. Stok hücresini değiştirmezseniz stok yazılmaz. "
                + "Dosyayı indirdikten sonra stoğu değişen (örneğin satılan) bir üründe Stok hücresini de değiştirdiyseniz o satır atlanır ve önizlemede listelenir." },
            new object?[] { "Mağaza fiyatları: her mağaza için satış ve liste fiyatı. Yalnız o mağazada fiyat kaydı olan varyantlar güncellenir; liste fiyatı satış fiyatından küçük olamaz. Fiyat panele kaydedilir; mağazanın otomatik fiyat ve stok gönderimi açıksa kayıttan hemen sonra o mağazaya gönderim başlar, kapalıysa başlamaz. O mağazada Özel Fiyat seçili değilse ve ürünün panel fiyatı varsa pazaryerine buradaki fiyat değil panel fiyatı gider; buradaki fiyat saklanır ve ürün sayfasında o mağazanın Özel Fiyat'ını açtığınızda kutuya gelir, Kaydet ile gider." },
            new object?[] { "Sayılar 123,45 ya da 1.234,56 biçiminde yazılabilir; ₺ ve TL işaretleri yok sayılır. Yalnız noktalı 1.234 belirsizdir ve reddedilir: 1234 ya da 1,234 yazın." },
            new object?[] { "Boş hücre değiştirilmez. Kayıtlı bir maliyeti ya da model kodunu silmek için hücreye - ya da sil yazın (model kodu yalnız taslak üründe); desi, stok, fiyat, KDV, ürün adı, marka ve barkod silinemez." },
            new object?[] { "Satır önce Stok Kodu, bulunamazsa Barkod ile eşleştirilir. Stok Kodu sütununu ve sütun başlıklarını değiştirmeyin." },
            new object?[] { "Dosyayı yükledikten sonra değişiklikler önce önizlenir; siz onaylamadan hiçbir şey kaydedilmez." },
            new object?[] { "Dosyayı .xlsx olarak kaydedin (CSV de kabul edilir) ve en fazla 20.000 satır, 10 MiB yükleyin. Formül içeren hücreler okunmaz." }
        };
        if (tooLong.Count > 0)
            notes.Insert(3, new object?[] { $"Bu Modelin Açıklaması Excel İçin Çok Uzun, Editörden Düzenleyin: {string.Join(", ", tooLong)}. Bu modellerin Açıklama hücresi boş bırakıldı; boş hücre açıklamayı değiştirmez." });
        var workbook = SimpleXlsxWriter.Write(
        [
            new SimpleXlsxSheet("Ürünler", data, widths),
            new SimpleXlsxSheet("Açıklama", notes, [150])
        ]);
        return ServiceResult<byte[]>.Ok(workbook);
    }

    public async Task<ServiceResult<ProductTransferImportPreview>> PreviewAsync(Guid tenantId, string fileName, Stream content, IReadOnlyCollection<string> fields, CancellationToken cancellationToken)
    {
        if (fields.Count == 0 || fields.Any(field => !ProductTransferFields.All.Contains(field)))
            return ServiceResult<ProductTransferImportPreview>.Fail("PRODUCT_TRANSFER_FIELDS_INVALID", "Aktarılacak en az bir alan seçin: ürün adı, açıklama, marka, barkod, model kodu, panel fiyatı, KDV oranı, stok, desi, maliyet ya da mağaza fiyatları.", 400);
        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length is 0 or > MaximumFileBytes)
            return ServiceResult<ProductTransferImportPreview>.Fail("PRODUCT_TRANSFER_FILE_SIZE", "Dosya boş olamaz ve en fazla 10 MiB olabilir.", 413);
        var safeName = Path.GetFileName(fileName);
        if (safeName.Length > 260) safeName = safeName[..260];
        var stores = await StoresAsync(tenantId, cancellationToken);
        ProductTransferFile file;
        try
        {
            buffer.Position = 0;
            file = string.Equals(Path.GetExtension(safeName), ".csv", StringComparison.OrdinalIgnoreCase)
                ? ProductTransferFileParser.ParseCsv(buffer, stores)
                : ProductTransferFileParser.ParseXlsx(buffer, MaximumExpandedBytes, stores);
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Xml.XmlException)
        {
            return ServiceResult<ProductTransferImportPreview>.Fail("PRODUCT_TRANSFER_FILE_INVALID", exception is InvalidDataException ? exception.Message : "Dosya okunamadı; Ravencia'dan indirilen ürün dosyasını yükleyin.", 422);
        }
        if (file.Rows.Count == 0)
            return ServiceResult<ProductTransferImportPreview>.Fail("PRODUCT_TRANSFER_FILE_EMPTY", "Dosyada ürün satırı yok.", 422);

        // Every variant of the tenant, archived ones included: a row is matched against the catalog as it is, and the
        // keys are compared in memory with the shared key so legacy stored forms ("ABC_01") still match. The desi a row is
        // compared with is the model's (EffectiveCatalog.Variants).
        var variants = await (
            from variant in EffectiveCatalog.Variants(db)
            where variant.TenantId == tenantId
            join product in EffectiveCatalog.Products(db) on new { variant.TenantId, Id = variant.ProductId } equals new { product.TenantId, product.Id }
            select new
            {
                variant.Id,
                variant.ProductId,
                variant.Version,
                variant.Sku,
                variant.Barcode,
                product.Title,
                variant.OptionSignature,
                variant.CostPrice,
                variant.Desi,
                ProductVersion = product.Version,
                variant.ModelCode,
                PanelSalePrice = variant.DefaultSalePrice ?? product.DefaultSalePrice,
                PanelListPrice = variant.DefaultListPrice ?? product.DefaultListPrice,
                product.VatRate,
                product.BrandId,
                ProductStatus = product.Status
            })
            .ToListAsync(cancellationToken);
        var brandNames = await db.Brands.AsNoTracking().Where(brand => brand.TenantId == tenantId).ToDictionaryAsync(brand => brand.Id, brand => brand.Name, cancellationToken);
        // A brand the file names that the user switched off: its rows are refused (PanelBrandByName never revives one).
        var switchedOffBrandKeys = new List<string>();
        if (fields.Contains(ProductTransferFields.Brand))
        {
            var brandLookup = new PanelBrandByName(db, tenantId);
            var names = file.Rows.Where(row => row.Brand.Kind == ProductTransferValueKind.Set).Select(row => row.Brand.Text).DistinctBy(PanelBrandByName.Key).ToList();
            await brandLookup.PreloadAsync(names, cancellationToken);
            foreach (var name in names)
                if ((await brandLookup.FindAsync(name, cancellationToken)).SwitchedOff is not null) switchedOffBrandKeys.Add(PanelBrandByName.Key(name));
        }
        var stockByVariant = fields.Contains(ProductTransferFields.Stock)
            ? (await db.InventoryItems.AsNoTracking().Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN").Select(item => new { item.VariantId, item.OnHand }).ToListAsync(cancellationToken))
                .GroupBy(item => item.VariantId).ToDictionary(group => group.Key, group => group.First().OnHand)
            : [];
        var storeIds = stores.Select(store => store.ConnectionId).ToArray();
        var offersByVariant = fields.Contains(ProductTransferFields.Prices)
            ? (await db.ChannelOffers.AsNoTracking().Where(offer => offer.TenantId == tenantId && storeIds.Contains(offer.ConnectionId))
                .Select(offer => new { offer.VariantId, Offer = new ProductTransferOffer(offer.ConnectionId, offer.Id, offer.Version, offer.OwnSalePrice ?? offer.SalePrice, offer.OwnListPrice ?? offer.ListPrice) }).ToListAsync(cancellationToken))
                .GroupBy(item => item.VariantId).ToDictionary(group => group.Key, group => (IReadOnlyList<ProductTransferOffer>)group.Select(item => item.Offer).ToList())
            : [];
        // The model's description each card reads (only when the description is picked: it can be long).
        var descriptions = fields.Contains(ProductTransferFields.Description)
            ? await EffectiveCatalog.Products(db).Where(product => product.TenantId == tenantId).Select(product => new { product.Id, product.Description }).ToDictionaryAsync(product => product.Id, product => (string?)product.Description, cancellationToken)
            : [];
        var candidates = variants.Select(variant => new ProductTransferCandidate(
            variant.Id, variant.ProductId, variant.Version, variant.Sku, variant.Barcode, variant.Title, variant.OptionSignature, variant.CostPrice, variant.Desi,
            stockByVariant.TryGetValue(variant.Id, out var onHand) ? onHand : null,
            offersByVariant.GetValueOrDefault(variant.Id),
            variant.ProductVersion,
            variant.ModelCode,
            variant.PanelSalePrice,
            variant.PanelListPrice,
            variant.VatRate,
            variant.BrandId is Guid brandId ? brandNames.GetValueOrDefault(brandId) : null,
            ProductDraftPolicy.IsDraft(variant.ProductStatus),
            descriptions.GetValueOrDefault(variant.ProductId),
            variant.ProductStatus == ProductStatus.Archived)).ToList();
        var preview = ProductTransferImportPlanner.Plan(safeName, file.Rows, candidates, fields, stores, file.AvailableFields, switchedOffBrandKeys);
        // SEC-003: the nightly check's price guard, measured on what the preview proposes; apply checks it again.
        var candidateById = candidates.ToDictionary(candidate => candidate.VariantId);
        var offerById = candidates.SelectMany(candidate => candidate.Offers ?? []).ToDictionary(offer => offer.OfferId);
        var (guardChanges, largestShare, tripped) = ProductTransferPriceGuard.Evaluate(PriceGuardPairs(preview.Changes,
            offerId => offerById.TryGetValue(offerId, out var offer) ? (offer.SalePrice, offer.ListPrice) : null,
            variantId => candidateById.TryGetValue(variantId, out var candidate) ? (candidate.PanelSalePrice, candidate.PanelListPrice) : (null, null)));
        return ServiceResult<ProductTransferImportPreview>.Ok(preview with { PriceGuardTripped = tripped, PriceGuardChanges = guardChanges, PriceGuardLargestShare = largestShare });
    }

    public Task<ServiceResult<ProductTransferApplyResult>> ApplyAsync(Guid tenantId, Guid userId, ApplyProductTransferCommand command, string correlationId, CancellationToken cancellationToken) =>
        new ProductTransferApplyRun(db, timeProvider, tenantId, userId, command, correlationId, cancellationToken).RunAsync();

    // The stores the export has price columns for: every connection that is not deleted and has offers, in a fixed
    // order. Two stores with one name get "(2)", "(3)" so each column pair names one store.
    private async Task<IReadOnlyList<ProductTransferStoreView>> StoresAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.Status != "DELETED"
                && db.ChannelOffers.Any(offer => offer.TenantId == tenantId && offer.ConnectionId == connection.Id))
            .OrderBy(connection => connection.PlatformCode).ThenBy(connection => connection.DisplayName).ThenBy(connection => connection.Id)
            .Select(connection => new { connection.Id, connection.DisplayName })
            .ToListAsync(cancellationToken);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return connections.Select(connection =>
        {
            var name = connection.DisplayName.Trim();
            var key = ProductTransferFileParser.HeaderKey(name);
            seen[key] = seen.GetValueOrDefault(key) + 1;
            return new ProductTransferStoreView(connection.Id, seen[key] == 1 ? name : $"{name} ({seen[key]})");
        }).ToList();
    }

    // The variants the export lists and the summary counts: those of products that are not archived, themselves not
    // archived. The desi is the model's (EffectiveCatalog.Variants, KATALOG-14 D5 step B2a).
    private IQueryable<CatalogVariant> ListedVariants(Guid tenantId) =>
        from variant in EffectiveCatalog.Variants(db)
        where variant.TenantId == tenantId && variant.Status != ProductStatus.Archived
        join product in EffectiveCatalog.Products(db) on new { variant.TenantId, Id = variant.ProductId } equals new { product.TenantId, product.Id }
        where product.Status != ProductStatus.Archived
        select variant;

    // The store offers and panel prices a change list changes, with their old prices (ProductTransferPriceGuard); a price
    // that already holds the new value is no change.
    internal static IEnumerable<(decimal? OldSale, decimal NewSale, decimal? OldList, decimal NewList)> PriceGuardPairs(IEnumerable<ProductTransferChange> changes,
        Func<Guid, (decimal Sale, decimal List)?> offerPrices, Func<Guid, (decimal? Sale, decimal? List)> panelPrices)
    {
        foreach (var change in changes)
        {
            foreach (var price in change.Prices ?? [])
            {
                var old = offerPrices(price.OfferId);
                if (old is { } known && known.Sale == price.SalePrice && known.List == price.ListPrice) continue;
                yield return (old?.Sale, price.SalePrice, old?.List, price.ListPrice);
            }
            if (change.PanelPrice is { } panel && panelPrices(change.VariantId) is var (sale, list) && (sale != panel.SalePrice || list != panel.ListPrice))
                yield return (sale, panel.SalePrice, list, panel.ListPrice);
        }
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    // Stock is a count: a whole number goes out as an integer cell ("2", not "2,00").
    private static object WholeStock(decimal onHand) => decimal.Truncate(onHand) == onHand ? (object)decimal.ToInt64(onHand) : onHand;

    private static decimal? Rounded(decimal? value) => value is decimal number ? Math.Round(number, 2, MidpointRounding.AwayFromZero) : null;
}
