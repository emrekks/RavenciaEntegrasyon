using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// PTT AVM product send (UpdateProductsV3, an upsert keyed by the product barcode). A product sent without variants
// loses every variant it has on PTT AVM. A product with a single variant (its model family has no other variant) is
// sent as a product without variants under that variant's barcode, and only when PTT AVM cannot be holding it as a
// product with variants: the product's links on this connection must be that one barcode and nothing else.
// A product with variants is PTT AVM's model product: the panel's whole model family (every colour card sharing the
// brand and model code) under the model code, every non-archived variant of every card in one request. PTT AVM
// deletes the variants a request leaves out, so a variant that cannot be sent stops the whole send (none is skipped)
// and the adapter compares the request with the variants PTT AVM holds right before the send.
// The category must be a leaf; PTT AVM has no brand or attribute service, so no mapping is needed: the panel brand's
// name goes in the optional Brand field as text.
internal sealed class PttAvmProductPublicationComposer(AppDbContext db, IConfiguration configuration, PublicationSharedReads? shared = null)
{
    // vatRequired false: an update that sends neither the KDV nor the price (PttAvmProductUpdateComposer), which a model without a
    // rate must not stop. The draft then holds 0 as its rate; the update leaves the field out, so that 0 never goes anywhere.
    private static decimal? DraftRate(decimal? modelVatRate, bool vatRequired) => vatRequired ? modelVatRate : PttAvmPriceInventoryRules.VatRate(modelVatRate) ?? 0m;

