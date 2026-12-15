using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor's read side (K8, 13 Dec 2026): the editor view of a card (GetProductAsync: the card with every colour
// card of its model, the model's eight fields and attributes, the family's pictures) and a card's listing profile. Reads
// only. DI builds one a scope (AddCatalogClasses) over the scope's DbContext and product view builder; ProductEditorSaveService answers a
// save with its view.
internal sealed class ProductEditorReadService(AppDbContext db, ProductViewBuilder viewBuilder)
{
    private readonly ProductViewBuilder _viewBuilder = viewBuilder;

    public async Task<ServiceResult<ProductView>> GetProductAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var product = await CatalogQueries.VisibleProducts(db, tenantId).SingleOrDefaultAsync(x => x.Id == id, cancellationToken); if (product is null) return CatalogResults.NotFound<ProductView>();
        var ownVariants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == id)
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var modelCode = ownVariants.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim();
        var familyProductIds = await CatalogQueries.VisibleFamilyProductIdsAsync(db, tenantId, product.BrandId, modelCode, cancellationToken, product.FamilyId);
        if (!familyProductIds.Contains(id)) familyProductIds.Add(id);
        var familyProducts = await CatalogQueries.VisibleProducts(db, tenantId)
            .Where(x => familyProductIds.Contains(x.Id))
            .OrderBy(x => x.Id == id ? 0 : 1)
            .ThenBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        var familyVariants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && familyProductIds.Contains(x.ProductId))
            .ToListAsync(cancellationToken);
        var familyViews = await _viewBuilder.BuildProductViewsAsync(tenantId, familyProducts, familyVariants, cancellationToken, id);
        var primaryView = familyViews.First(x => x.Id == id);
        var allVariants = familyViews.SelectMany(x => x.Variants).ToList();
        var allOptions = familyViews.SelectMany(x => x.Options ?? [])
            .GroupBy(x => x.Label, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ProductOptionView(
                group.First().Id,
                group.First().Label,
                group.SelectMany(x => x.Values)
                    .GroupBy(value => value.Label, StringComparer.OrdinalIgnoreCase)
                    .Select(value => value.First())
                    .ToList()))
            .ToList();
        var familyMediaRows = await (from item in db.ProductMedia.AsNoTracking()
                                     join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                                     where item.TenantId == tenantId && familyProductIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE"
                                         && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                                     orderby item.SortOrder, item.ProductId, item.Id
                                     select new { MediaId = item.Id, item.ProductId, item.VariantId, item.SortOrder, AssetId = asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        var familyProductTitles = familyProducts.ToDictionary(item => item.Id, item => item.Title);
        var familyRows = familyMediaRows.Select(item => new CatalogFamilyMedia.Row(item.MediaId, item.ProductId, item.VariantId, item.SortOrder, CatalogMediaDisplay.Url(item.AssetId, item.Classification, item.Url))).ToList();
        // The family's cards oldest first, whichever colour row was opened: the strip and each card's pictures read the
        // same from every row of the model (owner, 11.11.2026).
        var familyCardOrder = familyProducts.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).Select(item => item.Id).ToList();
        var (familyMediaUrls, familyMediaItems) = CatalogFamilyMedia.Build(familyRows, familyProductTitles, familyCardOrder);
        var familyOrderedMediaUrls = CatalogFamilyMedia.OrderedUrls(familyRows);
        var familyChartUrls = familyViews.Select(view => view.SizeChartUrl).ToList();
        List<ProductView> familyCardViews = [.. familyCardOrder.Select(cardId => familyViews.First(view => view.Id == cardId))];
        List<ProductFamilySharedFields.CardFields> familyCardFields = [.. familyCardViews.Select(SharedFieldsOf)];
        // Temel Ürün Bilgileri are the model's, one value whichever colour row was opened (ProductFamilySharedFields).
        var openedColor = familyCardFields.First(card => card.ProductId == id).Color;
        // Model Kaydı Faz 2: the model record's values when the editor saved them after every card's last change (they are
        // then the cards' own values); the cards' majority otherwise.
        var today = await ProductModelSavedValues.SavedFieldsAsync(db, tenantId, product.FamilyId, familyProducts, openedColor, cancellationToken)
            ?? ProductFamilySharedFields.ModelValues(familyCardFields, openedColor);
        // KATALOG-14 phase C: from the model record where it holds the cards' one value; today's value otherwise.
        var model = await ProductModelValues.RecordFieldsAsync(db, tenantId, product.FamilyId, familyProducts, familyCardFields, openedColor, today, cancellationToken) ?? today;
        var modelAttributes = await SavedModelAttributesAsync(tenantId, product.FamilyId, familyProducts, primaryView, cancellationToken)
            ?? await ModelAttributesAsync(tenantId, familyCardViews, primaryView, cancellationToken);
        // Every card's size chart closes the strip, in the strip's own order: no chart stands among the colours' pictures,
        // and the opened card's is not singled out.
        IReadOnlyList<string> FamilyStripWithChartsLast(IReadOnlyList<string> urls) => SizeCharts.SizeChartPlacement.LastAll(urls, familyChartUrls);
        return ServiceResult<ProductView>.Ok(primaryView with
        {
            Title = model.Title,
            Description = model.Description,
            BrandId = model.BrandId,
            CategoryId = model.CategoryId,
            CategoryPath = familyCardViews.First(view => view.CategoryId == model.CategoryId).CategoryPath,
            VatRate = model.VatRate,
            VatInclusion = model.VatInclusion,
            WarrantyMonths = model.WarrantyMonths,
            DeliveryDays = model.DeliveryDays,
            Attributes = modelAttributes,
            Variants = allVariants,
            TotalStock = allVariants.Sum(x => x.OnHand),
            StartingPrice = CatalogPricePolicy.MinimumPositivePrice(familyViews.SelectMany(view => view.Variants.Select(variant => CatalogPricePolicy.EffectiveSalePrice(variant.SalePrice, variant.DefaultSalePrice, view.DefaultSalePrice)))),
            Options = allOptions,
            FamilyMediaUrls = FamilyStripWithChartsLast(familyMediaUrls),
            FamilyMediaItems = familyMediaItems,
            FamilyOrderedMediaUrls = familyViews.Any(view => view.HasCustomMediaOrder) ? FamilyStripWithChartsLast(familyOrderedMediaUrls) : null,
            FamilyProductIds = familyViews.Select(view => view.Id).ToList(),
            FamilyVersions = familyViews.ToDictionary(view => view.Id, view => view.Version),
            FamilyGalleries = CatalogFamilyMedia.Galleries(familyRows, familyCardOrder, familyViews.ToDictionary(view => view.Id, view => view.SizeChartUrl))
        });
    }

    // A colour card's model-row fields with its colour (its variants' Renk), for the model's shared fields.
    private static ProductFamilySharedFields.CardFields SharedFieldsOf(ProductView view) => new(
        view.Id,
        view.Variants.Select(variant => ProductFamilyColorOrder.ColorOf(variant.OptionSignature)).FirstOrDefault(color => !string.IsNullOrWhiteSpace(color)),
        view.Title, view.Description, view.BrandId, view.CategoryId, view.VatRate, view.VatInclusion, view.WarrantyMonths, view.DeliveryDays);

    // Faz 2: the model record's attributes (ProductModelSavedValues.SavedAttributesAsync) with the opened card's own colour
    // attributes, in the opened card's order; null when the record is not the cards' current set.
    private async Task<IReadOnlyList<ProductAttributeAssignmentView>?> SavedModelAttributesAsync(Guid tenantId, Guid? familyId, IReadOnlyCollection<CatalogCard> cards, ProductView opened, CancellationToken cancellationToken)
    {
        var own = opened.Attributes ?? [];
        var rows = await ProductModelSavedValues.SavedAttributesAsync(db, tenantId, familyId, cards, [.. own.Select(x => (x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue))], cancellationToken);
        if (rows is null) return null;
        // The opened card holds the model's set (checked): its own rows are the model's plus its colour attributes.
        return own;
    }

    // The model's category attributes: the set most colour cards hold (on a tie the oldest card's), with the opened card's
    // own colour attributes (Renk, Web Color), which stay each card's.
    private async Task<IReadOnlyList<ProductAttributeAssignmentView>?> ModelAttributesAsync(Guid tenantId, IReadOnlyList<ProductView> cardsInOrder, ProductView opened, CancellationToken cancellationToken)
    {
        if (cardsInOrder.Count < 2) return opened.Attributes;
        var attributeIds = cardsInOrder.SelectMany(view => view.Attributes ?? []).Select(item => item.AttributeId).Distinct().ToArray();
        if (attributeIds.Length == 0) return opened.Attributes;
        var colorAttributeIds = (await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == tenantId && attributeIds.Contains(x.Id)).Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken))
            .Where(x => VariantOptionSignature.IsColorName(x.Name) || VariantOptionSignature.IsWebColorName(x.Name)).Select(x => x.Id).ToHashSet();
        static string Key(ProductAttributeAssignmentView item) => $"{item.AttributeId:N}|{item.ValueId:N}|{item.TextValue?.Trim()}|{item.NumberValue?.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}|{item.BooleanValue}";
        var keys = cardsInOrder.Select(view => string.Join(";", (view.Attributes ?? []).Where(item => !colorAttributeIds.Contains(item.AttributeId)).Select(Key).Order(StringComparer.Ordinal))).ToList();
        var modelCard = cardsInOrder[ProductFamilySharedFields.ModelAttributeCard(keys)];
        if (modelCard.Id == opened.Id) return opened.Attributes;
        return [.. (modelCard.Attributes ?? []).Where(item => !colorAttributeIds.Contains(item.AttributeId))
            .Concat((opened.Attributes ?? []).Where(item => colorAttributeIds.Contains(item.AttributeId)))
            .OrderBy(item => item.SortOrder)];
    }

    public async Task<ServiceResult<ListingProfileView>> GetListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var profile = await db.ChannelListingProfiles.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProductId == productId && x.ConnectionId == connectionId, cancellationToken);
        return profile is null ? CatalogResults.NotFound<ListingProfileView>() : ServiceResult<ListingProfileView>.Ok(MapProfile(profile));
    }

    internal static ListingProfileView MapProfile(ChannelListingProfile value) =>
        new(value.Id, value.ProductId, value.ConnectionId, value.TitleOverride, value.DescriptionOverride,
        value.ExternalCategoryId, value.ExternalBrandId, value.DeliveryTimeDays, value.Enabled, value.DesiredStatus, value.ActualStatus, value.Version);
}
