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
    private static bool TakesListPrice(string platformCode) => NightlyDiffPolicy.ReadFields(platformCode).Contains(MarketplaceComparisonFields.ListPrice);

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

    // The far prices of a plan.
    internal static IReadOnlyList<Far> OfPlan(FullStockReconcileRuns.Plan plan, string platformCode, IReadOnlyDictionary<Guid, Seen>? seen = null) =>
        FarOff(plan.Lines.Where(line => line.SalePrice is not null)
            .Select(line => new Priced(line.VariantId, line.SalePrice!.Value, line.ListPrice, line.PreviousSalePrice, line.PreviousListPrice)), platformCode, seen);

    // A far price the normal send already has on its way (the owner's own change, still queued) is not the check's to hold or to warn
    // of (owner, 2 Jan 2027); no price at all is held whoever queued it.
    private static async Task<IReadOnlyList<Far>> NotQueuedAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<Far> far, CancellationToken cancellationToken, Guid? sending = null)
    {
        var queued = await QueuedPrices.AmongAsync(db, connection.TenantId, connection.Id, [.. far.Select(x => x.VariantId)], cancellationToken, sending);
        return queued.Count == 0 ? far : [.. far.Where(x => x.Price <= 0 || !queued.Contains(x.VariantId))];
    }

    // The holds of a plan, with their reason and the owner's notice.
    internal static async Task<(IReadOnlyCollection<Guid> Held, string? Reason)> HoldPlanAsync(AppDbContext db, PlatformConnection connection, FullStockReconcileRuns.Plan plan,
        IReadOnlyDictionary<Guid, Seen>? seen, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var far = await NotQueuedAsync(db, connection, OfPlan(plan, connection.PlatformCode, seen), cancellationToken);
        if (far.Count == 0) return ([], null);
        await NotifyAsync(db, connection, far, now, cancellationToken);
        var variants = far.Select(x => x.VariantId).ToList();
        return (FullStockReconcileRuns.IsPttAvm(connection.PlatformCode) ? FullStockReconcileRuns.WholeUnits(variants, plan.Units) : variants, FullStockReconcilePolicy.GuardHeld);
    }

    // At send time: the batch's priced lines checked again, so a price edited while the run goes cannot slip past. Returns the variants
    // whose price must be held beside the ones already held (PTT AVM: whose product stays out); they have their notice.
    internal static async Task<HashSet<Guid>> HoldAtSendAsync(AppDbContext db, PlatformConnection connection, Guid? runId, IReadOnlyList<PriceInventoryPushLine> lines,
        IReadOnlyCollection<Guid> held, DateTimeOffset now, CancellationToken cancellationToken, Guid? sending = null)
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
        }).Where(price => !Delivered(price)), connection.PlatformCode, seen);
        far = await NotQueuedAsync(db, connection, far, cancellationToken, sending);
        if (far.Count > 0) await NotifyAsync(db, connection, far, now, cancellationToken);
        return far.Select(x => x.VariantId).ToHashSet();
    }

    // The very price the marketplace confirmed: one delivered since the run's read (what the read saw then was held at the plan).
    private static bool Delivered(Priced price) => price.Sale > 0 && price.Sale == price.ConfirmedSale && (price.List is null || price.ConfirmedList is null || price.List == price.ConfirmedList);

    // What the run's read saw (its difference lines; none for a run that read nothing).
    private static async Task<IReadOnlyDictionary<Guid, Seen>> SeenAsync(AppDbContext db, Guid tenantId, Guid runId, Guid[] variantIds, CancellationToken cancellationToken) =>
        SeenOf(await db.FullStockReconcileLines.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunId == runId && variantIds.Contains(x.VariantId))
            .ToListAsync(cancellationToken));

    internal static IReadOnlyDictionary<Guid, Seen> SeenOf(IEnumerable<FullStockReconcileLine> lines) =>
        lines.GroupBy(line => line.VariantId).ToDictionary(group => group.Key, group => SeenIn(group.First()));

    // A value the read could not vouch for (n11 showing its campaign price) is on the line without a difference: it is none to compare with.
    private static Seen SeenIn(FullStockReconcileLine line) => new(
        Vouched(line, MarketplaceComparisonFields.SalePrice, line.PanelSaleAtRead, line.MarketSaleAtRead), Vouched(line, MarketplaceComparisonFields.ListPrice, line.PanelListAtRead, line.MarketListAtRead));

    private static decimal? Vouched(FullStockReconcileLine line, string field, decimal? panel, decimal? market) =>
        market == panel || line.DiffFields?.Contains($",{field},", StringComparison.Ordinal) == true ? market : null;

    internal static IReadOnlyDictionary<Guid, Seen> SeenOf(IEnumerable<NightlyReadRow> rows) =>
        rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId)
            .ToDictionary(group => group.Key, group => new Seen(Cell(group.First(), MarketplaceComparisonFields.SalePrice), Cell(group.First(), MarketplaceComparisonFields.ListPrice)));

    private static decimal? Cell(NightlyReadRow row, string field) => row.Cells.FirstOrDefault(cell => cell.Field == field && cell.Outcome != MarketplaceComparisonOutcomes.Unreadable)?.Marketplace;

    // How far back an announced price is looked for: a price that waits longer is told again.
    private static readonly TimeSpan AnnouncedFor = TimeSpan.FromDays(7);

    // The far prices no earlier run of the connection held at the same panel price: what waits hour after hour rings once, and a new one
    // beside it is told alone.
    private static async Task<IReadOnlyList<Far>> NewAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<Far> far, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var ids = far.Select(x => x.VariantId).ToArray();
        var since = (now - AnnouncedFor).ToUniversalTime();
        var runs = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && x.CreatedAt >= since && x.PriceHeldReason == FullStockReconcilePolicy.GuardHeld && x.PriceHeldJson != null)
            .Select(x => new { x.Id, x.PriceHeldJson }).ToListAsync(cancellationToken);
        if (runs.Count == 0) return far;
        var runIds = runs.Select(x => x.Id).ToArray();
        var heldBy = runs.ToDictionary(x => x.Id, x => JsonSerializer.Deserialize<HashSet<Guid>>(x.PriceHeldJson!) ?? []);
        var told = (await db.FullStockReconcileLines.AsNoTracking()
                .Where(x => x.TenantId == connection.TenantId && runIds.Contains(x.RunId) && ids.Contains(x.VariantId))
                .Select(x => new { x.RunId, x.VariantId, x.PanelSaleAtRead, x.PanelListAtRead }).ToListAsync(cancellationToken))
            .Where(x => heldBy[x.RunId].Contains(x.VariantId)).SelectMany(x => new[] { (x.VariantId, x.PanelSaleAtRead, false), (x.VariantId, x.PanelListAtRead, true) }).ToHashSet();
        return [.. far.Where(x => !told.Contains((x.VariantId, x.Price, x.List)))];
    }

    // One notice per set of new variants and prices.
    private static async Task NotifyAsync(AppDbContext db, PlatformConnection connection, IReadOnlyList<Far> far, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var fresh = await NewAsync(db, connection, far, now, cancellationToken);
        if (fresh.Count == 0) return;
        var ids = fresh.Select(x => x.VariantId).ToArray();
        var names = await (from variant in db.ProductVariants.AsNoTracking()
                           join product in db.Products.AsNoTracking() on new { variant.TenantId, variant.ProductId } equals new { product.TenantId, ProductId = product.Id }
                           where variant.TenantId == connection.TenantId && ids.Contains(variant.Id)
                           select new { variant.Id, variant.Sku, product.Title }).ToDictionaryAsync(x => x.Id, cancellationToken);
        var ordered = fresh.OrderBy(x => names.GetValueOrDefault(x.VariantId)?.Sku ?? "", StringComparer.Ordinal).ThenBy(x => x.VariantId).ToList();
        var items = ordered.Take(NamedItems).Select(x =>
        {
            names.TryGetValue(x.VariantId, out var name);
            var title = name?.Title ?? "";
            return new FarPriceItem(title.Length > NameLength ? title[..NameLength].TrimEnd() + "…" : title, name?.Sku ?? "", x.Before, x.Price, x.List);
        }).ToList();
        var key = FullStockReconcilePolicy.HeldSetKey(connection.Id, "price-guard", ordered.Select(x => $"{x.VariantId:N}:{TurkishNumber.Amount(x.Before)}:{TurkishNumber.Amount(x.Price)}"));
        await FullStockReconcileRuns.NotifyAsync(db, connection.TenantId, connection.Id, connection, key, PanelNotificationSeverities.Warning, FullStockReconcilePolicy.PriceGuardTitle,
            FullStockReconcilePolicy.PriceGuardMessage(connection.DisplayName, ordered.Count, items, FullStockReconcileRuns.IsPttAvm(connection.PlatformCode)), now, cancellationToken);
    }
}