    private static async Task<Dictionary<Guid, CardPanelPrice>> CardPricesAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> productIds, bool vatRequired, CancellationToken cancellationToken) =>
        (await PriceInventoryComposer.CardPanelPricesAsync(db, tenantId, productIds, cancellationToken)).ToDictionary(x => x.Key, x => x.Value with { VatRate = DraftRate(x.Value.VatRate, vatRequired) });

    public async Task<ServiceResult<ProductPublicationDraft>> BuildAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken, PublicationDryRun? run = null, bool vatRequired = true)
    {
        var product = await EffectiveCatalog.Products(db).SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == productId, shared, cancellationToken);
        if (product is null) return NotFound();
        if (product.Status == ProductStatus.Archived) return Fail("PRODUCT_ARCHIVED", "Arşivlenmiş ürün yayınlanamaz.");
        if (product.Status == ProductStatus.Draft) return Fail(ProductDraftPolicy.SendBlockedCode, ProductDraftPolicy.SendBlockedMessage);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == PlatformCodes.PttAvm, shared, cancellationToken);
        if (connection is null) return NotFound();
        var profile = run.ProfileOf(await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken), tenantId, productId, connectionId);
        if (profile is null) return Fail("LISTING_PROFILE_REQUIRED", ImportedListingProfiles.MissingPublicationMessage("PttAVM"));
        if (!profile.Enabled) return Fail("LISTING_PROFILE_DISABLED", "Bu mağazadaki yayın kaydı devre dışı; yayın işi oluşturulamaz.");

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
            var unmapped = await CategoryMappingRequirement.MessageAsync(db, tenantId, connectionId, product.CategoryId, "PttAVM", cancellationToken, shared);
            if (run.Stops(Fail(CategoryMappingRequirement.Code, unmapped, "categoryId")) is { } refusal) return refusal;
        }
        else if (!long.TryParse(categoryMapping.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var remoteCategoryId) || remoteCategoryId <= 0)
        {
            if (run.Stops(Fail("CATEGORY_MAPPING_INVALID", "PttAVM kategori kimliği sayı olmalıdır.", "categoryId")) is { } refusal) return refusal;
        }
        else if (!string.IsNullOrWhiteSpace(profile.ExternalCategoryId) && profile.ExternalCategoryId != categoryMapping.ExternalId)
        {
            if (run.Stops(Fail("LISTING_MAPPING_CONFLICT", await ListingMappingConflict.CategoryAsync(db, categoryMapping, profile.ExternalCategoryId, "PttAVM", cancellationToken), status: 409)) is { } refusal) return refusal;
        }
        else if (!await db.ReferenceEntriesOf(tenantId)
            .AnyAsync(x => x.TenantId == tenantId && x.SnapshotId == categoryMapping.SnapshotId && x.ResourceType == "CATEGORIES"
                && x.ExternalId == categoryMapping.ExternalId && x.IsActive && x.IsLeaf, shared, cancellationToken))
        {
            if (run.Stops(Fail("CATEGORY_LEAF_REQUIRED", "PttAVM'de ürün yalnız en alt kategoriye açılabilir; kategori eşlemesini bir alt kategoriye güncelleyin.", "categoryId")) is { } refusal) return refusal;
        }

        var allVariants = await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && x.ProductId == productId).OrderBy(x => x.Id).ToListAsync(shared, cancellationToken);
        var variants = allVariants.Where(x => x.Status != ProductStatus.Archived).ToList();
        if (variants.Count == 0) return Fail("PRODUCT_VARIANT_REQUIRED", "Yayın için en az bir etkin varyant gerekir.");

        // The model family: the card's own model code (its first variant carrying one) names it.
        var modelCode = variants.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        var familyIds = await ProductFamilyScope.ProductIdsAsync(db, tenantId, product.BrandId, modelCode, db.ProductVariants.AsNoTracking(), cancellationToken, product.FamilyId, shared: shared);
        if (!familyIds.Contains(productId)) familyIds.Add(productId);
        // Card order is creation order (the id breaks a tie), so the family keeps one order on every publication.
        var members = await EffectiveCatalog.Products(db)
            .Where(x => x.TenantId == tenantId && familyIds.Contains(x.Id) && x.Status == ProductStatus.Active) // never an archived card or a draft
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(shared, cancellationToken);
        var memberIds = members.Select(x => x.Id).ToArray();
        var memberIndex = members.Select((member, index) => (member.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var familyVariants = (await EffectiveCatalog.Variants(db)
                .Where(x => x.TenantId == tenantId && memberIds.Contains(x.ProductId) && x.Status != ProductStatus.Archived)
                .ToListAsync(shared, cancellationToken))
            .OrderBy(x => memberIndex[x.ProductId]).ThenBy(x => x.SortOrder).ThenBy(x => x.Id)
            .ToList();
        if (familyVariants.Count > 1)
            return await BuildFamilyAsync(tenantId, productId, connectionId, product, profile, categoryMapping?.ExternalId ?? "", members, familyVariants, run, vatRequired, cancellationToken);

        var variant = variants[0];
        var barcode = variant.Barcode?.Trim();
        if (string.IsNullOrEmpty(barcode) || barcode.Length > PttAvmPriceInventoryRules.MaxBarcodeLength)
            return Fail("BARCODE_REQUIRED", $"PttAVM ürünü barkodla tanır; varyantın barkodu (en fazla {PttAvmPriceInventoryRules.MaxBarcodeLength} karakter) olmalıdır.");
        if (string.IsNullOrWhiteSpace(variant.Sku))
            if (run.Stops(Fail("STOCK_CODE_INVALID", "PttAVM ürün kodu olarak kullanılan SKU boş olamaz.")) is { } refusal) return refusal;
        if (await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenantId, connectionId, [variant.Id], [barcode], [barcode], cancellationToken) is { } takenBarcode)
            if (run.Stops(Fail("BARCODE_DUPLICATE", ProductPublicationComposer.ConnectionDuplicateMessage(takenBarcode), status: 409)) is { } taken) return taken;

        // The variant-deletion guard: every barcode this product is linked to on PTT AVM must be the one being sent.
        var variantIds = allVariants.Select(item => item.Id).ToArray();
        var linkedBarcodes = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId))
            .Select(x => x.ExternalId)
            .ToListAsync(cancellationToken);
        if (PttAvmProductPayloadRules.VariantDeletionRisk(barcode, linkedBarcodes) is { } risk)
            if (run.Stops(Fail("PTTAVM_VARIANT_DELETION_RISK", risk, status: 409)) is { } deletes) return deletes;

        var offers = run.OffersOf(await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variant.Id && x.Status == "ACTIVE")
            .ToDictionaryAsync(x => x.VariantId, cancellationToken), [variant.Id]);
        var offer = offers.GetValueOrDefault(variant.Id);
        var inventory = await db.InventoryItems.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.VariantId == variant.Id && x.LocationCode == "MAIN", cancellationToken);
        if (offer is null)
            if (run.Stops(Fail("CHANNEL_OFFER_REQUIRED", "Varyant için etkin PttAVM fiyat teklifi gerekir.")) is { } refusal) return refusal;
        if (inventory is null)
            if (run.Stops(Fail("INVENTORY_REQUIRED", "Varyant için MAIN stok kaydı gerekir.")) is { } refusal) return refusal;
        var modelVatRate = DraftRate(product.VatRate, vatRequired);
        // The rate before the price: without it a price kept without VAT is unknown, not wrong.
        if (offer is not null && modelVatRate is null)
            if (run.Stops(Fail(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(variant.Sku))) is { } unrated) return unrated;
        // The price in force, from the function the price-stock send uses (review of 18 Nov 2026).
        var salePrice = offer is null ? 0 : PriceInventoryComposer.PttAvmPriceInForce(offer, variant, await CardPricesAsync(db, tenantId, [variant.ProductId], vatRequired, cancellationToken));
        if (offer is not null && (!string.Equals(offer.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || salePrice <= 1) && !OfferModelVat.PriceUnknown(offer, modelVatRate))
            if (run.Stops(Fail("CHANNEL_OFFER_INVALID", $"'{variant.Sku}' için TRY para birimi ve 1'den büyük satış fiyatı gerekir.")) is { } refusal) return refusal;
        var vatRate = PttAvmPriceInventoryRules.VatRate(modelVatRate);
        if (offer is not null && modelVatRate is not null && vatRate is null)
            if (run.Stops(Fail("VAT_RATE_INVALID", $"'{variant.Sku}' için KDV oranı PttAVM'de 0, 1, 10 veya 20 olmalıdır.")) is { } refusal) return refusal;
        if (variant.Desi is not > 0)
            if (run.Stops(Fail("DESI_REQUIRED", $"'{variant.Sku}' için PttAVM'nin istediği desi değeri girilmemiş.")) is { } refusal) return refusal;

        var title = (profile.TitleOverride ?? product.Title).Trim();
        var description = (profile.DescriptionOverride ?? product.Description).Trim();
        if (title.Length is < 1 or > PttAvmProductPayloadRules.MaxNameLength)
            if (run.Stops(Fail("PRODUCT_TITLE_INVALID", $"PttAVM ürün adı 1-{PttAvmProductPayloadRules.MaxNameLength} karakter olmalıdır; ürün adını kısaltın.", "title")) is { } refusal) return refusal;
        if (description.Length == 0)
            if (run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", "PttAVM ürün açıklaması boş olamaz.")) is { } refusal) return refusal;

        var media = await (from productMedia in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on productMedia.FileAssetId equals asset.Id
                           where productMedia.TenantId == tenantId && productMedia.ProductId == productId && productMedia.Status == "ACTIVE" && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                           orderby productMedia.SortOrder, productMedia.Id
                           select new { productMedia.VariantId, asset.Id, asset.Classification, asset.RelativePath }).ToListAsync(shared, cancellationToken);
        var sizeChartAssetId = await SizeCharts.SizeChartPlacement.ModelAssetIdAsync(db, tenantId, product, variants, cancellationToken, shared: shared);
        // The model's size chart for a card whose own rows lack it (another colour card holds it): it goes last all the same.
        var modelChart = await SizeCharts.SizeChartPlacement.MissingAssetAsync(db, tenantId, sizeChartAssetId, media.Select(x => x.Id), cancellationToken);
        var chartRow = modelChart is null ? null : new { VariantId = (Guid?)null, modelChart.Id, modelChart.Classification, modelChart.RelativePath };
        // Every size of a colour goes with the colour's pictures (PublicationVariantMedia, colour rule).
        var colours = await PublicationColours.LoadAsync(db, tenantId, product, variants, cancellationToken, shared: shared);
        var relevantMedia = PublicationVariantMedia.For(media, variant.Id, x => x.VariantId, x => x.Id, sizeChartAssetId, colours, chartRow);
        if (relevantMedia.Where(x => x.Classification == "PRODUCT_MEDIA_URL").Any(x => !ProductPublicationComposer.IsPublicHttpsUrl(x.RelativePath.Trim())))
            if (run.Stops(Fail("PRODUCT_MEDIA_PUBLIC_URL_INVALID", $"'{variant.Sku}' için görsel adresleri geçerli herkese açık HTTPS adresi olmalıdır.")) is { } refusal) return refusal;
        var pictureUrls = relevantMedia
            .Select(item => (item.Id, Url: item.Classification == "PRODUCT_MEDIA_URL" ? item.RelativePath.Trim() : ProductPublicationComposer.BuildPublicProductMediaUrl(configuration["Marketplace:PublicBaseUrl"], item.Id)))
            .ToList();
        var imageUrls = ProductPublicationComposer.SelectPublicationImageUrls(pictureUrls.Select(item => item.Url), PublicationVariantMedia.SizeChartUrl(pictureUrls, sizeChartAssetId));
        // PTT AVM needs at least one image for a new product.
        if (imageUrls.Count == 0)
            if (run.Stops(Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", $"'{variant.Sku}' için en az bir herkese açık HTTPS ürün görseli gerekir.")) is { } refusal) return refusal;

        if (run.Found<ProductPublicationDraft>() is { } found) return found;
        var draft = new PttAvmProductPayloadRules.ProductDraft(barcode, title, description, categoryMapping!.ExternalId, variant.Sku.Trim(), salePrice, vatRate!.Value,
            PttAvmPriceInventoryRules.Quantity(inventory!.Available - offer!.SafetyStock), Math.Ceiling(variant.Desi!.Value), imageUrls, Brand: await BrandNameAsync(tenantId, product.BrandId, cancellationToken));
        return Draft(profile.Id, categoryMapping.ExternalId, draft, [new(variant.Id, variant.Sku.Trim(), barcode)]);
    }

    // The whole model family as one PTT AVM product. The lead card (the family's first) gives the name and the
    // description, as for Shopify; every colour's first image comes first, then the rest, up to eight per colour.
    private async Task<ServiceResult<ProductPublicationDraft>> BuildFamilyAsync(Guid tenantId, Guid productId, Guid connectionId, CatalogCard product, ChannelListingProfile profile, string externalCategoryId,
        IReadOnlyList<CatalogCard> members, IReadOnlyList<CatalogVariant> familyVariants, PublicationDryRun? run, bool vatRequired, CancellationToken cancellationToken)
    {
        if (members.FirstOrDefault(member => member.CategoryId != product.CategoryId) is { } otherCategory)
            if (run.Stops(Fail("PTTAVM_FAMILY_CATEGORY_MISMATCH",
                $"Model ailesinin kartları PttAVM'de tek ürün olarak gönderilir; '{otherCategory.Title}' kartının kategorisi bu kartınkinden farklı. Ailenin kartlarını aynı kategoriye alın.", "categoryId")) is { } mismatch) return mismatch;
        var memberIds = members.Select(x => x.Id).ToArray();
        var lead = members[0];
        var leadProfile = lead.Id == productId ? profile : await db.ChannelListingProfiles.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == lead.Id, cancellationToken);
        var title = (leadProfile?.TitleOverride ?? lead.Title).Trim();
        var description = (leadProfile?.DescriptionOverride ?? lead.Description).Trim();
        if (title.Length is < 1 or > PttAvmProductPayloadRules.MaxNameLength && run.Stops(Fail("PRODUCT_TITLE_INVALID",
            $"PttAVM ürün adı 1-{PttAvmProductPayloadRules.MaxNameLength} karakter olmalıdır; '{lead.Title}' kartının adını kısaltın.",
            "title")) is { } titleRefusal) return titleRefusal;
        if (description.Length == 0)
            if (run.Stops(Fail("PRODUCT_DESCRIPTION_INVALID", $"PttAVM ürün açıklaması boş olamaz ('{lead.Title}' kartı).")) is { } refusal) return refusal;

        var variantIds = familyVariants.Select(x => x.Id).ToArray();
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.Status == "ACTIVE")
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        run.OffersOf(offers, variantIds);
        var inventories = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN")
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var externalCodes = await db.MarketplaceProductLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && memberIds.Contains(x.ProductId) && x.ExternalCode != null)
            .Select(x => x.ExternalCode!)
            .ToListAsync(cancellationToken);
        // Model Kaydı Faz 2: the barcode the model's PTT AVM product has (its model link, still held by a variant link of
        // the model) counts too, e.g. when the colour card holding the product link is archived; PlanFamily refuses a
        // family whose codes disagree with the model code, so it can only stop a send, never redirect one.
        if (await MarketplaceModelLinks.ForCardAsync(db, tenantId, connectionId, product.FamilyId, cancellationToken) is { ExternalCode: { } modelBarcode } && !string.IsNullOrWhiteSpace(modelBarcode))
            externalCodes.Add(modelBarcode);
        var titles = members.ToDictionary(x => x.Id, x => x.Title);
        var modelVatRates = members.ToDictionary(x => x.Id, x => DraftRate(x.VatRate, vatRequired));
        // The product price and each variant's difference from the price in force, as the price-stock send computes them.
        var cardPrices = await CardPricesAsync(db, tenantId, familyVariants.Select(x => x.ProductId), vatRequired, cancellationToken);
        // A variant PTT AVM lists under its own colour or size name keeps that name (MarketplaceVariantLink.ExternalOptionSignature).
        var ownNames = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.ExternalOptionSignature != null)
            .ToDictionaryAsync(x => x.VariantId, x => x.ExternalOptionSignature, cancellationToken);
        var rows = familyVariants.Select(variant =>
        {
            var offer = offers.GetValueOrDefault(variant.Id);
            var inventory = inventories.GetValueOrDefault(variant.Id);
            var attributes = PriceInventoryComposer.PttAvmVariantAttributes(ownNames.GetValueOrDefault(variant.Id) ?? variant.OptionSignature);
            return new FamilyVariantRow(variant.Id, titles[variant.ProductId], variant.Sku, variant.Barcode, variant.ModelCode,
                attributes.FirstOrDefault(x => x.Definition == "Renk")?.Value, attributes.FirstOrDefault(x => x.Definition == "Beden")?.Value, variant.Desi,
                offer is null ? null : PriceInventoryComposer.PttAvmPriceInForce(offer, variant, cardPrices), offer?.Currency, modelVatRates[variant.ProductId],
                offer is null || inventory is null ? null : PttAvmPriceInventoryRules.Quantity(inventory.Available - offer.SafetyStock), inventory is not null);
        }).ToList();
        List<FamilyError>? broken = run is null ? null : [];
        var planned = PlanFamily(rows, externalCodes, broken);
        foreach (var each in broken ?? []) run!.NoteVariant(new(each.Code, each.Message, each.Status), each.Variant);
        if (planned.Error is { } error) return Fail(error.Code, error.Message, status: error.Status);
        var plan = planned.Plan!;

        var barcodes = plan.Variants.Select(x => x.Barcode).ToArray();
        if (await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenantId, connectionId, variantIds, barcodes, barcodes, cancellationToken) is { } takenBarcode)
            if (run.Stops(Fail("BARCODE_DUPLICATE", ProductPublicationComposer.ConnectionDuplicateMessage(takenBarcode), status: 409)) is { } taken) return taken;

        var media = await (from productMedia in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on productMedia.FileAssetId equals asset.Id
                           where productMedia.TenantId == tenantId && memberIds.Contains(productMedia.ProductId) && productMedia.Status == "ACTIVE" && asset.TenantId == tenantId && asset.Status == "ACTIVE" && asset.ArchivedAt == null
                           orderby productMedia.SortOrder, productMedia.Id
                           select new { productMedia.ProductId, productMedia.VariantId, asset.Id, asset.Classification, asset.RelativePath }).ToListAsync(shared, cancellationToken);
        // Each colour's images are the pictures its variants go with on the variant-level marketplaces
        // (PublicationVariantMedia, assignment rule): every variant's list in variant order, once each, the size chart
        // last. A card's gallery holding other colours' pictures (live MZ051BYC Siyah) sends none of them; a card
        // holding several colours (live MZ050YNC, RYP006) gives each colour its own list.
        var mediaByMember = media.GroupBy(item => item.ProductId).ToDictionary(group => group.Key, group => group.ToList());
        var variantsByMember = familyVariants.GroupBy(x => x.ProductId).ToDictionary(group => group.Key, group => group.ToList());
        var coloursByMember = await PublicationColours.LoadManyAsync(db, tenantId,
            [.. members.Select(member => (member, (IReadOnlyCollection<CatalogVariant>)(variantsByMember.GetValueOrDefault(member.Id) ?? [])))], cancellationToken);
        var chartByMember = (await db.ProductSizeCharts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && memberIds.Contains(x.ProductId) && x.FileAssetId != null)
            .Select(x => new { x.ProductId, AssetId = x.FileAssetId!.Value })
            .ToListAsync(cancellationToken))
            .GroupBy(x => x.ProductId).ToDictionary(group => group.Key, group => group.First().AssetId);
        // A card without a chart of its own goes with the model's (SizeChartPlacement.ModelAssetIdAsync, live RYP003T).
        // KATALOG-14 phase D4: the model row's picture first, then the family's earliest chart.
        var familyChart = members.All(member => chartByMember.ContainsKey(member.Id)) ? null
            : (product.FamilyId is Guid modelId ? await SizeCharts.SizeChartPlacement.ModelRowAssetIdAsync(db, tenantId, modelId, cancellationToken, shared: shared) : null)
            ?? await SizeCharts.SizeChartPlacement.FamilyAssetIdAsync(db, tenantId, await ProductFamilyScope.ProductIdsAsync(db, tenantId, product.BrandId,
                familyVariants.Where(x => x.ProductId == productId).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)),
                db.ProductVariants.AsNoTracking(), cancellationToken, product.FamilyId, shared: shared), cancellationToken);
        Guid? ChartOf(Guid memberId) => chartByMember.TryGetValue(memberId, out var own) ? own : familyChart;
        // Each chart's row for a card whose own rows lack it: another card's row of the same picture, else the file itself.
        var chartRowById = media.Where(item => chartByMember.ContainsValue(item.Id) || item.Id == familyChart).DistinctBy(item => item.Id).ToDictionary(item => item.Id);
        foreach (var chartId in chartByMember.Values.Append(familyChart ?? Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToList())
            if (await SizeCharts.SizeChartPlacement.MissingAssetAsync(db, tenantId, chartId, chartRowById.Keys, cancellationToken) is { } chartFile)
                chartRowById[chartId] = new { ProductId = Guid.Empty, VariantId = (Guid?)null, chartFile.Id, chartFile.Classification, chartFile.RelativePath };
        var colourOf = rows.ToDictionary(row => row.VariantId, row => row.Color!.Trim());
        var publishedByColour = familyVariants
            .GroupBy(variant => (variant.ProductId, Colour: colourOf[variant.Id].ToUpperInvariant()))
            .Select(group => (group.Key.ProductId, Pictures: PublicationVariantMedia.ForCard(mediaByMember.GetValueOrDefault(group.Key.ProductId) ?? [], group.Select(variant => variant.Id),
                x => x.VariantId, x => x.Id, ChartOf(group.Key.ProductId), coloursByMember[group.Key.ProductId],
                ChartOf(group.Key.ProductId) is Guid chartId && !(mediaByMember.GetValueOrDefault(group.Key.ProductId)?.Any(item => item.Id == chartId) ?? false) ? chartRowById.GetValueOrDefault(chartId) : null)))
            .ToList();
        if (publishedByColour.SelectMany(group => group.Pictures).Where(x => x.Classification == "PRODUCT_MEDIA_URL").Any(x => !ProductPublicationComposer.IsPublicHttpsUrl(x.RelativePath.Trim())))
            if (run.Stops(Fail("PRODUCT_MEDIA_PUBLIC_URL_INVALID", "Model ailesinin görsel adresleri geçerli herkese açık HTTPS adresi olmalıdır.")) is { } refusal) return refusal;
        var chartUrls = new List<string>();
        var imagesByColour = publishedByColour.Select(group =>
        {
            var pictureUrls = group.Pictures
                .Select(item => (item.Id, Url: item.Classification == "PRODUCT_MEDIA_URL" ? item.RelativePath.Trim() : ProductPublicationComposer.BuildPublicProductMediaUrl(configuration["Marketplace:PublicBaseUrl"], item.Id)))
                .ToList();
            var chartUrl = PublicationVariantMedia.SizeChartUrl(pictureUrls, ChartOf(group.ProductId));
            if (!string.IsNullOrWhiteSpace(chartUrl)) chartUrls.Add(chartUrl);
            return ProductPublicationComposer.SelectPublicationImageUrls(pictureUrls.Select(item => item.Url), chartUrl);
        }).ToList();
        // PTT AVM's images are the product's: up to eight per colour, one per colour first, then each colour's others,
        // the size chart last.
        var imageUrls = SizeCharts.SizeChartPlacement.TakeKeepingCharts(
            PttAvmProductPayloadRules.FamilyImages(imagesByColour, PttAvmProductPayloadRules.ImageLimit(plan.Variants)), int.MaxValue, chartUrls);
        if (imageUrls.Count == 0)
            if (run.Stops(Fail("PRODUCT_MEDIA_PUBLIC_URL_REQUIRED", "PttAVM'ye model ailesini göndermek için en az bir herkese açık HTTPS ürün görseli gerekir.")) is { } refusal) return refusal;

        if (run.Found<ProductPublicationDraft>() is { } found) return found;
        var draft = new PttAvmProductPayloadRules.ProductDraft(plan.ParentBarcode, title, description, externalCategoryId, plan.ParentBarcode, plan.Price, plan.VatRate,
            plan.Variants.Sum(x => x.Quantity), plan.Desi, imageUrls, plan.Variants, await BrandNameAsync(tenantId, product.BrandId, cancellationToken));
        // This card's job records only this card's variants; the family's other cards have jobs of their own.
        var own = familyVariants.Where(x => x.ProductId == productId).Select(x => new PublicationVariantDraft(x.Id, x.Sku.Trim(), x.Barcode!.Trim())).ToList();
        return Draft(profile.Id, externalCategoryId, draft, own);
    }

    internal sealed record FamilyVariantRow(Guid VariantId, string CardTitle, string Sku, string? Barcode, string? ModelCode, string? Color, string? Size, decimal? Desi,
        decimal? SalePrice, string? Currency, decimal? VatRate, int? Quantity, bool HasInventory);

    internal sealed record FamilyPlan(string ParentBarcode, decimal Price, decimal VatRate, decimal Desi, IReadOnlyList<PttAvmProductPayloadRules.VariantDraft> Variants);

    internal sealed record FamilyError(string Code, string Message, int Status = 422, string Variant = "");

    // One variant's broken rules, in the order a send names them.
    private static IEnumerable<FamilyError> RowErrors(FamilyVariantRow row, string parent, string name)
    {
        FamilyError Refuse(string code, string message) => new(code, message, Variant: name);
        var barcode = row.Barcode?.Trim();
        if (string.IsNullOrEmpty(barcode) || barcode.Length > PttAvmPriceInventoryRules.MaxBarcodeLength)
            yield return Refuse("BARCODE_REQUIRED",
                $"PttAVM varyantı barkodla tanır; {name} varyantının barkodu yok (en fazla {PttAvmPriceInventoryRules.MaxBarcodeLength} karakter). Varyant gönderilmeden ailenin gönderimi PttAVM'de onu silerdi.");
        else if (string.Equals(barcode, parent, StringComparison.OrdinalIgnoreCase))
            yield return Refuse("PTTAVM_VARIANT_BARCODE_IS_PARENT", $"{name} varyantının barkodu ürün barkoduyla ({parent}) aynı; PttAVM'de varyant barkodu ürün barkodundan farklı olmalıdır.");
        if (string.IsNullOrWhiteSpace(row.Color) || string.IsNullOrWhiteSpace(row.Size))
            yield return Refuse("PTTAVM_VARIANT_OPTIONS_REQUIRED", $"PttAVM varyantı Renk ve Beden değeriyle tanır; {name} varyantında {(string.IsNullOrWhiteSpace(row.Color) ? "renk" : "beden")} seçeneği yok.");
        else if (row.Color.Trim().Length > PttAvmProductPayloadRules.MaxVariantValueLength || row.Size.Trim().Length > PttAvmProductPayloadRules.MaxVariantValueLength)
            yield return Refuse("PTTAVM_VARIANT_OPTIONS_INVALID", $"{name} varyantının renk veya beden değeri {PttAvmProductPayloadRules.MaxVariantValueLength} karakterden uzun.");
        // Without a price row the VAT rate and the quantity to send are not known either: the price is what is missing.
        if (row.SalePrice is not null && row.VatRate is null) yield return Refuse(OfferModelVat.RequiredCode, OfferModelVat.RequiredMessage(row.Sku));
        if (row.SalePrice is not { } price)
            yield return Refuse("CHANNEL_OFFER_REQUIRED", $"PttAVM için her varyantta etkin fiyat teklifi gerekir; {name} için yok. Varyant gönderilmeden ailenin gönderimi PttAVM'de onu silerdi.");
        else if (!string.Equals(row.Currency, "TRY", StringComparison.OrdinalIgnoreCase) || price <= 1)
            yield return Refuse("CHANNEL_OFFER_INVALID", $"{name} için TRY para birimi ve 1'den büyük satış fiyatı gerekir.");
        if (row.SalePrice is not null && row.VatRate is not null && PttAvmPriceInventoryRules.VatRate(row.VatRate) is null)
            yield return Refuse("VAT_RATE_INVALID", $"{name} için KDV oranı PttAVM'de 0, 1, 10 veya 20 olmalıdır.");
        if (!row.HasInventory || row.SalePrice is not null && row.Quantity is null)
            yield return Refuse("INVENTORY_REQUIRED", $"PttAVM için her varyantta MAIN stok kaydı gerekir; {name} için yok. Varyant gönderilmeden ailenin gönderimi PttAVM'de onu silerdi.");
        if (row.Desi is not > 0)
            yield return Refuse("DESI_REQUIRED", $"{name} için PttAVM'nin istediği desi değeri girilmemiş.");
    }

    // The family's variants as one PTT AVM product, or the first reason it cannot be sent. Pure, so it can be tested.
    // Rows carry the outbound sale price (null without an active offer) and the stock to send (null without a MAIN
    // stock record or an offer). The parent barcode is the code PTT AVM keeps the family by (a product link's
    // ExternalCode on this connection) or, before any import recorded one, the model code; the two must agree.
    // found: a check's list of every variant's every broken rule; a send (null) ends at the first.
    internal static (FamilyPlan? Plan, FamilyError? Error) PlanFamily(IReadOnlyList<FamilyVariantRow> rows, IReadOnlyCollection<string> externalCodes, List<FamilyError>? found = null)
    {
        static (FamilyPlan?, FamilyError?) Refuse(string code, string message, int status = 422) => (null, new(code, message, status));
        string Name(FamilyVariantRow row) => $"'{row.Sku.Trim()}' ({row.CardTitle})";
        if (rows.Count > PttAvmPriceInventoryRules.MaxVariantsPerProduct)
            return Refuse("PTTAVM_VARIANT_LIMIT_EXCEEDED", $"PttAVM bir üründe en fazla {PttAvmPriceInventoryRules.MaxVariantsPerProduct} varyant tutar; model ailesinin kartlarında {rows.Count} etkin varyant var.");
        if (rows.FirstOrDefault(row => ProductFamilyKeyPolicy.ModelCodeKey(row.ModelCode) is null) is { } uncoded)
            return Refuse("PTTAVM_MODEL_CODE_REQUIRED", $"PttAVM varyantlı ürünü model koduyla tanır; {Name(uncoded)} varyantında model kodu yok. Ailenin tüm varyantlarına aynı model kodunu girin.");
        var modelCode = rows[0].ModelCode!.Trim();
        if (rows.FirstOrDefault(row => ProductFamilyKeyPolicy.ModelCodeKey(row.ModelCode) != ProductFamilyKeyPolicy.ModelCodeKey(modelCode)) is { } otherModel)
            return Refuse("PTTAVM_MODEL_CODE_MISMATCH", $"PttAVM'ye bir ürün tek model koduyla gönderilir; {Name(otherModel)} varyantının model kodu ({otherModel.ModelCode!.Trim()}) '{modelCode}' değil.");
        var codes = externalCodes.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (codes.Count > 1 || codes.Count == 1 && !string.Equals(codes[0], modelCode, StringComparison.OrdinalIgnoreCase))
            return Refuse("PTTAVM_PARENT_BARCODE_MISMATCH",
                $"PttAVM bu model ailesini '{string.Join("', '", codes)}' barkoduyla tutuyor, panelin model kodu '{modelCode}'; ürün yanlış barkoda gönderilmesin diye gönderilmedi. Model kodunu PttAVM'deki ürün barkoduyla aynı yapın.",
                409);
        var parent = codes.Count == 1 ? codes[0] : modelCode;
        if (parent.Length > PttAvmPriceInventoryRules.MaxBarcodeLength)
            return Refuse("BARCODE_REQUIRED", $"PttAVM ürün barkodu en fazla {PttAvmPriceInventoryRules.MaxBarcodeLength} karakter olabilir; model kodu '{modelCode}' daha uzun.");

        // Every variant must be sendable: one left out would be deleted on PTT AVM.
        foreach (var row in rows)
        {
            if (RowErrors(row, parent, Name(row)).ToList() is not { Count: > 0 } errors) continue;
            if (found is null) return (null, errors[0]);
            found.AddRange(errors);
        }
        if (found is { Count: > 0 }) return (null, found[0]);
        if (rows.GroupBy(row => row.Barcode!.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1) is { } sameBarcode)
            return Refuse("BARCODE_DUPLICATE", $"Model ailesinde '{sameBarcode.Key}' barkodu birden fazla varyantta var; PttAVM'de her varyantın barkodu ayrı olmalıdır.", 409);
        if (rows.GroupBy(row => $"{row.Color!.Trim().ToUpperInvariant()}/{row.Size!.Trim().ToUpperInvariant()}", StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1) is { } sameOptions)
            return Refuse("PTTAVM_VARIANT_OPTIONS_DUPLICATE",
                $"{string.Join(" ve ", sameOptions.Select(Name))} aynı renk ve bedeni taşıyor ({sameOptions.First().Color!.Trim()} / {sameOptions.First().Size!.Trim()}); PttAVM bunları ayrı varyant olarak tutamaz.");
        if (rows.Select(row => row.VatRate!.Value).Distinct().Count() > 1)
            return Refuse("PTTAVM_VARIANT_VAT_DIFFERS", "PttAVM'de bir ürünün tek KDV oranı vardır; model ailesinin varyantlarında farklı KDV oranları var.");
        var total = rows.Sum(row => row.Quantity!.Value);
        if (total > PttAvmPriceInventoryRules.MaxQuantity)
            return Refuse("PTTAVM_STOCK_TOTAL_TOO_HIGH", $"PttAVM bir ürünün stoğunu en fazla {PttAvmPriceInventoryRules.MaxQuantity} tutar; model ailesinin varyantlarında toplam {total} adet var.");

        // Owner decision of 18 Nov 2026 ("normal beden 100 TL ise büyük beden 150 ise farkı 50 olarak sistem hesaplasın"):
        // PTT AVM keeps one product price and, per variant, a VAT-inclusive price difference added to it (UpdateProductsV3
        // VariantV3.Price; product price + difference must not be below 0). The product price is the family's lowest
        // price, so every difference is 0 or more; each variant carries its own price less it, as the price-stock send does.
        var basePrice = PttAvmPriceInventoryRules.Price(rows.Min(row => row.SalePrice!.Value));
        var variants = rows.Select(row => new PttAvmProductPayloadRules.VariantDraft(row.Barcode!.Trim(), row.Color!.Trim(), row.Size!.Trim(), row.Quantity!.Value,
            PttAvmPriceInventoryRules.Price(row.SalePrice!.Value) - basePrice)).ToList();
        return (new FamilyPlan(parent, basePrice, rows[0].VatRate!.Value, Math.Ceiling(rows.Max(row => row.Desi!.Value)), variants), null);
    }

    // The panel brand's name for PTT AVM's optional Brand field (the family shares one brand); null without one.
    private async Task<string?> BrandNameAsync(Guid tenantId, Guid? brandId, CancellationToken cancellationToken) =>
        brandId is not { } id ? null
            : (await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == id).Select(x => x.Name).SingleOrDefaultAsync(shared, cancellationToken))?.Trim() is { Length: > 0 } name ? name : null;

    private static ServiceResult<ProductPublicationDraft> Draft(Guid profileId, string externalCategoryId, PttAvmProductPayloadRules.ProductDraft draft, IReadOnlyList<PublicationVariantDraft> variants)
    {
        var payloadJson = PttAvmProductPayloadRules.Payload(draft);
        if (PttAvmProductPayloadRules.Read(payloadJson, out var invalid) is null) return Fail("PRODUCT_PAYLOAD_INVALID", invalid ?? "PttAVM ürün içeriği geçersiz.");
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        return ServiceResult<ProductPublicationDraft>.Ok(new(profileId, externalCategoryId, string.Empty, payloadHash, payloadJson, variants));
    }

    private static ServiceResult<ProductPublicationDraft> NotFound() => ServiceResult<ProductPublicationDraft>.Fail("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404);
    private static ServiceResult<ProductPublicationDraft> Fail(string code, string message, string? field = null, int status = 422) =>
        ServiceResult<ProductPublicationDraft>
            .Fail(code, message, status, field is null ? null : new Dictionary<string, string[]> { [field] = [message] });
}
