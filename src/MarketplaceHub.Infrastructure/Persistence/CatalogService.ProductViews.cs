using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class CatalogService
{
    // listShape: the products list's slim card (GET /products). It carries what the list screens show (the card's platform
    // marks and sale state, prices, stock, options, the first picture) and leaves out what only the product editor reads
    // through GET /products/{id}: the description, the card attributes and options, the card's picture strip and size
    // chart, each variant's per-marketplace offers (platformStatuses) and every variant picture past the first. A
    // 20-family page was 2.45 MB with them (9 Nov 2026).
    private async Task<IReadOnlyList<ProductView>> BuildProductViewsAsync(Guid tenantId, IReadOnlyList<CatalogCard> products, IReadOnlyList<ProductVariant> storedVariants, CancellationToken cancellationToken, Guid? variantAttributeProductId = null, bool listShape = false)
    {
        if (products.Count == 0) return [];
        // KATALOG-14 D5 step B2a: every view shows the model's desi (EffectiveCatalog), never the variant's copy.
        var variants = await EffectiveCatalog.WithModelDesiAsync(db, tenantId, storedVariants, cancellationToken);
        var productIds = products.Select(x => x.Id).ToArray();
        var variantIds = variants.Select(x => x.Id).ToArray();
        var inventories = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId) && x.LocationCode == "MAIN").ToListAsync(cancellationToken);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId)).OrderByDescending(x => x.Status == "ACTIVE").ThenBy(x => x.Id).ToListAsync(cancellationToken);
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId) && x.Enabled
            && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED"))).ToListAsync(cancellationToken);
        var variantLinks = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && variantIds.Contains(x.VariantId))
            .KnownOnMarketplace(db, tenantId)
            .Select(x => new { x.ConnectionId, x.VariantId, x.HealthStatus, x.SaleState, x.SaleStateReason })
            .ToListAsync(cancellationToken);
        var profileIds = profiles.Select(x => x.Id).ToArray();
        var listingVariants = await db.ChannelListingVariants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && profileIds.Contains(x.ProfileId) && variantIds.Contains(x.VariantId))
            .Select(x => new { x.ProfileId, x.VariantId, x.ActualStatus, x.RejectionCode })
            .ToListAsync(cancellationToken);
        var productAttributes = listShape ? [] : await db.ProductAttributeAssignments.AsNoTracking()
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId) && x.VariantId == null)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        var variantAttributeRows = variantAttributeProductId is Guid attributeProductId
            ? await db.ProductAttributeAssignments.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ProductId == attributeProductId && x.VariantId != null && variantIds.Contains(x.VariantId.Value))
                .OrderBy(x => x.SortOrder)
                .Select(x => new { VariantId = x.VariantId!.Value, Assignment = new ProductAttributeAssignmentView(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder) })
                .ToListAsync(cancellationToken)
            : [];
        var variantAttributesByVariant = variantAttributeRows
            .GroupBy(x => x.VariantId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductAttributeAssignmentView>)group.Select(x => x.Assignment).ToList());
        var productOptions = listShape ? [] : await db.ProductOptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId))
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        var optionIds = productOptions.Select(x => x.Id).ToArray();
        var optionValues = await db.ProductOptionValues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && optionIds.Contains(x.OptionId))
            .OrderBy(x => x.SortOrder)
            .ToListAsync(cancellationToken);
        var variantOptionRows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                                       join option in db.ProductOptions.AsNoTracking() on new { assignment.TenantId, assignment.OptionId } equals new { option.TenantId, OptionId = option.Id }
                                       join value in db.ProductOptionValues.AsNoTracking() on new { assignment.TenantId, assignment.OptionValueId } equals new { value.TenantId, OptionValueId = value.Id }
                                       where assignment.TenantId == tenantId && variantIds.Contains(assignment.VariantId) && productIds.Contains(option.ProductId)
                                       select new { assignment.VariantId, OptionLabel = option.Label, ValueLabel = value.Label }).ToListAsync(cancellationToken);
        var variantOptionsByVariant = variantOptionRows
            .GroupBy(item => item.VariantId)
            .ToDictionary(group => group.Key, group => (IReadOnlyDictionary<string, string>)group
                .GroupBy(item => item.OptionLabel, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(option => option.Key, option => option.Last().ValueLabel, StringComparer.OrdinalIgnoreCase));
        var connections = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (x.Status == "ACTIVE" || x.Status == "VERIFIED") && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm))
            .ToDictionaryAsync(x => x.Id, x => new { x.DisplayName, x.PlatformCode }, cancellationToken);
        var media = await (from item in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                           where item.TenantId == tenantId && productIds.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE" && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby item.SortOrder, item.VariantId, item.Id
                           select new { item.ProductId, item.VariantId, item.MediaRole, item.SortOrder, MediaId = item.Id, asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        // Each card's size chart (one of its active pictures), always its last picture everywhere it is listed.
        var sizeChartAssetByProduct = await db.ProductSizeCharts.AsNoTracking()
            .Where(x => x.TenantId == tenantId && productIds.Contains(x.ProductId) && x.FileAssetId != null)
            .ToDictionaryAsync(x => x.ProductId, x => x.FileAssetId!.Value, cancellationToken);
        var sizeChartUrlByProduct = media
            .Where(item => sizeChartAssetByProduct.TryGetValue(item.ProductId, out var chartAssetId) && item.Id == chartAssetId)
            .GroupBy(item => item.ProductId)
            .ToDictionary(group => group.Key, group => CatalogMediaDisplay.Url(group.First().Id, group.First().Classification, group.First().Url));
        var mediaUrlsByVariant = media.Where(x => x.VariantId is not null)
            .GroupBy(x => x.VariantId!.Value)
            .ToDictionary(group => group.Key, group => SizeCharts.SizeChartPlacement.Last(CatalogImageIdentity.DistinctDisplayUrls(group.Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url))), sizeChartUrlByProduct.GetValueOrDefault(group.First().ProductId)));
        // The card's pictures (mediaUrls) in its strip's order (CatalogFamilyMedia.StripUrls), the same rule the editor,
        // the family strip and the marketplace payloads read.
        var mediaRowsByProduct = media
            .GroupBy(item => item.ProductId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CatalogFamilyMedia.Row>)group
                .Select(item => new CatalogFamilyMedia.Row(item.MediaId, item.ProductId, item.VariantId, item.SortOrder, CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)))
                .ToList());
        var customMediaOrderProductIds = media
            .Where(item => item.MediaRole.StartsWith("ORDERED_", StringComparison.Ordinal))
            .Select(item => item.ProductId)
            .ToHashSet();
        var categoryIds = products.Select(x => x.CategoryId).OfType<Guid>().Distinct().ToArray();
        var categoryPathById = categoryIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await db.Categories.AsNoTracking()
                .Where(x => x.TenantId == tenantId && categoryIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Path, cancellationToken);
        // The card's front picture is the first picture its variants go out with (PublicationVariantMedia, the
        // assignment rule the marketplace payloads use): a gallery holding other colours' pictures (live MZ051BYC Siyah)
        // no longer shows them.
        var mediaByProduct = media.GroupBy(item => item.ProductId).ToDictionary(group => group.Key, group => group.ToList());
        var activeVariantsByProduct = variants.Where(x => x.Status != ProductStatus.Archived)
            .GroupBy(x => x.ProductId)
            .ToDictionary(group => group.Key, group => group.OrderBy(x => x.SortOrder).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToList());
        var publicationColours = await PublicationColours.LoadManyAsync(db, tenantId,
            [.. products.Where(product => mediaByProduct.ContainsKey(product.Id) && activeVariantsByProduct.ContainsKey(product.Id))
                .Select(product => (product, (IReadOnlyCollection<CatalogVariant>)activeVariantsByProduct[product.Id]))], cancellationToken);
        var inventoryByVariant = inventories.GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First());
        var offerByVariant = offers.GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First());
        var offerByVariantConnection = offers.ToDictionary(x => (x.VariantId, x.ConnectionId));
        // Each card's variants, profiles, links and listings and each profile's listings by one lookup, in their read order:
        // the list once scanned every one of them per card, variant and connection (a 443-card Düşük Stok page: tens of
        // millions of comparisons).
        var variantsByProduct = variants.ToLookup(x => x.ProductId);
        var profilesByProduct = profiles.ToLookup(x => x.ProductId);
        var productOfVariant = variants.ToDictionary(x => x.Id, x => x.ProductId);
        var linksByProduct = variantLinks.Where(x => productOfVariant.ContainsKey(x.VariantId)).ToLookup(x => productOfVariant[x.VariantId]);
        var listingsByVariant = listingVariants.ToLookup(x => x.VariantId);
        var listingsByProfile = listingVariants.ToLookup(x => x.ProfileId);
        return products.Select(product =>
        {
            // Product variants are inserted in the marketplace response order.
            // Sorting by SKU made the gallery jump between colours (for example
            // black, green, black) even though Trendyol sent each colour as a
            // contiguous block.
            var productVariants = variantsByProduct[product.Id]
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.CreatedAt)
                .ThenBy(x => x.Id)
                .ToList();
            var productVariantIds = productVariants.Select(x => x.Id).ToHashSet();
            var productProfiles = profilesByProduct[product.Id].ToList();
            // A variant the marketplace still reviews or refused (its listing APPROVAL_PENDING or REJECTED: Trendyol's
            // unapproved list) is not on sale there, though an import linked it: it is not matched, so the card reads
            // "Reddedildi" / "Onay Bekliyor", not "Yayında", and Yayınla can send it again (owner, 14 Nov 2026: MZ056).
            var heldLinks = productVariants.SelectMany(variant => listingsByVariant[variant.Id])
                .Where(x => ImportedApprovalStates.IsHeldListing(x.ActualStatus))
                .Select(x => (x.VariantId, ConnectionId: productProfiles.FirstOrDefault(profile => profile.Id == x.ProfileId)?.ConnectionId))
                .Where(x => x.ConnectionId is not null)
                .Select(x => (x.VariantId, x.ConnectionId!.Value))
                .ToHashSet();
            var productLinks = linksByProduct[product.Id].Where(x => !heldLinks.Contains((x.VariantId, x.ConnectionId))).ToList();
            // The variants the marketplace no longer knows, per connection: neither matched nor live there.
            var productArchived = product.Status == ProductStatus.Archived;
            var missingLinks = productLinks
                .Where(x => ProductListingHealth.CountsAsMissing(x.HealthStatus, productArchived, productProfiles.FirstOrDefault(profile => profile.ConnectionId == x.ConnectionId)?.ActualStatus))
                .Select(x => (x.VariantId, x.ConnectionId))
                .ToHashSet();
            var variantViews = productVariants.Select(variant =>
            {
                inventoryByVariant.TryGetValue(variant.Id, out var inventory); offerByVariant.TryGetValue(variant.Id, out var offer);
                var linkedConnectionIds = productLinks.Where(x => x.VariantId == variant.Id && !missingLinks.Contains((x.VariantId, x.ConnectionId))).Select(x => x.ConnectionId).ToHashSet();
                var listingConnectionIds = listingsByVariant[variant.Id]
                    .Select(x => productProfiles.FirstOrDefault(profile => profile.Id == x.ProfileId)?.ConnectionId)
                    .OfType<Guid>()
                    .Where(connectionId => !missingLinks.Contains((variant.Id, connectionId)))
                    .ToHashSet();
                // Present on a connection: a healthy link, or a LIVE listing (a family send lists colour cards that get
                // no link of their own; live 2026-10-29 MZ053TCD on PTT AVM: 24 LIVE variants, 9 links).
                var liveListingConnectionIds = listingsByVariant[variant.Id]
                    .Where(x => x.ActualStatus == "LIVE")
                    .Select(x => productProfiles.FirstOrDefault(profile => profile.Id == x.ProfileId)?.ConnectionId)
                    .OfType<Guid>()
                    .Where(connectionId => !missingLinks.Contains((variant.Id, connectionId)))
                    .ToHashSet();
                var variantPlatformStatuses = listShape ? null : connections
                    .OrderBy(connection => connection.Value.PlatformCode)
                    .ThenBy(connection => connection.Value.DisplayName)
                    .Select(connection =>
                    {
                        var connectionId = connection.Key;
                        var profile = productProfiles.FirstOrDefault(x => x.ConnectionId == connectionId);
                        var isLinked = linkedConnectionIds.Contains(connectionId) || listingConnectionIds.Contains(connectionId);
                        var isMissing = missingLinks.Contains((variant.Id, connectionId));
                        offerByVariantConnection.TryGetValue((variant.Id, connectionId), out var channelOffer);
                        // The sale state rides on the variant's link; a variant the marketplace no longer knows has none.
                        var saleLink = isMissing ? null : productLinks.FirstOrDefault(x => x.VariantId == variant.Id && x.ConnectionId == connectionId);
                        var listing = profile is null ? null : listingsByVariant[variant.Id].FirstOrDefault(x => x.ProfileId == profile.Id);
                        return new ProductVariantPlatformStatusView(
                            connection.Value.DisplayName,
                            connection.Value.PlatformCode,
                            isLinked,
                            isMissing ? ProductListingHealth.NotFound : profile?.ActualStatus ?? (isLinked ? "LINKED" : "UNLINKED"),
                            connectionId,
                            channelOffer?.Id,
                            channelOffer?.ListPrice,
                            channelOffer?.SalePrice,
                            channelOffer?.Currency,
                            channelOffer?.VatRate,
                            channelOffer?.VatInclusion,
                            channelOffer?.RoundingMode,
                            channelOffer?.SafetyStock,
                            channelOffer?.Version,
                            linkedConnectionIds.Contains(connectionId) || liveListingConnectionIds.Contains(connectionId),
                            isMissing,
                            channelOffer?.Status,
                            channelOffer?.FollowsPanelPrice,
                            saleLink?.SaleState,
                            saleLink?.SaleStateReason,
                            listing?.ActualStatus,
                            VariantRejectionReason(listing?.ActualStatus, listing?.RejectionCode));
                    })
                    .ToList();
                return ListVariantShape(listShape, new ProductVariantView(variant.Id, variant.Sku, variant.Barcode, variant.ModelCode, variant.OptionSignature, variant.Status.ToString().ToUpperInvariant(), variant.Version, variant.Weight, variant.Width, variant.Height, variant.Length, variant.Desi, variant.CostPrice, inventory?.OnHand ?? 0, inventory?.Available ?? 0, inventory?.Version, offer?.Id, offer?.ListPrice, offer?.SalePrice, offer?.Currency, offer?.Status, offer?.PriceVersion, offer?.Version, offer?.VatRate, offer?.VatInclusion, offer?.RoundingMode, offer?.SafetyStock, VariantMediaUrls(mediaUrlsByVariant.GetValueOrDefault(variant.Id), listShape), variantOptionsByVariant.GetValueOrDefault(variant.Id), variantPlatformStatuses, variant.DefaultListPrice, variant.DefaultSalePrice, variantAttributesByVariant.GetValueOrDefault(variant.Id), variant.ProductId));
            }).ToList();
            var productConnectionIds = connections.Keys.ToList();
            var platformStatuses = productConnectionIds
                .Select(connectionId =>
                {
                    var profile = productProfiles.FirstOrDefault(x => x.ConnectionId == connectionId);
                    var linkedVariantIds = productLinks.Where(x => x.ConnectionId == connectionId).Select(x => x.VariantId).ToHashSet();
                    // A listed variant counts only once it is live there: one the marketplace refused (n11 MZ059YNC-03)
                    // or one still queued is not matched, so a 23 of 24 card does not read 24 of 24.
                    if (profile is not null)
                    {
                        foreach (var listing in listingsByProfile[profile.Id].Where(x => x.ActualStatus == "LIVE")) linkedVariantIds.Add(listing.VariantId);
                    }
                    // A variant the marketplace no longer knows is not matched there, even with a LIVE listing behind it.
                    var missingVariantCount = linkedVariantIds.RemoveWhere(variantId => missingLinks.Contains((variantId, connectionId)));
                    // A variant whose listing waits for a person (MANUAL_REVIEW: the marketplace's answer could not be
                    // settled, e.g. Trendyol's approval check found another product id) is not counted live there: the
                    // mark says "İncelemede" (owner, 15 Nov 2026: MZ056 Mürdüm read as matched).
                    var reviewVariantCount = profile is null ? 0 : linkedVariantIds.RemoveWhere(variantId => listingsByProfile[profile.Id].Any(x => x.VariantId == variantId && x.ActualStatus == "MANUAL_REVIEW"));

                    var matchedVariantCount = linkedVariantIds.Count;
                    var status = ProductListingHealth.Status(profile?.ActualStatus, matchedVariantCount, missingVariantCount, productVariantIds.Count);
                    var connection = connections[connectionId];
                    // The sale state of the matched variants, from their links (a variant matched only through a LIVE
                    // listing has no link and stays unknown).
                    var saleLinks = productLinks.Where(x => x.ConnectionId == connectionId && linkedVariantIds.Contains(x.VariantId)).ToList();
                    var updating = ProductListingHealth.IsUpdateInFlight(profile?.ActualStatus);
                    var rejectedVariantCount = profile is null ? 0 : listingsByProfile[profile.Id].Where(x => productVariantIds.Contains(x.VariantId) && x.ActualStatus == ImportedApprovalStates.Rejected).Select(x => x.VariantId).Distinct().Count();
                    return new ProductPlatformStatusView(connection.DisplayName, status, matchedVariantCount, productVariantIds.Count, IsPlatformUpdateInProgress(profile?.ActualStatus), connection.PlatformCode, missingVariantCount,
                        saleLinks.Count(x => x.SaleState == ListingSaleState.OnSale),
                        saleLinks.Count(x => x.SaleState == ListingSaleState.OffSale),
                        saleLinks.Count(x => x.SaleState == ListingSaleState.OffSale && x.SaleStateReason == ListingSaleState.StockZero),
                        ListingSaleState.ClosedBeyondStockReasonCounts(saleLinks.Select(x => (x.SaleState, x.SaleStateReason))),
                        PlatformRejectionReason(status, profile?.LastRejectionCode),
                        // The variants the marketplace refused or still reviews there (their listing's state), for the
                        // list mark's breakdown; they are in neither the matched nor the missing count. A refused variant of
                        // a card whose update is on its way was sent again: "Onaya Gönderildi", not "Reddedildi", until
                        // the marketplace answers (ProductListingHealth.UpdateInFlightStatuses).
                        updating ? 0 : rejectedVariantCount,
                        profile is null ? 0 : listingsByProfile[profile.Id].Where(x => productVariantIds.Contains(x.VariantId) && x.ActualStatus == ImportedApprovalStates.Pending).Select(x => x.VariantId).Distinct().Count())
                    {
                        ResubmittedVariantCount = updating ? rejectedVariantCount : 0,
                        UpdatingVariantCount = updating ? matchedVariantCount : 0,
                        ReviewVariantCount = reviewVariantCount
                    };
                })
                .OrderBy(x => x.Platform, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var activePlatforms = platformStatuses.Select(x => x.Platform).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
            // The card's front picture is never its size chart while it has another picture.
            var chartAssetId = sizeChartAssetByProduct.TryGetValue(product.Id, out var chartAsset) ? chartAsset : (Guid?)null;
            var published = publicationColours.TryGetValue(product.Id, out var colours)
                ? PublicationVariantMedia.ForCard(mediaByProduct[product.Id], activeVariantsByProduct[product.Id].Select(variant => variant.Id), x => x.VariantId, x => x.Id, chartAssetId, colours).FirstOrDefault(x => x.Id != chartAssetId)
                : null;
            var productMedia = mediaByProduct.GetValueOrDefault(product.Id) ?? [];
            var image = (published is null ? null : CatalogMediaDisplay.Url(published.Id, published.Classification, published.Url))
                ?? productMedia.Where(x => x.VariantId == null && x.Id != chartAssetId).Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)).FirstOrDefault()
                ?? productMedia.Where(x => x.Id != chartAssetId).Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)).FirstOrDefault()
                ?? productMedia.Select(item => CatalogMediaDisplay.Url(item.Id, item.Classification, item.Url)).FirstOrDefault();
            var sizeChartUrl = sizeChartUrlByProduct.GetValueOrDefault(product.Id);
            var prices = variantViews.Select(variant => CatalogPricePolicy.EffectiveSalePrice(variant.SalePrice, variant.DefaultSalePrice, product.DefaultSalePrice));
            var currency = variantViews.Select(x => x.Currency).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "TRY";
            var modelCode = variantViews.Select(x => x.ModelCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            var attributes = productAttributes.Where(x => x.ProductId == product.Id && x.VariantId is null)
                .Select(x => new ProductAttributeAssignmentView(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder))
                .ToList();
            var options = productOptions.Where(x => x.ProductId == product.Id)
                .Select(option => new ProductOptionView(option.Id, option.Label, optionValues.Where(value => value.OptionId == option.Id).Select(value => new ProductOptionValueView(value.Id, value.Label)).ToList()))
                .ToList();
            var hasCustomMediaOrder = customMediaOrderProductIds.Contains(product.Id);
            if (listShape)
                return new ProductView(product.Id, product.Title, string.Empty, product.BrandId, product.CategoryId, product.Status.ToString().ToUpperInvariant(), product.UpdatedAt, product.Version, variantViews, image, variantViews.Sum(x => x.OnHand), CatalogPricePolicy.MinimumPositivePrice(prices), currency, modelCode, activePlatforms, null, null, null, null, platformStatuses, product.CategoryId is Guid listCategoryId ? categoryPathById.GetValueOrDefault(listCategoryId) : null, null, hasCustomMediaOrder, product.DefaultListPrice, product.DefaultSalePrice, product.WarrantyMonths, product.TrendyolWebColorValueId, product.VatRate, product.VatInclusion, product.DeliveryDays) { FamilyKey = ProductFamilyKeyPolicy.FamilyKey(product.Id, product.BrandId, modelCode) };
            return new ProductView(product.Id, product.Title, product.Description, product.BrandId, product.CategoryId, product.Status.ToString().ToUpperInvariant(), product.UpdatedAt, product.Version, variantViews, image, variantViews.Sum(x => x.OnHand), CatalogPricePolicy.MinimumPositivePrice(prices), currency, modelCode, activePlatforms, attributes, options, SizeCharts.SizeChartPlacement.Last(CatalogFamilyMedia.StripUrls(mediaRowsByProduct.GetValueOrDefault(product.Id) ?? [], hasCustomMediaOrder, variantViews.Select(variant => variant.Id).ToList()), sizeChartUrl), null, platformStatuses, product.CategoryId is Guid categoryId ? categoryPathById.GetValueOrDefault(categoryId) : null, null, hasCustomMediaOrder, product.DefaultListPrice, product.DefaultSalePrice, product.WarrantyMonths, product.TrendyolWebColorValueId, product.VatRate, product.VatInclusion, product.DeliveryDays) { SizeChartUrl = sizeChartUrl };
        }).ToList();
    }

    // The list's variant keeps what the list and the quick edit window's first copy show (code, options, stock, prices,
    // version); the dimensions, cost and the first offer's VAT, rounding, safety stock, ids and versions are read with
    // the product by id (the quick edit window refuses a price save until then: panelPriceTarget, quickPriceTarget).
    private static ProductVariantView ListVariantShape(bool listShape, ProductVariantView view) => !listShape ? view : view with
    {
        Weight = null,
        Width = null,
        Height = null,
        Length = null,
        Desi = null,
        CostPrice = null,
        InventoryVersion = null,
        OfferId = null,
        OfferStatus = null,
        PriceVersion = null,
        OfferVersion = null,
        VatRate = null,
        VatInclusion = null,
        RoundingMode = null,
        SafetyStock = null
    };

    // The list keeps a variant's first picture only (the low-stock window's fallback when the card has none).
    private static IReadOnlyList<string>? VariantMediaUrls(IReadOnlyList<string>? urls, bool listShape) => listShape && urls is { Count: > 1 } ? [urls[0]] : urls;

    private static decimal? PositiveOrNull(decimal? value) => value is > 0 ? value : null;

    private const string VatRateRequired = "KDV oranı zorunludur.";

    private const string VatInclusionRequired = "KDV dahil bilgisi zorunludur.";

    // The product card's VAT: a rate 0-100 and, when given, INCLUDED or EXCLUDED.
    private static (string Field, string Message)? ValidateProductVat(decimal? vatRate, string? vatInclusion)
    {
        if (vatRate is < 0 or > 100) return ("vatRate", "KDV oranı 0 ile 100 arasında olmalıdır.");
        if (!string.IsNullOrWhiteSpace(vatInclusion) && vatInclusion.Trim().ToUpperInvariant() is not ("INCLUDED" or "EXCLUDED")) return ("vatInclusion", "KDV dahil bilgisi INCLUDED veya EXCLUDED olmalıdır.");
        return null;
    }

    private static string NormalizeVatInclusion(string? vatInclusion) => vatInclusion?.Trim().ToUpperInvariant() == "EXCLUDED" ? "EXCLUDED" : "INCLUDED";

    // O15: whether an editor row carries a change to the stored variant's sale data (codes, model
    // code, prices, options, variant attributes). The row order alone is not a marketplace change.
    private static bool VariantDataChanged(ProductVariant variant, decimal? storedDesi, UpdateVariantCommand update, IEnumerable<ProductAttributeAssignment> storedAttributes)
    {
        if (!string.Equals(variant.Sku, update.Sku.Trim(), StringComparison.Ordinal)) return true;
        if (!string.Equals(variant.Barcode, CatalogText.NullTrim(update.Barcode), StringComparison.Ordinal)) return true;
        if (!string.Equals(variant.ModelCode, CatalogText.NullTrim(update.ModelCode), StringComparison.Ordinal)) return true;
        // An unsent cost (null) leaves the stored one as it is; the editor sends only a cost the user changed.
        if (update.CostPrice is decimal cost && variant.CostPrice != PositiveOrNull(cost)) return true;
        if (update.Desi is decimal desi && storedDesi != desi) return true;
        if (update.DefaultListPrice is decimal listPrice && variant.DefaultListPrice != listPrice) return true;
        if (update.DefaultSalePrice is decimal salePrice && variant.DefaultSalePrice != salePrice) return true;
        if (update.Options is not null)
        {
            var stored = VariantOptionSignature.ParseKeyed(variant.OptionSignature);
            var proposed = VariantOptionSignature.ParseKeyed(CatalogText.Signature(update.Options));
            if (stored.Count != proposed.Count || stored.Any(pair => !proposed.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))) return true;
        }
        if (update.Attributes is not null)
        {
            static string AttributeKey(Guid attributeId, Guid? valueId, string? text, decimal? number, bool? boolean) =>
                $"{attributeId:N}|{valueId:N}|{(string.IsNullOrWhiteSpace(text) ? "" : text.Trim())}|{number?.ToString("G29", System.Globalization.CultureInfo.InvariantCulture)}|{boolean}";
            var stored = storedAttributes.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal).ToList();
            var proposed = update.Attributes.Select(x => AttributeKey(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue)).Order(StringComparer.Ordinal).ToList();
            if (!stored.SequenceEqual(proposed, StringComparer.Ordinal)) return true;
        }
        return false;
    }
}