// Of the given variants, the ones whose price change is already on its way: a dispatch of a price edit, or a send that carries the price,
// still queued, running or retrying. A stock job alone says nothing of the price. The check's own batches, and the job being sent, are
// left out: they are what the guard judges.
internal static class QueuedPrices
{
    internal static async Task<HashSet<Guid>> AmongAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken, Guid? sending = null)
    {
        if (variantIds.Count == 0) return [];
        var open = db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && !x.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix)
                && (sending == null || x.Id != sending) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled));
        // A dispatch and the send it makes carry their variant in the correlation id; a price edit's dispatch names it as its source event.
        var correlations = variantIds.ToDictionary(StockProjectionOutbox.CorrelationId, id => id, StringComparer.Ordinal);
        var own = correlations.Keys.ToArray();
        var queued = (await open.Where(x => x.JobType == MarketplaceJobTypes.StockProjectionDispatch && own.Contains(x.CorrelationId) && x.PayloadJson.Contains(StockProjectionOutbox.PriceEventMark))
            .Select(x => x.CorrelationId).Distinct().ToListAsync(cancellationToken)).Select(x => correlations[x]).ToHashSet();
        // A send names its lines: one of a variant asked for, or one of several variants (sent from the panel, gathered).
        var payloads = await open.Where(x => x.JobType == MarketplaceJobTypes.PriceInventorySync && (own.Contains(x.CorrelationId)
                || !x.CorrelationId.StartsWith(StockProjectionOutbox.CorrelationPrefix) || x.PayloadJson.Contains(nameof(PriceInventoryJobPayload.GatheredVariantIds))))
            .Select(x => x.PayloadJson).ToListAsync(cancellationToken);
        foreach (var payload in payloads)
            queued.UnionWith(PriceInventoryJobSupersession.LinesOf(payload).Where(line => !line.PriceOmitted).Select(line => line.VariantId));
        queued.IntersectWith(variantIds);
        return queued;
    }
}
