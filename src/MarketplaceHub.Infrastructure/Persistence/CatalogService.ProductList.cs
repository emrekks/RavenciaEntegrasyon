using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService
{
    public Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort, CancellationToken cancellationToken) =>
        ListProductsAsync(tenantId, limit, after, status, search, platform, stock, sort, sqlPaging: true, cancellationToken);

    // sqlPaging false: the in-memory grouping, never a request's path since P6: the reference the database list is tested
    // against (KATALOG-10).
    internal async Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort, bool sqlPaging, CancellationToken cancellationToken)
    {
        var hasPlatformStatusFilter = TryProductPlatformFilter(platform?.Trim() ?? string.Empty, out var platformFilterCode, out var platformFilterState);
        var query = VisibleProducts(tenantId);
        ApplyProductFilters(ref query, tenantId, status, platform);
        // P6 (PRF-015): while the stored model links do not give the model-code rule's grouping, the cards carry the rule's
        // model instead of their link (WithRuleModelsAsync), so the database list below groups them as the rule does.
        if (sqlPaging && !await FamilyIdMatchesModelCodeRuleCachedAsync(tenantId, cancellationToken))
            query = await WithRuleModelsAsync(tenantId, query, cancellationToken);
        // The search keeps whole models: a card matched by one variant's stock code or barcode, one colour's code or its
        // title brings every card of its model the other filters keep, so the card shows all its colours and sizes and the
        // count counts models, not matches.
        var searchText = search?.Trim();
        var searchMatches = string.IsNullOrEmpty(searchText) ? null : ProductSearchMatches(query, tenantId, searchText);
        var countKey = $"catalog:product-family-count:v3:{tenantId:N}:{status?.Trim()}:{search?.Trim()}:{platform?.Trim()}:{stock?.Trim()}";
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
        var views = await WithFamilyImagesAsync(tenantId, await BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
        var lastFamily = pageFamilies.LastOrDefault();
        var hasMore = lastFamily is not null && families.Any(x => x.Primary.CreatedAt < lastFamily.Primary.CreatedAt || x.Primary.CreatedAt == lastFamily.Primary.CreatedAt && x.Primary.Id.CompareTo(lastFamily.Primary.Id) < 0);
        return new(views, hasMore ? cursors.EncodeProduct(lastFamily!.Primary.CreatedAt, lastFamily.Primary.Id) : null, hasMore, totalCount);
    }

    // Price and stock sorting run over every card of the filtered catalog, by the values the card shows: the lowest
    // effective sale price of its variants (BuildProductViewsAsync: channel offer, else variant, else product default)
    // and the total MAIN stock. The cursor carries the last card's value, so page 2 continues where page 1 ended.
    private async Task<PageResult<ProductView>> ListSortedProductFamiliesAsync(Guid tenantId, IQueryable<CatalogCard> query, IReadOnlyList<ProductFamily> families, IReadOnlyDictionary<Guid, List<ProductVariant>> variantsByProduct, IReadOnlyDictionary<Guid, decimal> inventoryByVariant, ProductCatalogSort catalogSort, ProductCatalogSortKey? afterSortKey, int limit, int totalCount, CancellationToken cancellationToken)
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
                return CatalogPricePolicy.MinimumPositivePrice(familyVariants.Select(item => CatalogPricePolicy.EffectiveSalePrice(offerPriceByVariant.TryGetValue(item.variant.Id, out var salePrice) ? salePrice : null, item.variant.DefaultSalePrice, item.product.DefaultSalePrice)));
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
        var views = await WithFamilyImagesAsync(tenantId, await BuildProductViewsAsync(tenantId, products, variants, cancellationToken, listShape: true), cancellationToken);
        var hasMore = pageItems.Count > 0 && catalogSort.Compare(ordered[^1].Key, pageItems[^1].Key) > 0;
        return new(views, hasMore ? cursors.EncodeProductSort(catalogSort.Value, pageItems[^1].Key) : null, hasMore, totalCount);
    }

    private sealed record ProductFamily(string Key, CatalogCard Primary, IReadOnlyList<CatalogCard> Products);

    private IQueryable<ProductVariant> VariantShapes(Guid tenantId) => db.ProductVariants.AsNoTracking()
        .Where(x => x.TenantId == tenantId)
        // KATALOG-1: in the card's row order, so the list reads a card's model code from the same row the model link does.
        .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
        .Select(x => new ProductVariant { Id = x.Id, TenantId = x.TenantId, ProductId = x.ProductId, Sku = "", SkuNormalized = "", ModelCode = x.ModelCode, OptionSignature = x.OptionSignature, Status = x.Status, DefaultSalePrice = x.DefaultSalePrice });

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
        var cards = VisibleProducts(tenantId).Select(product => new
        {
            product.Id,
            product.Status,
            Model = product.FamilyId ?? product.Id,
            Total = main.Where(item => variants.Any(variant => variant.Id == item.VariantId && variant.ProductId == product.Id)).Sum(item => (decimal?)item.OnHand) ?? 0m
        });
        // One narrow row per card (its id, status, model and summed stock); the variants stay in the database.
        var totals = await cards.ToListAsync(cancellationToken);
        var countedCards = totals.Where(card => !ProductDraftPolicy.IsDraft(card.Status)).ToList();
        // Düşük Stok is decided per model (as the LOW filter): the cards of the models that still have stock.
        var stockedModels = countedCards.Where(card => card.Total > 0m).Select(card => card.Model).ToHashSet();
        var candidates = countedCards.Where(card => stockedModels.Contains(card.Model)).Select(card => card.Id).ToArray();
        var rows = await variants.Where(variant => candidates.Contains(variant.ProductId))
            .Select(variant => new { variant.Id, variant.ProductId, variant.OptionSignature, Stock = main.Where(item => item.VariantId == variant.Id).Sum(item => (decimal?)item.OnHand) })
            .ToListAsync(cancellationToken);
        var stockByVariant = rows.Where(row => row.Stock is not null).ToDictionary(row => row.Id, row => row.Stock!.Value);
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
        var products = await VisibleProducts(tenantId)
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

    public async Task<ServiceResult<BulkProductStatusResult>> BulkSetStatusAsync(Guid tenantId, BulkProductStatusCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null)
    {
        var ids = command.ProductIds.Distinct().ToArray();
        if (ids.Length is 0 or > 500) return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_LIMIT", "Toplu işlemde 1-500 ürün seçilebilir.", 422);
        if (!Enum.TryParse<ProductStatus>(command.Status, true, out var status) || status == ProductStatus.Draft)
            return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_STATUS_INVALID", "Toplu işlem yalnız ACTIVE veya ARCHIVED durumuna izin verir.", 422);

        var products = await db.Products.Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        if (products.Count != ids.Length) return ServiceResult<BulkProductStatusResult>.Fail("BULK_PRODUCT_NOT_FOUND", "Seçilen ürünlerden biri bulunamadı veya bu çalışma alanına ait değil.", 404);
        // A draft goes on sale only from its editor, with every rule met (ProductDraftPolicy): the bulk change leaves it as it is.
        products.RemoveAll(product => ProductDraftPolicy.IsDraft(product.Status));
        // A closed card goes on sale only with every required field (ProductRequiredFields). Owner, 13 Nov 2026: "Eksik
        // olanı atlasın, bildirsin": the complete cards are opened, each incomplete one is skipped and returned with what
        // it misses (the panel notifies it).
        List<RequiredFieldsSkippedProduct> skipped = [];
        if (status == ProductStatus.Active
            && await IncompleteCardsAsync(tenantId, [.. products.Where(product => product.Status != ProductStatus.Active).Select(product => product.Id)], cancellationToken) is { Count: > 0 } incomplete)
        {
            skipped = [.. incomplete.Select(SkippedFor)];
            var skippedIds = incomplete.Select(item => item.Product.Id).ToHashSet();
            products.RemoveAll(product => skippedIds.Contains(product.Id));
        }
        var correlation = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId;
        await ApplyBulkStatusAsync(tenantId, products, status, actorUserId, correlation, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<BulkProductStatusResult>.Ok(new(products.Count, skipped));
    }

    private static RequiredFieldsSkippedProduct SkippedFor(IncompleteCard card) =>
        new(card.Product.Id, card.Product.Title.Trim(), card.ModelCode, [.. card.Gaps.Select(gap => gap.Label)]);

    private sealed record IncompleteCard(CatalogCard Product, IReadOnlyList<ProductRequiredFields.Gap> Gaps, string? ModelCode);

    // The stored cards that miss a required field (ProductRequiredFields), with what they miss and their model code (the
    // first variant's), in the given order.
    private async Task<List<IncompleteCard>> IncompleteCardsAsync(Guid tenantId, IReadOnlyList<Guid> productIds, CancellationToken cancellationToken)
    {
        if (productIds.Count == 0) return [];
        var ids = productIds.Distinct().ToArray();
        // The desi as every reader sees it (its model's, EffectiveCatalog.Variants).
        var rows = (await EffectiveCatalog.Variants(db).Where(x => x.TenantId == tenantId && ids.Contains(x.ProductId))
                .OrderBy(x => x.SortOrder).ThenBy(x => x.Id)
                .Select(x => new { x.ProductId, Row = new ProductRequiredFields.Row(x.Sku, x.Barcode, x.ModelCode, x.Desi, x.DefaultListPrice, x.DefaultSalePrice) }).ToListAsync(cancellationToken))
            .GroupBy(x => x.ProductId).ToDictionary(group => group.Key, group => group.Select(x => x.Row).ToList());
        var result = new List<IncompleteCard>();
        // The cards' shared values as every reader sees them (EffectiveCatalog); the caller keeps the tracked cards.
        var effective = await EffectiveCatalog.Products(db).Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        foreach (var productId in productIds)
        {
            if (effective.GetValueOrDefault(productId) is not { } product) continue;
            var productRows = rows.GetValueOrDefault(product.Id) ?? [];
            var gaps = ProductRequiredFields.Missing(new ProductRequiredFields.Card(product.Title, product.BrandId, product.CategoryId, WarrantyGiven: product.WarrantyMonths is not null, DeliveryDaysGiven: product.DeliveryDays is not null,
                product.DefaultListPrice, product.DefaultSalePrice, productRows, VatGiven: product.VatRate is not null && !string.IsNullOrWhiteSpace(product.VatInclusion)));
            if (gaps.Count > 0) result.Add(new(product, gaps, productRows.Select(row => row.ModelCode?.Trim()).FirstOrDefault(code => !string.IsNullOrEmpty(code))));
        }
        return result;
    }

    // D4 (K8): the bulk change moves the same rows as the editor's status change: the product, its sale rows and its
    // marketplace links (a local edit). Archive and activate are both status flips only, so an archived product comes
    // back with its variants and images on activation. Drafts are left out by the caller. Nothing is saved here.
    private async Task ApplyBulkStatusAsync(Guid tenantId, IReadOnlyList<Product> products, ProductStatus status, Guid? actorUserId, string correlation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var changedProductIds = products.Where(product => product.Status != status).Select(product => product.Id).ToArray();
        var variants = changedProductIds.Length == 0
            ? []
            : await db.ProductVariants.Where(x => x.TenantId == tenantId && changedProductIds.Contains(x.ProductId) && x.Status != status).ToListAsync(cancellationToken);
        foreach (var product in products)
        {
            if (ProductChangeLog.Status(tenantId, product.Id, null, product.Status, status, ProductChangeSources.BulkEdit, actorUserId, null, correlation, now) is { } change)
                db.ProductChangeEntries.Add(change);
            product.Status = status;
            product.ArchivedAt = status == ProductStatus.Archived ? product.ArchivedAt ?? now : null;
            product.UpdatedAt = now;
            product.BumpVersion();
        }
        foreach (var variant in variants) { variant.Status = status; variant.UpdatedAt = now; variant.BumpVersion(); }
        await CatalogLocalEdits.MarkLinksDirtyAsync(db, tenantId, changedProductIds, CatalogLocalEdits.ProductField, cancellationToken);
    }

    private IQueryable<CatalogCard> VisibleProducts(Guid tenantId) => EffectiveCatalog.Products(db).Where(product =>
        product.TenantId == tenantId
        && (!db.MarketplaceProductLinks.Any(link => link.TenantId == tenantId && link.ProductId == product.Id)
            || db.MarketplaceProductLinks.Any(link => link.TenantId == tenantId && link.ProductId == product.Id
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == link.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))));

    // The search is not applied here: it picks models, not cards (ProductSearchMatches, ListProductsAsync).
    private void ApplyProductFilters(ref IQueryable<CatalogCard> query, Guid tenantId, string? status, string? platform)
    {
        if (!string.IsNullOrWhiteSpace(status) && TryProductStatus(status, out var parsed))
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
        var pattern = $"%{EscapeLike(search)}%";
        var folded = TurkishSearchText.LikePattern(search);
        return query.Where(product =>
            EF.Functions.ILike(TurkishSearchText.Folded(product.Title)!, folded, LikeEscape) ||
            db.ProductVariants.Any(variant => variant.TenantId == tenantId && variant.ProductId == product.Id &&
                (EF.Functions.ILike(variant.Sku, pattern, LikeEscape) ||
                 (variant.Barcode != null && EF.Functions.ILike(variant.Barcode, pattern, LikeEscape)) ||
                 (variant.ModelCode != null && EF.Functions.ILike(variant.ModelCode, pattern, LikeEscape)))));
    }

    // The catalog's variants matched on a marketplace (a variant link or a listing on one of its active connections) and
    // those the marketplace no longer knows (a NOT_FOUND or REJECTED link, as the product views count them). A missing
    // variant is matched only through another connection of the same marketplace where it still holds. OffSale: matched
    // variants whose link says the marketplace closed them to sale for a reason other than a stock of 0.
    private async Task<(HashSet<Guid> Matched, HashSet<Guid> Missing, HashSet<Guid> OffSale)> PlatformVariantStatesAsync(Guid tenantId, string platformCode, IReadOnlyList<CatalogCard> products, IReadOnlyList<ProductVariant> variants, CancellationToken cancellationToken)
    {
        if (variants.Count == 0) return ([], [], []);
        var variantIds = variants.Select(variant => variant.Id).ToArray();
        var connectionIds = db.PlatformConnections
            .Where(connection => connection.TenantId == tenantId && connection.PlatformCode == platformCode && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))
            .Select(connection => connection.Id);
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && connectionIds.Contains(link.ConnectionId) && variantIds.Contains(link.VariantId))
            .KnownOnMarketplace(db, tenantId)
            .Select(link => new { link.VariantId, link.ConnectionId, link.HealthStatus, link.SaleState, link.SaleStateReason })
            .ToListAsync(cancellationToken);
        var listings = await (from listing in db.ChannelListingVariants.AsNoTracking()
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
}
