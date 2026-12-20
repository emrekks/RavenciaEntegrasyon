using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 11 Dec 2026: a summary tab that carries figures beside its count (Yeni, İşleme Alınanlar, Bekleyen, Geciken, and the Yeniden
// Gönderim card) reads its orders once, as (id, store), and takes the count and the figures from that list. They were each
// a query of their own over the whole tab predicate. The figures are what the owner reads on the cards, so this holds the new
// summary to the old per-figure queries, kept below as the reference, over a mix of stores, statuses, split and cancelled
// packages, hand-added and exchange resends, orders without lines or packages, and every filter the page sends.
[Collection("postgres-integration")]
public sealed class OrderSummaryFiguresEquivalencePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly string[] AllTabs = ["ALL", "NEW", "PROCESSING", "SHIPPED", "DELIVERED", "RESENT", "ON_HOLD", "CANCELLED", "RETURNED", "RETURN_IN_TRANSIT", "PARTIALLY_CANCELLED", "MANUAL_REVIEW", "PENDING", "UNVERIFIED", "PAYMENT_PENDING", "UNDELIVERED", "LATE"];

    [PostgreSqlFact]
    public async Task EveryFigureBesideACount_EqualsTheOldPerFigureQuery_UnderEveryFilter()
    {
        var tenantId = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = Service(db);
            var queries = new[]
            {
                new OrderListQuery(), new OrderListQuery(Search: "Ayşe"), new OrderListQuery(Search: "elbise"), new OrderListQuery(Platform: "TRENDYOL"), new OrderListQuery(Platforms: ["HEPSIBURADA", "SHOPIFY"]),
                new OrderListQuery(Cargo: "ARAS"), new OrderListQuery(LabelPrinted: false), new OrderListQuery(DateFrom: DateTimeOffset.UtcNow.AddDays(-20)), new OrderListQuery(Listing: "OPEN"),
            };
            var seenFigures = 0;
            foreach (var query in queries)
            {
                foreach (var withResentCard in new[] { false, true })
                {
                    var options = query with { ResentNotShipped = withResentCard ? true : null };
                    var summary = await service.OrderSummaryAsync(tenantId, options, CancellationToken.None);
                    seenFigures += await AssertFiguresAsync(db, service, tenantId, options, summary, withResentCard);
                    // Counters stay the lists' totals.
                    foreach (var tab in AllTabs)
                        Assert.True(Counter(summary, tab) == (await service.OrdersAsync(tenantId, 500, 1, null, options with { Status = tab }, CancellationToken.None)).TotalCount, $"{tab} counter differs from its list total");
                }
                // A single-tab request (the cards and badges ask for one) and the micro-export card's detail.
                foreach (var tab in new[] { "NEW", "PROCESSING", "PENDING", "LATE" })
                {
                    var single = await service.OrderSummaryAsync(tenantId, query, CancellationToken.None, [tab]);
                    Assert.Equal(Counter(await service.OrderSummaryAsync(tenantId, query, CancellationToken.None), tab), Counter(single, tab));
                }
                var micro = await service.OrderSummaryAsync(tenantId, query with { MicroExport = true }, CancellationToken.None, ["PENDING"]);
                Assert.Null(micro.PendingByConnection);
                Assert.Null(micro.PendingUnitsByConnection);
            }
            Assert.True(seenFigures > 0, "the seed produced no figure to compare");
        }
        finally { await CleanAsync(tenantId); }
    }

    // The tab predicate (the orders table with the tab's rule) runs once per tab: the stores, products and cargo companies beside
    // a count come from the tab's own list of ids, not from the predicate again.
    [PostgreSqlFact]
    public async Task EachTabsPredicateRunsOnce_AndItsFiguresAreReadByTheOrdersIds()
    {
        var tenantId = await SeedAsync();
        try
        {
            var capture = new CommandCapture();
            await using var db = fixture.CreateContextWith(capture);
            var summary = await Service(db).OrderSummaryAsync(tenantId, new OrderListQuery(ResentNotShipped: true), CancellationToken.None);
            Assert.True(summary.New > 0 && summary.Pending > 0 && summary.Late > 0 && summary.Resent > 0);
            Assert.Equal(AllTabs.Length, capture.Commands.Count(command => System.Text.RegularExpressions.Regex.IsMatch(command, @"FROM sales\.orders AS o\b")));
        }
        finally { await CleanAsync(tenantId); }
    }

    private sealed class CommandCapture : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override System.Data.Common.DbDataReader ReaderExecuted(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, System.Data.Common.DbDataReader result)
        {
            Commands.Add(command.CommandText);
            return result;
        }

        public override ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private static int Counter(OrderSummaryView summary, string tab) => tab switch
    {
        "ALL" => summary.All,
        "NEW" => summary.New,
        "PROCESSING" => summary.Processing,
        "SHIPPED" => summary.Shipped,
        "DELIVERED" => summary.Delivered,
        "RESENT" => summary.Resent,
        "ON_HOLD" => summary.OnHold,
        "CANCELLED" => summary.Cancelled,
        "RETURNED" => summary.Returned,
        "RETURN_IN_TRANSIT" => summary.ReturnInTransit,
        "PARTIALLY_CANCELLED" => summary.PartiallyCancelled,
        "MANUAL_REVIEW" => summary.ManualReview,
        "PENDING" => summary.Pending,
        "UNVERIFIED" => summary.Unverified,
        "PAYMENT_PENDING" => summary.PaymentPending,
        "UNDELIVERED" => summary.Undelivered,
        _ => summary.Late,
    };

    // The summary's figures against the old queries; returns how many non-empty figures were compared.
    private static async Task<int> AssertFiguresAsync(AppDbContext db, MarketplaceSalesService service, Guid tenantId, OrderListQuery options, OrderSummaryView summary, bool resentCard)
    {
        IQueryable<Order> Tab(string tab) => service.FilteredOrders(tenantId, options with { Status = tab, Sort = null });
        var compared = 0;
        void Same<T>(string name, IReadOnlyDictionary<string, T>? actual, IReadOnlyDictionary<string, T> expected)
        {
            Assert.True(actual is not null, $"{name} is missing");
            Assert.True(expected.OrderBy(x => x.Key).SequenceEqual(actual!.OrderBy(x => x.Key)), $"{name}: expected [{string.Join(", ", expected.Select(x => $"{x.Key}={x.Value}"))}] got [{string.Join(", ", actual!.Select(x => $"{x.Key}={x.Value}"))}]");
            if (expected.Count > 0) compared++;
        }
        Same("NewByConnection", summary.NewByConnection, await OldByConnection(Tab("NEW")));
        Same("ProcessingByConnection", summary.ProcessingByConnection, await OldByConnection(Tab("PROCESSING")));
        Same("PendingByConnection", summary.PendingByConnection, await OldByConnection(Tab("PENDING")));
        Same("LateByConnection", summary.LateByConnection, await OldByConnection(Tab("LATE")));
        Same("NewUnitsByConnection", summary.NewUnitsByConnection, await OldUnits(db, Tab("NEW")));
        Same("ProcessingUnitsByConnection", summary.ProcessingUnitsByConnection, await OldUnits(db, Tab("PROCESSING")));
        Same("PendingUnitsByConnection", summary.PendingUnitsByConnection, await OldUnits(db, Tab("PENDING")));
        foreach (var (name, actual, tab) in new[] { ("NewByCargo", summary.NewByCargo, "NEW"), ("ProcessingByCargo", summary.ProcessingByCargo, "PROCESSING") })
        {
            var expected = await OldCargo(db, service, tenantId, Tab(tab));
            Assert.True(actual is not null, $"{name} is missing");
            Assert.True(expected.SequenceEqual(actual!), $"{name}: expected [{string.Join(", ", expected.Select(x => $"{x.Cargo}:{x.Orders}:{x.Units}"))}] got [{string.Join(", ", actual!.Select(x => $"{x.Cargo}:{x.Orders}:{x.Units}"))}]");
            if (expected.Count > 0) compared++;
        }
        if (resentCard)
        {
            Same("ResentByConnection", summary.ResentByConnection, await OldByConnection(Tab("RESENT")));
            Same("ResentExchangeByConnection", summary.ResentExchangeByConnection, await OldExchange(db, Tab("RESENT")));
        }
        else
        {
            Assert.Null(summary.ResentByConnection);
            Assert.Null(summary.ResentExchangeByConnection);
        }
        return compared;
    }

    // The queries as they were before the tab's orders were read once: one per figure, over the whole tab predicate.
    private static async Task<Dictionary<string, int>> OldByConnection(IQueryable<Order> orders) => await orders
        .GroupBy(order => order.ConnectionId).Select(group => new { ConnectionId = group.Key, Count = group.Count() })
        .ToDictionaryAsync(row => row.ConnectionId.ToString("D"), row => row.Count);

    private static async Task<Dictionary<string, decimal>> OldUnits(AppDbContext db, IQueryable<Order> orders)
    {
        var rows = await (
            from order in orders
            join line in db.OrderLines.AsNoTracking() on new { order.TenantId, OrderId = order.Id } equals new { line.TenantId, line.OrderId }
            group line by order.ConnectionId into grouped
            select new { ConnectionId = grouped.Key, Units = grouped.Sum(line => line.OrderedQuantity > line.CancelledQuantity ? line.OrderedQuantity - line.CancelledQuantity : 0m) })
            .ToListAsync();
        return rows.ToDictionary(row => row.ConnectionId.ToString("D"), row => row.Units);
    }

    private static async Task<List<OrderCargoCountView>> OldCargo(AppDbContext db, MarketplaceSalesService service, Guid tenantId, IQueryable<Order> orders)
    {
        var pairs = await service.CurrentShipmentPackages()
            .Where(package => package.TenantId == tenantId && orders.Any(order => order.Id == package.OrderId))
            .Select(package => new { package.OrderId, Cargo = package.CargoProviderExternalId ?? "" })
            .Distinct().ToListAsync();
        var units = await (from order in orders
                           join line in db.OrderLines.AsNoTracking() on new { order.TenantId, OrderId = order.Id } equals new { line.TenantId, line.OrderId }
                           group line by order.Id into grouped
                           select new { OrderId = grouped.Key, Units = grouped.Sum(line => line.OrderedQuantity > line.CancelledQuantity ? line.OrderedQuantity - line.CancelledQuantity : 0m) })
            .ToDictionaryAsync(x => x.OrderId, x => x.Units);
        var known = pairs.Select(x => x.OrderId).ToHashSet();
        var rows = pairs.Select(x => (x.OrderId, Cargo: CargoCompanies.Name(x.Cargo) ?? ""))
            .Concat(units.Keys.Where(id => !known.Contains(id)).Select(id => (OrderId: id, Cargo: "")));
        return rows.GroupBy(x => x.Cargo, StringComparer.OrdinalIgnoreCase)
            .Select(group => { var ids = group.Select(x => x.OrderId).Distinct().ToList(); return new OrderCargoCountView(group.Key, ids.Count, ids.Sum(id => units.GetValueOrDefault(id))); })
            .OrderByDescending(x => x.Orders).ThenBy(x => x.Cargo, StringComparer.Ordinal).ToList();
    }

    private static async Task<Dictionary<string, int>> OldExchange(AppDbContext db, IQueryable<Order> orders)
    {
        var exchangeNotShipped = db.ReturnClaims.Where(ExchangeResendRules.NotShipped(db));
        return await orders
            .Where(order => exchangeNotShipped.Any(claim => claim.TenantId == order.TenantId && claim.OrderId == order.Id && claim.Status != ReturnClaimStatus.Cancelled
                && claim.CustomerRequest == ReturnCustomerRequestPolicy.Change
                && (claim.ReplacementPackageId != null || claim.ResolvedWith == ReturnCustomerRequestPolicy.Change)))
            .GroupBy(order => order.ConnectionId).Select(group => new { ConnectionId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(row => row.ConnectionId.ToString("D"), row => row.Count);
    }

    private MarketplaceSalesService Service(AppDbContext db) =>
        new(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

    // Five stores; per store a spread of tabs. Every order has a name and a product so the search finds some of them.
    private async Task<Guid> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"sf-{Guid.NewGuid():N}"[..16], DisplayName = "sf", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var stores = new[] { "TRENDYOL", "HEPSIBURADA", "SHOPIFY", "N11", "PAZARAMA" }.Select(code => new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = code, Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" }).ToArray();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(stores);
        var index = 0;
        Order Add(PlatformConnection store, string derived, ShipmentPackageStatus[] packages, string name = "Ayşe", string title = "Kadın Elbise", int lines = 1, decimal cancelled = 0, bool late = false, int daysAgo = 2, string[]? cargos = null)
        {
            index++;
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = store.Id,
                ExternalOrderId = $"sf-{index}",
                OrderNumber = $"SF{index}",
                Currency = "TRY",
                OrderedAt = now.AddDays(-daysAgo).AddMinutes(-index),
                LastRemoteModifiedAt = now.AddHours(-1),
                ShipmentDueAt = late ? now.AddHours(-3) : derived is "NEW" or "PROCESSING" ? now.AddDays(1) : null,
                CustomerSnapshotJson = $"{{\"customerFirstName\":\"{name}\"}}",
                ShipmentAddressSnapshotJson = $"{{\"fullName\":\"{name}\"}}",
                InvoiceAddressSnapshotJson = $"{{\"fullName\":\"{name}\"}}",
                DerivedStatus = derived,
                CreatedAt = now,
                UpdatedAt = now,
                Version = 1
            }.Derived();
            db.Orders.Add(order);
            for (var line = 0; line < lines; line++)
                db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = $"{index}-{line}", Sku = $"SF-{index}-{line}", TitleSnapshot = title, OrderedQuantity = 3, CancelledQuantity = line == 0 ? cancelled : 0, ShippedQuantity = derived is "DELIVERED" or "SHIPPED" ? 3 : 0, UnitPrice = 10m, VatRate = 20m, RawStatus = derived });
            for (var pack = 0; pack < packages.Length; pack++)
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, OrderId = order.Id, ExternalPackageId = $"sf-{index}-{pack}", Status = packages[pack], RawStatus = packages[pack].ToString(), CargoProviderExternalId = cargos is null ? (index % 2 == 0 ? "ARAS" : "YURTICI") : cargos[pack], StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            return order;
        }
        ReturnClaim Exchange(PlatformConnection store, Order order, string id, Action<ReturnClaim> shape)
        {
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, OrderId = order.Id, ExternalClaimId = id, Status = ReturnClaimStatus.Approved, RawStatus = "Accepted", CustomerRequest = ReturnCustomerRequestPolicy.Change, CreatedAt = now, UpdatedAt = now };
            shape(claim);
            db.ReturnClaims.Add(claim);
            return claim;
        }
        foreach (var store in stores)
        {
            var hepsiburada = store.PlatformCode == "HEPSIBURADA";
            Add(store, "NEW", [ShipmentPackageStatus.New], lines: 2, cancelled: 1);
            Add(store, "NEW", [ShipmentPackageStatus.New], name: "Mehmet", late: true, lines: 3);
            Add(store, "NEW", [ShipmentPackageStatus.New, ShipmentPackageStatus.Cancelled], name: "Mehmet", title: "Gömlek", cargos: ["ARAS", "YURTICI"]);
            Add(store, "NEW", [ShipmentPackageStatus.New, ShipmentPackageStatus.New], title: "Pantolon", cargos: ["ARAS", "MNG"]);
            Add(store, "NEW", [ShipmentPackageStatus.New], lines: 0);
            Add(store, "PROCESSING", [ShipmentPackageStatus.Processing], lines: 2);
            Add(store, "PROCESSING", [ShipmentPackageStatus.ReadyToShip], late: true);
            Add(store, "PARTIALLY_CANCELLED", [ShipmentPackageStatus.PartiallyCancelled], cancelled: 2);
            Add(store, "MANUAL_REVIEW", [ShipmentPackageStatus.ManualReview]);
            Add(store, "SHIPPED", [ShipmentPackageStatus.Shipped]);
            Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Zeynep", daysAgo: 12);
            Add(store, "CANCELLED", [ShipmentPackageStatus.Cancelled], cancelled: 3);
            Add(store, "RETURNED", [ShipmentPackageStatus.Returned], name: "Zeynep");
            Add(store, "ON_HOLD", [ShipmentPackageStatus.OnHold]);
            Add(store, "UNVERIFIED", []);
            // Without a package: a Hepsiburada order not packed yet is still listed under Yeni for a month, then drops out.
            Add(store, "NEW", [], daysAgo: 3);
            Add(store, "NEW", [], daysAgo: 45);
            // Resends: a package the marketplace named, an exchange claim naming its package, one with a tracking link (shipped), one marked made.
            var resend = Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Ayşe", title: "Kadın Elbise");
            db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, OrderId = resend.Id, ExternalPackageId = $"{resend.ExternalOrderId}-r", OriginExternalPackageId = $"{resend.ExternalOrderId}-0", CreatedBy = "resend", Status = ShipmentPackageStatus.New, RawStatus = "Created", CargoProviderExternalId = "ARAS", StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            Exchange(store, Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Mehmet"), $"x1-{index}", claim => claim.ReplacementPackageId = "9001");
            Exchange(store, Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Mehmet"), $"x2-{index}", claim => { claim.ReplacementPackageId = "9002"; claim.ReplacementCargoTrackingLink = "https://track/9002"; });
            Exchange(store, Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Zeynep"), $"x3-{index}", claim => claim.ResolvedWith = ReturnCustomerRequestPolicy.Change);
            Exchange(store, Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Zeynep"), $"x4-{index}", claim => { claim.ResolvedWith = ReturnCustomerRequestPolicy.Change; claim.ReplacementShippedAt = now; });
            // A Hepsiburada exchange whose exchange line shipped closes the exchange; a second exchange claim on the order leaves it open.
            var exchangeLine = Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Ayşe");
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = exchangeLine.Id, ExternalLineId = "x-line", Sku = "XL", TitleSnapshot = "Değişim", OrderedQuantity = 1, ShippedQuantity = 1, UnitPrice = 1m, VatRate = 20m, RawStatus = "Delivered", SourceSnapshotJson = "{\"creationReason\":\"ClaimChangeAccepted\"}" });
            Exchange(store, exchangeLine, $"x5-{index}", claim => claim.ResolvedWith = ReturnCustomerRequestPolicy.Change);
            var twoExchanges = Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Mehmet");
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = twoExchanges.Id, ExternalLineId = "x-line", Sku = "XL", TitleSnapshot = "Değişim", OrderedQuantity = 1, ShippedQuantity = 1, UnitPrice = 1m, VatRate = 20m, RawStatus = "Delivered", SourceSnapshotJson = "{\"creationReason\":\"ClaimChangeAccepted\"}" });
            Exchange(store, twoExchanges, $"x6-{index}", claim => claim.ResolvedWith = ReturnCustomerRequestPolicy.Change);
            Exchange(store, twoExchanges, $"x7-{index}", claim => claim.ResolvedWith = ReturnCustomerRequestPolicy.Change);
            // Hand-added resends, waiting and shipped (one on a stale unpackaged order that would be hidden otherwise).
            db.ManualResends.Add(new ManualResend { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = Add(store, "SHIPPED", [ShipmentPackageStatus.Shipped], name: "Ayşe").Id, CreatedAt = now, UpdatedAt = now });
            db.ManualResends.Add(new ManualResend { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = Add(store, "DELIVERED", [ShipmentPackageStatus.Delivered], name: "Mehmet").Id, CreatedAt = now, ShippedAt = now, UpdatedAt = now });
            if (hepsiburada) db.ManualResends.Add(new ManualResend { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = Add(store, "ON_HOLD", [], name: "Ayşe", daysAgo: 50).Id, CreatedAt = now, UpdatedAt = now });
            // Shopify: a status set by hand in the panel decides the tab, not the package.
            if (store.PlatformCode == "SHOPIFY")
            {
                var manual = Add(store, "PROCESSING", [ShipmentPackageStatus.New], name: "Ayşe");
                db.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = manual.Id, CanonicalStatus = "PROCESSING", RawStatus = "MANUAL_SHOPIFY_STATUS:PROCESSING", SourceEventId = $"m-{index}", OccurredAt = now, RecordedAt = now });
            }
        }
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task CleanAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualResends.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
