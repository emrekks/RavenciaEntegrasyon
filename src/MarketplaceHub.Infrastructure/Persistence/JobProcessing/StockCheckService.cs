using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The stock difference control's read (STOCK_CHECK, phase A, 30 Nov 2026). One run reads the connection's whole catalog
// through the same adapter read the product import and the link verification use (IProductPort.ListCatalogAsync: every
// marketplace's listing answer carries its stock), keeps per panel variant the stock the marketplace holds
// (channel_inventory_observations, location "__listing__"), lists the listings it could not tie to exactly one panel
// variant (channel_unmatched_listings), and at the end compares every listing it read with the quantity the panel would
// send now (StockCheckPolicy.Compare). It never writes to a marketplace and never writes the panel's stock, prices or
// links. It runs in the background lane, under the connection's "products" lock, in slices that resume from the saved
// page; the quota buckets and the background share of the adapters apply as to every read.
internal sealed class StockCheckService(
    AppDbContext db,
    SyncCursorStore cursors,
    IProductPort products,
    TimeProvider timeProvider,
    JobRunContext run)
{
    // Adapters bring it to their own page limit (Trendyol and Pazarama 100, Hepsiburada 10, Shopify 5, n11 250).
    internal const int PageSize = 250;
    internal const int PagesPerSlice = 25;
    internal static readonly TimeSpan SliceTime = TimeSpan.FromMinutes(4);

    private sealed record LinkCodes(Guid VariantId, string ExternalId, string? ExternalSku, string? ExternalBarcode, bool? FulfilledByMarketplace);

    internal async Task<JobExecutionResult> CheckStock(Guid tenantId, Guid connectionId, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null || !StockCheckPolicy.Supports(connection.PlatformCode))
            return JobExecutionResult.Blocked("STOCK_CHECK_UNSUPPORTED", "Bu bağlantıda stok farkı kontrolü yapılmaz.");
        if (connection.Environment is not ("STAGE" or "PRODUCTION"))
            return JobExecutionResult.Blocked("STOCK_CHECK_UNSUPPORTED", "Stok farkı kontrolü yalnız canlı ve test ortamı bağlantılarında yapılır.");
        var runJobId = jobId ?? Guid.CreateVersion7();
        var cursor = await cursors.GetAsync(tenantId, connectionId, StockCheckPolicy.StateCursorResource, cancellationToken);
        var state = StockCheckState.Parse(cursor.OpaqueCursor);
        // A second run (a manual start beside the scheduled one) is folded into the one under way.
        if (state.RunJobId is { } runningJob && runningJob != runJobId && state.StartedAt is not null
            && await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == runningJob
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken))
            return JobExecutionResult.SuccessWithNote("STOCK_CHECK_ALREADY_RUNNING", "Bu bağlantının stok farkı kontrolü zaten sürüyor; bu çalıştırma ona katıldı.");
        if (state.RunJobId != runJobId || state.StartedAt is null) state = state.Begin(runJobId, timeProvider.GetUtcNow());

        if (!state.PagesDone)
        {
            var sliceStarted = timeProvider.GetUtcNow();
            var slicePages = 0;
            while (true)
            {
                run.TrackRequest();
                var result = await products.ListCatalogAsync(
                    new AdapterContext(tenantId, connectionId, correlationId, $"stock-check:{runJobId:N}:{state.Next ?? "0"}", timeProvider.GetUtcNow().AddMinutes(2)),
                    new(state.Next, PageSize), new ProductReadFilter(null), cancellationToken);
                if (!result.IsSuccess)
                {
                    run.TrackResultFailure(result.Error);
                    await SaveState(cursor, state, cancellationToken);
                    throw JobProcessingException.FromAdapter(result.Error!);
                }
                var page = result.Value!;
                foreach (var _ in page.Items) run.TrackReceived(changed: false);
                if (page.HasMore && string.IsNullOrWhiteSpace(page.NextCursor))
                    throw new InvalidOperationException("Pazar yeri ürün sayfası hasMore=true ancak sonraki sayfa imleci boş döndü.");
                var observedAt = timeProvider.GetUtcNow().ToUniversalTime();
                var (matched, unmatched) = await RecordPage(tenantId, connection, page.Items, observedAt, cancellationToken);
                state = state with
                {
                    Next = page.HasMore ? page.NextCursor : null,
                    Pages = state.Pages + 1,
                    Received = state.Received + page.Items.Sum(item => item.Variants.Count),
                    Matched = state.Matched + matched,
                    Unmatched = state.Unmatched + unmatched,
                    LastPageAt = observedAt,
                    PagesDone = !page.HasMore
                };
                await SaveState(cursor, state, cancellationToken);
                slicePages++;
                if (!page.HasMore) break;
                if (slicePages >= PagesPerSlice || timeProvider.GetUtcNow() - sliceStarted >= SliceTime)
                    return JobExecutionResult.Continue($"Stok farkı okuması sürüyor: {state.Pages:N0} sayfa, {state.Received:N0} ilan okundu.");
            }
        }

        // The comparison waits (bounded) for an order read of the connection that started after the last page: an order
        // placed before the read is then off the panel's stock too. What is still not covered after the wait is held.
        var now = timeProvider.GetUtcNow();
        var orders = await OrderReadAsync(tenantId, connectionId, cancellationToken);
        if (orders.ReadsOrders && state.LastPageAt is { } lastPage && !StockCheckPolicy.OrdersReadAfter(lastPage, orders.AttemptAt, orders.SuccessAt)
            && now - lastPage < StockCheckPolicy.OrderReadMaxWait)
            return JobExecutionResult.Deferred(OrderFreshnessGatePolicy.WaitCode, "Okumadan sonra başlayan sipariş okuması bekleniyor; araya düşen sipariş önce stoktan düşülecek, sonra karşılaştırılacak.", StockCheckPolicy.OrderReadRecheck);

        var counts = await CompareAsync(tenantId, connection, state.StartedAt!.Value, orders, cancellationToken);
        // A complete run that did not see a listing again: the listing is gone or no longer tied to the variant.
        var startedAt = state.StartedAt!.Value;
        await db.ChannelStockComparisons.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ObservedAt < startedAt).ExecuteDeleteAsync(cancellationToken);
        await db.ChannelUnmatchedListings.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ObservedAt < startedAt).ExecuteDeleteAsync(cancellationToken);
        var platformName = ListingVerificationPolicy.PlatformName(connection.PlatformCode);
        var summary = $"{platformName} stok farkı okuması: {state.Received:N0} ilan okundu, {state.Matched:N0} panel varyantıyla eşleşti, {state.Unmatched:N0} ilan eşleşmedi; "
            + $"{counts.Compared:N0} karşılaştırıldı, {counts.Different:N0} farklı ({counts.Higher:N0} pazaryeri fazla, {counts.Lower:N0} pazaryeri az), {counts.Pending:N0} doğrulanıyor, {counts.Held:N0} bekletildi, {counts.NotComparable:N0} karşılaştırılamadı. Hiçbir şey gönderilmedi.";
        cursor.OpaqueCursor = state.Complete(timeProvider.GetUtcNow()).ToJson();
        cursor.Version++;
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.SuccessWithNote("STOCK_CHECK_COMPLETED", summary);
    }

    private async Task SaveState(SyncCursor cursor, StockCheckState state, CancellationToken cancellationToken)
    {
        cursor.OpaqueCursor = state.ToJson();
        cursor.Version++;
        await db.SaveChangesAsync(cancellationToken);
    }

    // One page: each listing variant is tied to the panel variant whose link carries one of its codes (the link's own id
    // first), PTT AVM's model variants by their colour and size values; its stock is recorded as the variant's current
    // observation (the one before kept beside it). A listing tied to no variant or to more than one is listed apart.
    internal async Task<(int Matched, int Unmatched)> RecordPage(Guid tenantId, PlatformConnection connection, IReadOnlyList<RemoteCatalogProduct> page, DateTimeOffset observedAt, CancellationToken cancellationToken)
    {
        // A product on the waiting-for-approval list is not on sale; its approved listing (if any) carries the stock.
        var listings = page.Where(product => !product.IsPendingApproval).SelectMany(product => product.Variants.Select(variant => (Product: product, Variant: variant))).ToList();
        if (listings.Count == 0) return (0, 0);
        var connectionId = connection.Id;
        var codes = listings.SelectMany(item => Codes(item.Variant)).Distinct(StringComparer.Ordinal).ToArray();
        var links = codes.Length == 0 ? [] : await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (codes.Contains(x.ExternalId) || x.ExternalSku != null && codes.Contains(x.ExternalSku) || x.ExternalBarcode != null && codes.Contains(x.ExternalBarcode)))
            .Select(x => new LinkCodes(x.VariantId, x.ExternalId, x.ExternalSku, x.ExternalBarcode, x.FulfilledByMarketplace))
            .ToListAsync(cancellationToken);
        var pttModels = connection.PlatformCode == "PTTAVM" ? await PttModelVariantsAsync(tenantId, connectionId, listings.Select(item => item.Product), cancellationToken) : new Dictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>>();

        var resolved = new List<(Guid VariantId, RemoteCatalogProduct Product, RemoteCatalogVariant Variant, LinkCodes? Link)>();
        var unmatched = new List<(RemoteCatalogProduct Product, RemoteCatalogVariant Variant, string Reason)>();
        var taken = new HashSet<Guid>();
        foreach (var (product, variant) in listings)
        {
            var (variantId, reason) = Match(variant, product, links, pttModels);
            // A second listing of the same variant on the page is not taken as its stock (which one sells is unknown).
            if (variantId is { } id && !taken.Add(id)) { unmatched.Add((product, variant, "DUPLICATE")); continue; }
            if (variantId is { } matchedId) resolved.Add((matchedId, product, variant, links.FirstOrDefault(link => link.VariantId == matchedId)));
            else unmatched.Add((product, variant, reason!));
        }

        if (resolved.Count > 0)
        {
            var ids = resolved.Select(item => item.VariantId).ToArray();
            var observations = await db.ChannelInventoryObservations
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId) && x.ExternalLocationId == StockCheckPolicy.ListingLocation)
                .ToDictionaryAsync(x => x.VariantId, cancellationToken);
            var comparisons = await db.ChannelStockComparisons
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
                .ToDictionaryAsync(x => x.VariantId, cancellationToken);
            foreach (var (variantId, product, variant, link) in resolved)
            {
                var quantity = variant.StockQuantity is { } stock ? decimal.Round(Math.Max(0m, stock), 4, MidpointRounding.ToEven) : (decimal?)null;
                var note = ReadNote(connection.PlatformCode, variant, link, quantity);
                if (quantity is { } observed)
                {
                    if (observations.TryGetValue(variantId, out var observation))
                    {
                        if (observation.ObservedAt != observedAt)
                        {
                            observation.PreviousQuantity = observation.Quantity;
                            observation.PreviousObservedAt = observation.ObservedAt;
                        }
                        observation.Quantity = observed;
                        observation.ObservedAt = observedAt;
                        observation.Version++;
                    }
                    else db.ChannelInventoryObservations.Add(new ChannelInventoryObservation
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenantId,
                        ConnectionId = connectionId,
                        VariantId = variantId,
                        ExternalLocationId = StockCheckPolicy.ListingLocation,
                        Quantity = observed,
                        ObservedAt = observedAt,
                        Version = 1
                    });
                }
                var passive = variant.Archived || ListingSaleState.ClosedBeyondStock(variant.SaleState, variant.SaleStateReason);
                var saleState = passive ? StockCheckDirections.Passive : variant.SaleState;
                var code = Short(variant.ExternalVariantId, 256);
                if (comparisons.TryGetValue(variantId, out var comparison))
                {
                    comparison.ObservedAt = observedAt;
                    comparison.MarketplaceQuantity = quantity;
                    comparison.ReadNote = note;
                    comparison.ExternalCode = code;
                    comparison.SaleState = saleState;
                    comparison.Version++;
                }
                else db.ChannelStockComparisons.Add(new ChannelStockComparison
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    VariantId = variantId,
                    State = StockCheckStates.Held,
                    Reason = StockCheckReasons.AwaitingCompare,
                    MarketplaceQuantity = quantity,
                    ReadNote = note,
                    ObservedAt = observedAt,
                    ComparedAt = observedAt,
                    ExternalCode = code,
                    SaleState = saleState,
                    Version = 1
                });
            }
        }

        if (unmatched.Count > 0)
        {
            var unmatchedCodes = unmatched.Select(item => Short(item.Variant.ExternalVariantId, 256)).Where(code => code.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            var existing = await db.ChannelUnmatchedListings
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && unmatchedCodes.Contains(x.ExternalCode))
                .ToDictionaryAsync(x => x.ExternalCode, StringComparer.Ordinal, cancellationToken);
            foreach (var (product, variant, reason) in unmatched)
            {
                var code = Short(variant.ExternalVariantId, 256);
                if (code.Length == 0) continue;
                var quantity = variant.StockQuantity is { } stock ? decimal.Round(Math.Max(0m, stock), 4, MidpointRounding.ToEven) : (decimal?)null;
                var barcode = Optional(variant.Barcode, 160);
                var sku = Optional(variant.Sku, 160);
                var title = Optional(product.Title, 512);
                if (!existing.TryGetValue(code, out var row))
                {
                    row = new ChannelUnmatchedListing { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalCode = code, Reason = reason, Version = 1 };
                    db.ChannelUnmatchedListings.Add(row);
                    existing[code] = row;
                }
                else row.Version++;
                row.Barcode = barcode;
                row.Sku = sku;
                row.Title = title;
                row.Quantity = quantity;
                row.Reason = reason;
                row.ObservedAt = observedAt;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        return (resolved.Count, unmatched.Count);
    }

    // The listing's codes a link may carry; listing placeholders are never a code.
    private static IEnumerable<string> Codes(RemoteCatalogVariant variant) =>
        new[] { variant.ExternalVariantId, variant.Sku, variant.Barcode }
            .Where(code => !string.IsNullOrWhiteSpace(code) && !MarketplaceVariantLinkHealth.IsListingPlaceholder(code))
            .Select(code => Short(code!.Trim(), 256));

    // The panel variant of one listing variant: the link whose id is the listing's own id, else the one variant whose link
    // carries any of the listing's codes; more than one is ambiguous (never guessed).
    private static (Guid? VariantId, string? Reason) Match(RemoteCatalogVariant variant, RemoteCatalogProduct product, IReadOnlyList<LinkCodes> links, IReadOnlyDictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>> pttModels)
    {
        var id = Short(variant.ExternalVariantId, 256);
        var byId = links.Where(link => string.Equals(link.ExternalId, id, StringComparison.OrdinalIgnoreCase)).Select(link => link.VariantId).Distinct().ToList();
        if (byId.Count == 1) return (byId[0], null);
        var codes = Codes(variant).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = links
            .Where(link => new[] { link.ExternalId, link.ExternalSku, link.ExternalBarcode }.Any(code => !string.IsNullOrWhiteSpace(code) && codes.Contains(code.Trim())))
            .Select(link => link.VariantId).Distinct().ToList();
        if (candidates.Count == 1) return (candidates[0], null);
        if (candidates.Count > 1) return (null, "AMBIGUOUS");
        // PTT AVM names a model's variants only by their colour and size values: the one linked panel variant of the
        // model whose values the listing variant carries (the rule its link verification and mapping use).
        if (PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId) && product.ProductMainId?.Trim() is { Length: > 0 } model
            && pttModels.TryGetValue(model, out var panelVariants))
        {
            var seen = ListingVerificationService.PttAvmModelVariantsSeen(product with { Variants = [variant] }, panelVariants);
            if (seen.Count == 1) return (seen[0], null);
            if (seen.Count > 1) return (null, "AMBIGUOUS");
        }
        return (null, "NO_LINK");
    }

    // The panel variants of the listed PTT AVM models that hold a link of this connection, by model code.
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<(Guid Id, string? ModelCode, string? OptionSignature)>>> PttModelVariantsAsync(Guid tenantId, Guid connectionId, IEnumerable<RemoteCatalogProduct> products, CancellationToken cancellationToken)
    {
        var models = products.Where(product => product.Variants.Any(variant => PttAvmVariantMapper.IsModelVariantId(variant.ExternalVariantId)))
            .Select(product => product.ProductMainId?.Trim()).Where(code => !string.IsNullOrEmpty(code)).Select(code => code!).Distinct(StringComparer.Ordinal).ToArray();
        if (models.Length == 0) return new Dictionary<string, IReadOnlyList<(Guid, string?, string?)>>();
        var rows = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived && variant.ModelCode != null && models.Contains(variant.ModelCode)
                && db.MarketplaceVariantLinks.Any(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == variant.Id))
            .Select(variant => new { variant.Id, variant.ModelCode, variant.OptionSignature })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.ModelCode!.Trim(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<(Guid, string?, string?)>)group.Select(row => (row.Id, (string?)row.ModelCode, (string?)row.OptionSignature)).ToList(), StringComparer.Ordinal);
    }

    // What the read itself says makes the row incomparable.
    internal static string? ReadNote(string platformCode, RemoteCatalogVariant variant, LinkCodesView? link, decimal? quantity) =>
        quantity is null ? StockCheckReasons.NoStockInAnswer
        : (variant.FulfilledByMarketplace ?? link?.FulfilledByMarketplace) == true ? StockCheckReasons.MarketplaceFulfilled
        : platformCode == "SHOPIFY" && variant.InventoryLevels is { Count: > 1 } ? StockCheckReasons.MultiLocation
        : null;

    private static string? ReadNote(string platformCode, RemoteCatalogVariant variant, LinkCodes? link, decimal? quantity) =>
        ReadNote(platformCode, variant, link is null ? null : new LinkCodesView(link.FulfilledByMarketplace), quantity);

    internal sealed record LinkCodesView(bool? FulfilledByMarketplace);

    internal sealed record OrderReadState(bool ReadsOrders, DateTimeOffset? AttemptAt, DateTimeOffset? SuccessAt);

    private async Task<OrderReadState> OrderReadAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var readsOrders = await db.ConnectionSyncPolicies.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ORDERS" && x.Enabled, cancellationToken);
        var cursor = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
            .Select(x => new { x.LastAttemptAt, x.LastSuccessAt })
            .SingleOrDefaultAsync(cancellationToken);
        return new(readsOrders && cursor is not null, cursor?.LastAttemptAt, cursor?.LastSuccessAt);
    }

    internal sealed record CompareCounts(int Compared, int Different, int Higher, int Lower, int Pending, int Held, int NotComparable);

    // Every listing this run read is compared with the quantity the panel would send now.
    private async Task<CompareCounts> CompareAsync(Guid tenantId, PlatformConnection connection, DateTimeOffset startedAt, OrderReadState orders, CancellationToken cancellationToken)
    {
        var connectionId = connection.Id;
        var now = timeProvider.GetUtcNow();
        var rows = await db.ChannelStockComparisons.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ObservedAt >= startedAt).ToListAsync(cancellationToken);
        if (rows.Count == 0) return new(0, 0, 0, 0, 0, 0, 0);
        var ids = rows.Select(x => x.VariantId).ToArray();
        var offers = await db.ChannelOffers.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Status, x.SafetyStock, x.LastSentAt, x.LastStockProjectionVersion })
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var inventory = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && ids.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.Available, x.ProjectionVersion })
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var writesOpen = await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken);
        var sendInFlight = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.JobType == MarketplaceJobTypes.PriceInventorySync || x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.StockReconciliation)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
        var activity = await LastOrderActivityAsync(tenantId, connectionId, ids, startedAt - StockCheckPolicy.OrderActivityMargin, cancellationToken);
        var counts = new int[7];
        foreach (var row in rows)
        {
            offers.TryGetValue(row.VariantId, out var offer);
            inventory.TryGetValue(row.VariantId, out var stock);
            var notComparable = row.ReadNote ?? (offer is null || offer.Status != "ACTIVE" ? StockCheckReasons.NoActiveOffer : null);
            decimal? panel = offer is not null && stock is not null ? StockCheckExpectation.Quantity(connection.PlatformCode, stock.Available, offer.SafetyStock) : null;
            var input = new StockCheckInput(
                row.MarketplaceQuantity, row.ObservedAt, panel, notComparable,
                SendInFlight: sendInFlight,
                LastSentAt: offer?.LastSentAt,
                SendPending: writesOpen && offer is not null && stock is not null && offer.LastStockProjectionVersion != stock.ProjectionVersion,
                LastOrderActivityAt: activity.TryGetValue(row.VariantId, out var at) ? at : null,
                ReadsOrders: orders.ReadsOrders, OrderReadAttemptAt: orders.AttemptAt, OrderReadSuccessAt: orders.SuccessAt,
                PassiveListing: row.SaleState == StockCheckDirections.Passive);
            // An earlier "awaiting comparison" is no state of its own: the row starts its run of reads afresh.
            var previous = row.Reason == StockCheckReasons.AwaitingCompare
                ? null
                : new StockCheckPrevious(row.State, row.Direction, row.ConsecutiveDifferentReads, row.DifferentSince, row.ComparedObservedAt);
            var outcome = StockCheckPolicy.Compare(input, previous);
            row.State = outcome.State;
            row.Direction = outcome.Direction;
            row.Reason = outcome.Reason;
            row.PanelQuantity = panel;
            row.Difference = outcome.Difference;
            row.DifferentSince = outcome.DifferentSince;
            row.ConsecutiveDifferentReads = outcome.ConsecutiveDifferentReads;
            row.ComparedAt = now;
            // A held read is not the read the run of reads works from: the next comparison of it is still its first.
            if (outcome.State != StockCheckStates.Held) row.ComparedObservedAt = row.ObservedAt;
            row.Version++;
            switch (outcome.State)
            {
                case StockCheckStates.Match: counts[0]++; break;
                case StockCheckStates.Different:
                    counts[0]++; counts[1]++;
                    if (outcome.Direction == StockCheckDirections.MarketplaceHigher) counts[2]++;
                    else if (outcome.Direction == StockCheckDirections.MarketplaceLower) counts[3]++;
                    break;
                case StockCheckStates.Pending: counts[0]++; counts[4]++; break;
                case StockCheckStates.Held: counts[5]++; break;
                default: counts[6]++; break;
            }
        }
        await db.SaveChangesAsync(cancellationToken);
        return new(counts[0], counts[1], counts[2], counts[3], counts[4], counts[5], counts[6]);
    }

    // The latest order or cancellation time of each variant on this connection from the given moment on.
    private async Task<Dictionary<Guid, DateTimeOffset>> LastOrderActivityAsync(Guid tenantId, Guid connectionId, Guid[] variantIds, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var lines = await (from line in db.OrderLines.AsNoTracking()
                           join order in db.Orders.AsNoTracking() on new { line.TenantId, Id = line.OrderId } equals new { order.TenantId, order.Id }
                           where line.TenantId == tenantId && order.ConnectionId == connectionId && line.VariantId != null && variantIds.Contains(line.VariantId.Value)
                               && (order.OrderedAt >= since || line.CancelledAt >= since || line.CancelSeenAt >= since)
                           select new { VariantId = line.VariantId!.Value, order.OrderedAt, line.CancelledAt, line.CancelSeenAt })
            .ToListAsync(cancellationToken);
        return lines.GroupBy(line => line.VariantId)
            .ToDictionary(group => group.Key, group => group.Max(line => new[] { line.OrderedAt, line.CancelledAt ?? DateTimeOffset.MinValue, line.CancelSeenAt ?? DateTimeOffset.MinValue }.Max()));
    }

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value?.Trim(), maximum) ?? string.Empty;

    private static string? Optional(string? value, int maximum) => string.IsNullOrWhiteSpace(value) ? null : CatalogAttributeService.Short(value.Trim(), maximum);
}
