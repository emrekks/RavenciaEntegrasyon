using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record N11SkuAttribute(long Id, long? ValueId, string? CustomValue);
internal sealed record N11SkuDraft(string Title, string Description, long CategoryId, string ProductMainId, int PreparingDay,
    string ShipmentTemplate, string StockCode, string? Barcode, int Quantity, IReadOnlyList<string> Images,
    IReadOnlyList<N11SkuAttribute> Attributes, decimal SalePrice, decimal ListPrice, int VatRate);

// n11 product create body (developer.n11.com "Ürün Yükleme"). Every variant is one SKU
// keyed by its stock code (the variant SKU, which price/stock writes use too); SKUs that
// share productMainId (the model code) appear as one product. The brand is attribute 1
// sent as free text because n11 has no brand list. Other attributes are sent by n11 value
// id, or as free text where the attribute accepts it. The shipment template comes from the
// connection settings; the preparing day is the product card's Teslimat Süresi, else the
// connection's preparing day.
internal sealed class N11ProductPublicationComposer(AppDbContext db, IConfiguration configuration, PublicationSharedReads? shared = null)
{
    internal const string BrandAttributeId = "1";
    internal const int DefaultPreparingDay = 3;
    internal const int MaxPreparingDay = 30;
    internal const int MaxShipmentTemplateLength = 100;
    private const int MaxStockCodeLength = 255;
    internal const string ShipmentTemplateCode = "N11_SHIPMENT_TEMPLATE_REQUIRED";
    internal const string ShipmentTemplateMessage =
        "N11'de ürün açmak için kargo şablonu seçilmemiş. Sol menüden Entegrasyonlar sayfasını açın, N11 bağlantısının kartındaki Yönet düğmesine basın, açılan pencerede Araçlar sekmesine geçin. N11 Ürün Açma Ayarları bölümündeki Kargo Şablonu listesinden (şablonlar N11 satıcı panelinizden okunur) birini seçip Ayarları Kaydet'e basın, sonra ürünü N11'e yeniden yayınlayın.";

