using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// KATALOG-10: the product list pages its models in SQL by the stored model link: a model is COALESCE(products.FamilyId,
// products.Id), its row the newest card (CreatedAt, Id), and only the page's cards, variants and stock are read. The
// in-memory grouping (ProductFamilyKey: brand + the first variant's model-code key, else the card alone) stays the rule:
// the stored link is used only while the tenant's links give exactly that grouping (FamilyIdMatchesModelCodeRuleAsync).
// P6 (PRF-015): a link that is late or ambiguous (KENE01's two brands, a card whose link failed) or a code SQL cannot key
// no longer sends the request down the in-memory path: the cards then carry the rule's model, worked out in the database
// (WithRuleModelsAsync), and the same SQL list runs over them.
public sealed partial class CatalogService
{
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
        var listings = from listing in db.ChannelListingVariants.AsNoTracking()
                       join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                       where listing.TenantId == tenantId && profile.Enabled && connectionIds.Contains(profile.ConnectionId)
                       select new PlatformListingRow { VariantId = listing.VariantId, ConnectionId = profile.ConnectionId, ActualStatus = listing.ActualStatus };
        // A variant the marketplace still reviews or refused is not matched there, by link or listing.
        var held = listings.Where(PolicyExpressions.On<PlatformListingRow, string?>(ImportedApprovalStates.IsHeldListingRule, row => row.ActualStatus));
        var links = db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && connectionIds.Contains(link.ConnectionId))
            .KnownOnMarketplace(db, tenantId)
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
}
