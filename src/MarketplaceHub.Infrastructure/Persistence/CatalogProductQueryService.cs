using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürünler: the product list (its filters, search, sorts and paging, the model picture of each row) and the summary cards.
// KATALOG-10: the list pages its models in SQL by the stored model link: a model is COALESCE(products.FamilyId,
// products.Id), its row the newest card (CreatedAt, Id), and only the page's cards, variants and stock are read. The
// in-memory grouping (ProductFamilyKey: brand + the first variant's model-code key, else the card alone) stays the rule:
// the stored link is used only while the tenant's links give exactly that grouping (FamilyIdMatchesModelCodeRuleAsync).
// P6 (PRF-015): a link that is late or ambiguous (KENE01's two brands, a card whose link failed) or a code SQL cannot key
// no longer sends the request down the in-memory path: the cards then carry the rule's model, worked out in the database
// (WithRuleModelsAsync), and the same SQL list runs over them. Reads only. DI builds one a scope (AddCatalogClasses) over
// the scope's DbContext, cursor codec and product view builder, the shared count cache and the logger (its log category
// stays CatalogService); the facade hands it the ICatalogService list members.
internal sealed class CatalogProductQueryService(AppDbContext db, CursorCodec cursors, IMemoryCache countCache, ProductViewBuilder viewBuilder, ILogger<CatalogService>? logger)
{
    private readonly ProductViewBuilder _viewBuilder = viewBuilder;

    // Narrow rows for catalog-wide grouping and counting; never saved or shown as they are.
    private static readonly System.Linq.Expressions.Expression<Func<CatalogCard, CatalogCard>> ProductShape =
        x => new CatalogCard { Id = x.Id, TenantId = x.TenantId, Title = "", Description = "", BrandId = x.BrandId, Status = x.Status, CreatedAt = x.CreatedAt, UpdatedAt = x.UpdatedAt, Version = x.Version, DefaultSalePrice = x.DefaultSalePrice };

    internal static readonly string[] ProductFilterPlatformCodes = [PlatformCodes.Trendyol, PlatformCodes.Shopify, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm];