    public async Task<ServiceResult<ProductPublicationDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, PublicationDryRun? run = null)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return NotFound();
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);

        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.N11, shared, cancellationToken);
        if (connection is null) return NotFound();
        var (shipmentTemplate, connectionPreparingDay) = PublishSettings(connection.SettingsJson);
        // The product card's Teslimat Süresi; the connection's preparing day only for a card without one.
        var preparingDay = PreparingDay(product.DeliveryDays, connectionPreparingDay);
        if (shipmentTemplate is null && run.Stops(Fail(ShipmentTemplateCode, ShipmentTemplateMessage)) is { } templateRefusal) return templateRefusal;
        if (preparingDay is < 1 or > MaxPreparingDay)
            if (run.Stops(Fail("N11_PREPARING_DAY_INVALID", $"Ürün kartındaki teslimat süresi (yoksa N11 bağlantısındaki hazırlık süresi) 1-{MaxPreparingDay} gün arasında olmalıdır.")) is { } refusal) return refusal;
        var profile = run.ProfileOf(await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken), tenantId, productId, connectionId);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", ImportedListingProfiles.MissingPublicationMessage("N11"));
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki yayın kaydı devre dışı; yayın işi oluşturulamaz.");

        var loaded = await LoadAttributeContextAsync(tenantId, product, connectionId, profile, cancellationToken, run);
        if (!loaded.Succeeded && run.Stops(Relay(loaded)) is { } contextRefusal) return contextRefusal;

        var variants = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived).OrderBy(x => x.Id).ToListAsync(shared, cancellationToken);
        if (variants.Count == 0) return Fail("PRODUCT_VARIANT_REQUIRED", "Yayın için en az bir etkin varyant gerekir.");
        // A variant already live on n11 (live state and an n11 variant link) is not sent again: publishing a partly refused
        // card sends only its other variants, under the same productMainId so n11 keeps them in one product. A variant whose
        // link n11 no longer knows (NOT_FOUND or REJECTED) is not live there and goes again. One the owner cut (UNLINKED) never goes.
        var cardVariantIds = variants.Select(x => x.Id).ToArray();
        var liveVariantIds = await (from state in db.MarketplaceListingStates.AsNoTracking()
                                    join link in db.MarketplaceVariantLinks.AsNoTracking() on new { state.TenantId, state.ConnectionId, state.VariantId } equals new { link.TenantId, link.ConnectionId, link.VariantId }
                                    where state.TenantId == tenantId && state.ConnectionId == connectionId && cardVariantIds.Contains(state.VariantId) && state.ActualStatus == "LIVE"
                                        && link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected
                                    select state.VariantId).ToListAsync(cancellationToken);
        var cutVariantIds = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && cardVariantIds.Contains(x.VariantId) && x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked)
            .Select(x => x.VariantId).ToListAsync(cancellationToken);
        variants = variants.Where(x => !liveVariantIds.Contains(x.Id) && !cutVariantIds.Contains(x.Id)).ToList();
        if (variants.Count == 0) return Fail("PRODUCT_ALREADY_LIVE", "Kartın bütün varyantları N11'de zaten yayında.", status: 409);
        if (variants.Count > N11PriceInventoryRules.MaxSkusPerRequest)
            if (run.Stops(Fail("PRODUCT_BATCH_LIMIT_EXCEEDED", $"Tek N11 ürün açma isteğinde en fazla {N11PriceInventoryRules.MaxSkusPerRequest} varyant gönderilebilir.")) is { } refusal) return refusal;
        if (variants.Any(x => string.IsNullOrWhiteSpace(x.Sku) || x.Sku.Trim().Length > MaxStockCodeLength))
            if (run.Stops(Fail("STOCK_CODE_INVALID", $"N11 stok kodu olarak kullanılan SKU boş olmamalı ve en fazla {MaxStockCodeLength} karakter olmalıdır.")) is { } refusal) return refusal;
        if (variants.Select(x => x.Sku.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != variants.Count)
            if (run.Stops(Fail("STOCK_CODE_DUPLICATE", "N11 ürün açma isteğindeki stok kodları (SKU) benzersiz olmalıdır.")) is { } refusal) return refusal;
        var barcodes = variants.Where(x => !string.IsNullOrWhiteSpace(x.Barcode)).Select(x => x.Barcode!.Trim()).ToList();
        if (barcodes.Distinct(StringComparer.OrdinalIgnoreCase).Count() != barcodes.Count)
            if (run.Stops(Fail("BARCODE_DUPLICATE", "N11 ürün açma isteğindeki barkodlar benzersiz olmalıdır.")) is { } refusal) return refusal;
        // n11 keys a listing by its stock code (the variant link carries it), so both codes are checked.
        if (await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenantId, connectionId, variants.Select(x => x.Id).ToArray(), barcodes, variants.Select(x => x.Sku.Trim()).ToArray(), cancellationToken) is { } takenCode)
            if (run.Stops(Fail("BARCODE_DUPLICATE", ProductPublicationComposer.ConnectionDuplicateMessage(takenCode), status: 409)) is { } taken) return taken;
        // KATALOG-14 phase D5b: the model's code (EffectiveCatalog.CardModelCodesAsync).
        var modelCodes = await EffectiveCatalog.CardModelCodesAsync(db, tenantId, productId, variants.Select(x => x.ModelCode), cancellationToken, shared: shared);
        if (modelCodes.Count != 1 || string.IsNullOrWhiteSpace(modelCodes[0]))
            if (run.Stops(Fail("MODEL_CODE_REQUIRED", "N11 varyant grubu tek bir ortak model kodu (productMainId) kullanmalıdır.")) is { } refusal) return refusal;
        var productMainId = modelCodes.FirstOrDefault() ?? "";

        var variantIds = variants.Select(x => x.Id).ToArray();
        var optionRows = await VariantOptionRows.OfCardAsync(db, tenantId, productId, cancellationToken, shared);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.Status == "ACTIVE").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var inventories = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToDictionaryAsync(x => x.VariantId, cancellationToken);
        run.OffersOf(offers, variantIds);
        OfferModelVat.Apply(offers, product.VatRate);
        if (offers.Count != variants.Count)
            if (run.Stops(Fail("CHANNEL_OFFER_REQUIRED", await SaleStatusScope.OfferRequiredMessageAsync(db, tenantId, connectionId, variantIds, PlatformCodes.N11, "'de", cancellationToken))) is { } refusal) return refusal;
        if (inventories.Count != variants.Count)
            if (run.Stops(Fail("INVENTORY_REQUIRED", "Her varyant için MAIN stok kaydı gerekir.")) is { } refusal) return refusal;

        var sizeChartAssetId = await SizeCharts.SizeChartPlacement.ModelAssetIdAsync(db, tenantId, product, variants, cancellationToken, shared: shared);
        // Every size of a colour goes with the colour's pictures (PublicationVariantMedia, colour rule).
        var colours = await PublicationColours.LoadAsync(db, tenantId, product, variants, cancellationToken, shared: shared);
        var media = await (from productMedia in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on productMedia.FileAssetId equals asset.Id
                           where productMedia.TenantId == tenantId && productMedia.ProductId == productId && productMedia.Status == "ACTIVE"
                               && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                               && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby productMedia.SortOrder, productMedia.Id
                           select new { productMedia.VariantId, asset.Id, asset.Classification, asset.RelativePath }).ToListAsync(shared, cancellationToken);
        // The model's size chart for a card whose own rows lack it (another colour card holds it): it goes last all the same.
        var modelChart = await SizeCharts.SizeChartPlacement.MissingAssetAsync(db, tenantId, sizeChartAssetId, media.Select(x => x.Id), cancellationToken);
        var chartRow = modelChart is null ? null : new { VariantId = (Guid?)null, modelChart.Id, modelChart.Classification, modelChart.RelativePath };
        var title = (profile.TitleOverride ?? product.Title).Trim();
        var description = (profile.DescriptionOverride ?? product.Description).Trim();
        if (title.Length is < 15 or > 255)
            if (run.Stops(Fail("PRODUCT_TITLE_INVALID", "N11 ürün başlığı 15-255 karakter olmalıdır.", "title")) is { } refusal) return refusal;
        if (description.Length == 0)
            if (run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", "N11 ürün açıklaması boş olamaz.")) is { } refusal) return refusal;

        if (run.FoundBeforeItems<ProductPublicationDraft>() is { } unbuildable) return unbuildable;
        if (loaded.Value is not { } attributeContext) return Relay(loaded);
        var skus = new List<N11SkuDraft>(variants.Count);
        var draftVariants = new List<PublicationVariantDraft>(variants.Count);
        foreach (var variant in variants)
        {
            var stockCode = variant.Sku.Trim();
            var offer = offers[variant.Id];
            // Before the price: without the rate a price kept without VAT is unknown, not wrong.
            if (offer.VatRate is null && run.StopsVariant(Fail(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(variant.Sku)), variant.Sku) is { } unrated) return unrated;
            var salePrice = N11PriceInventoryRules.Price(PriceInventoryComposer.OutboundSalePrice(offer));
            var listPrice = N11PriceInventoryRules.Price(PriceInventoryComposer.OutboundListPrice(offer));
            if (!OfferModelVat.PriceUnknown(offer, offer.VatRate) && (!string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || salePrice <= 0 || listPrice < salePrice))
                if (run.StopsVariant(Fail("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' için TRY para birimi ve listPrice >= salePrice > 0 kuralı sağlanmalıdır."), variant.Sku) is { } refusal) return refusal;
            var vatRate = offer.VatRate is { } modelRate ? VatRate(modelRate) : null;
            if (offer.VatRate is { } given && vatRate is null)
                if (run.StopsVariant(Fail("VAT_RATE_INVALID", $"'{variant.Sku}' için KDV oranı {given.ToString("0.##", CultureInfo.InvariantCulture)}; N11 yalnız 0, 1, 10 veya 20 kabul eder."), variant.Sku) is { } refusal) return refusal;

            // Explicit variant media replaces the product gallery for that variant.
            var relevantMedia = PublicationVariantMedia.For(media, variant.Id, x => x.VariantId, x => x.Id, sizeChartAssetId, colours, chartRow);
            if (relevantMedia.Where(x => x.Classification == "PRODUCT_MEDIA_URL").Any(x => !ProductPublicationComposer.IsPublicHttpsUrl(x.RelativePath.Trim())))
                if (run.StopsVariant(Fail("PRODUCT_MEDIA_PUBLIC_URL_INVALID", $"'{variant.Sku}' için görsel adresleri geçerli herkese açık HTTPS adresi olmalıdır."), variant.Sku) is { } refusal) return refusal;
            var pictureUrls = relevantMedia
                .Select(item => (item.Id, Url: item.Classification == "PRODUCT_MEDIA_URL" ? item.RelativePath.Trim() : ProductPublicationComposer.BuildPublicProductMediaUrl(configuration["Marketplace:PublicBaseUrl"], item.Id)))
                .ToList();
            var imageUrls = ProductPublicationComposer.SelectPublicationImageUrls(pictureUrls.Select(item => item.Url), PublicationVariantMedia.SizeChartUrl(pictureUrls, sizeChartAssetId));
            if (imageUrls.Count == 0)
                if (run.StopsVariant(Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", $"'{variant.Sku}' için en az bir herkese açık HTTPS ürün görseli gerekir."), variant.Sku) is { } refusal) return refusal;

            var composed = await VariantAttributesAsync(attributeContext, optionRows, variant, title, cancellationToken, run: run);
            if (!composed.Succeeded && run.StopsVariant(Relay(composed), variant.Sku) is { } attributeRefusal) return attributeRefusal;
            var attributes = composed.Value ?? [];

            var barcode = string.IsNullOrWhiteSpace(variant.Barcode) ? null : variant.Barcode.Trim();
            var quantity = (int)N11PriceInventoryRules.Quantity(inventories[variant.Id].Available - offer.SafetyStock);
            skus.Add(new(title, description, attributeContext.RemoteCategoryId, productMainId, preparingDay, shipmentTemplate ?? "", stockCode, barcode, quantity, imageUrls, attributes, salePrice, listPrice, vatRate ?? 0));
            draftVariants.Add(new(variant.Id, stockCode, barcode ?? ""));
        }

        if (run.Found<ProductPublicationDraft>() is { } found) return found;
        var payloadJson = Payload(N11PriceInventoryRules.Integrator, skus);
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        return ServiceResult<ProductPublicationDraft>.Ok(new(profile.Id, attributeContext.CategoryExternalId, attributeContext.BrandName, payloadHash, payloadJson, draftVariants));
    }

    // What every SKU's attribute list is built from: the verified n11 category of the card, its attribute snapshot and
    // mappings, the connection defaults and the product brand. Product create and product update share it, so an update
    // sends the same attributes a create would.
    internal sealed record AttributeContext(
        string CategoryExternalId,
        long RemoteCategoryId,
        IReadOnlyList<ReferenceItem> RemoteAttributes,
        IReadOnlyDictionary<string, ReferenceItem> RemoteById,
        IReadOnlyDictionary<Guid, IReadOnlyList<AttributeMapping>> MappingsByLocalId,
        IReadOnlyDictionary<string, N11SkuAttribute> AttributeDefaults,
        IReadOnlyList<ProductFieldSources.FieldDefault> FieldDefaults,
        IReadOnlyList<ProductAttributeAssignment> Assignments,
        IReadOnlyList<AttributeDefinition> LocalAttributes,
        IReadOnlyList<AttributeValue> LocalValues,
        string BrandName,
        Guid TenantId,
        Guid ConnectionId);


    internal async Task<ServiceResult<AttributeContext>> LoadAttributeContextAsync(Guid tenantId, CatalogCard product, Guid connectionId, ChannelListingProfile profile, CancellationToken cancellationToken,
        PublicationDryRun? run = null, RequiredAttributeGaps? gaps = null)
    {
        var categoryMapping = product.CategoryId is Guid categoryId
            ? await db.CategoryMappings.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == categoryId && x.Status == "VERIFIED")
                .Join(db.ReferenceSnapshots.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORIES" && x.IsCurrent),
                    mapping => mapping.SnapshotId, snapshot => snapshot.Id, (mapping, _) => mapping)
                .SingleOrDefaultAsync(shared, cancellationToken)
            : null;
        if (categoryMapping is null)
        {
            var unmapped = await CategoryMappingRequirement.MessageAsync(db, tenantId, connectionId, product.CategoryId, ListingVerificationPolicy.PlatformName(PlatformCodes.N11), cancellationToken, shared);
            return Refuse<AttributeContext>(CategoryMappingRequirement.Code, unmapped, "categoryId");
        }
        if (!string.IsNullOrWhiteSpace(profile.ExternalCategoryId) && profile.ExternalCategoryId != categoryMapping.ExternalId)
            return Refuse<AttributeContext>("LISTING_MAPPING_CONFLICT",
                await ListingMappingConflict.CategoryAsync(db, categoryMapping, profile.ExternalCategoryId, ListingVerificationPolicy.PlatformName(PlatformCodes.N11), cancellationToken), status: 409);
        if (!long.TryParse(categoryMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var remoteCategoryId) || remoteCategoryId <= 0)
            return Refuse<AttributeContext>("CATEGORY_MAPPING_INVALID", "N11 kategori kimliği pozitif bir tam sayı olmalıdır.", "categoryId");
        // n11 lists products only on leaf categories.
        if (!await db.ReferenceEntriesOf(tenantId)
            .AnyAsync(x => x.TenantId == tenantId && x.SnapshotId == categoryMapping.SnapshotId && x.ResourceType == "CATEGORIES"
                && x.ExternalId == categoryMapping.ExternalId && x.IsActive && x.IsLeaf, shared, cancellationToken))
            return Refuse<AttributeContext>("CATEGORY_LEAF_REQUIRED", "N11'de ürün yalnız en alt kategoriye açılabilir; kategori eşlemesini bir alt kategoriye güncelleyin.", "categoryId");

        var categorySnapshot = await db.ReferenceSnapshots.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "CATEGORY_ATTRIBUTES"
                && x.ScopeExternalId == categoryMapping.ExternalId && x.IsCurrent, shared, cancellationToken);
        if (categorySnapshot is null) return Refuse<AttributeContext>("ATTRIBUTE_SNAPSHOT_REQUIRED", "Seçilen N11 kategorisinin güncel özellik listesi gerekir; Eşleştirmeler › Kategori Eşleme'de Pazaryerinden Güncelle ile okuyun.");
        var remoteAttributes = await db.ReferenceEntriesOf(tenantId).Where(x => x.TenantId == tenantId && x.SnapshotId == categorySnapshot.Id && x.ResourceType == "CATEGORY_ATTRIBUTES" && x.IsActive).ToListAsync(shared, cancellationToken);
        var attributeMappings = await db.AttributeMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId == categoryMapping.ExternalId
                && x.SnapshotId == categorySnapshot.Id && x.Status == "VERIFIED")
            .ToListAsync(shared, cancellationToken);
        if (AttributeFieldConflict.Find(attributeMappings) is { } conflict)
            return await AttributeFieldConflict.RefusalAsync<AttributeContext>(db, tenantId, connectionId, ListingVerificationPolicy.PlatformName(PlatformCodes.N11),
                categoryMapping.ExternalId, conflict, remoteAttributes, cancellationToken);
        var remoteById = remoteAttributes.ToDictionary(x => x.ExternalId, StringComparer.Ordinal);
        var mappingsByLocalId = AttributeFieldConflict.ByLocalId(attributeMappings);
        var staleNames = await AttributeFieldConflict.StaleNamesAsync(db, tenantId, attributeMappings, remoteById.ContainsKey, cancellationToken);
        foreach (var mapping in attributeMappings)
        {
            if (!remoteById.ContainsKey(mapping.ExternalId))
                if (run.Stops(Refuse<AttributeContext>("ATTRIBUTE_MAPPING_STALE", AttributeFieldConflict.StaleMessage(ListingVerificationPolicy.PlatformName(PlatformCodes.N11), staleNames[mapping.LocalId]), status: 409)
                    .On(mapping.ExternalId, staleNames[mapping.LocalId])) is { } refusal) return refusal;
            if (!long.TryParse(mapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out _)) return Refuse<AttributeContext>("MAPPING_IDENTIFIER_INVALID", "N11 özellik kimlikleri sayısal olmalıdır.");
        }
        // The brand (attribute 1) is always filled from the product brand, so it needs no mapping.
        var missingRequiredExternalIds = RequiredAttributeMappingPolicy.FindMissingExternalIds(
            categorySnapshot.Id,
            remoteAttributes.Where(x => x.IsRequired == true && x.ExternalId != BrandAttributeId).Select(x => new RequiredAttributeMappingReference(categorySnapshot.Id, x.ExternalId)),
            attributeMappings.Select(x => new RequiredAttributeMappingReference(x.SnapshotId, x.ExternalId)));
        // Connection defaults fill the attributes a product leaves empty, so a required
        // attribute with a usable default needs no panel attribute mapping.
        var attributeDefaults = await ResolveAttributeDefaultsAsync(tenantId, connectionId, categoryMapping.ExternalId, remoteAttributes, cancellationToken);
        var fieldDefaults = (await ProductFieldSources.LoadAsync(db, tenantId, connectionId, remoteAttributes, cancellationToken, shared)).Where(field => field.ExternalAttributeId != BrandAttributeId).ToList();
        foreach (var required in remoteAttributes.Where(x => missingRequiredExternalIds.Contains(x.ExternalId) && !attributeDefaults.ContainsKey(x.ExternalId) && fieldDefaults.All(field => field.ExternalAttributeId != x.ExternalId)))
            if (gaps is not null) gaps.Unmapped(required.Name);
            else if (run.Stops(Refuse<AttributeContext>("REQUIRED_ATTRIBUTE_MAPPING_REQUIRED", $"Zorunlu N11 özelliği '{required.Name}' eşlenmemiş.").On(required)) is { } refusal) return refusal;

        var brand = product.BrandId is Guid brandId
            ? await db.Brands.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == brandId && x.IsActive, shared, cancellationToken)
            : null;
        if (brand is null || string.IsNullOrWhiteSpace(brand.Name)) return Refuse<AttributeContext>("BRAND_REQUIRED", "N11 ürün açma için etkin bir yerel marka seçilmelidir.", "brandId");

        // A panel attribute the marketplace category has no field for (Cep on Hepsiburada Bluz) is not sent: only mapped
        // attributes travel. Required marketplace fields are still checked above and per variant.
        var assignments = (await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == product.Id).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(shared, cancellationToken))
            .Where(x => mappingsByLocalId.ContainsKey(x.AttributeId)).ToList();
        var localAttributes = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && mappingsByLocalId.Keys.Contains(x.Id)).ToListAsync(shared, cancellationToken);
        var localValues = await db.AttributeValues.AsNoTracking().Where(x => x.TenantId == tenantId && mappingsByLocalId.Keys.Contains(x.AttributeId) && x.IsActive).ToListAsync(shared, cancellationToken);
        return ServiceResult<AttributeContext>
            .Ok(new(categoryMapping.ExternalId, remoteCategoryId, remoteAttributes, remoteById, mappingsByLocalId, attributeDefaults, fieldDefaults,
                assignments, localAttributes, localValues, brand.Name.Trim(), tenantId, connectionId));
    }

    // One SKU's n11 attributes: the brand (attribute 1, free text), the mapped product attributes, the variant options
    // (colour, size), then connection defaults and product fields for what is still empty. Every attribute the category
    // marks required must be there; an update given gaps notes the missing ones and decides (RequiredAttributeGaps). A check (`run`) notes
    // every field's own refusal and goes on: the field counts as filled then, so it is not called missing as well.
    internal async Task<ServiceResult<IReadOnlyList<N11SkuAttribute>>> VariantAttributesAsync(AttributeContext context, IReadOnlyList<VariantOptionRow> optionRows, CatalogVariant variant, string title,
        CancellationToken cancellationToken, RequiredAttributeGaps? gaps = null, PublicationDryRun? run = null)
    {
        var tenantId = context.TenantId;
        var connectionId = context.ConnectionId;
        var attributes = new List<N11SkuAttribute> { new(long.Parse(BrandAttributeId, CultureInfo.InvariantCulture), null, context.BrandName) };
        var emittedIds = new HashSet<long> { attributes[0].Id };
        foreach (var group in VariantAttributeAssignments.ForVariant(context.Assignments, variant.Id))
        {
            if (!context.MappingsByLocalId.TryGetValue(group.Key, out var mappings)
                || mappings.Count == 0)
            {
                if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("ATTRIBUTE_MAPPING_REQUIRED", "Üründe kullanılan özellik için doğrulanmış N11 eşlemesi bulunamadı."), variant.Sku) is { } refusal) return refusal;
                continue;
            }
            // A panel attribute mapped to several fields of the category fills each through that field's own value mapping.
            var values = group.ToList();
            foreach (var mapping in mappings)
            {
                // The product brand is the n11 brand; a panel attribute mapped to it is not sent.
                if (mapping.ExternalId == BrandAttributeId) continue;
                var remote = context.RemoteById[mapping.ExternalId];
                if (values.Count > 1)
                {
                    if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("ATTRIBUTE_MULTIVALUE_UNSUPPORTED", $"N11 '{remote.Name}' özelliği için tek değer kabul eder.").On(remote), variant.Sku) is { } refusal) return refusal;
                    emittedIds.Add(long.Parse(mapping.ExternalId, CultureInfo.InvariantCulture));
                    continue;
                }
                var resolved = await ResolveAssignmentAsync(tenantId, connectionId, context.CategoryExternalId, mapping.ExternalId, values[0], remote, context.LocalValues, cancellationToken);
                if (!resolved.Succeeded)
                {
                    if (run.StopsVariant(AttributeFieldConflict.ForField<N11SkuAttribute, IReadOnlyList<N11SkuAttribute>>(resolved, remote.Name, mappings.Count > 1).On(remote), variant.Sku) is { } refusal) return refusal;
                    emittedIds.Add(long.Parse(mapping.ExternalId, CultureInfo.InvariantCulture));
                    continue;
                }
                var attribute = resolved.Value!;
                if (!emittedIds.Add(attribute.Id))
                {
                    if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("ATTRIBUTE_MAPPING_AMBIGUOUS", $"'{remote.Name}' özelliğine birden fazla değer eşlenmiş.", status: 409).On(remote), variant.Sku) is { } refusal) return refusal;
                    continue;
                }
                attributes.Add(attribute);
            }
        }

        foreach (var option in optionRows.Where(x => x.VariantId == variant.Id).OrderBy(x => x.Label, StringComparer.OrdinalIgnoreCase))
        {
            var localAttribute = context.LocalAttributes.FirstOrDefault(x => Normalize(option.Label) == Normalize(x.Name));
            if (localAttribute is null
                || !context.MappingsByLocalId.TryGetValue(localAttribute.Id,
                    out var optionMappings))
            {
                if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("OPTION_MAPPING_REQUIRED",
                    $"'{option.Label}' varyant seçeneği için N11 özellik eşlemesi gerekir.").On(null, option.Label), variant.Sku) is { } refusal) return refusal;
                emittedIds.UnionWith(context.RemoteAttributes.Where(x => Normalize(x.Name) == Normalize(option.Label) && long.TryParse(x.ExternalId, out _)).Select(x => long.Parse(x.ExternalId, CultureInfo.InvariantCulture)));
                continue;
            }
            var several = optionMappings.Count > 1;
            foreach (var optionMapping in optionMappings)
            {
                if (optionMapping.ExternalId == BrandAttributeId) continue;
                if (!context.RemoteById.TryGetValue(optionMapping.ExternalId, out var optionRemote))
                {
                    if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("OPTION_MAPPING_REQUIRED", $"'{option.Label}' eşlemesi N11 kategorisinin güncel özellikleri arasında bulunamadı; eşlemeyi yenileyin.")
                        .On(optionMapping.ExternalId, option.Label), variant.Sku) is { } refusal) return refusal;
                    continue;
                }
                var optionAttributeId = long.Parse(optionMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture);
                var match = SizeMarks.Option(context.LocalValues, localAttribute.Id, option, optionRows);
                N11SkuAttribute optionAttribute;
                if (match is not null)
                {
                    var valueId = await ResolveMappedValueIdAsync(tenantId, connectionId, context.CategoryExternalId, optionRemote, match.Value.Id, match.Name, cancellationToken, match);
                    if (valueId.Succeeded) optionAttribute = new(optionAttributeId, valueId.Value, null);
                    else if (UnmappedFreeText(valueId, optionRemote, match.Name) is { } freeText) optionAttribute = new(optionAttributeId, null, freeText);
                    else
                    {
                        // A value found by the inch mark alone, with no mapping of the variant's own size, says nothing: as without a value.
                        var refused = match.OwnSizeUnmapped(valueId.Error)
                            ? Refuse<IReadOnlyList<N11SkuAttribute>>("OPTION_VALUE_MAPPING_REQUIRED", PublicationValueRefusal.Option(PlatformName, option, match, several ? optionRemote.Name : null)).On(optionRemote, match.Value.Id, option.ValueLabel)
                            : AttributeFieldConflict.ForField<long, IReadOnlyList<N11SkuAttribute>>(valueId, optionRemote.Name, several).On(optionRemote);
                        if (run.StopsVariant(refused, variant.Sku) is { } refusal) return refusal;
                        emittedIds.Add(optionAttributeId);
                        continue;
                    }
                }
                else if (optionRemote.AllowsCustomValue == true) optionAttribute = new(optionAttributeId, null, option.ValueLabel.Trim());
                else
                {
                    if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("OPTION_VALUE_MAPPING_REQUIRED", PublicationValueRefusal.OptionOutsideList(option.Label, option.ValueLabel, several ? optionRemote.Name : null))
                        .On(optionRemote, value: option.ValueLabel), variant.Sku) is { } refusal) return refusal;
                    emittedIds.Add(optionAttributeId);
                    continue;
                }
                // The variant option is the field's truth: an attribute assignment of the same field (Beden held on each
                // variant as well, live 27 Oct 2026) is replaced by it instead of stopping the publication.
                if (!emittedIds.Add(optionAttributeId)) attributes.RemoveAll(attribute => attribute.Id == optionAttributeId);
                attributes.Add(optionAttribute);
            }
        }

        // Defaults only fill attributes the product and its variant options left empty.
        foreach (var (_, defaultAttribute) in context.AttributeDefaults.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            if (emittedIds.Add(defaultAttribute.Id)) attributes.Add(defaultAttribute);
        // Product fields (the variant's own model code, stock code, barcode or title) fill what the product left empty.
        foreach (var field in context.FieldDefaults)
        {
            if (!long.TryParse(field.ExternalAttributeId, NumberStyles.None, CultureInfo.InvariantCulture, out var fieldAttributeId) || emittedIds.Contains(fieldAttributeId)) continue;
            if (ProductFieldSources.Value(field.Field, variant, title) is not { } fieldValue)
            {
                if (run.StopsVariant(Refuse<IReadOnlyList<N11SkuAttribute>>("PRODUCT_FIELD_EMPTY", ProductFieldSources.MissingValueMessage(variant.Sku, field))
                    .On(field.ExternalAttributeId, field.AttributeName), variant.Sku) is { } refusal) return refusal;
                emittedIds.Add(fieldAttributeId);
                continue;
            }
            emittedIds.Add(fieldAttributeId);
            attributes.Add(new(fieldAttributeId, null, fieldValue));
        }

        var missingRequired = context.RemoteAttributes
            .Where(x => x.IsRequired == true && (!long.TryParse(x.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var requiredId) || !emittedIds.Contains(requiredId)))
            .ToList();
        gaps?.Empty(missingRequired.Select(x => x.Name));
        if (missingRequired.Count > 0 && gaps is null) return Refuse<IReadOnlyList<N11SkuAttribute>>("REQUIRED_ATTRIBUTE_MISSING",
            $"'{variant.Sku}' için N11'in zorunlu özellikleri eksik: {string.Join(", ", missingRequired.Select(x => x.Name))}. Ürünün kategori özelliklerinde bu alanlara değer seçin ve değerlerini eşleyin.").On(missingRequired);
        return ServiceResult<IReadOnlyList<N11SkuAttribute>>.Ok(attributes);
    }

    // The n11 body: {"payload":{"integrator":...,"skus":[...]}}. Prices carry exactly two
    // decimals; catalogId stays null (no catalog match) and a missing barcode is left out.
    internal static string Payload(string integrator, IReadOnlyList<N11SkuDraft> skus)
    {
        var items = new JsonArray();
        foreach (var sku in skus)
        {
            var images = new JsonArray();
            for (var index = 0; index < sku.Images.Count; index++) images.Add(new JsonObject { ["url"] = sku.Images[index], ["order"] = index });
            var attributes = new JsonArray();
            foreach (var attribute in sku.Attributes) attributes.Add(new JsonObject { ["id"] = attribute.Id, ["valueId"] = attribute.ValueId, ["customValue"] = attribute.CustomValue });
            var item = new JsonObject
            {
                ["title"] = sku.Title,
                ["description"] = sku.Description,
                ["categoryId"] = sku.CategoryId,
                ["currencyType"] = "TL",
                ["productMainId"] = sku.ProductMainId,
                ["preparingDay"] = sku.PreparingDay,
                ["shipmentTemplate"] = sku.ShipmentTemplate,
                ["stockCode"] = sku.StockCode,
                ["catalogId"] = null,
                ["quantity"] = Math.Clamp(sku.Quantity, 0, N11PriceInventoryRules.MaxQuantity),
                ["images"] = images,
                ["attributes"] = attributes,
                ["salePrice"] = N11PriceInventoryRules.TwoDecimals(sku.SalePrice),
                ["listPrice"] = N11PriceInventoryRules.TwoDecimals(sku.ListPrice),
                ["vatRate"] = sku.VatRate
            };
            if (sku.Barcode is not null) item["barcode"] = sku.Barcode;
            items.Add(item);
        }
        return new JsonObject { ["payload"] = new JsonObject { ["integrator"] = integrator, ["skus"] = items } }.ToJsonString();
    }

    // n11 accepts only these VAT rates.
    internal static int? VatRate(decimal value) => value is 0m or 1m or 10m or 20m ? (int)value : null;

    // Shipment template and preparing day from the n11 connection settings; the
    // preparing day falls back to the default when it was never saved.
    internal static int PreparingDay(int? productDeliveryDays, int connectionPreparingDay) => productDeliveryDays is > 0 ? productDeliveryDays.Value : connectionPreparingDay;

    internal static (string? ShipmentTemplate, int PreparingDay) PublishSettings(string settingsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(settingsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, DefaultPreparingDay);
            var template = root.TryGetProperty("N11ShipmentTemplate", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString()!.Trim() : null;
            var preparingDay = root.TryGetProperty("N11PreparingDay", out var day) && day.ValueKind == JsonValueKind.Number && day.TryGetInt32(out var parsed) ? parsed : DefaultPreparingDay;
            return (template, preparingDay);
        }
        catch (JsonException) { return (null, DefaultPreparingDay); }
    }

    // One n11 value for a panel value: the only mapped value, or the one whose name equals
    // the panel value when several are mapped. Null when the choice is ambiguous.
    internal static long? SelectValueId(string localValue, IReadOnlyList<(string ExternalId, string Name)> candidates)
    {
        var usable = candidates.Where(candidate => long.TryParse(candidate.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out _)).ToList();
        var exact = usable.Where(candidate => Normalize(candidate.Name) == Normalize(localValue)).ToList();
        var chosen = exact.Count == 1 ? exact[0].ExternalId : exact.Count == 0 && usable.Count == 1 ? usable[0].ExternalId : null;
        return chosen is null ? null : long.Parse(chosen, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    // A list value goes by its mapped n11 value id; free text only where the attribute takes it.
    private async Task<ServiceResult<N11SkuAttribute>> ResolveAssignmentAsync(Guid tenantId, Guid connectionId, string categoryId,
        string attributeId, ProductAttributeAssignment assignment, ReferenceItem remote, IReadOnlyList<AttributeValue> localValues,
        CancellationToken cancellationToken)
    {
        var remoteAttributeId = long.Parse(attributeId, NumberStyles.None, CultureInfo.InvariantCulture);
        if (assignment.ValueId is Guid valueId)
        {
            var localValue = localValues.FirstOrDefault(value => value.AttributeId == assignment.AttributeId && value.Id == valueId);
            if (localValue is null) return ServiceResult<N11SkuAttribute>.Fail("ATTRIBUTE_VALUE_INVALID", $"'{remote.Name}' için seçilen yerel değer bulunamadı.", 422).On(remote);
            var mapped = await ResolveMappedValueIdAsync(tenantId, connectionId, categoryId, remote, valueId, localValue.Value, cancellationToken);
            if (mapped.Succeeded) return ServiceResult<N11SkuAttribute>.Ok(new(remoteAttributeId, mapped.Value, null));
            // A free-text n11 field (Boy) takes the panel value's own text when no n11 value is mapped to it.
            if (UnmappedFreeText(mapped, remote, localValue.Value) is { } freeText) return ServiceResult<N11SkuAttribute>.Ok(new(remoteAttributeId, null, freeText));
            return ServiceResult<N11SkuAttribute>.Fail(mapped.Error!.Code, mapped.Error.Message, mapped.Error.Status, mapped.Error.FieldErrors);
        }
        var custom = assignment.TextValue?.Trim()
            ?? assignment.NumberValue?.ToString(CultureInfo.InvariantCulture)
            ?? assignment.BooleanValue?.ToString().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(custom) || remote.AllowsCustomValue != true) return ServiceResult<N11SkuAttribute>
            .Fail("ATTRIBUTE_VALUE_MAPPING_REQUIRED", $"'{remote.Name}' serbest değer kabul etmiyor; doğrulanmış N11 değer eşlemesi gerekir.", 422).On(remote, value: custom);
        return ServiceResult<N11SkuAttribute>.Ok(new(remoteAttributeId, null, custom));
    }

    // The panel value's text for a field n11 takes as free text, when the value has no n11 value mapped. An ambiguous
    // mapping (several n11 values) still stops: the operator chose values and the choice has to be made single.
    internal static string? UnmappedFreeText(ServiceResult<long> mapped, ReferenceItem remote, string localValue) =>
        !mapped.Succeeded && mapped.Error?.Code == "ATTRIBUTE_VALUE_MAPPING_REQUIRED" && remote.AllowsCustomValue == true && !string.IsNullOrWhiteSpace(localValue)
            ? localValue.Trim()
            : null;

    private static string PlatformName => ListingVerificationPolicy.PlatformName(PlatformCodes.N11);

    // match: of the mapped values, only those the variant's own size may go as (SizeMarks.OptionMatch).
    private async Task<ServiceResult<long>> ResolveMappedValueIdAsync(Guid tenantId, Guid connectionId, string categoryId, ReferenceItem remote, Guid localValueId, string localValue, CancellationToken cancellationToken,
        SizeMarks.OptionMatch? match = null)
    {
        ServiceResult<long> Refused(string message, string code = PublicationValueRefusal.Code) => ServiceResult<long>.Fail(code, message, 422).On(remote, localValueId, localValue);
        var scope = $"{categoryId}/{remote.ExternalId}";
        var snapshotId = await db.ReferenceSnapshots.AsNoTracking()
            .Where(snapshot => snapshot.TenantId == tenantId && snapshot.ConnectionId == connectionId && snapshot.ResourceType == "ATTRIBUTE_VALUES" && snapshot.ScopeExternalId == scope && snapshot.IsCurrent)
            .OrderByDescending(snapshot => snapshot.FetchedAt)
            .Select(snapshot => (Guid?)snapshot.Id)
            .FirstOrDefaultAsync(shared, cancellationToken);
        if (snapshotId is null)
            return Refused(PublicationValueRefusal.Unmapped(PlatformName, remote.Name, localValue));
        var externalIds = await db.AttributeValueMappings.AsNoTracking()
            .Where(mapping => mapping.TenantId == tenantId && mapping.ConnectionId == connectionId && mapping.LocalId == localValueId && mapping.ScopeExternalId == scope && mapping.SnapshotId == snapshotId && mapping.Status == "VERIFIED")
            .Select(mapping => mapping.ExternalId)
            .ToListAsync(shared, cancellationToken);
        if (externalIds.Count == 0)
            return Refused(PublicationValueRefusal.Unmapped(PlatformName, remote.Name, localValue));
        var remoteValues = await db.ReferenceEntriesOf(tenantId)
            .Where(item => item.TenantId == tenantId && item.SnapshotId == snapshotId && item.ResourceType == "ATTRIBUTE_VALUES" && item.IsActive && externalIds.Contains(item.ExternalId))
            .Select(item => new { item.ExternalId, item.Name })
            .ToListAsync(shared, cancellationToken);
        if (remoteValues.Count == 0)
            return Refused(PublicationValueRefusal.Stale(PlatformName, remote.Name, localValue));
        var listed = await SizeMarks.ListedAlikeAsync(db, tenantId, connectionId, scope, match, remoteValues.Select(item => item.Name), shared, cancellationToken);
        if (match is not null) remoteValues = [.. remoteValues.Where(item => match.Takes(item.Name, listed))];
        if (remoteValues.Count == 0)
            return Refused(PublicationValueRefusal.Unmapped(PlatformName, remote.Name, localValue), listed ? SizeMarks.OptionRefusal : PublicationValueRefusal.Code);
        return SelectValueId(localValue, remoteValues.Select(item => (item.ExternalId, item.Name)).ToList()) is long selected
            ? ServiceResult<long>.Ok(selected)
            : Refused(PublicationValueRefusal.Ambiguous(PlatformName, remote.Name, localValue), "ATTRIBUTE_VALUE_MAPPING_AMBIGUOUS");
    }

    // Connection defaults this category can use, keyed by attribute id. A list default counts only
    // while its value is active in the category's current value snapshot; a free-text default only
    // where the attribute accepts free text. The brand never comes from a default.
    private async Task<Dictionary<string, N11SkuAttribute>> ResolveAttributeDefaultsAsync(Guid tenantId, Guid connectionId, string categoryExternalId, IReadOnlyList<ReferenceItem> remoteAttributes, CancellationToken cancellationToken)
    {
        var resolved = new Dictionary<string, N11SkuAttribute>(StringComparer.Ordinal);
        var defaults = await db.ConnectionAttributeDefaults.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .ToListAsync(shared, cancellationToken);
        foreach (var attributeDefault in defaults)
        {
            var remote = remoteAttributes.FirstOrDefault(x => x.ExternalId == attributeDefault.ExternalAttributeId);
            if (remote is null || attributeDefault.ExternalAttributeId == BrandAttributeId || !long.TryParse(attributeDefault.ExternalAttributeId, NumberStyles.None, CultureInfo.InvariantCulture, out var attributeId)) continue;
            if (!string.IsNullOrWhiteSpace(attributeDefault.ExternalValueId))
            {
                if (!long.TryParse(attributeDefault.ExternalValueId, NumberStyles.None, CultureInfo.InvariantCulture, out var valueId)) continue;
                var scope = $"{categoryExternalId}/{attributeDefault.ExternalAttributeId}";
                var offered = await db.ReferenceListEntriesOf(tenantId).AnyAsync(item => item.ConnectionId == connectionId && item.ResourceType == "ATTRIBUTE_VALUES" && item.SnapshotScopeExternalId == scope && item.SnapshotIsCurrent
                    && item.ExternalId == attributeDefault.ExternalValueId && item.IsActive, shared, cancellationToken);
                if (offered) resolved[attributeDefault.ExternalAttributeId] = new(attributeId, valueId, null);
            }
            else if (!string.IsNullOrWhiteSpace(attributeDefault.CustomValue) && remote.AllowsCustomValue == true)
            {
                resolved[attributeDefault.ExternalAttributeId] = new(attributeId, null, attributeDefault.CustomValue.Trim());
            }
        }
        return resolved;
    }

    private static string Normalize(string value) => value.Trim().ToUpperInvariant();
    private static ServiceResult<ProductPublicationDraft> NotFound() => ServiceResult<ProductPublicationDraft>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<ProductPublicationDraft> Fail(string code, string message, string? field = null, int status = 422) => Refuse<ProductPublicationDraft>(code, message, field, status);
    internal static ServiceResult<T> Refuse<T>(string code, string message, string? field = null, int status = 422) => ServiceResult<T>.Fail(code, message, status, field is null ? null : new Dictionary<string, string[]> { [field] = [message] });
    internal static ServiceResult<TOut> Relay<TIn, TOut>(ServiceResult<TIn> failed) => ServiceResult<TOut>.Fail(failed.Error!.Code, failed.Error.Message, failed.Error.Status, failed.Error.FieldErrors);
    private static ServiceResult<ProductPublicationDraft> Relay<TIn>(ServiceResult<TIn> failed) => Relay<TIn, ProductPublicationDraft>(failed);
}
