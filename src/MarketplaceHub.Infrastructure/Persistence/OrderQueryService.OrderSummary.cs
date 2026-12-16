using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.InvoiceLabelPolicy;
using static MarketplaceHub.Infrastructure.Persistence.OrderSnapshotReader;
using static MarketplaceHub.Infrastructure.Persistence.SalesResults;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class OrderQueryService
{
    // The tabs the order summary counts; "ALL" is the list without a status tab.
    internal static readonly string[] OrderSummaryTabs = ["ALL", "NEW", "PROCESSING", "SHIPPED", "DELIVERED", "RESENT", "ON_HOLD", "CANCELLED",
        "RETURNED", "RETURN_IN_TRANSIT", "PARTIALLY_CANCELLED", "MANUAL_REVIEW", "PENDING", "UNVERIFIED", "PAYMENT_PENDING", "UNDELIVERED", "LATE"];

    public Task<OrderSummaryView> OrderSummaryAsync(Guid tenantId, string? platform, CancellationToken cancellationToken) =>
        OrderSummaryAsync(tenantId, new OrderListQuery(Platform: platform), cancellationToken);

    // A cached answer per tenant, filters and tab set. Every open panel page polls the menu counter; without
    // this, identical counts ran side by side and their memory took the database over its limit (live
    // 20 Oct 2026: PostgreSQL killed by the out-of-memory killer while several 15-tab counts ran).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, string Stamp, OrderSummaryView View)> OrderSummaryCache = new();
    // One lock per key while a count of that key runs or waits; it leaves with its last user (KeyedAsyncLock).
    private static readonly KeyedAsyncLock OrderSummaryGates = new();
    internal static int OrderSummaryGatesInUse => OrderSummaryGates.Count;
    // An answer is reused while no order or package of the tenant changed (a cheap stamp read), at most this long.
    // The full count takes seconds on live data (8 s on 20 Oct 2026), so it runs again only after a change.
    internal static readonly TimeSpan OrderSummaryCacheLifetime = TimeSpan.FromMinutes(5);

    // Each counter is the number of distinct orders its tab lists for the same filters (date,
    // search, platform, cargo, invoice, label): the tab query itself, counted once per tab. Only the requested tabs are
    // counted.
    public Task<OrderSummaryView> OrderSummaryAsync(Guid tenantId, OrderListQuery options, CancellationToken cancellationToken, IReadOnlyCollection<string>? tabs = null, bool allowCached = false) =>
        OrderSummaryAsync(tenantId, options, cancellationToken, tabs, allowCached, stamp: null);

    // The Siparişler page's one summary read (PRF-002): the list's counters and the two unfiltered cards it used to read
    // in two more requests. Each card goes through OrderSummaryAsync with its own query, exactly as its own request would
    // (same counts, same cache entry), and the three share one read of the change stamp.
    public async Task<OrderSummaryView> OrderSummaryWithCardsAsync(Guid tenantId, OrderListQuery options, IReadOnlyCollection<string>? tabs, OrderListQuery resentCard, OrderListQuery microCard, CancellationToken cancellationToken)
    {
        Task<string>? stamp = null;
        Task<string> Stamp() => stamp ??= OrderSummaryStampAsync(tenantId, cancellationToken);
        var list = await OrderSummaryAsync(tenantId, options, cancellationToken, tabs, allowCached: true, Stamp);
        var resent = await OrderSummaryAsync(tenantId, resentCard, cancellationToken, ["RESENT"], allowCached: true, Stamp);
        var micro = await OrderSummaryAsync(tenantId, microCard, cancellationToken, ["PENDING"], allowCached: true, Stamp);
        return list with { Cards = new OrderSummaryCardsView(resent.Resent, resent.ResentByConnection, resent.ResentExchangeByConnection, micro.MicroExport, micro.MicroExportCountries) };
    }

    // stamp: the change stamp a caller already read for this request (OrderSummaryWithCardsAsync), else read here.
    private async Task<OrderSummaryView> OrderSummaryAsync(Guid tenantId, OrderListQuery options, CancellationToken cancellationToken, IReadOnlyCollection<string>? tabs, bool allowCached, Func<Task<string>>? stamp)
    {
        var requested = tabs is null ? OrderSummaryTabs : OrderSummaryTabs.Where(tab => tabs.Contains(tab, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (requested.Length == 0) requested = OrderSummaryTabs;
        // The micro-export count and its countries are read only by the card, which asks for one tab by name over the
        // micro-export orders (OrderMicroExportRules): the pending ones (PENDING). The tab counters skip them.
        var includeMicro = options.MicroExport == true && tabs is not null && requested.Length == 1;
        if (!allowCached) return await CountOrderSummaryAsync(tenantId, options, requested, includeMicro, cancellationToken);
        // SIPARIS-STOK-4: the Geciken tab moves with the clock (an order passes its ship-by time with no change to stamp),
        // so it is counted fresh on every call; the other tabs keep their cached answer.
        if (requested.Contains("LATE"))
        {
            if (requested.Length == 1) return await CountOrderSummaryAsync(tenantId, options, requested, includeMicro, cancellationToken);
            // The cached tabs (when counted again) and the Geciken tab share one match of the search term.
            Task<Func<OrderListQuery, IQueryable<Order>>>? matched = null;
            Task<Func<OrderListQuery, IQueryable<Order>>> SharedOrders() => matched ??= SummaryOrdersAsync(tenantId, options, cancellationToken);
            var others = await CachedOrderSummaryAsync(tenantId, options, requested.Where(tab => tab != "LATE").ToArray(), includeMicro: false, cancellationToken, SharedOrders, stamp);
            var late = await CountOrderSummaryAsync(tenantId, options, ["LATE"], includeMicro: false, cancellationToken, SharedOrders);
            return others with { Late = late.Late, LateByConnection = late.LateByConnection };
        }
        return await CachedOrderSummaryAsync(tenantId, options, requested, includeMicro, cancellationToken, stampOf: stamp);
    }

    private async Task<OrderSummaryView> CachedOrderSummaryAsync(Guid tenantId, OrderListQuery options, string[] requested, bool includeMicro,
        CancellationToken cancellationToken, Func<Task<Func<OrderListQuery, IQueryable<Order>>>>? summaryOrders = null,
        Func<Task<string>>? stampOf = null)
    {
        // Everything the answer depends on: the same tabs and filters with and without the micro-export detail (ALL asked
        // alone, or beside LATE) are two answers.
        var key = $"{tenantId:N}|{string.Join(',', requested)}|{includeMicro}|{JsonSerializer.Serialize(options)}";
        var stamp = stampOf is null ? await OrderSummaryStampAsync(tenantId, cancellationToken) : await stampOf();
        if (OrderSummaryCache.TryGetValue(key, out var cached) && cached.Stamp == stamp && DateTimeOffset.UtcNow - cached.At < OrderSummaryCacheLifetime) return cached.View;
        using (await OrderSummaryGates.AcquireAsync(key, cancellationToken))
        {
            // A request that waited behind an identical one takes its answer.
            if (OrderSummaryCache.TryGetValue(key, out cached) && cached.Stamp == stamp && DateTimeOffset.UtcNow - cached.At < OrderSummaryCacheLifetime) return cached.View;
            var view = await CountOrderSummaryAsync(tenantId, options, requested, includeMicro, cancellationToken, summaryOrders);
            if (OrderSummaryCache.Count > 1000) OrderSummaryCache.Clear();
            OrderSummaryCache[key] = (DateTimeOffset.UtcNow, stamp, view);
            return view;
        }
    }

    // Changes of the tenant's orders (a label print too: it sets LabelPrintedAt without touching UpdatedAt), packages,
    // return claims, invoices and their deliveries, or connections: any of them can move a counter (SIPARIS-STOK-4).
    // Read in one round trip. It was eight reads, one after the other, on every summary and facets request (live 16 Dec
    // 2026: the stamp is all a cached summary costs, 34 ms median for the request; 3 293 stamps in five days). The same
    // tables, columns and aggregates as OrderSummaryStampByTableAsync, which the tests hold it against.
    internal async Task<string> OrderSummaryStampAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var read = await db.Database.SqlQuery<string>($"""
            SELECT concat_ws('|',
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') || ':' || coalesce(extract(epoch FROM max("LabelPrintedAt"))::text, '') FROM sales.orders WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') FROM sales.shipment_packages WHERE "TenantId" = {tenantId}),
                (SELECT coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') FROM sales.return_claims WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') || ':' || coalesce(sum("Version"), 0) FROM billing.invoices WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') FROM billing.marketplace_delivery_states WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("CompletedAt"))::text, '') FROM billing.marketplace_deliveries WHERE "TenantId" = {tenantId}),
                (SELECT coalesce(sum("Version"), 0)::text FROM integration.platform_connections WHERE "TenantId" = {tenantId}),
                (SELECT count(*) || ':' || coalesce(extract(epoch FROM max("UpdatedAt"))::text, '') || ':' || coalesce(sum("Version"), 0) FROM sales.manual_resends WHERE "TenantId" = {tenantId})) AS "Value"
            """).ToListAsync(cancellationToken);
        return $"{read.Single()}|{timeProvider.GetUtcNow():yyyyMMddHH}";
    }

    // The stamp read table by table, as it was: never a request's path, the reference OrderSummaryStampAsync is tested against
    // (each changes exactly when the other does).
    internal async Task<string> OrderSummaryStampByTableAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var orders = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt), LabelPrinted = group.Max(x => x.LabelPrintedAt) }).SingleOrDefaultAsync(cancellationToken);
        var packages = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt) }).SingleOrDefaultAsync(cancellationToken);
        var claims = await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId).MaxAsync(x => (DateTimeOffset?)x.UpdatedAt, cancellationToken);
        var invoices = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt), Versions = group.Sum(x => x.Version) }).SingleOrDefaultAsync(cancellationToken);
        var deliveryStates = await db.MarketplaceDeliveryStates.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt) }).SingleOrDefaultAsync(cancellationToken);
        var deliveries = await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Completed = group.Max(x => x.CompletedAt) }).SingleOrDefaultAsync(cancellationToken);
        var connections = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId).SumAsync(x => (long)x.Version, cancellationToken);
        return $"{orders?.Count}|{orders?.Changed:O}|{orders?.LabelPrinted:O}|{packages?.Count}|{packages?.Changed:O}|{claims:O}"
            + $"|{invoices?.Count}|{invoices?.Changed:O}|{invoices?.Versions}|{deliveryStates?.Count}|{deliveryStates?.Changed:O}|{deliveries?.Count}|{deliveries?.Completed:O}"
            + $"|{connections}|{timeProvider.GetUtcNow():yyyyMMddHH}"
            + await ManualResendStampAsync(tenantId, cancellationToken);
    }

    // The hand-added re-shipments move the Yeniden Gönderimler counter (added, removed, marked shipped).
    private async Task<string> ManualResendStampAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var manual = await db.ManualResends.AsNoTracking().Where(x => x.TenantId == tenantId).GroupBy(_ => 1)
            .Select(group => new { Count = group.Count(), Changed = group.Max(x => (DateTimeOffset?)x.UpdatedAt), Versions = group.Sum(x => x.Version) }).SingleOrDefaultAsync(cancellationToken);
        return $"|{manual?.Count}|{manual?.Changed:O}|{manual?.Versions}";
    }

    // summaryOrders: the orders a caller already matched for the same options (SummaryOrdersAsync), shared between counts.
    private async Task<OrderSummaryView> CountOrderSummaryAsync(Guid tenantId, OrderListQuery options, string[] requested, bool includeMicro,
        CancellationToken cancellationToken, Func<Task<Func<OrderListQuery, IQueryable<Order>>>>? summaryOrders = null)
    {
        // One small query per tab, one after the other. They were one query of 16 tab queries joined by UNION ALL: EF
        // compiles such a query the first time it meets it, and the union took 9-12 s on live right after every deploy
        // (18 s on a seeded copy, where the 16 tab queries alone compile in under 0.5 s together and count in ~130 ms).
        var orders = summaryOrders is null ? await SummaryOrdersAsync(tenantId, options, cancellationToken) : await summaryOrders();
        // A tab whose figures go beyond the count (the stores, products and cargo companies the cards show) reads its orders once,
        // as (id, store), and takes the count and every figure from that list: its orders were matched by the full tab query once
        // for the count and again for each figure (28 queries for a summary, 11 of them repeats; live 11 Dec 2026: the tab
        // query is the expensive part, the figures from a few hundred ids are not). The tab's list is a few hundred orders at most.
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var members = new Dictionary<string, TabMember[]>(StringComparer.Ordinal);
        // The micro-export card counts them in the one tab it asked for, under the same filters: its count is the number of
        // the orders it reads for their countries (the same query; it was run twice, once to count).
        var (micro, microCountries) = includeMicro ? await MicroExportCountsAsync(tenantId, orders, options with { Status = requested[0] }, cancellationToken) : (0, null);
        foreach (var tab in requested)
        {
            if (includeMicro) counts[tab] = micro;
            else if (ReadsItsOrders(tab, options))
            {
                members[tab] = await TabMembersAsync(orders, options, tab, cancellationToken);
                counts[tab] = members[tab].Length;
            }
            else counts[tab] = await orders(options with { Status = tab }).CountAsync(cancellationToken);
        }
        int Count(string tab) => counts.GetValueOrDefault(tab);
        // The Geciken card's stores (the late orders per store), and the Yeniden Gönderim card's, which asks for the RESENT
        // tab over the resends not handed to the carrier (resentNotShipped=true); the tab counters skip them otherwise.
        var lateStores = members.TryGetValue("LATE", out var late) ? OrdersByConnection(late) : null;
        var resentStores = members.TryGetValue("RESENT", out var resent) ? OrdersByConnection(resent) : null;
        // Of those, the exchanges whose package is not known to be handed to the carrier (the card's hover says what it counts).
        var resentExchangeStores = resent is null ? null : await ResentExchangeStoresAsync(tenantId, resent, cancellationToken);
        async Task<T?> From<T>(string tab, Func<TabMember[], Task<T>> read) where T : class => members.TryGetValue(tab, out var tabMembers) ? await read(tabMembers) : null;
        var newUnits = await From("NEW", tabMembers => TabUnitsByConnectionAsync(tenantId, tabMembers, cancellationToken));
        var processingUnits = await From("PROCESSING", tabMembers => TabUnitsByConnectionAsync(tenantId, tabMembers, cancellationToken));
        var newByCargo = await From("NEW", tabMembers => TabByCargoAsync(tenantId, tabMembers, cancellationToken));
        var processingByCargo = await From("PROCESSING", tabMembers => TabByCargoAsync(tenantId, tabMembers, cancellationToken));
        var pendingUnits = await From("PENDING", tabMembers => TabUnitsByConnectionAsync(tenantId, tabMembers, cancellationToken));
        return new OrderSummaryView(Count("ALL"), Count("NEW"), Count("PROCESSING"), Count("SHIPPED"), Count("DELIVERED"), Count("RESENT"), Count("ON_HOLD"),
            Count("CANCELLED"), Count("RETURNED"), Count("RETURN_IN_TRANSIT"), Count("PARTIALLY_CANCELLED"), Count("MANUAL_REVIEW"),
                Count("PENDING"), Count("UNVERIFIED"), Count("PAYMENT_PENDING"), Count("UNDELIVERED"), Count("LATE"), micro, microCountries,
                newUnits, processingUnits,
            lateStores ?? (requested.Contains("LATE") && !includeMicro ? new Dictionary<string, int>() : null), resentStores,
            newByCargo, processingByCargo,
            members.TryGetValue("NEW", out var newOrders) ? OrdersByConnection(newOrders) : null,
            members.TryGetValue("PROCESSING", out var processingOrders) ? OrdersByConnection(processingOrders) : null,
            members.TryGetValue("PENDING", out var pendingOrders) ? OrdersByConnection(pendingOrders) : null,
            pendingUnits,
            resentExchangeStores);
    }

    // The tabs whose summary figures come with the orders behind the count: Yeni, İşleme Alınanlar, Bekleyen and Geciken
    // always (their stores, products and cargo companies feed the cards and badges), Yeniden Gönderim for the card that asks
    // for the resends not handed to the carrier.
    private static bool ReadsItsOrders(string tab, OrderListQuery options) =>
        tab is "NEW" or "PROCESSING" or "PENDING" or "LATE" || tab == "RESENT" && options.ResentNotShipped == true;

    private readonly record struct TabMember(Guid Id, Guid ConnectionId);

    // The orders a tab lists under the same filters, as (id, store): one read of the tab query.
    private static async Task<TabMember[]> TabMembersAsync(Func<OrderListQuery, IQueryable<Order>> tabOrders, OrderListQuery options, string tab, CancellationToken cancellationToken) =>
        [.. (await tabOrders(options with { Status = tab }).Select(order => new { order.Id, order.ConnectionId }).ToListAsync(cancellationToken)).Select(row => new TabMember(row.Id, row.ConnectionId))];


    // The orders a counter counts: the list's filters with the counter's own (its tab, the micro-export card's). A search
    // term is matched once, over the list without a tab, and the counters take its orders: it is one more filter of every
    // counter, so they count the same orders. Matched in each tab query instead, the customer-snapshot pattern ran over
    // every order once per tab: 2-7 s per summary on live (19 and 23 Nov 2026), 1.3-3.5 s on a seeded copy.
    private async Task<Func<OrderListQuery, IQueryable<Order>>> SummaryOrdersAsync(Guid tenantId, OrderListQuery options, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Search)) return tabOptions => FilteredOrders(tenantId, tabOptions with { Sort = null });
        var matched = await FilteredOrders(tenantId, options with { Status = null, Sort = null }, keepManualResends: true).Select(order => order.Id).ToListAsync(cancellationToken);
        return tabOptions => FilteredOrders(tenantId, tabOptions with { Search = null, Sort = null }).Where(order => matched.Contains(order.Id));
    }

    // The orders a tab lists under the same filters by the cargo company of their current package, with their products.
    private async Task<IReadOnlyList<OrderCargoCountView>> TabByCargoAsync(Guid tenantId, TabMember[] members, CancellationToken cancellationToken)
    {
        var orderIds = members.Select(member => member.Id).ToArray();
        var pairs = orderIds.Length == 0 ? [] : await CurrentShipmentPackages()
            .Where(package => package.TenantId == tenantId && orderIds.Contains(package.OrderId))
            .Select(package => new { package.OrderId, Cargo = package.CargoProviderExternalId ?? "" })
            .Distinct().ToListAsync(cancellationToken);
        var units = orderIds.Length == 0 ? [] : await db.OrderLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId && orderIds.Contains(line.OrderId))
            .GroupBy(line => line.OrderId)
            .Select(grouped => new { OrderId = grouped.Key, Units = grouped.Sum(line => line.OrderedQuantity > line.CancelledQuantity ? line.OrderedQuantity - line.CancelledQuantity : 0m) })
            .ToDictionaryAsync(x => x.OrderId, x => x.Units, cancellationToken);
        var known = pairs.Select(x => x.OrderId).ToHashSet();
        var rows = pairs.Select(x => (x.OrderId, Cargo: x.Cargo.Trim()))
            .Concat(units.Keys.Where(id => !known.Contains(id)).Select(id => (OrderId: id, Cargo: "")));
        return rows.GroupBy(x => x.Cargo)
            .Select(group => { var ids = group.Select(x => x.OrderId).Distinct().ToList(); return new OrderCargoCountView(group.Key, ids.Count, ids.Sum(id => units.GetValueOrDefault(id))); })
            .OrderByDescending(x => x.Orders).ThenBy(x => x.Cargo, StringComparer.Ordinal).ToList();
    }
    // The orders a tab lists under the same filters, per store.
    private static IReadOnlyDictionary<string, int> OrdersByConnection(TabMember[] members) =>
        members.GroupBy(member => member.ConnectionId).ToDictionary(group => group.Key.ToString("D"), group => group.Count());

    // The products of the orders a tab (Yeni, İşleme Alınanlar, Bekleyen) lists under the same filters, per store: each line's
    // ordered quantity less what was cancelled of it (the rule of the overview's Bekleyen Ürün Adedi).
    private async Task<IReadOnlyDictionary<string, decimal>> TabUnitsByConnectionAsync(Guid tenantId, TabMember[] members, CancellationToken cancellationToken)
    {
        if (members.Length == 0) return new Dictionary<string, decimal>();
        var orderIds = members.Select(member => member.Id).ToArray();
        var lines = await db.OrderLines.AsNoTracking()
            .Where(line => line.TenantId == tenantId && orderIds.Contains(line.OrderId))
            .Select(line => new { line.OrderId, Units = line.OrderedQuantity > line.CancelledQuantity ? line.OrderedQuantity - line.CancelledQuantity : 0m })
            .ToListAsync(cancellationToken);
        var storeOf = members.ToDictionary(member => member.Id, member => member.ConnectionId);
        return lines.GroupBy(line => storeOf[line.OrderId]).ToDictionary(group => group.Key.ToString("D"), group => group.Sum(line => line.Units));
    }

    // Of the Yeniden Gönderim card's orders, per store, those with an exchange whose package is not known to be handed to the carrier.
    private async Task<IReadOnlyDictionary<string, int>> ResentExchangeStoresAsync(Guid tenantId, TabMember[] members, CancellationToken cancellationToken)
    {
        if (members.Length == 0) return new Dictionary<string, int>();
        var orderIds = members.Select(member => member.Id).ToArray();
        var exchangeOrderIds = await db.ReturnClaims.Where(ExchangeResendRules.NotShipped(db))
            .Where(claim => claim.TenantId == tenantId && orderIds.Contains(claim.OrderId) && claim.Status != ReturnClaimStatus.Cancelled
                && claim.CustomerRequest == ReturnCustomerRequestPolicy.Change
                && (claim.ReplacementPackageId != null || claim.ResolvedWith == ReturnCustomerRequestPolicy.Change))
            .Select(claim => claim.OrderId).Distinct().ToListAsync(cancellationToken);
        var storeOf = members.ToDictionary(member => member.Id, member => member.ConnectionId);
        return exchangeOrderIds.GroupBy(id => storeOf[id]).ToDictionary(group => group.Key.ToString("D"), group => group.Count());
    }

    // The tab's orders under the list's other filters first (the micro-export filter is one more condition on each order,
    // OrderListQuery.MicroExport), then the rule over those only (OrderMicroExportRules.IdsAmong). As one query the rule
    // decoded every order's snapshot of the tenant: 205 ms of the 209 ms count on live (13 Dec 2026), the tab alone 30-45 ms.
    private async Task<(int Count, IReadOnlyDictionary<string, int> Countries)> MicroExportCountsAsync(Guid tenantId, Func<OrderListQuery, IQueryable<Order>> tabOrders, OrderListQuery options, CancellationToken cancellationToken)
    {
        var candidates = await tabOrders(options with { MicroExport = null }).Select(order => order.Id).ToArrayAsync(cancellationToken);
        if (candidates.Length == 0) return (0, new Dictionary<string, int>());
        var microIds = OrderMicroExportRules.IdsAmong(db, tenantId, MicroExportState.MicroExport, candidates);
        var rows = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && microIds.Contains(order.Id))
            .Select(order => new { order.InvoiceAddressSnapshotJson, order.StoreFrontCode }).ToListAsync(cancellationToken);
        return (rows.Count, MicroExportCountryCounts(rows.Select(row => (row.InvoiceAddressSnapshotJson, row.StoreFrontCode))));
    }

    // Micro-export orders per country, the country the row's flag shows (the invoice address's, else the storefront's).
    // An order whose country is not known (a domestic address and storefront) is listed as "".
    internal static IReadOnlyDictionary<string, int> MicroExportCountryCounts(IEnumerable<(string InvoiceAddressJson, string? StoreFrontCode)> orders) => orders
        .GroupBy(order => MicroExportCountry(order.InvoiceAddressJson, order.StoreFrontCode) ?? "")
        .ToDictionary(group => group.Key, group => group.Count());

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, string Stamp, OrderFacetsView View)> OrderFacetsCache = new();

    // The orders each platform and cargo choice would list: the list's filters, status tab included, without the
    // column's own choice. A cargo counts the orders with a current package of that provider, as its filter does.
    public async Task<OrderFacetsView> OrderFacetsAsync(Guid tenantId, OrderListQuery options, CancellationToken cancellationToken)
    {
        var key = $"{tenantId:N}|{JsonSerializer.Serialize(options with { Sort = null })}";
        var stamp = await OrderSummaryStampAsync(tenantId, cancellationToken);
        if (OrderFacetsCache.TryGetValue(key, out var cached) && cached.Stamp == stamp && DateTimeOffset.UtcNow - cached.At < OrderSummaryCacheLifetime) return cached.View;

        var byPlatform = FilteredOrders(tenantId, options with { Platform = null, Platforms = null, Sort = null });
        var platforms = await byPlatform
            .Join(db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId), order => order.ConnectionId, connection => connection.Id, (_, connection) => connection.PlatformCode)
            .GroupBy(code => code).Select(group => new { Code = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Code, row => row.Count, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var byCargo = FilteredOrders(tenantId, options with { Cargo = null, Sort = null });
        var cargos = await CurrentShipmentPackages()
            .Where(package => package.TenantId == tenantId && package.CargoProviderExternalId != null && package.CargoProviderExternalId != ""
                && byCargo.Any(order => order.Id == package.OrderId))
            .Select(package => new { package.OrderId, Cargo = package.CargoProviderExternalId! }).Distinct()
            .GroupBy(row => row.Cargo).Select(group => new { Cargo = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.Cargo, row => row.Count, StringComparer.Ordinal, cancellationToken);
        var view = new OrderFacetsView(platforms, cargos);
        if (OrderFacetsCache.Count > 1000) OrderFacetsCache.Clear();
        OrderFacetsCache[key] = (DateTimeOffset.UtcNow, stamp, view);
        return view;
    }
}