    public async Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort,
        CancellationToken cancellationToken, ProductTagFilter? tags = null) => await ProductTagReads.WithTagsAsync(db, tenantId,
            await ListProductsAsync(tenantId, limit, after, status, search, platform, stock, sort, sqlPaging: true, cancellationToken, tags), cancellationToken);

    // sqlPaging false: the in-memory grouping, never a request's path since P6: the reference the database list is tested against (KATALOG-10).
    internal async Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort,
        bool sqlPaging, CancellationToken cancellationToken, ProductTagFilter? tags = null)
    {
        var hasPlatformStatusFilter = TryProductPlatformFilter(platform?.Trim() ?? string.Empty, out var platformFilterCode, out var platformFilterState);
        var query = CatalogQueries.VisibleProducts(db, tenantId);
        ApplyProductFilters(ref query, tenantId, status, platform); query = ProductTagReads.Filter(db, query, tenantId, tags);
        // P6 (PRF-015): while the stored model links do not give the model-code rule's grouping, the cards carry the rule's
        // model instead of their link (WithRuleModelsAsync), so the database list below groups them as the rule does.
        if (sqlPaging && !await FamilyIdMatchesModelCodeRuleCachedAsync(tenantId, cancellationToken))
            query = await WithRuleModelsAsync(tenantId, query, cancellationToken);
        // The search keeps whole models: a card matched by one variant's stock code or barcode, one colour's code or its title brings every
        // card of its model the other filters keep, so the card shows all its colours and sizes and the count counts models, not matches.
        var searchText = search?.Trim();
        var searchMatches = string.IsNullOrEmpty(searchText) ? null : ProductSearchMatches(query, tenantId, searchText);
        var countKey = $"catalog:product-family-count:v3:{tenantId:N}:{status?.Trim()}:{search?.Trim()}:{platform?.Trim()}:{stock?.Trim()}:{ProductTagReads.CountKey(tenantId, tags)}";
        var cachedCount = hasPlatformStatusFilter ? null : countCache.Get(countKey);
        var catalogSort = ProductCatalogSort.Parse(sort);
        var afterCreatedAt = default(DateTimeOffset);
        var afterId = Guid.Empty;
        ProductCatalogSortKey? afterSortKey = null;
        if (!string.IsNullOrWhiteSpace(after))
        {
            var validCursor = catalogSort is null
                ? cursors.TryDecodeProduct(after, out afterCreatedAt, out afterId)
                : cursors.TryDecodeProductSort(after, catalogSort.Value, out var sortKey) && (afterSortKey = sortKey) is not null;
            if (!validCursor) throw new ArgumentException("Cursor geçersiz veya süresi dolmuş.", nameof(after));
        }
        // KATALOG-10: the models are paged in SQL by COALESCE(FamilyId, Id).
        // KATALOG-10 (round 7): the stock filters, the platform-state filters and the price and stock sorts too: the filters
        // narrow the cards in the database, the sorts read one metric per model from the database and order those rows.
        // KATALOG-10 (round 8): the platform state too, by the same rules written once as expressions
        // (ApplyPlatformStateFilterInSqlAsync); the in-memory reference below keeps them compiled.
        // P6: every request, the sorted pages ordered and cut in the database as well.
        if (sqlPaging)
        {
            if (searchMatches is not null)
            {
                // The matched models are read once (the list composes count, heads and pages over the query).
                var matchedFamilies = await searchMatches.Select(product => product.FamilyId ?? product.Id).Distinct().ToArrayAsync(cancellationToken);
                query = query.Where(product => matchedFamilies.Contains(product.FamilyId ?? product.Id));
            }
            if (!string.IsNullOrWhiteSpace(stock)) query = await ApplyStockFilterInSqlAsync(tenantId, query, stock, cancellationToken);
            if (hasPlatformStatusFilter) query = await ApplyPlatformStateFilterInSqlAsync(tenantId, query, platformFilterCode, platformFilterState, cancellationToken);
            return catalogSort is null
                ? await ListProductFamiliesInSqlAsync(tenantId, query, afterCreatedAt, afterId, limit, countKey, cachedCount as int?, cancellationToken)
                : await ListSortedProductFamiliesInSqlAsync(tenantId, query, catalogSort, afterSortKey, limit, countKey, cachedCount as int?, cancellationToken);
        }
        // The in-memory reference (tests only): the family grouping by the model-code rule, the stock and platform filters
        // and the paging over the whole filtered catalog, on narrow rows; full rows are read only for the page. A platform
        // refresh updates the card content but must not reshuffle the catalog: insertion order, not UpdatedAt.
        var allProducts = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(ProductShape).ToListAsync(cancellationToken);
        var allProductIds = allProducts.Select(x => x.Id).ToArray();
        var allVariants = await VariantShapes(tenantId).Where(x => query.Any(product => product.Id == x.ProductId)).ToListAsync(cancellationToken);
        var inventoryByVariant = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && query.Any(product => db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == x.VariantId && variant.ProductId == product.Id)))
            .GroupBy(x => x.VariantId)
            .Select(group => new { VariantId = group.Key, TotalStock = group.Sum(x => x.OnHand) })
            .ToDictionaryAsync(x => x.VariantId, x => x.TotalStock, cancellationToken);
        if (searchMatches is not null)
        {
            // The models of the matched cards by the model-code rule, every card of them kept.
            var matchedIds = (await searchMatches.Select(product => product.Id).ToArrayAsync(cancellationToken)).ToHashSet();
            var variantsByProductForSearch = allVariants
                .GroupBy(x => x.ProductId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
            string FamilyKeyOf(CatalogCard product) => ProductFamilyKey(product, variantsByProductForSearch.GetValueOrDefault(product.Id) ?? []);
            var matchedFamilyKeys = allProducts.Where(product => matchedIds.Contains(product.Id)).Select(FamilyKeyOf).ToHashSet(StringComparer.Ordinal);
            allProducts = allProducts.Where(product => matchedFamilyKeys.Contains(FamilyKeyOf(product))).ToList();
            allProductIds = allProducts.Select(x => x.Id).ToArray();
            var keptIds = allProductIds.ToHashSet();
            allVariants = allVariants.Where(x => keptIds.Contains(x.ProductId)).ToList();
        }
        if (!string.IsNullOrWhiteSpace(stock))
        {
            var variantsByProductForFilter = allVariants
                .GroupBy(x => x.ProductId)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
            var stockByProduct = variantsByProductForFilter.ToDictionary(x => x.Key, x => ProductStockPolicy.TotalStock(x.Value, inventoryByVariant));
            // GAP and LOW are decided per model (the list groups by model code): the models whose cards still have stock.
            var stockedModels = allProducts
                .Where(product => !ProductDraftPolicy.IsDraft(product.Status) && stockByProduct.GetValueOrDefault(product.Id) > 0)
                .Select(product => ProductFamilyKey(product, variantsByProductForFilter.GetValueOrDefault(product.Id) ?? []))
                .ToHashSet(StringComparer.Ordinal);
            // A stock filter shows the cards the stock counts count (ProductSummaryAsync): never a draft.
            allProducts = allProducts.Where(product => !ProductDraftPolicy.IsDraft(product.Status) && stock.Trim().ToUpperInvariant() switch
            {
                "OUT" => stockByProduct.GetValueOrDefault(product.Id) <= 0,
                // A colour with at least half its variants sold out while the model still has stock (a colour sold out in
                // every size too, a one-size colour among them).
                "LOW" => stockedModels.Contains(ProductFamilyKey(product, variantsByProductForFilter.GetValueOrDefault(product.Id) ?? []))
                    && ProductStockPolicy.IsLowStock(variantsByProductForFilter.GetValueOrDefault(product.Id) ?? [], inventoryByVariant),
                // Some variant sold out while the model still has stock (one size of a colour is enough; a colour sold out
                // in every size is listed too, so a model of one-size colours shows its sold-out colours).
                "GAP" => stockedModels.Contains(ProductFamilyKey(product, variantsByProductForFilter.GetValueOrDefault(product.Id) ?? []))
                    && ProductStockPolicy.HasSoldOutVariant(variantsByProductForFilter.GetValueOrDefault(product.Id) ?? [], inventoryByVariant),
                "OK" => stockByProduct.GetValueOrDefault(product.Id) > 0
                    && !ProductStockPolicy.IsLowStock(variantsByProductForFilter.GetValueOrDefault(product.Id) ?? [], inventoryByVariant),
                _ => true
            }).ToList();
            allProductIds = allProducts.Select(x => x.Id).ToArray();
            allVariants = allVariants.Where(x => allProductIds.Contains(x.ProductId)).ToList();
        }
        if (hasPlatformStatusFilter)
        {
            var kept = await PlatformStateProductIdsAsync(tenantId, allProducts, allVariants, platformFilterCode, platformFilterState, cancellationToken);
            allProducts = allProducts.Where(product => kept.Contains(product.Id)).ToList();
            allProductIds = allProducts.Select(x => x.Id).ToArray();
            allVariants = allVariants.Where(x => allProductIds.Contains(x.ProductId)).ToList();
        }
        var variantsByProduct = allVariants.GroupBy(x => x.ProductId).ToDictionary(x => x.Key, x => x.ToList());
        var families = allProducts
            .GroupBy(product => ProductFamilyKey(product, variantsByProduct.GetValueOrDefault(product.Id) ?? []), StringComparer.Ordinal)
            .Select(group => new ProductFamily(group.Key, group.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).First(), group.ToList()))
            .OrderByDescending(x => x.Primary.CreatedAt).ThenByDescending(x => x.Primary.Id)
            .ToList();
        var totalCount = cachedCount is int count ? count : families.Count;
        if (cachedCount is not int)
            countCache.Set(countKey, totalCount, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15), Size = 1 });
        if (catalogSort is not null)
            return await ListSortedProductFamiliesAsync(tenantId, query, families, variantsByProduct, inventoryByVariant, catalogSort, afterSortKey, limit, totalCount, cancellationToken);
        var pageFamilies = families
            .Where(x => afterId == Guid.Empty || x.Primary.CreatedAt < afterCreatedAt || x.Primary.CreatedAt == afterCreatedAt && x.Primary.Id.CompareTo(afterId) < 0)
            .Take(limit)
            .ToList();
        var pageProductIds = pageFamilies.SelectMany(x => x.Products).Select(x => x.Id).ToArray();
        var fullProducts = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var products = pageProductIds.Where(fullProducts.ContainsKey).Select(productId => fullProducts[productId]).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var views = await WithFamilyImagesAsync(tenantId, await _viewBuilder.BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
        var lastFamily = pageFamilies.LastOrDefault();
        var hasMore = lastFamily is not null && families.Any(x => x.Primary.CreatedAt < lastFamily.Primary.CreatedAt || x.Primary.CreatedAt == lastFamily.Primary.CreatedAt && x.Primary.Id.CompareTo(lastFamily.Primary.Id) < 0);
        return new(views, hasMore ? cursors.EncodeProduct(lastFamily!.Primary.CreatedAt, lastFamily.Primary.Id) : null, hasMore, totalCount);
    }

    // Price and stock sorting run over every card of the filtered catalog, by the values the card shows: the lowest
    // effective sale price of its variants (BuildProductViewsAsync: channel offer, else variant, else product default)
    // and the total MAIN stock. The cursor carries the last card's value, so page 2 continues where page 1 ended.
    private async Task<PageResult<ProductView>> ListSortedProductFamiliesAsync(Guid tenantId, IQueryable<CatalogCard> query, IReadOnlyList<ProductFamily> families,
        IReadOnlyDictionary<Guid, List<ProductVariant>> variantsByProduct, IReadOnlyDictionary<Guid, decimal> inventoryByVariant,
        ProductCatalogSort catalogSort, ProductCatalogSortKey? afterSortKey, int limit, int totalCount, CancellationToken cancellationToken)
    {
        var offerPriceByVariant = new Dictionary<Guid, decimal>();
        if (catalogSort.ByPrice)
        {
            // The card takes each variant's first offer, active ones first (BuildProductViewsAsync's order).
            var offers = await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && query.Any(product => db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.Id == x.VariantId && variant.ProductId == product.Id)))
                .OrderByDescending(x => x.Status == "ACTIVE").ThenBy(x => x.Id)
                .Select(x => new { x.VariantId, x.SalePrice })
                .ToListAsync(cancellationToken);
            foreach (var offer in offers) offerPriceByVariant.TryAdd(offer.VariantId, offer.SalePrice);
        }
        decimal? FamilyMetric(ProductFamily family)
        {
            var familyVariants = family.Products.SelectMany(product => (variantsByProduct.GetValueOrDefault(product.Id) ?? []).Select(variant => (product, variant))).ToList();
            if (catalogSort.ByPrice)
                return CatalogPricePolicy.MinimumPositivePrice(familyVariants.Select(item => CatalogPricePolicy.EffectiveSalePrice(
                    offerPriceByVariant.TryGetValue(item.variant.Id, out var salePrice) ? salePrice : null, item.variant.DefaultSalePrice, item.product.DefaultSalePrice)));
            var stocked = familyVariants.Where(item => inventoryByVariant.ContainsKey(item.variant.Id)).ToList();
            return stocked.Count == 0 ? null : stocked.Sum(item => inventoryByVariant[item.variant.Id]);
        }
        var ordered = families
            .Select(family => (Family: family, Key: new ProductCatalogSortKey(FamilyMetric(family), family.Primary.CreatedAt, family.Primary.Id)))
            .OrderBy(item => item.Key, catalogSort)
            .ToList();
        var pageItems = ordered
            .Where(item => afterSortKey is not { } afterKey || catalogSort.Compare(item.Key, afterKey) > 0)
            .Take(limit)
            .ToList();
        var pageProductIds = pageItems.SelectMany(item => item.Family.Products).Select(x => x.Id).ToArray();
        var fullProducts = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var products = pageProductIds.Where(fullProducts.ContainsKey).Select(productId => fullProducts[productId]).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        var views = await WithFamilyImagesAsync(tenantId, await _viewBuilder.BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
        var hasMore = pageItems.Count > 0 && catalogSort.Compare(ordered[^1].Key, pageItems[^1].Key) > 0;
        return new(views, hasMore ? cursors.EncodeProductSort(catalogSort.Value, pageItems[^1].Key) : null, hasMore, totalCount);
    }

    private sealed record ProductFamily(string Key, CatalogCard Primary, IReadOnlyList<CatalogCard> Products);

    private IQueryable<ProductVariant> VariantShapes(Guid tenantId) => db.ProductVariants.AsNoTracking()
        .Where(x => x.TenantId == tenantId)
        // KATALOG-1: in the card's row order, so the list reads a card's model code from the same row the model link does.
        .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
        .Select(x =>
            new ProductVariant { Id = x.Id, TenantId = x.TenantId, ProductId = x.ProductId, Sku = "", SkuNormalized = "", ModelCode = x.ModelCode, OptionSignature = x.OptionSignature, Status = x.Status, DefaultSalePrice = x.DefaultSalePrice });

    private static string ProductFamilyKey(CatalogCard product, IReadOnlyList<ProductVariant> variants)
    {
        var modelCode = variants.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        return ProductFamilyKeyPolicy.FamilyKey(product.Id, product.BrandId, modelCode);
    }

    // KATALOG-10 (round 7): the counts worked out in the database: each card's MAIN stock is summed there; only the cards
    // of stocked models read their narrow variant rows, for the colour groups of the low-stock count (ProductStockPolicy).
    public async Task<ProductSummaryView> ProductSummaryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var main = db.InventoryItems.Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN");
        var variants = db.ProductVariants.Where(variant => variant.TenantId == tenantId);
        // One narrow row per card (its id, status and model); the variants stay in the database.
        var cards = await CatalogQueries.VisibleProducts(db, tenantId).Select(product => new { product.Id, product.Status, Model = product.FamilyId ?? product.Id }).ToListAsync(cancellationToken);
        // Each variant's MAIN stock, one grouped join: a sum per card and per variant was 4 283 sub-queries a summary (live 16 Dec 2026).
        var stocks = await variants.Join(main, variant => variant.Id, item => item.VariantId, (variant, item) => new { variant.Id, variant.ProductId, item.OnHand })
            .GroupBy(row => new { row.Id, row.ProductId })
            .Select(group => new { group.Key.Id, group.Key.ProductId, Stock = group.Sum(row => row.OnHand) })
            .ToListAsync(cancellationToken);
        var totalByCard = stocks.GroupBy(row => row.ProductId).ToDictionary(group => group.Key, group => group.Sum(row => row.Stock));
        var totals = cards.Select(card => new { card.Id, card.Status, card.Model, Total = totalByCard.GetValueOrDefault(card.Id) }).ToList();
        var countedCards = totals.Where(card => !ProductDraftPolicy.IsDraft(card.Status)).ToList();
        // Düşük Stok is decided per model (as the LOW filter): the cards of the models that still have stock.
        var stockedModels = countedCards.Where(card => card.Total > 0m).Select(card => card.Model).ToHashSet();
        var candidates = countedCards.Where(card => stockedModels.Contains(card.Model)).Select(card => card.Id).ToArray();
        var rows = await variants.Where(variant => candidates.Contains(variant.ProductId)).Select(variant => new { variant.Id, variant.ProductId, variant.OptionSignature }).ToListAsync(cancellationToken);
        var rowIds = rows.Select(row => row.Id).ToHashSet();
        var stockByVariant = stocks.Where(row => rowIds.Contains(row.Id)).ToDictionary(row => row.Id, row => row.Stock);
        var low = rows.GroupBy(row => row.ProductId)
            .Count(group => ProductStockPolicy.IsLowStock(group.Select(row => new ProductVariant { Id = row.Id, TenantId = tenantId, ProductId = row.ProductId, Sku = "", SkuNormalized = "", OptionSignature = row.OptionSignature }), stockByVariant));
        return new(totals.Count, totals.Count(card => card.Status == ProductStatus.Active), countedCards.Count(card => card.Total <= 0m), low,
            await SummaryPlatformsAsync(tenantId, cancellationToken), countedCards.Sum(card => Math.Max(0, card.Total)));
    }

    private Task<List<string>> SummaryPlatformsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        (from profile in db.ChannelListingProfiles.AsNoTracking()
         join connection in db.PlatformConnections.AsNoTracking()
             on new { profile.TenantId, profile.ConnectionId } equals new { connection.TenantId, ConnectionId = connection.Id }
         where profile.TenantId == tenantId && profile.Enabled && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
         select connection.DisplayName)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync(cancellationToken);

    // The counts worked out over every card and variant in memory: the reference ProductSummaryAsync is tested against.
    internal async Task<ProductSummaryView> ProductSummaryInMemoryAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var products = await CatalogQueries.VisibleProducts(db, tenantId)
            .Select(x => new { x.Id, x.Status, x.BrandId })
            .ToListAsync(cancellationToken);
        // K7 (partial): only the columns the stock counts need.
        var variants = await VariantShapes(tenantId).ToListAsync(cancellationToken);
        var inventoryByVariant = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN")
            .GroupBy(x => x.VariantId)
            .Select(group => new { VariantId = group.Key, TotalStock = group.Sum(x => x.OnHand) })
            .ToDictionaryAsync(x => x.VariantId, x => x.TotalStock, cancellationToken);
        var stockByProduct = variants
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => ProductStockPolicy.TotalStock(group, inventoryByVariant));
        var variantsByProduct = variants
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
        var platforms = await (from profile in db.ChannelListingProfiles.AsNoTracking()
                               join connection in db.PlatformConnections.AsNoTracking()
                                   on new { profile.TenantId, profile.ConnectionId } equals new { connection.TenantId, ConnectionId = connection.Id }
                               where profile.TenantId == tenantId && profile.Enabled && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                               select connection.DisplayName)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync(cancellationToken);
        // A draft is listed (Tüm Ürünler, Taslak) but not counted in the stock figures (ProductDraftPolicy).
        var stocked = products.Where(x => !ProductDraftPolicy.IsDraft(x.Status)).ToList();
        // Düşük Stok per model, as the LOW filter decides it: the models (model-code rule) whose cards still have stock.
        string ModelKey(Guid id, Guid? brandId) => ProductFamilyKeyPolicy.FamilyKey(id, brandId,
            (variantsByProduct.GetValueOrDefault(id) ?? []).Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)));
        var stockedModels = stocked.Where(x => stockByProduct.GetValueOrDefault(x.Id) > 0).Select(x => ModelKey(x.Id, x.BrandId)).ToHashSet(StringComparer.Ordinal);

        return new(
            products.Count,
            products.Count(x => x.Status == ProductStatus.Active),
            stocked.Count(x => stockByProduct.GetValueOrDefault(x.Id) <= 0),
            stocked.Count(x => stockedModels.Contains(ModelKey(x.Id, x.BrandId))
                && ProductStockPolicy.IsLowStock(variantsByProduct.GetValueOrDefault(x.Id) ?? [], inventoryByVariant)),
            platforms,
            stocked.Sum(x => Math.Max(0, stockByProduct.GetValueOrDefault(x.Id))));
    }

    // The search is not applied here: it picks models, not cards (ProductSearchMatches, ListProductsAsync).
    private void ApplyProductFilters(ref IQueryable<CatalogCard> query, Guid tenantId, string? status, string? platform)
    {
        if (!string.IsNullOrWhiteSpace(status) && CatalogText.TryProductStatus(status, out var parsed))
            query = query.Where(x => x.Status == parsed);

        if (!string.IsNullOrWhiteSpace(platform))
        {
            var platformFilter = platform.Trim();
            if (!TryProductPlatformFilter(platformFilter, out _, out _))
            {
                var platformName = platformFilter;
                query = query.Where(product => db.ChannelListingProfiles.Any(profile =>
                    profile.TenantId == tenantId && profile.ProductId == product.Id && profile.Enabled &&
                    db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == profile.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED") && connection.DisplayName == platformName)));
            }
        }
    }

    // The cards of the query whose title, or one of whose variants' stock code, barcode or model code, holds the search text.
    // The list shows the whole model of every such card (owner 30 Nov 2026: a stock code search brings the card with all its
    // colours and sizes, as the unfiltered list shows it), so these cards name the models, never the cards shown.
    private IQueryable<CatalogCard> ProductSearchMatches(IQueryable<CatalogCard> query, Guid tenantId, string search)
    {
        // K23: "%" and "_" typed by the user are literal characters, not wildcards. The title ignores case the Turkish way
        // (TurkishSearchText): "istanbul" finds "İSTANBUL", "ışık" finds "IŞIK"; the codes are matched as typed.
        search = TurkishSearchText.Bounded(search);
        var pattern = $"%{CatalogText.EscapeLike(search)}%";
        var folded = TurkishSearchText.LikePattern(search);
        return query.Where(product =>
            EF.Functions.ILike(TurkishSearchText.Folded(product.Title)!, folded, CatalogText.LikeEscape) ||
            db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.ProductId == product.Id &&
                (EF.Functions.ILike(variant.Sku, pattern, CatalogText.LikeEscape) ||
                 (variant.Barcode != null && EF.Functions.ILike(variant.Barcode, pattern, CatalogText.LikeEscape)) ||
                 (variant.ModelCode != null && EF.Functions.ILike(variant.ModelCode, pattern, CatalogText.LikeEscape)))));
    }

    // The catalog's variants matched on a marketplace (a variant link or a listing on one of its active connections) and
    // those the marketplace no longer knows (a NOT_FOUND or REJECTED link, as the product views count them). A missing
    // variant is matched only through another connection of the same marketplace where it still holds. OffSale: matched
    // variants whose link says the marketplace closed them to sale for a reason other than a stock of 0.
    private async Task<(HashSet<Guid> Matched, HashSet<Guid> Missing, HashSet<Guid> OffSale)> PlatformVariantStatesAsync(Guid tenantId, string platformCode,
        IReadOnlyList<CatalogCard> products, IReadOnlyList<ProductVariant> variants, CancellationToken cancellationToken)
    {
        if (variants.Count == 0) return ([], [], []);
        var variantIds = variants.Select(variant => variant.Id).ToArray();
        var connectionIds = db.PlatformConnections
            .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == platformCode && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
            .Select(connection => connection.Id);
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && connectionIds.Contains(link.ConnectionId) && variantIds.Contains(link.VariantId))
            .KnownOnMarketplace(db, tenantId).NotRemoved()
            .Select(link => new { link.VariantId, link.ConnectionId, link.HealthStatus, link.SaleState, link.SaleStateReason })
            .ToListAsync(cancellationToken);
        var listings = await (from listing in db.ChannelListingVariants.AsNoTracking().NotRemoved(db, tenantId)
                              join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                              where listing.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId) && variantIds.Contains(listing.VariantId)
                              select new { listing.VariantId, profile.ConnectionId, listing.ActualStatus }).Distinct().ToListAsync(cancellationToken);
        // A variant the marketplace still reviews or refused is not matched there (ImportedApprovalStates.IsHeldListing).
        var held = listings.Where(listing => ImportedApprovalStates.IsHeldListing(listing.ActualStatus)).Select(listing => (listing.VariantId, listing.ConnectionId)).ToHashSet();
        links = links.Where(link => !held.Contains((link.VariantId, link.ConnectionId))).ToList();
        listings = listings.Where(listing => !held.Contains((listing.VariantId, listing.ConnectionId))).ToList();
        var brokenLinks = links.Where(link => MarketplaceVariantLinkHealth.IsBroken(link.HealthStatus)).ToList();
        var archivedProfiles = new HashSet<(Guid ProductId, Guid ConnectionId)>();
        if (brokenLinks.Count > 0)
        {
            var brokenVariantIds = brokenLinks.Select(link => link.VariantId).ToHashSet();
            var brokenProductIds = variants.Where(variant => brokenVariantIds.Contains(variant.Id)).Select(variant => variant.ProductId).Distinct().ToArray();
            var archived = await db.ChannelListingProfiles.AsNoTracking()
                .Where(profile => profile.TenantId == tenantId && profile.Enabled && profile.ActualStatus == "ARCHIVED" && brokenProductIds.Contains(profile.ProductId) && connectionIds.Contains(profile.ConnectionId))
                .Select(profile => new { profile.ProductId, profile.ConnectionId })
                .ToListAsync(cancellationToken);
            archivedProfiles = archived.Select(profile => (profile.ProductId, profile.ConnectionId)).ToHashSet();
        }
        var productByVariant = variants.ToDictionary(variant => variant.Id, variant => variant.ProductId);
        var archivedProductIds = products.Where(product => product.Status == ProductStatus.Archived).Select(product => product.Id).ToHashSet();
        var missingLinks = brokenLinks
            .Where(link => productByVariant.TryGetValue(link.VariantId, out var productId)
                && ProductListingHealth.CountsAsMissing(link.HealthStatus, archivedProductIds.Contains(productId), archivedProfiles.Contains((productId, link.ConnectionId)) ? "ARCHIVED" : null))
            .Select(link => (link.VariantId, link.ConnectionId))
            .ToHashSet();
        var matched = links.Where(link => !missingLinks.Contains((link.VariantId, link.ConnectionId))).Select(link => link.VariantId)
            .Concat(listings.Where(listing => !missingLinks.Contains((listing.VariantId, listing.ConnectionId))).Select(listing => listing.VariantId))
            .ToHashSet();
        var missing = missingLinks.Select(link => link.VariantId).Where(variantId => !matched.Contains(variantId)).ToHashSet();
        var offSale = links
            .Where(link => !missingLinks.Contains((link.VariantId, link.ConnectionId)) && ListingSaleState.ClosedBeyondStock(link.SaleState, link.SaleStateReason))
            .Select(link => link.VariantId)
            .ToHashSet();
        return (matched, missing, offSale);
    }

    private static bool PlatformFilterMatchesFamily(IEnumerable<Guid> familyVariantIds, IReadOnlySet<Guid> matchedVariantIds, IReadOnlySet<Guid> missingVariantIds, IReadOnlySet<Guid> offSaleVariantIds, string platformState)
    {
        var variantIds = familyVariantIds.Distinct().ToArray();
        return ProductListingHealth.MatchesFilter(platformState, variantIds.Length, variantIds.Count(matchedVariantIds.Contains), variantIds.Count(missingVariantIds.Contains), variantIds.Count(offSaleVariantIds.Contains));
    }

    internal const string AllPlatformsFilterCode = "ALL";

    internal static bool TryProductPlatformFilter(string value, out string platformCode, out string platformState)
    {
        var parts = value.Split(':', 2, StringSplitOptions.TrimEntries);
        platformCode = parts.Length == 2 ? parts[0].ToUpperInvariant() : string.Empty;
        platformState = parts.Length == 2 ? parts[1].ToUpperInvariant() : string.Empty;
        return (ProductFilterPlatformCodes.Contains(platformCode) || platformCode == AllPlatformsFilterCode)
            && platformState is "ACTIVE" or "PARTIAL" or "PASSIVE" or ProductListingHealth.NotFound or ProductListingHealth.OffSale or ProductListingHealth.Error or ProductListingHealth.Waiting;
    }

    // The products whose enabled publication on one of the marketplace's active connections is in one of these states,
    // or has a listing in it (a refused colour card's listing REJECTED under an imported profile).
    private async Task<HashSet<Guid>> PlatformFlaggedProductIdsAsync(Guid tenantId, string platformCode, IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<string> statuses, CancellationToken cancellationToken)
    {
        if (productIds.Count == 0) return [];
        var ids = productIds.ToArray();
        var byProfile = await PlatformFlaggedByProfile(tenantId, platformCode, db.Products.Where(product => product.TenantId == tenantId && ids.Contains(product.Id)).Select(product => product.Id), statuses).ToListAsync(cancellationToken);
        var byListing = await PlatformFlaggedByListing(tenantId, platformCode, db.Products.Where(product => product.TenantId == tenantId && ids.Contains(product.Id)).Select(product => product.Id), statuses).ToListAsync(cancellationToken);
        return [.. byProfile, .. byListing];
    }

    private IQueryable<Guid> PlatformActiveConnectionIds(Guid tenantId, string platformCode) => db.PlatformConnections
        .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == platformCode && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
        .Select(connection => connection.Id);

    // The products (of productIds) whose enabled publication on one of the marketplace's active connections is in one of
    // these states (KATALOG-10: one query, run as it is by the in-memory reference and inside the database filter).
    private IQueryable<Guid> PlatformFlaggedByProfile(Guid tenantId, string platformCode, IQueryable<Guid> productIds, IReadOnlyCollection<string> statuses)
    {
        var states = statuses.ToArray();
        var connectionIds = PlatformActiveConnectionIds(tenantId, platformCode);
        return db.ChannelListingProfiles.AsNoTracking()
            .Where(profile => profile.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId) && productIds.Contains(profile.ProductId) && states.Contains(profile.ActualStatus))
            .Select(profile => profile.ProductId);
    }

    // The products (of productIds) with a listing in one of these states under an enabled publication there. A refused
    // variant whose card's update is on its way was sent again (the list mark's "Onaya Gönderildi"): it is waiting, not
    // failed, until the marketplace answers.
    private IQueryable<Guid> PlatformFlaggedByListing(Guid tenantId, string platformCode, IQueryable<Guid> productIds, IReadOnlyCollection<string> statuses)
    {
        var states = statuses.ToArray();
        var connectionIds = PlatformActiveConnectionIds(tenantId, platformCode);
        var inFlight = ProductListingHealth.UpdateInFlightStatuses.ToArray();
        var waiting = states.Contains(ImportedApprovalStates.Pending);
        return from listing in db.ChannelListingVariants.AsNoTracking()
               join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
               where listing.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId) && productIds.Contains(profile.ProductId)
                   && (states.Contains(listing.ActualStatus) && !(listing.ActualStatus == ImportedApprovalStates.Rejected && inFlight.Contains(profile.ActualStatus))
                       || waiting && listing.ActualStatus == ImportedApprovalStates.Rejected && inFlight.Contains(profile.ActualStatus))
               select profile.ProductId;
    }

    // True when grouping the tenant's cards by COALESCE(FamilyId, Id) gives the same groups as the model-code rule: every
    // code is one SqlKey computes like CatalogKeyNormalizer.Key and the two partitions are equal (as many groups each as
    // pairs of both). Equal for every card holds for every filtered subset of them.
    internal async Task<bool> FamilyIdMatchesModelCodeRuleAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var code = "c.\"ModelCode\"";
        var sql = $"""
            WITH first_code AS (
                SELECT DISTINCT ON (v."ProductId") v."ProductId", v."ModelCode"
                FROM catalog.product_variants v
                WHERE v."TenantId" = @tenant AND v."ModelCode" IS NOT NULL AND v."ModelCode" ~ '[^[:space:]]'
                ORDER BY v."ProductId", v."SortOrder", v."Id"
            ), cards AS (
                SELECT p."Id", p."FamilyId", p."BrandId", c."ModelCode",
                    CASE WHEN c."ModelCode" IS NULL OR {ProductModelLinks.SqlKey(code)} = '' THEN 'p:' || p."Id"::text
                         ELSE 'k:' || coalesce(p."BrandId"::text, '-') || ':' || {ProductModelLinks.SqlKey(code)} END AS rule_key,
                    coalesce(p."FamilyId", p."Id") AS link_key,
                    c."ModelCode" IS NULL OR {ProductModelLinks.SqlKeySafe(code)} AS safe
                FROM catalog.products p LEFT JOIN first_code c ON c."ProductId" = p."Id"
                WHERE p."TenantId" = @tenant
            )
            SELECT coalesce(bool_and(safe), true)
                AND count(DISTINCT rule_key) = count(DISTINCT link_key)
                AND count(DISTINCT rule_key) = count(DISTINCT (rule_key, link_key)) AS "Value"
            FROM cards
            """;
        return await db.Database.SqlQueryRaw<bool>(sql, new NpgsqlParameter("tenant", tenantId)).SingleAsync(cancellationToken);
    }

    // KATALOG-10: the rule check reads every card and variant of the tenant; the list asks it on every request. Its answer
    // is kept per tenant as long as the family count (15 s), and dropped at once when a card or variant of the tenant is
    // saved in this process or the model links are written (CatalogListGenerations). A write in the other process (the
    // worker) is seen within the 15 s, as the list's count already is.
    internal static readonly TimeSpan FamilyRuleCacheLifetime = TimeSpan.FromSeconds(15);

    internal async Task<bool> FamilyIdMatchesModelCodeRuleCachedAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var key = $"catalog:family-rule:v1:{tenantId:N}:{CatalogListGenerations.Of(tenantId)}";
        if (countCache.Get(key) is bool cached) return cached;
        var generation = CatalogListGenerations.Of(tenantId);
        var matches = await FamilyIdMatchesModelCodeRuleAsync(tenantId, cancellationToken);
        // PRF-015: the product list then works out the rule's model of every card in the database (WithRuleModelsAsync), a
        // slower query. Said once per check (at most every 15 s per tenant), so the logs show whether it runs on live.
        if (!matches) logger?.LogWarning("Product list groups by the model-code rule in the database for tenant {TenantId}: a card's stored model link does not follow the rule, or a model code cannot be keyed in SQL.", tenantId);
        // A save during the check moved the generation: the answer is not kept.
        if (generation == CatalogListGenerations.Of(tenantId))
            countCache.Set(key, matches, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = FamilyRuleCacheLifetime, Size = 1 });
        return matches;
    }

    // P6 (PRF-015): the cards with the model-code rule's model in FamilyId instead of their stored link, so every query the
    // list composes over COALESCE(FamilyId, Id) groups them as ProductFamilyKey does: the first variant (SortOrder, Id) whose
    // code is not blank gives the key, under the card's brand; a card without one, or whose code keys to nothing, is a model
    // of its own (FamilyId null). A code of ASCII and Turkish letters only is keyed in SQL (ProductModelLinks.SqlKey, the
    // same key as CatalogKeyNormalizer.Key); any other code (accents, other scripts, a no-break space) is keyed here by the
    // rule itself and passed in, with null for a code that is blank to .NET. A model's id is the md5 of its brand and key:
    // only which cards share it matters, it is never shown.
    private async Task<IQueryable<CatalogCard>> WithRuleModelsAsync(Guid tenantId, IQueryable<CatalogCard> query, CancellationToken cancellationToken)
    {
        var code = "v.\"ModelCode\"";
        var codesSql = $"""SELECT DISTINCT v."ModelCode" AS "Value" FROM catalog.product_variants v WHERE v."TenantId" = @tenant AND v."ModelCode" IS NOT NULL AND NOT {ProductModelLinks.SqlKeySafe(code)}""";
        var otherCodes = await db.Database.SqlQueryRaw<string>(codesSql, new NpgsqlParameter("tenant", tenantId)).ToArrayAsync(cancellationToken);
        var otherKeys = otherCodes.Select(value => string.IsNullOrWhiteSpace(value) ? null : CatalogKeyNormalizer.Key(value)).ToArray();
        var sql = $$"""
            SELECT p."Id" AS "ProductId",
                CASE WHEN f.key IS NULL OR f.key = '' THEN NULL
                     ELSE md5('k:' || coalesce(p."BrandId"::text, '-') || ':' || f.key)::uuid END AS "ModelId"
            FROM catalog.products p
            LEFT JOIN LATERAL (
                SELECT CASE WHEN {{ProductModelLinks.SqlKeySafe(code)}} THEN {{ProductModelLinks.SqlKey(code)}} ELSE x.key END AS key
                FROM catalog.product_variants v
                LEFT JOIN unnest({1}::text[], {2}::text[]) AS x(code, key) ON NOT {{ProductModelLinks.SqlKeySafe(code)}} AND x.code = v."ModelCode"
                WHERE v."TenantId" = {0} AND v."ProductId" = p."Id" AND v."ModelCode" IS NOT NULL
                    AND CASE WHEN {{ProductModelLinks.SqlKeySafe(code)}} THEN v."ModelCode" ~ '[^[:space:]]' ELSE x.key IS NOT NULL END
                ORDER BY v."SortOrder", v."Id"
                LIMIT 1) f ON true
            WHERE p."TenantId" = {0}
            """;
        var models = db.Database.SqlQuery<RuleModelRow>(System.Runtime.CompilerServices.FormattableStringFactory.Create(sql, tenantId, otherCodes, otherKeys));
        return from card in query
               join model in models on card.Id equals model.ProductId
               select new CatalogCard
               {
                   Id = card.Id,
                   TenantId = card.TenantId,
                   Title = card.Title,
                   Description = card.Description,
                   BrandId = card.BrandId,
                   CategoryId = card.CategoryId,
                   DefaultListPrice = card.DefaultListPrice,
                   DefaultSalePrice = card.DefaultSalePrice,
                   WarrantyMonths = card.WarrantyMonths,
                   DeliveryDays = card.DeliveryDays,
                   TrendyolWebColorValueId = card.TrendyolWebColorValueId,
                   VatRate = card.VatRate,
                   VatInclusion = card.VatInclusion,
                   Status = card.Status,
                   SourcePolicyVersion = card.SourcePolicyVersion,
                   ArchivedAt = card.ArchivedAt,
                   FamilyId = model.ModelId,
                   TitleOverride = card.TitleOverride,
                   DescriptionOverride = card.DescriptionOverride,
                   CreatedAt = card.CreatedAt,
                   UpdatedAt = card.UpdatedAt,
                   Version = card.Version
               };
    }

    private sealed class RuleModelRow
    {
        public Guid ProductId { get; set; }
        public Guid? ModelId { get; set; }
    }

    // The cards of the filtered catalog whose model is in the platform state on the marketplace (or on any, "ALL"), by the
    // narrow card and variant rows: the families are grouped by the model-code rule, as the list groups them. The
    // in-memory path's filter, and the reference the database filter (ApplyPlatformStateFilterInSqlAsync) is tested against.
    private async Task<HashSet<Guid>> PlatformStateProductIdsAsync(Guid tenantId, IReadOnlyList<CatalogCard> allProducts,
        IReadOnlyList<ProductVariant> allVariants, string platformFilterCode, string platformFilterState, CancellationToken cancellationToken)
    {
        var allProductIds = allProducts.Select(x => x.Id).ToArray();
        var variantsByProductForPlatform = allVariants
            .GroupBy(variant => variant.ProductId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariant>)group.ToList());
        var familyGroups = allProducts
            .GroupBy(product => ProductFamilyKey(product, variantsByProductForPlatform.GetValueOrDefault(product.Id) ?? []), StringComparer.Ordinal)
            .ToList();
        var matchingFamilyKeys = new HashSet<string>(StringComparer.Ordinal);
        // "ALL" (Tüm Platformlar › a state, owner 14 Nov 2026): the family is in that state on at least one marketplace.
        foreach (var code in platformFilterCode == AllPlatformsFilterCode ? ProductFilterPlatformCodes : [platformFilterCode])
        {
            var (matchedVariantIds, missingVariantIds, offSaleVariantIds) = await PlatformVariantStatesAsync(tenantId, code, allProducts, allVariants, cancellationToken);
            // Hatalı / Onay Bekliyor: a card of the family whose publication there the marketplace refused or failed
            // (the products list's red mark), or still reviews (ProductListingHealth.ErrorStatuses / WaitingStatuses).
            var flaggedProductIds = platformFilterState is ProductListingHealth.Error or ProductListingHealth.Waiting
                ? await PlatformFlaggedProductIdsAsync(tenantId, code, allProductIds, platformFilterState == ProductListingHealth.Error ? ProductListingHealth.ErrorStatuses : ProductListingHealth.WaitingStatuses, cancellationToken)
                : null;
            foreach (var group in familyGroups.Where(group => !matchingFamilyKeys.Contains(group.Key)))
            {
                var matches = flaggedProductIds is not null
                    ? group.Any(product => flaggedProductIds.Contains(product.Id))
                    : PlatformFilterMatchesFamily(
                        group.SelectMany(product => variantsByProductForPlatform.GetValueOrDefault(product.Id) ?? []).Select(variant => variant.Id),
                        matchedVariantIds,
                        missingVariantIds,
                        offSaleVariantIds,
                        platformFilterState);
                if (matches) matchingFamilyKeys.Add(group.Key);
            }
        }
        return allProducts
            .Where(product => matchingFamilyKeys.Contains(ProductFamilyKey(product, variantsByProductForPlatform.GetValueOrDefault(product.Id) ?? [])))
            .Select(product => product.Id)
            .ToHashSet();
    }

    // KATALOG-10: the platform-state filter decided in the database, by the rules the in-memory reference
    // (PlatformStateProductIdsAsync, PlatformVariantStatesAsync) compiles: ImportedApprovalStates.IsHeldListingRule,
    // ProductListingHealth.KnownOnMarketplace and CountsAsMissingRule (MarketplaceVariantLinkHealth.IsBrokenRule inside),
    // ListingSaleState.ClosedBeyondStockRule and ProductListingHealth.MatchesFilterRule, each written once as an
    // expression. Runs only while the stored model links give the model-code grouping, so a model is
    // COALESCE(FamilyId, Id). "ALL": the model is in the state on any of the marketplaces.
    private async Task<IQueryable<CatalogCard>> ApplyPlatformStateFilterInSqlAsync(Guid tenantId, IQueryable<CatalogCard> query, string platformFilterCode, string platformFilterState, CancellationToken cancellationToken)
    {
        // The models in the state are read once (the list then counts and pages over them several times).
        var families = await PlatformStateFamiliesInSql(tenantId, query, platformFilterCode, platformFilterState).Distinct().ToArrayAsync(cancellationToken);
        return query.Where(product => families.Contains(product.FamilyId ?? product.Id));
    }

    private IQueryable<Guid> PlatformStateFamiliesInSql(Guid tenantId, IQueryable<CatalogCard> query, string platformFilterCode, string platformFilterState)
    {
        IQueryable<Guid>? families = null;
        foreach (var code in platformFilterCode == AllPlatformsFilterCode ? ProductFilterPlatformCodes : [platformFilterCode])
        {
            IQueryable<Guid> codeFamilies;
            if (platformFilterState is ProductListingHealth.Error or ProductListingHealth.Waiting)
            {
                // Hatalı / Onay Bekliyor: a card of the model is flagged there.
                var statuses = platformFilterState == ProductListingHealth.Error ? ProductListingHealth.ErrorStatuses : ProductListingHealth.WaitingStatuses;
                var productIds = query.Select(product => product.Id);
                var flagged = PlatformFlaggedByProfile(tenantId, code, productIds, statuses).Concat(PlatformFlaggedByListing(tenantId, code, productIds, statuses));
                codeFamilies = query.Where(product => flagged.Contains(product.Id)).Select(product => product.FamilyId ?? product.Id);
            }
            else
                codeFamilies = PlatformStateFamilies(tenantId, query, code, platformFilterState);
            families = families is null ? codeFamilies : families.Concat(codeFamilies);
        }
        return families!;
    }

    // The models of the filtered cards whose variants on the marketplace's active connections are in the state.
    private IQueryable<Guid> PlatformStateFamilies(Guid tenantId, IQueryable<CatalogCard> query, string platformCode, string platformState)
    {
        var connectionIds = PlatformActiveConnectionIds(tenantId, platformCode);
        var listings = from listing in db.ChannelListingVariants.AsNoTracking().NotRemoved(db, tenantId)
                       join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                       where listing.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId)
                       select new PlatformListingRow { VariantId = listing.VariantId, ConnectionId = profile.ConnectionId, ActualStatus = listing.ActualStatus };
        // A variant the marketplace still reviews or refused is not matched there, by link or listing.
        var held = listings.Where(PolicyExpressions.On<PlatformListingRow, string?>(ImportedApprovalStates.IsHeldListingRule, row => row.ActualStatus));
        var links = db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && connectionIds.Contains(link.ConnectionId))
            .KnownOnMarketplace(db, tenantId).NotRemoved()
            .Where(link => !held.Any(row => row.VariantId == link.VariantId && row.ConnectionId == link.ConnectionId))
            .Select(link => new PlatformLinkRow { LinkId = link.Id, VariantId = link.VariantId, ConnectionId = link.ConnectionId, HealthStatus = link.HealthStatus, SaleState = link.SaleState, SaleStateReason = link.SaleStateReason });
        var heldFreeListings = listings.Where(listing => !held.Any(row => row.VariantId == listing.VariantId && row.ConnectionId == listing.ConnectionId));
        // The links the marketplace no longer knows, unless the card or its listing there is archived (a link is one per
        // variant and connection, so a missing link is that pair).
        var missing = (from link in links
                       from variant in db.ProductVariants.Where(variant => variant.TenantId == tenantId && variant.Id == link.VariantId)
                       from product in db.Products.Where(product => product.TenantId == tenantId && product.Id == variant.ProductId)
                       select new PlatformMissingRow
                       {
                           LinkId = link.LinkId,
                           VariantId = link.VariantId,
                           ConnectionId = link.ConnectionId,
                           HealthStatus = link.HealthStatus,
                           ProductArchived = product.Status == ProductStatus.Archived,
                           ProfileArchived = db.ChannelListingProfiles.Any(profile => profile.TenantId == tenantId && profile.Enabled
                               && profile.ActualStatus == "ARCHIVED" && profile.ProductId == product.Id && profile.ConnectionId == link.ConnectionId)
                       })
            .Where(PolicyExpressions.On<PlatformMissingRow, string?, bool, bool>(ProductListingHealth.CountsAsMissingRule, row => row.HealthStatus, row => row.ProductArchived, row => row.ProfileArchived));
        var missingLinkIds = missing.Select(row => row.LinkId);
        var closed = links.Where(PolicyExpressions.On<PlatformLinkRow, string?, string?>(ListingSaleState.ClosedBeyondStockRule, row => row.SaleState, row => row.SaleStateReason));
        // The variant sets, each read once as an uncorrelated set (a sub-query per variant in the select list ran once
        // per variant and timed out on 20,000 variants).
        var matchedVariantIds = links.Where(link => !missingLinkIds.Contains(link.LinkId)).Select(link => link.VariantId)
            .Concat(heldFreeListings.Where(listing => !missing.Any(row => row.VariantId == listing.VariantId && row.ConnectionId == listing.ConnectionId)).Select(listing => listing.VariantId));
        var missingVariantIds = missing.Select(row => row.VariantId);
        var offSaleVariantIds = closed.Where(link => !missingLinkIds.Contains(link.LinkId)).Select(link => link.VariantId);
        var facts = from product in query
                    from variant in db.ProductVariants.Where(variant => variant.TenantId == tenantId && variant.ProductId == product.Id)
                    select new
                    {
                        Key = product.FamilyId ?? product.Id,
                        Matched = matchedVariantIds.Contains(variant.Id),
                        Missing = !matchedVariantIds.Contains(variant.Id) && missingVariantIds.Contains(variant.Id),
                        OffSale = offSaleVariantIds.Contains(variant.Id)
                    };
        var families = facts.GroupBy(fact => fact.Key)
            .Select(group => new PlatformStateCounts
            {
                FamilyKey = group.Key,
                VariantCount = group.Count(),
                MatchedVariantCount = group.Sum(fact => fact.Matched ? 1 : 0),
                MissingVariantCount = group.Sum(fact => fact.Missing ? 1 : 0),
                OffSaleVariantCount = group.Sum(fact => fact.OffSale ? 1 : 0)
            })
            .Where(ProductListingHealth.MatchesFilterRule(platformState))
            .Select(counts => counts.FamilyKey);
        // A model without a variant has no row above: it is in the state when the rule holds for no variants at all.
        if (ProductListingHealth.MatchesFilter(platformState, 0, 0, 0, 0))
            families = families.Concat(query
                .Where(product => !query.Any(other => (other.FamilyId ?? other.Id) == (product.FamilyId ?? product.Id) && db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.ProductId == other.Id)))
                .Select(product => product.FamilyId ?? product.Id));
        return families;
    }

    private sealed class PlatformListingRow
    {
        public Guid VariantId { get; init; }
        public Guid ConnectionId { get; init; }
        public string? ActualStatus { get; init; }
    }

    private sealed class PlatformLinkRow
    {
        public Guid LinkId { get; init; }
        public Guid VariantId { get; init; }
        public Guid ConnectionId { get; init; }
        public string? HealthStatus { get; init; }
        public string? SaleState { get; init; }
        public string? SaleStateReason { get; init; }
    }

    private sealed class PlatformMissingRow
    {
        public Guid LinkId { get; init; }
        public Guid VariantId { get; init; }
        public Guid ConnectionId { get; init; }
        public string? HealthStatus { get; init; }
        public bool ProductArchived { get; init; }
        public bool ProfileArchived { get; init; }
    }

    // The stock filter as the in-memory list applies it (never a draft): OUT and GAP decided in the database from the MAIN
    // stock of each card and variant; LOW and OK need the colour groups (ProductStockPolicy.IsLowStock), decided on the
    // narrow variant rows of the cards of stocked models (LOW) or of the stocked cards (OK).
    private async Task<IQueryable<CatalogCard>> ApplyStockFilterInSqlAsync(Guid tenantId, IQueryable<CatalogCard> query, string stock, CancellationToken cancellationToken)
    {
        var mode = stock.Trim().ToUpperInvariant();
        var nonDraft = query.Where(product => product.Status != ProductStatus.Draft);
        var main = db.InventoryItems.Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN");
        var variants = db.ProductVariants.Where(variant => variant.TenantId == tenantId);
        var withTotal = nonDraft.Select(product => new { Product = product, Total = main.Where(item => variants.Any(variant => variant.Id == item.VariantId && variant.ProductId == product.Id)).Sum(item => (decimal?)item.OnHand) ?? 0m });
        switch (mode)
        {
            case "OUT":
                return withTotal.Where(row => row.Total <= 0m).Select(row => row.Product);
            case "GAP":
                // Decided per model, as the Tükenen Varyantlar list groups it: a model that still has stock lists every
                // card with a sold-out variant, a colour sold out in all its sizes too (a model of one-size colours has only those).
                // The stocked models are read once: as a subquery they were summed again inside every query the list
                // composes over this one (the platform-state filter's union, the count, the pages).
                var stockedModels = await withTotal.Where(row => row.Total > 0m).Select(row => row.Product.FamilyId ?? row.Product.Id).Distinct().ToArrayAsync(cancellationToken);
                return nonDraft.Where(product => stockedModels.Contains(product.FamilyId ?? product.Id)
                    && variants.Any(variant => variant.ProductId == product.Id && (main.Where(item => item.VariantId == variant.Id).Sum(item => (decimal?)item.OnHand) ?? 0m) <= 0m));
            case "LOW":
            case "OK":
                // LOW is decided per model too (Düşük Stok Renkleri): a card of a model that still has stock whose colour
                // has at least half its variants sold out, a colour sold out in every size included. OK: a card with
                // stock of its own that is not LOW. The cards are read once and passed on as id lists.
                var cardTotals = await withTotal.Select(row => new { row.Product.Id, Model = row.Product.FamilyId ?? row.Product.Id, row.Total }).ToListAsync(cancellationToken);
                var stockedModelKeys = cardTotals.Where(card => card.Total > 0m).Select(card => card.Model).ToHashSet();
                var candidates = cardTotals.Where(card => mode == "LOW" ? stockedModelKeys.Contains(card.Model) : card.Total > 0m).Select(card => card.Id).ToArray();
                var rows = await variants.Where(variant => candidates.Contains(variant.ProductId))
                    .Select(variant => new { variant.Id, variant.ProductId, variant.OptionSignature, Stock = main.Where(item => item.VariantId == variant.Id).Sum(item => (decimal?)item.OnHand) })
                    .ToListAsync(cancellationToken);
                var stockByVariant = rows.Where(row => row.Stock is not null).ToDictionary(row => row.Id, row => row.Stock!.Value);
                var low = rows.GroupBy(row => row.ProductId)
                    .Where(group =>
                        ProductStockPolicy.IsLowStock(group.Select(row =>
                            new ProductVariant
                            {
                                Id = row.Id,
                                TenantId = tenantId,
                                ProductId = row.ProductId,
                                Sku = "",
                                SkuNormalized = "",
                                OptionSignature = row.OptionSignature
                            }),
                            stockByVariant))
                    .Select(group => group.Key).ToHashSet();
                var picked = mode == "LOW" ? low.ToArray() : candidates.Where(id => !low.Contains(id)).ToArray();
                return nonDraft.Where(product => picked.Contains(product.Id));
            default:
                return nonDraft;
        }
    }

    // Price and stock sorts: one metric per model, worked out in the database exactly as ListSortedProductFamiliesAsync works
    // it out (price: the lowest effective sale price of the model's variants, each variant's first offer active ones first;
    // stock: the MAIN stock of the variants that have an item, null without one). P6: the models are ordered, cut after the
    // cursor and counted in the database too, by ProductCatalogSort's order (a model without a metric last in both
    // directions, then newest first), so only one page of model rows is read.
    private async Task<PageResult<ProductView>> ListSortedProductFamiliesInSqlAsync(Guid tenantId, IQueryable<CatalogCard> query,
        ProductCatalogSort catalogSort, ProductCatalogSortKey? afterSortKey, int limit, string countKey, int? cachedCount,
        CancellationToken cancellationToken)
    {
        var heads = FamilyHeads(query);
        var totalCount = cachedCount ?? await heads.CountAsync(cancellationToken);
        if (cachedCount is null)
            countCache.Set(countKey, totalCount, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15), Size = 1 });
        IQueryable<FamilyMetric> metrics;
        if (catalogSort.ByPrice)
        {
            var prices = from product in query
                         from variant in db.ProductVariants.Where(variant => variant.TenantId == tenantId && variant.ProductId == product.Id)
                         let offer = db.ChannelOffers.Where(offer => offer.TenantId == tenantId && offer.VariantId == variant.Id)
                             .OrderByDescending(offer => offer.Status == "ACTIVE").ThenBy(offer => offer.Id).Select(offer => (decimal?)offer.SalePrice).FirstOrDefault()
                         select new
                         {
                             Key = product.FamilyId ?? product.Id,
                             Price = offer > 0m ? offer : variant.DefaultSalePrice > 0m ? variant.DefaultSalePrice : product.DefaultSalePrice > 0m ? product.DefaultSalePrice : null
                         };
            metrics = prices.GroupBy(row => row.Key).Select(group => new FamilyMetric { Key = group.Key, Metric = group.Min(row => row.Price) });
        }
        else
        {
            var stocks = from product in query
                         from variant in db.ProductVariants.Where(variant => variant.TenantId == tenantId && variant.ProductId == product.Id)
                         from item in db.InventoryItems.Where(item => item.TenantId == tenantId && item.LocationCode == "MAIN" && item.VariantId == variant.Id)
                         select new { Key = product.FamilyId ?? product.Id, item.OnHand };
            metrics = stocks.GroupBy(row => row.Key).Select(group => new FamilyMetric { Key = group.Key, Metric = (decimal?)group.Sum(row => row.OnHand) });
        }
        var rows = from head in heads
                   join metric in metrics on head.FamilyId ?? head.Id equals metric.Key into headMetrics
                   from metric in headMetrics.DefaultIfEmpty()
                   select new SortedHead { Key = head.FamilyId ?? head.Id, Id = head.Id, CreatedAt = head.CreatedAt, Metric = metric == null ? null : metric.Metric };
        if (afterSortKey is { } after)
        {
            // ProductCatalogSort.Compare(row, after) > 0, in SQL.
            var afterCreatedAt = after.CreatedAt.ToUniversalTime();
            var afterId = after.Id;
            if (after.Metric is not { } afterMetric)
                rows = rows.Where(row => row.Metric == null && (row.CreatedAt < afterCreatedAt || row.CreatedAt == afterCreatedAt && row.Id.CompareTo(afterId) < 0));
            else if (catalogSort.Descending)
                rows = rows.Where(row => row.Metric == null || row.Metric < afterMetric
                    || row.Metric == afterMetric && (row.CreatedAt < afterCreatedAt || row.CreatedAt == afterCreatedAt && row.Id.CompareTo(afterId) < 0));
            else
                rows = rows.Where(row => row.Metric == null || row.Metric > afterMetric
                    || row.Metric == afterMetric && (row.CreatedAt < afterCreatedAt || row.CreatedAt == afterCreatedAt && row.Id.CompareTo(afterId) < 0));
        }
        var byMetric = catalogSort.Descending
            ? rows.OrderBy(row => row.Metric == null).ThenByDescending(row => row.Metric)
            : rows.OrderBy(row => row.Metric == null).ThenBy(row => row.Metric);
        var page = await byMetric.ThenByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = page.Count > limit;
        if (hasMore) page.RemoveAt(page.Count - 1);
        var views = await FamilyPageViewsAsync(tenantId, query, [.. page.Select(row => row.Key)], cancellationToken);
        var last = page.LastOrDefault();
        return new(views, hasMore ? cursors.EncodeProductSort(catalogSort.Value, new ProductCatalogSortKey(last!.Metric, last.CreatedAt, last.Id)) : null, hasMore, totalCount);
    }

    private sealed class FamilyMetric
    {
        public Guid Key { get; init; }
        public decimal? Metric { get; init; }
    }

    private sealed class SortedHead
    {
        public Guid Key { get; init; }
        public Guid Id { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public decimal? Metric { get; init; }
    }

    private sealed record FamilyHead(Guid Key, Guid Id, DateTimeOffset CreatedAt);

    // A model's head is its newest visible card: no visible card of the same model is newer, or as new with a greater id.
    private static IQueryable<CatalogCard> FamilyHeads(IQueryable<CatalogCard> query) =>
        query.Where(product => !query.Any(other => (other.FamilyId ?? other.Id) == (product.FamilyId ?? product.Id)
            && (other.CreatedAt > product.CreatedAt || other.CreatedAt == product.CreatedAt && other.Id.CompareTo(product.Id) > 0)));

    // The page's models in the given order, each model's cards newest first (the in-memory list's order), as list views.
    private async Task<IReadOnlyList<ProductView>> FamilyPageViewsAsync(Guid tenantId, IQueryable<CatalogCard> query, Guid[] keys, CancellationToken cancellationToken)
    {
        var members = await query.Where(product => keys.Contains(product.FamilyId ?? product.Id))
            .Select(product => new { product.Id, Key = product.FamilyId ?? product.Id, product.CreatedAt })
            .ToListAsync(cancellationToken);
        var order = keys.Select((key, index) => (key, index)).ToDictionary(item => item.key, item => item.index);
        var pageProductIds = members.OrderBy(member => order[member.Key]).ThenByDescending(member => member.CreatedAt).ThenByDescending(member => member.Id).Select(member => member.Id).ToArray();
        var fullProducts = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var products = pageProductIds.Where(fullProducts.ContainsKey).Select(productId => fullProducts[productId]).ToList();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && pageProductIds.Contains(x.ProductId)).ToListAsync(cancellationToken);
        return await WithFamilyImagesAsync(tenantId, await _viewBuilder.BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
    }

    // The page of models after the cursor, read in SQL: a model's head is its newest visible card (no visible card of the
    // same model is newer, or as new with a greater id), the models in their heads' order (CreatedAt, Id descending).
    private async Task<PageResult<ProductView>> ListProductFamiliesInSqlAsync(Guid tenantId, IQueryable<CatalogCard> query,
        DateTimeOffset afterCreatedAtAnyOffset, Guid afterId, int limit, string countKey, int? cachedCount, CancellationToken cancellationToken)
    {
        var afterCreatedAt = afterCreatedAtAnyOffset.ToUniversalTime();
        var heads = FamilyHeads(query);
        var totalCount = cachedCount ?? await heads.CountAsync(cancellationToken);
        if (cachedCount is null)
            countCache.Set(countKey, totalCount, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(15), Size = 1 });
        var page = await heads
            .Where(product => afterId == Guid.Empty || product.CreatedAt < afterCreatedAt || product.CreatedAt == afterCreatedAt && product.Id.CompareTo(afterId) < 0)
            .OrderByDescending(product => product.CreatedAt).ThenByDescending(product => product.Id)
            .Select(product => new FamilyHead(product.FamilyId ?? product.Id, product.Id, product.CreatedAt))
            .Take(limit + 1)
            .ToListAsync(cancellationToken);
        var hasMore = page.Count > limit;
        if (hasMore) page.RemoveAt(page.Count - 1);
        var views = await FamilyPageViewsAsync(tenantId, query, [.. page.Select(head => head.Key)], cancellationToken);
        var last = page.LastOrDefault();
        return new(views, hasMore ? cursors.EncodeProduct(last!.CreatedAt, last.Id) : null, hasMore, totalCount);
    }

    // The products list's model row (owner, 12.11.2026: "51 de 1. görsel yeşil ama kahve duruyor?"): a model is one card
    // with one gallery, so its picture is the first picture of the family gallery as the editor shows it
    // (CatalogFamilyMedia.FrontUrl), not the newest colour card's own. The whole visible family is read, also when a
    // filter (search, Düşük Stok) leaves only some of its cards on the page; each card keeps its own PrimaryImageUrl.
    private async Task<IReadOnlyList<ProductView>> WithFamilyImagesAsync(Guid tenantId, IReadOnlyList<ProductView> views, CancellationToken cancellationToken)
    {
        if (views.Count == 0) return views;
        var keyed = views.Where(view => ProductFamilyKeyPolicy.ModelCodeKey(view.ModelCode) is not null).ToList();
        var brandIds = keyed.Select(view => view.BrandId).Distinct().ToList();
        List<FamilyCandidate> candidates = keyed.Count == 0 ? [] : [.. (await (
                from variant in db.ProductVariants.AsNoTracking()
                join product in CatalogQueries.VisibleProducts(db, tenantId) on variant.ProductId equals product.Id
                where variant.TenantId == tenantId && variant.ModelCode != null && brandIds.Contains(product.BrandId)
                select new { variant.ProductId, product.BrandId, variant.ModelCode })
            .Distinct()
            .ToListAsync(cancellationToken)).Select(row => new FamilyCandidate(row.ProductId, row.BrandId, row.ModelCode))];
        // ProductFamilyKeyPolicy.SameFamily (same brand, same non-empty model-code key) by one lookup: each code's key is
        // worked out once instead of once per view and candidate (443 Düşük Stok cards x 3,721 variant rows on live took
        // about 0.3 s of key folding).
        var candidatesByFamily = candidates
            .Select(row => (row.ProductId, row.BrandId, Key: ProductFamilyKeyPolicy.ModelCodeKey(row.ModelCode)))
            .Where(row => row.Key is not null)
            .ToLookup(row => (row.BrandId, row.Key!), row => row.ProductId);
        var familyByView = views.ToDictionary(view => view.Id, view =>
        {
            var ids = ProductFamilyKeyPolicy.ModelCodeKey(view.ModelCode) is not { } key ? [] : candidatesByFamily[(view.BrandId, key)].ToHashSet();
            ids.Add(view.Id);
            return ids;
        });
        var familyIds = familyByView.Values.SelectMany(ids => ids).Distinct().ToArray();
        var cards = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && familyIds.Contains(x.Id))
            .Select(x => new { x.Id, x.CreatedAt }).ToListAsync(cancellationToken);
        var media = await (from item in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                           where item.TenantId == tenantId && familyIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE" && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby item.SortOrder, item.ProductId, item.Id
                           select new { MediaId = item.Id, item.ProductId, item.VariantId, item.SortOrder, item.MediaRole, AssetId = asset.Id, asset.Classification, Url = asset.RelativePath })
            .ToListAsync(cancellationToken);
        var chartAssets = await db.ProductSizeCharts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && familyIds.Contains(x.ProductId) && x.FileAssetId != null)
            .Select(x => new { x.ProductId, AssetId = x.FileAssetId!.Value })
            .ToListAsync(cancellationToken);
        var chartSet = chartAssets.Select(x => (x.ProductId, x.AssetId)).ToHashSet();

        var frontByFamily = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Front(HashSet<Guid> ids)
        {
            var key = string.Join(',', ids.Order());
            if (frontByFamily.TryGetValue(key, out var cached)) return cached;
            var rows = media.Where(item => ids.Contains(item.ProductId)).ToList();
            // The editor's card order: oldest first (GetProductAsync familyCardOrder).
            var cardOrder = cards.Where(card => ids.Contains(card.Id)).OrderBy(card => card.CreatedAt).ThenBy(card => card.Id).Select(card => card.Id).ToList();
            var charts = rows.Where(item => chartSet.Contains((item.ProductId, item.AssetId))).Select(item => CatalogMediaDisplay.Url(item.AssetId, item.Classification, item.Url));
            return frontByFamily[key] = CatalogFamilyMedia.FrontUrl(
                [.. rows.Select(item => new CatalogFamilyMedia.Row(item.MediaId, item.ProductId, item.VariantId, item.SortOrder, CatalogMediaDisplay.Url(item.AssetId, item.Classification, item.Url)))],
                cardOrder,
                customOrder: rows.Any(item => item.MediaRole.StartsWith("ORDERED_", StringComparison.Ordinal)),
                charts);
        }
        return [.. views.Select(view => view with { FamilyImageUrl = Front(familyByView[view.Id]) })];
    }

    private sealed record FamilyCandidate(Guid ProductId, Guid? BrandId, string? ModelCode);
}
