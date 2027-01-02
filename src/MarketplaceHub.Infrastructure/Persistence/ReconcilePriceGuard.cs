using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The price guard of the Stok ve Fiyat Kontrolü's own sends (scheduled runs, and a difference run started by hand). Owner, 2 Jan 2027:
// a bulk price change is sent by the check itself however many offers it touches; only an absurd difference warns. So each variant is
// judged alone (FullStockReconcilePolicy.AbsurdPrice): one whose price is far off what the marketplace asks has its price held, its
// stock and every other price go, and one notice names the products with both prices. Before, more than 50 changed prices or a single
// one above 30 % held every price of the run. PTT AVM takes no stock without its price: there the whole product stays out.
internal static class ReconcilePriceGuard
{
    private const int NamedItems = 5;
    private const int NameLength = 80;

    // What the run's read saw the marketplace ask for a variant (null: not read).
    internal readonly record struct Seen(decimal? Sale, decimal? List);

    // A price to send beside the ones the marketplace last confirmed for the offer (null: none).
    internal readonly record struct Priced(Guid VariantId, decimal Sale, decimal? List, decimal? ConfirmedSale, decimal? ConfirmedList);

    // A price far off: what the marketplace has (null: a price that is none, with nothing known there) and what the panel would send.
    internal readonly record struct Far(Guid VariantId, decimal? Before, decimal Price, bool List);

    // The list price goes by the same rule where the marketplace takes one (Trendyol, n11, Pazarama, Shopify; Hepsiburada takes none
    // and PTT AVM writes its one price as both).
    private static bool TakesListPrice(string platformCode) => platformCode.ToUpperInvariant() is not (PlatformCodes.Hepsiburada or PlatformCodes.PttAvm);

    // Compared with what the read saw; the last confirmed price stands in where the run read none. A first-ever price without either has
    // nothing to be compared with and goes.
    internal static IReadOnlyList<Far> FarOff(IEnumerable<Priced> prices, string platformCode, IReadOnlyDictionary<Guid, Seen>? seen = null)
    {
        var takesList = TakesListPrice(platformCode);
        var far = new List<Far>();
        foreach (var price in prices)
        {
            var read = seen?.GetValueOrDefault(price.VariantId) ?? default;
            var sale = FullStockReconcilePolicy.PriceBefore(read.Sale, price.ConfirmedSale);
            if (FullStockReconcilePolicy.AbsurdPrice(sale, price.Sale)) { far.Add(new(price.VariantId, sale, price.Sale, false)); continue; }
            if (!takesList || price.List is not { } list) continue;
            var before = FullStockReconcilePolicy.PriceBefore(read.List, price.ConfirmedList);
            if (FullStockReconcilePolicy.AbsurdPrice(before, list)) far.Add(new(price.VariantId, before, list, true));
        }
        return far;
    }

    // The plan's variants whose price waits (PTT AVM: every variant of their products).
    internal static (IReadOnlyCollection<Guid> Held, IReadOnlyList<Far> Far) OfPlan(FullStockReconcileRuns.Plan plan, string platformCode, IReadOnlyDictionary<Guid, Seen>? seen = null)
    {
        var far = FarOff(plan.Lines.Where(line => line.SalePrice is not null)
            .Select(line => new Priced(line.VariantId, line.SalePrice!.Value, line.ListPrice, line.PreviousSalePrice, line.PreviousListPrice)), platformCode, seen);
        var variants = far.Select(x => x.VariantId).ToList();
        return (FullStockReconcileRuns.IsPttAvm(platformCode) ? FullStockReconcileRuns.WholeUnits(variants, plan.Units) : variants, far);
    }

    // The holds of a plan, with their reason and the owner's notice.
    internal static async Task<(IReadOnlyCollection<Guid> Held, string? Reason)> HoldPlanAsync(AppDbContext db, PlatformConnection connection, FullStockReconcileRuns.Plan plan,
        IReadOnlyDictionary<Guid, Seen>? seen, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (held, far) = OfPlan(plan, connection.PlatformCode, seen);
        if (held.Count == 0) return ([], null);
        await NotifyAsync(db, connection, far, now, cancellationToken);
        return (held, FullStockReconcilePolicy.GuardHeld);
    }

