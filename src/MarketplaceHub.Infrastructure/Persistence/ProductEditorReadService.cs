using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The product editor's read side (K8, 13 Dec 2026): the editor view of a card (GetProductAsync: the card with every colour
// card of its model, the model's eight fields and attributes, the family's pictures) and a card's listing profile. Reads
// only. DI builds one a scope (AddCatalogClasses) over the scope's DbContext and product view builder; ProductEditorSaveService answers a
// save with its view.
internal sealed class ProductEditorReadService(AppDbContext db, ProductViewBuilder viewBuilder) : IProductViewsReader
{
    private readonly ProductViewBuilder _viewBuilder = viewBuilder;

    public async Task<ServiceResult<ProductView>> GetProductAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var product = await CatalogQueries.VisibleProducts(db, tenantId).SingleOrDefaultAsync(x => x.Id == id, cancellationToken); if (product is null) return CatalogResults.NotFound<ProductView>();
        var modelCode = (await ModelCodesAsync(tenantId, [id], cancellationToken)).GetValueOrDefault(id);
        return ServiceResult<ProductView>.Ok(await OpenedAsync(tenantId, id, await LoadFamilyAsync(tenantId, product, modelCode, [id], cancellationToken), cancellationToken));
    }

    // Many cards, each model read once (IProductViewsReader): cards with the same brand, model record and code are one family.
    public async Task<ServiceResult<ProductViewsAnswer>> ReadManyAsync(Guid tenantId, ProductViewsRequest request, CancellationToken cancellationToken)
    {
        var ids = (request.ProductIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count is 0 or > PublicationReadinessPolicy.MaxProducts) return CatalogResults.Invalid<ProductViewsAnswer>("productIds", $"Tek seferde 1-{PublicationReadinessPolicy.MaxProducts} ürün kartı okunur.");
        var cards = await CatalogQueries.VisibleProducts(db, tenantId).Where(x => ids.Contains(x.Id)).ToListAsync(cancellationToken);
        var codes = await ModelCodesAsync(tenantId, ids, cancellationToken);
        var items = new List<ProductView>();
        var siblings = new Dictionary<Guid, ProductSiblingVariants>();
        foreach (var group in cards.GroupBy(card => (card.BrandId, card.FamilyId, Code: codes.GetValueOrDefault(card.Id), Alone: codes.ContainsKey(card.Id) || card.FamilyId is not null ? Guid.Empty : card.Id)))
        {
            Family? shared = null;
            foreach (var card in group)
            {
                if (shared is null || shared.Views.All(view => view.Id != card.Id)) shared = await LoadFamilyAsync(tenantId, card, group.Key.Code, [.. group.Select(x => x.Id)], cancellationToken);
                var view = await OpenedAsync(tenantId, card.Id, shared, cancellationToken);
                items.Add(view with { Variants = [.. view.Variants.Where(variant => variant.ProductId == card.Id)] });
                foreach (var sibling in shared.Views.Where(sibling => !ids.Contains(sibling.Id))) siblings.TryAdd(sibling.Id, new(sibling.Id, sibling.Variants));
            }
        }
        return ServiceResult<ProductViewsAnswer>.Ok(new([.. items.OrderBy(item => ids.IndexOf(item.Id))], [.. siblings.Values]));
    }

    // A model family as every card of it is read: its cards oldest first with their views, and its pictures.
    private sealed record Family(IReadOnlyList<CatalogCard> Products, IReadOnlyList<ProductView> Views, IReadOnlyList<CatalogFamilyMedia.Row> MediaRows, IReadOnlyList<Guid>? VariantOrder);

    // Each card's model code: the first of its variants that has one.
    private async Task<Dictionary<Guid, string>> ModelCodesAsync(Guid tenantId, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        (await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId))
            .OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Select(x => new { x.ProductId, x.ModelCode }).ToListAsync(cancellationToken))
            .Where(x => !string.IsNullOrWhiteSpace(x.ModelCode)).DistinctBy(x => x.ProductId).ToDictionary(x => x.ProductId, x => x.ModelCode!.Trim());

    // askedIds: the cards whose variants come with their own attributes.
    private async Task<Family> LoadFamilyAsync(Guid tenantId, CatalogCard product, string? modelCode, IReadOnlyCollection<Guid> askedIds, CancellationToken cancellationToken)
    {
        var familyProductIds = await CatalogQueries.VisibleFamilyProductIdsAsync(db, tenantId, product.BrandId, modelCode, cancellationToken, product.FamilyId);
        if (!familyProductIds.Contains(product.Id)) familyProductIds.Add(product.Id);
        var familyProducts = await CatalogQueries.VisibleProducts(db, tenantId)
            .Where(x => familyProductIds.Contains(x.Id))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(cancellationToken);
        var familyVariants = await db.ProductVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && familyProductIds.Contains(x.ProductId))
            .ToListAsync(cancellationToken);
        var familyViews = await _viewBuilder.BuildProductViewsAsync(tenantId, familyProducts, familyVariants, cancellationToken, askedIds);
        var familyMediaRows = await (from item in db.ProductMedia.AsNoTracking()
                                     join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                                     where item.TenantId == tenantId && familyProductIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE"
                                         && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                                     orderby item.SortOrder, item.ProductId, item.Id
                                     select new { MediaId = item.Id, item.ProductId, item.VariantId, item.SortOrder, AssetId = asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        var savedAt = await db.ProductModels.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == product.FamilyId).Select(x => x.FieldsSavedAt).SingleOrDefaultAsync(cancellationToken);
        return new(familyProducts, familyViews, [.. familyMediaRows.Select(item => new CatalogFamilyMedia.Row(item.MediaId, item.ProductId, item.VariantId, item.SortOrder, CatalogMediaDisplay.Url(item.AssetId, item.Classification, item.Url)))],
            SavedVariantOrder(familyVariants.Select(x => (x.Id, x.SortOrder, x.CreatedAt)), savedAt));
    }

    // The row order the editor last saved (L41-3): its save numbers the family's rows from 0 on (ProductVariant.SortOrder), an
    // import numbers each card's in the marketplace's own order. So only a model the editor saved has one, and a variant
    // created after that save has no place in it. Two rows with one number (a card joined from another model) say no order.
    internal static IReadOnlyList<Guid>? SavedVariantOrder(IEnumerable<(Guid Id, int SortOrder, DateTimeOffset CreatedAt)> variants, DateTimeOffset? savedAt)
    {
        if (savedAt is null) return null;
        var placed = variants.Where(x => x.CreatedAt <= savedAt).OrderBy(x => x.SortOrder).ToList();
        return placed.Count == 0 || placed.DistinctBy(x => x.SortOrder).Count() != placed.Count ? null : [.. placed.Select(x => x.Id)];
    }

    // The family as the editor shows it from one of its cards: that card first, only its variants with their own attributes.
    private async Task<ProductView> OpenedAsync(Guid tenantId, Guid id, Family family, CancellationToken cancellationToken)
    {
        List<CatalogCard> familyProducts = [.. family.Products.OrderBy(x => x.Id == id ? 0 : 1)];
        List<ProductView> familyViews = [.. family.Views.OrderBy(x => x.Id == id ? 0 : 1)
            .Select(view => view.Id == id ? view : view with { Variants = [.. view.Variants.Select(variant => variant.Attributes is null ? variant : variant with { Attributes = null })] })];
        var familyRows = family.MediaRows;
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
        var familyProductTitles = familyProducts.ToDictionary(item => item.Id, item => item.Title);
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
        var today = await ProductModelSavedValues.SavedFieldsAsync(db, tenantId, familyProducts[0].FamilyId, familyProducts, openedColor, cancellationToken)
            ?? ProductFamilySharedFields.ModelValues(familyCardFields, openedColor);
        // KATALOG-14 phase C: from the model record where it holds the cards' one value; today's value otherwise.
        var model = await ProductModelValues.RecordFieldsAsync(db, tenantId, familyProducts[0].FamilyId, familyProducts, familyCardFields, openedColor, today, cancellationToken) ?? today;
        var modelAttributes = await SavedModelAttributesAsync(tenantId, familyProducts[0].FamilyId, familyProducts, primaryView, cancellationToken)
            ?? await ModelAttributesAsync(tenantId, familyCardViews, primaryView, cancellationToken);
        // Every card's size chart closes the strip, in the strip's own order: no chart stands among the colours' pictures,
        // and the opened card's is not singled out.
        IReadOnlyList<string> FamilyStripWithChartsLast(IReadOnlyList<string> urls) => SizeCharts.SizeChartPlacement.LastAll(urls, familyChartUrls);
        return primaryView with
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
            SavedVariantOrder = family.VariantOrder,
            FamilyGalleries = CatalogFamilyMedia.Galleries(familyRows, familyCardOrder, familyViews.ToDictionary(view => view.Id, view => view.SizeChartUrl))
        };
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
