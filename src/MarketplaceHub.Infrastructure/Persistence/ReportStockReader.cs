using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The stock report (Stok raporu), moved out of ReportsService unchanged on 21 Dec 2026: a read-only class the service builds
// over the scope's DbContext (no DI change). The units kept per variant come from the sales report's own reading
// (ReportsService.KeptUnitsAsync), so both reports count the same orders and returns.
internal sealed class ReportStockReader(AppDbContext db, TimeProvider timeProvider, ReportsService owner)
{
    // Stok raporu: the catalogue's variants with their MAIN stock and offers, and the units kept per variant in the period
    // and in the last ReportStock.DeadDays days, worked out as the sales report works them out (same orders, same returns).
    public async Task<ServiceResult<ReportInventoryView>> StockAsync(Guid tenantId, ReportStockQuery query, CancellationToken cancellationToken)
    {
        var timezoneId = await db.Tenants.AsNoTracking().Where(x => x.Id == tenantId).Select(x => x.Timezone).SingleOrDefaultAsync(cancellationToken);
        var timezone = DashboardReadService.ResolveTimezone(timezoneId);
        var now = timeProvider.GetUtcNow();
        var resolved = DashboardPerformancePeriod.Resolve(query.From, query.To, now, timezone);
        if (!resolved.Succeeded) return ServiceResult<ReportInventoryView>.Fail(resolved.Error!.Code, resolved.Error.Message, resolved.Error.Status);
        var period = resolved.Value!;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, timezone).Date);
        var recent = DashboardPerformancePeriod.Resolve(today.AddDays(1 - ReportStock.DeadDays), today, now, timezone).Value!;

        var excluded = DashboardRevenuePolicy.ExcludedConnectionStatuses;
        var channels = (await db.PlatformConnections.AsNoTracking()
                .Where(x => x.TenantId == tenantId && !excluded.Contains(x.Status))
                .OrderBy(x => x.PlatformCode).ThenBy(x => x.DisplayName)
                .Select(x => new { x.Id, x.PlatformCode, x.DisplayName, x.Environment })
                .ToListAsync(cancellationToken))
            .Select(x => new ReportChannelView(x.Id, x.PlatformCode.Trim().ToUpperInvariant(), x.DisplayName, ReportBuckets.IsTestEnvironment(x.Environment)))
            .ToList();
        var platformFilter = query.PlatformCodes?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var filtered = platformFilter is { Count: > 0 };
        var allowed = channels
            .Where(x => query.IncludeTest || !x.IsTest)
            .Where(x => !filtered || platformFilter!.Contains(x.PlatformCode))
            .ToDictionary(x => x.Id);
        var allowedIds = allowed.Keys.ToArray();

        // The products the product list shows (VisibleProducts there): not only linked to removed stores. A draft is not
        // counted in the stock figures (ProductDraftPolicy).
        var products = CatalogQueries.VisibleProducts(db, tenantId).Where(product => product.Status != ProductStatus.Draft);
        var variantRows = await (from variant in db.ProductVariants.AsNoTracking()
                                 join product in products on new { variant.TenantId, Id = variant.ProductId } equals new { product.TenantId, product.Id }
                                 join category in db.Categories.AsNoTracking() on new { product.TenantId, Id = product.CategoryId } equals new { category.TenantId, Id = (Guid?)category.Id } into categories
                                 from category in categories.DefaultIfEmpty()
                                 where variant.TenantId == tenantId
                                 select new
                                 {
                                     variant.Id,
                                     variant.ProductId,
                                     product.FamilyId,
                                     product.Title,
                                     variant.ModelCode,
                                     Category = category == null ? null : category.Name,
                                     variant.OptionSignature,
                                     variant.Status,
                                     variant.CostPrice,
                                     PanelPrice = variant.DefaultSalePrice ?? product.DefaultSalePrice,
                                     product.VatRate,
                                     product.VatInclusion,
                                     variant.CreatedAt,
                                     OnHand = db.InventoryItems.Where(item => item.TenantId == tenantId && item.VariantId == variant.Id && item.LocationCode == "MAIN").Sum(item => (decimal?)item.OnHand) ?? 0m,
                                     Available = db.InventoryItems.Where(item => item.TenantId == tenantId && item.VariantId == variant.Id && item.LocationCode == "MAIN").Sum(item => (decimal?)item.Available) ?? 0m
                                 }).ToListAsync(cancellationToken);
        var optionRows = await (from assignment in db.VariantOptionValues.AsNoTracking()
                                join option in db.ProductOptions.AsNoTracking() on new { assignment.TenantId, assignment.OptionId } equals new { option.TenantId, OptionId = option.Id }
                                join value in db.ProductOptionValues.AsNoTracking() on new { assignment.TenantId, assignment.OptionValueId } equals new { value.TenantId, OptionValueId = value.Id }
                                where assignment.TenantId == tenantId && (option.NormalizedKey == "RENK" || option.NormalizedKey == "BEDEN")
                                select new { assignment.VariantId, option.NormalizedKey, value.Label }).ToListAsync(cancellationToken);
        var colors = optionRows.Where(x => x.NormalizedKey == "RENK").GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First().Label);
        var sizes = optionRows.Where(x => x.NormalizedKey == "BEDEN").GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First().Label);
        // The panel price as the product editor shows it (CatalogPricePolicy): the variant's own, else its card's, else —
        // for a card imported from a marketplace that never had one — the variant's first offer, active ones first.
        var firstOfferPrice = (await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId)
                .OrderByDescending(x => x.Status == "ACTIVE").ThenBy(x => x.Id)
                .Select(x => new { x.VariantId, x.SalePrice, x.VatInclusion })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.VariantId).ToDictionary(x => x.Key, x => x.First());
        // The report compares with a cost that holds its VAT: a price kept without it is read as the customer pays it; unknown without a rate.
        static decimal? Paid(decimal? price, decimal? vatRate, string? vatInclusion) =>
            price is not { } known || !ChannelOfferPricePolicy.IsVatExcluded(vatInclusion) ? price
            : vatRate is null ? null : ChannelOfferPricePolicy.Outbound(known, vatRate, vatInclusion, null);
        var variants = variantRows.Select(x => new ReportStockVariantRow(x.Id, x.ProductId, x.Title, x.ModelCode, x.Category, colors.GetValueOrDefault(x.Id), sizes.GetValueOrDefault(x.Id),
            x.OptionSignature, x.Status == ProductStatus.Active, x.CostPrice, x.VatRate, x.OnHand, x.Available, x.CreatedAt,
            x.PanelPrice is not null ? Paid(x.PanelPrice, x.VatRate, x.VatInclusion)
                : firstOfferPrice.GetValueOrDefault(x.Id) is { } first ? Paid(first.SalePrice, x.VatRate, first.VatInclusion) : null, x.FamilyId)).ToList();
        // An offer that follows the panel price keeps it as the model does (PriceInventoryComposer.PricedInForce).
        var models = variantRows.ToDictionary(x => x.Id, x => (x.VatRate, Panel: x.PanelPrice is > 0 ? x.VatInclusion : null));
        var offers = (await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && allowedIds.Contains(x.ConnectionId))
                .Select(x => new { x.VariantId, x.ConnectionId, x.SalePrice, x.VatInclusion, x.FollowsPanelPrice, x.Currency, x.Status })
                .ToListAsync(cancellationToken))
            .Select(x =>
            {
                var model = models.GetValueOrDefault(x.VariantId);
                var form = (x.FollowsPanelPrice != false ? model.Panel : null) ?? x.VatInclusion;
                return new ReportStockOfferRow(x.VariantId, x.ConnectionId, Paid(x.SalePrice, model.VatRate, form) ?? 0m, x.Currency, x.Status);
            }).ToList();

        var periodSold = await owner.KeptUnitsAsync(tenantId, allowed, new ReportPeriod(period.From, period.To, period.CurrentStart, period.CurrentEnd), timezone, cancellationToken);
        var recentSold = await owner.KeptUnitsAsync(tenantId, allowed, new ReportPeriod(recent.From, recent.To, recent.CurrentStart, recent.CurrentEnd), timezone, cancellationToken);
        var report = ReportStock.Build(variants, offers, allowed, filtered, periodSold, recentSold, period.From, period.To, today, query.DeadByUnits);

        var imageProducts = report.TopCapital.Concat(report.Dead).Select(x => x.ProductId).Distinct().ToArray();
        var media = await (from item in db.ProductMedia.AsNoTracking()
                           join asset in db.FileAssets.AsNoTracking() on new { item.TenantId, item.FileAssetId } equals new { asset.TenantId, FileAssetId = asset.Id }
                           where item.TenantId == tenantId && imageProducts.Contains(item.ProductId) && item.Status == "ACTIVE" && asset.Status == "ACTIVE"
                               && (asset.Classification == "PRODUCT_MEDIA_URL" || asset.Classification == "PRODUCT_MEDIA")
                           orderby item.SortOrder, item.Id
                           select new { item.ProductId, item.VariantId, asset.Id, asset.Classification, Url = asset.RelativePath }).ToListAsync(cancellationToken);
        ReportStockItemView Pictured(ReportStockItemView item)
        {
            var picked = (item.VariantId is { } variantId ? media.FirstOrDefault(x => x.VariantId == variantId) : null)
                ?? media.FirstOrDefault(x => x.ProductId == item.ProductId && x.VariantId == null) ?? media.FirstOrDefault(x => x.ProductId == item.ProductId);
            return picked is null ? item : item with { ImageUrl = CatalogMediaDisplay.Url(picked.Id, picked.Classification, picked.Url) };
        }
        return ServiceResult<ReportInventoryView>.Ok(report with
        {
            GeneratedAt = now,
            TopCapital = report.TopCapital.Select(Pictured).ToList(),
            Dead = report.Dead.Select(Pictured).ToList(),
            Channels = channels
        });
    }
}