    // At send time: the batch's priced lines checked again, so a price edited while the run goes cannot slip past. Returns the variants
    // whose price must be held beside the ones already held (PTT AVM: whose product stays out); they have their notice.
    internal static async Task<HashSet<Guid>> HoldAtSendAsync(AppDbContext db, PlatformConnection connection, Guid? runId, IReadOnlyList<PriceInventoryPushLine> lines,
        IReadOnlyCollection<Guid> held, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenantId = connection.TenantId;
        var priced = lines.Where(line => !line.PriceOmitted && !held.Contains(line.VariantId)).ToList();
        if (priced.Count == 0) return [];
        var offerIds = priced.Select(line => line.OfferId).Distinct().ToArray();
        // F4: the confirmed prices are the offers' model rows, LastSent* where a row knows none at the code (OfferConfirmed.ConfirmedPriceAt).
        var legacy = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenantId && offerIds.Contains(x.Id))
            .Select(x => new { x.Id, x.LastSentCode, x.LastSentSalePrice, x.LastSentListPrice }).ToDictionaryAsync(x => x.Id, cancellationToken);
        var model = await OfferConfirmedReader.RowsAsync(db, tenantId, offerIds, cancellationToken);
        var seen = runId is { } run ? await SeenAsync(db, tenantId, run, [.. priced.Select(line => line.VariantId)], cancellationToken) : null;
        var far = FarOff(priced.Select(line =>
        {
            legacy.TryGetValue(line.OfferId, out var offer);
            var (sale, list) = OfferConfirmed.ConfirmedPriceAt(model.GetValueOrDefault(line.OfferId), offer?.LastSentCode, offer?.LastSentSalePrice, offer?.LastSentListPrice, line.Barcode);
            return new Priced(line.VariantId, line.SalePrice, line.ListPrice, sale, list);
        }), connection.PlatformCode, seen);
        if (far.Count > 0) await NotifyAsync(db, connection, far, now, cancellationToken);
        return far.Select(x => x.VariantId).ToHashSet();
    }

    // What the run's read saw (its difference lines; none for a run that read nothing).
    private static async Task<IReadOnlyDictionary<Guid, Seen>> SeenAsync(AppDbContext db, Guid tenantId, Guid runId, Guid[] variantIds, CancellationToken cancellationToken) =>
        (await db.FullStockReconcileLines.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunId == runId && variantIds.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.MarketSaleAtRead, x.MarketListAtRead }).ToListAsync(cancellationToken))
        .GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => new Seen(group.First().MarketSaleAtRead, group.First().MarketListAtRead));

    internal static IReadOnlyDictionary<Guid, Seen> SeenOf(IEnumerable<FullStockReconcileLine> lines) =>
        lines.GroupBy(line => line.VariantId).ToDictionary(group => group.Key, group => new Seen(group.First().MarketSaleAtRead, group.First().MarketListAtRead));

    internal static IReadOnlyDictionary<Guid, Seen> SeenOf(IEnumerable<NightlyReadRow> rows) =>
        rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId)
            .ToDictionary(group => group.Key, group => new Seen(Cell(group.First(), MarketplaceComparisonFields.SalePrice), Cell(group.First(), MarketplaceComparisonFields.ListPrice)));

    private static decimal? Cell(NightlyReadRow row, string field) => row.Cells.FirstOrDefault(cell => cell.Field == field)?.Marketplace;

    // One notice per set of variants and prices: the same differences found again every hour ring once, another price rings again.
    private static async Task NotifyAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<Far> far, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ordered = far.OrderBy(x => x.VariantId).ToList();
        var named = ordered.Take(NamedItems).ToList();
        var ids = named.Select(x => x.VariantId).ToArray();
        var names = await (from variant in db.ProductVariants.AsNoTracking()
                           join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
                           where variant.TenantId == connection.TenantId && ids.Contains(variant.Id)
                           select new { variant.Id, variant.Sku, product.Title }).ToDictionaryAsync(x => x.Id, cancellationToken);
        var items = named.Select(x =>
        {
            names.TryGetValue(x.VariantId, out var name);
            var title = name?.Title ?? "";
            return new FarPriceItem(title.Length > NameLength ? title[..NameLength].TrimEnd() + "…" : title, name?.Sku ?? "", x.Before, x.Price, x.List);
        }).ToList();
        var key = FullStockReconcilePolicy.HeldSetKey(connection.Id, "price-guard", ordered.Select(x => $"{x.VariantId:N}:{TurkishNumber.Amount(x.Before)}:{TurkishNumber.Amount(x.Price)}"));
        await FullStockReconcileRuns.NotifyAsync(db, connection.TenantId, connection.Id, connection, key, PanelNotificationSeverities.Warning, FullStockReconcilePolicy.PriceGuardTitle,
            FullStockReconcilePolicy.PriceGuardMessage(connection.DisplayName, far.Count, items, FullStockReconcileRuns.IsPttAvm(connection.PlatformCode)), now, cancellationToken);
    }
}

// Of the given variants, the ones a price of which is already on its way: a queued, running or retrying dispatch or send of the
// connection carries them. The hourly check neither sends such a price a second time nor warns of it (owner, 2 Jan 2027: a bulk price
// change of 1,350 variants was still queued when the check read, so it took its own changes for differences).
internal static class QueuedPrices
{
    internal static async Task<HashSet<Guid>> AmongAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return [];
        var open = db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.PriceInventorySync)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled));
        // A dispatch and the send it makes carry their variant in the correlation id.
        var single = (await open.Where(x => x.CorrelationId.StartsWith(StockProjectionOutbox.CorrelationPrefix)).Select(x => x.CorrelationId).Distinct().ToListAsync(cancellationToken))
            .Select(x => Guid.TryParse(x.AsSpan(StockProjectionOutbox.CorrelationPrefix.Length), out var id) ? id : (Guid?)null).OfType<Guid>().ToHashSet();
        // A send of several variants (a product sent from the panel, a check's own batch, a gathered send) names them in its payload.
        var payloads = await open.Where(x => x.JobType == MarketplaceJobTypes.PriceInventorySync
                && (!x.CorrelationId.StartsWith(StockProjectionOutbox.CorrelationPrefix) || x.PayloadJson.Contains(nameof(PriceInventoryJobPayload.GatheredVariantIds))))
            .Select(x => x.PayloadJson).ToListAsync(cancellationToken);
        foreach (var payload in payloads)
            single.UnionWith(PriceInventoryJobSupersession.LinesOf(payload).Where(line => !line.PriceOmitted).Select(line => line.VariantId));
        single.IntersectWith(variantIds);
        return single;
    }
}
