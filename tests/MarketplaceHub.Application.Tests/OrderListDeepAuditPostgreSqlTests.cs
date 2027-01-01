using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Deep audit 2026-10-20 S12, S13, S14, S29: every tab counter is the number of distinct orders its
// tab lists for the same filters, the new tabs count their orders, a split order shows its live
// package, and the order search ignores case the Turkish way.
[Collection("postgres-integration")]
public sealed class OrderListDeepAuditPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TabCountersEqualTheListTotalsForTheSameFilters()
    {
        var tenantId = await SeedAsync("ol-sum");
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var all = new OrderListQuery();
            var summary = await service.OrderSummaryAsync(tenantId, all, CancellationToken.None);

            foreach (var (tab, count) in new[] { ("ALL", summary.All), ("NEW", summary.New), ("PROCESSING", summary.Processing), ("SHIPPED", summary.Shipped), ("DELIVERED", summary.Delivered), ("CANCELLED", summary.Cancelled), ("MANUAL_REVIEW", summary.ManualReview), ("RETURNED", summary.Returned), ("UNDELIVERED", summary.Undelivered), ("PENDING", summary.Pending) })
            {
                var page = await service.OrdersAsync(tenantId, 50, 1, null, all with { Status = tab }, CancellationToken.None);
                Assert.True(page.TotalCount == count, $"{tab}: list {page.TotalCount}, counter {count}");
            }
            // The split order (one delivered, one new package) is one order, in Yeni and in Teslim Edildi.
            Assert.Equal(6, summary.All);
            Assert.Equal(3, summary.New);
            Assert.Equal(1, summary.Delivered);
            Assert.Equal(1, summary.ManualReview);
            Assert.Equal(1, summary.Undelivered);

            // The menu counter asks for one tab only: that counter matches, the others are not counted, and a cached
            // answer is the same.
            var menu = await service.OrderSummaryAsync(tenantId, all, CancellationToken.None, ["PENDING"], allowCached: true);
            Assert.Equal(summary.Pending, menu.Pending);
            Assert.Equal(0, menu.All);
            Assert.Equal(menu, await service.OrderSummaryAsync(tenantId, all, CancellationToken.None, ["PENDING"], allowCached: true));
            // The same answer carries the overview card's per-store split of those orders and their products: the
            // badge, the card and the tab read one count (owner, 6 Nov 2026: badge 13, card 12 at the same moment).
            Assert.NotNull(menu.PendingByConnection);
            Assert.Equal(menu.Pending, menu.PendingByConnection!.Values.Sum());
            Assert.NotNull(menu.PendingUnitsByConnection);
            var pendingOrders = service.FilteredOrders(tenantId, all with { Status = "PENDING" });
            var pendingUnits = await db.OrderLines.AsNoTracking()
                .Where(line => line.TenantId == tenantId && pendingOrders.Any(order => order.Id == line.OrderId))
                .SumAsync(line => line.OrderedQuantity > line.CancelledQuantity ? line.OrderedQuantity - line.CancelledQuantity : 0m);
            Assert.True(pendingUnits > 0);
            Assert.Equal(pendingUnits, menu.PendingUnitsByConnection!.Values.Sum());

            // The counters follow the list's other filters too.
            var searched = await service.OrderSummaryAsync(tenantId, all with { Search = "ışık" }, CancellationToken.None);
            Assert.Equal(2, searched.All);
            Assert.Equal(2, searched.New);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // The column filters show, next to each platform and cargo choice, the orders that choice would list under
    // the other filters and the status tab; a column's own choice does not narrow its counts.
    [PostgreSqlFact]
    public async Task FacetCountsEqualTheListTotalOfEachChoice()
    {
        var tenantId = await SeedAsync("ol-fac");
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            foreach (var tab in new[] { "ALL", "NEW" })
            {
                var query = new OrderListQuery(Status: tab);
                var facets = await service.OrderFacetsAsync(tenantId, query, CancellationToken.None);
                var total = (await service.OrdersAsync(tenantId, 50, 1, null, query, CancellationToken.None)).TotalCount;
                Assert.NotEmpty(facets.Platforms);
                Assert.Equal(total, facets.Platforms.Values.Sum());
                foreach (var (platform, count) in facets.Platforms)
                    Assert.Equal(count, (await service.OrdersAsync(tenantId, 50, 1, null, query with { Platforms = [platform] }, CancellationToken.None)).TotalCount);
                foreach (var (cargo, count) in facets.Cargos)
                    Assert.Equal(count, (await service.OrdersAsync(tenantId, 50, 1, null, query with { Cargo = cargo }, CancellationToken.None)).TotalCount);
                var platformPicked = await service.OrderFacetsAsync(tenantId, query with { Platforms = [facets.Platforms.Keys.First()] }, CancellationToken.None);
                Assert.Equal(facets.Platforms, platformPicked.Platforms);
            }
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // An order with some products cancelled stays open with the rest: it is in its own tab and in Kısmi İptal (a
    // delivered one too), not in İptal, every line goes to the list (the panel strikes the cancelled ones), and Tümü
    // finds them with the partial-cancel filter.
    [PostgreSqlFact]
    public async Task APartlyCancelledOrderIsInItsOwnTabAndInKismiIptalNotInIptal()
    {
        var tenantId = await SeedAsync("ol-part");
        Guid open, delivered;
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                var connectionId = await seedDb.PlatformConnections.Where(x => x.TenantId == tenantId).Select(x => x.Id).SingleAsync();
                var now = DateTimeOffset.UtcNow;
                Guid Add(string suffix, string derived, ShipmentPackageStatus packageStatus, params (decimal Ordered, decimal Cancelled)[] lines)
                {
                    var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"part-{suffix}", OrderNumber = $"part-{suffix}", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-30), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
                    seedDb.Orders.Add(order);
                    var index = 0;
                    foreach (var (ordered, cancelled) in lines)
                        seedDb.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = order.Id, ExternalLineId = $"{++index}", Sku = $"SKU-{suffix}-{index}", TitleSnapshot = "Ürün", OrderedQuantity = ordered, CancelledQuantity = cancelled, UnitPrice = 10m, VatRate = 20m, RawStatus = "Created" });
                    seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, OrderId = order.Id, ExternalPackageId = $"part-{suffix}", Status = packageStatus, RawStatus = packageStatus.ToString(), StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
                    return order.Id;
                }
                // Two of one product with one cancelled, and a second product cancelled whole.
                open = Add("open", "NEW", ShipmentPackageStatus.New, (2, 1), (1, 1));
                delivered = Add("done", "DELIVERED", ShipmentPackageStatus.Delivered, (1, 0), (1, 1));
                await seedDb.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = NewService(db);
            async Task<List<Guid>> Ids(OrderListQuery query) => (await service.OrdersAsync(tenantId, 50, 1, null, query, CancellationToken.None)).Items.Select(x => x.Id).ToList();

            // The seed's split order goes on with a new and a delivered package beside its cancelled one.
            var split = await db.Orders.Where(x => x.TenantId == tenantId && x.OrderNumber == "ol-part-split").Select(x => x.Id).SingleAsync();
            Assert.Equal(new[] { open, delivered, split }.OrderBy(x => x), (await Ids(new OrderListQuery(Status: "PARTIALLY_CANCELLED"))).OrderBy(x => x));
            Assert.Contains(open, await Ids(new OrderListQuery(Status: "NEW")));
            var cancelledTab = await Ids(new OrderListQuery(Status: "CANCELLED"));
            Assert.DoesNotContain(open, cancelledTab);
            Assert.DoesNotContain(delivered, cancelledTab);
            Assert.DoesNotContain(split, cancelledTab);
            Assert.Equal(new[] { open, delivered, split }.OrderBy(x => x), (await Ids(new OrderListQuery(PartialCancel: true))).OrderBy(x => x));

            var summary = await service.OrderSummaryAsync(tenantId, new OrderListQuery(), CancellationToken.None);
            Assert.Equal(3, summary.PartiallyCancelled);
            Assert.Equal(summary.Cancelled, (await Ids(new OrderListQuery(Status: "CANCELLED"))).Count);

            var row = (await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Status: "PARTIALLY_CANCELLED"), CancellationToken.None)).Items.Single(x => x.Id == open);
            Assert.Equal(2, row.Lines!.Count);
            Assert.Contains(row.Lines!, line => line.OrderedQuantity == 1 && line.CancelledQuantity == 1);
            Assert.Equal(1, row.ProductQuantity);
            Assert.Equal(1, row.LineCount);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Hepsiburada 4200000001 (26 Nov 2026): the customer cancelled the line, the order turned CANCELLED, and its package
    // still read Open (ReadyToShip) until Hepsiburada unpacked it minutes later. Meanwhile İşleme Alınanlar (and Yeni,
    // for a package still new) must not list or count it; İptal does.
    [PostgreSqlFact]
    public async Task AnOrderCancelledWholeIsNotStillToShipWhileItsPackageReadsOpen()
    {
        var tenantId = await SeedAsync("ol-cxl");
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                var connectionId = await seedDb.PlatformConnections.Where(x => x.TenantId == tenantId).Select(x => x.Id).SingleAsync();
                var now = DateTimeOffset.UtcNow;
                void Add(string number, string derived, ShipmentPackageStatus packageStatus, string raw)
                {
                    var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-5), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
                    seedDb.Orders.Add(order);
                    seedDb.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = order.Id, ExternalLineId = "1", Sku = $"SKU-{number}", TitleSnapshot = "Ürün", OrderedQuantity = 1, CancelledQuantity = derived == "CANCELLED" ? 1 : 0, UnitPrice = 10m, VatRate = 20m, RawStatus = derived == "CANCELLED" ? "CancelledByCustomer" : "Open" });
                    seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, OrderId = order.Id, ExternalPackageId = number, Status = packageStatus, RawStatus = raw, StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
                }
                Add("cxl-open", "CANCELLED", ShipmentPackageStatus.ReadyToShip, "Open");
                Add("cxl-new", "CANCELLED", ShipmentPackageStatus.New, "Created");
                Add("live-open", "READY_TO_SHIP", ShipmentPackageStatus.ReadyToShip, "Open");
                await seedDb.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = NewService(db);
            async Task<List<string>> Numbers(string tab) => (await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Status: tab), CancellationToken.None)).Items.Select(x => x.OrderNumber).ToList();

            Assert.Equal(["live-open"], await Numbers("PROCESSING"));
            Assert.DoesNotContain("cxl-new", await Numbers("NEW"));
            var cancelled = await Numbers("CANCELLED");
            Assert.Contains("cxl-open", cancelled);
            Assert.Contains("cxl-new", cancelled);
            var summary = await service.OrderSummaryAsync(tenantId, new OrderListQuery(), CancellationToken.None);
            Assert.Equal(1, summary.Processing);
            Assert.Equal((await Numbers("NEW")).Count, summary.New);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // The micro-export card counts the pending orders the row's flag marks (Trendyol micro = true), per country, under
    // the list's filters; its filter lists exactly those orders.
    [PostgreSqlFact]
    public async Task MicroExportFilterListsTheFlaggedOrdersAndTheSummaryCountsThemPerCountry()
    {
        var tenantId = await SeedAsync("ol-mic");
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                var connectionId = await seedDb.PlatformConnections.Where(x => x.TenantId == tenantId).Select(x => x.Id).SingleAsync();
                var now = DateTimeOffset.UtcNow;
                void Add(string suffix, string derived, string customerJson, string invoiceJson, string? storefront)
                    => seedDb.Orders.Add(new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"mic-{suffix}", OrderNumber = $"mic-{suffix}", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-20), LastRemoteModifiedAt = now, CustomerSnapshotJson = customerJson, ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = invoiceJson, StoreFrontCode = storefront, DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived());
                Add("sa1", "NEW", "{\"micro\":true}", "{\"countryCode\":\"SA\"}", null);
                Add("sa2", "CANCELLED", "{\"micro\": true}", "{\"countryCode\":\"SA\"}", "SA");
                Add("bg", "DELIVERED", "{\"micro\":true}", "{}", "BG");
                // micro = false (a 3P export) and a foreign address alone are no micro export.
                Add("no1", "NEW", "{\"micro\":false}", "{\"countryCode\":\"DE\"}", "DE");
                Add("no2", "NEW", "{}", "{\"countryCode\":\"SA\"}", "SA");
                await seedDb.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var listed = (await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(MicroExport: true), CancellationToken.None)).Items.Select(x => x.OrderNumber).OrderBy(x => x).ToList();
            Assert.Equal(["mic-bg", "mic-sa1", "mic-sa2"], listed);

            // The card asks for the PENDING tab alone over the micro-export orders: the pending ones (not yet handed to the
            // carrier, whatever day they were placed) and their countries; it is the PENDING count of the same request.
            var pending = await service.OrderSummaryAsync(tenantId, new OrderListQuery(MicroExport: true), CancellationToken.None, ["PENDING"]);
            Assert.Equal(1, pending.MicroExport);
            Assert.Equal(pending.Pending, pending.MicroExport);
            Assert.Equal(new Dictionary<string, int> { ["SA"] = 1 }, pending.MicroExportCountries);
            // The list the card opens (the micro-export orders in the PENDING tab) holds exactly those orders.
            Assert.Equal(["mic-sa1"], (await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Status: "PENDING", MicroExport: true), CancellationToken.None)).Items.Select(x => x.OrderNumber).ToList());
            // In the ALL tab every micro-export order counts, per country, and the count follows the list's filters.
            var summary = await service.OrderSummaryAsync(tenantId, new OrderListQuery(MicroExport: true), CancellationToken.None, ["ALL"]);
            Assert.Equal(3, summary.MicroExport);
            Assert.Equal(2, summary.MicroExportCountries!["SA"]);
            Assert.Equal(1, summary.MicroExportCountries["BG"]);
            Assert.Equal(1, (await service.OrderSummaryAsync(tenantId, new OrderListQuery(Search: "mic-bg", MicroExport: true), CancellationToken.None, ["ALL"])).MicroExport);
            // The list's day filter: the orders were placed 20 minutes ago, a real instant on every platform.
            var around = (double fromHours, double toHours) => new OrderListQuery(DateFrom: DateTimeOffset.UtcNow.AddHours(fromHours), DateTo: DateTimeOffset.UtcNow.AddHours(toHours));
            Assert.Equal(3, (await service.OrdersAsync(tenantId, 50, 1, null, around(-1, 1) with { MicroExport = true }, CancellationToken.None)).Items.Count);
            Assert.Empty((await service.OrdersAsync(tenantId, 50, 1, null, around(-4, -3) with { MicroExport = true }, CancellationToken.None)).Items);
            // The tab counters (every tab, no names), a menu counter that asks for one tab without micro=true, and the
            // micro-export list's own tab counters (several tabs) leave the micro-export count out.
            Assert.Equal(0, (await service.OrderSummaryAsync(tenantId, new OrderListQuery(), CancellationToken.None)).MicroExport);
            Assert.Equal(0, (await service.OrderSummaryAsync(tenantId, new OrderListQuery(), CancellationToken.None, ["PENDING"])).MicroExport);
            Assert.Null((await service.OrderSummaryAsync(tenantId, new OrderListQuery(MicroExport: true), CancellationToken.None)).MicroExportCountries);
            // Cached: the ALL tab counted beside LATE (no micro-export detail) is not the answer of the ALL tab asked alone.
            var withLate = await service.OrderSummaryAsync(tenantId, new OrderListQuery(MicroExport: true), CancellationToken.None, ["ALL", "LATE"], allowCached: true);
            Assert.Equal(0, withLate.MicroExport);
            var cachedAlone = await service.OrderSummaryAsync(tenantId, new OrderListQuery(MicroExport: true), CancellationToken.None, ["ALL"], allowCached: true);
            Assert.Equal((3, 2), (cachedAlone.MicroExport, cachedAlone.MicroExportCountries?["SA"] ?? 0));
            // The per-key locks of the cached counts leave when their count is done: they do not pile up one per search.
            for (var i = 0; i < 5; i++)
                await service.OrderSummaryAsync(tenantId, new OrderListQuery(Search: $"mic-gate-{i}"), CancellationToken.None, ["ALL"], allowCached: true);
            Assert.Equal(0, OrderQueryService.OrderSummaryGatesInUse);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // PERF (13 Dec 2026): the card classifies only its tab's orders now (OrderMicroExportRules.IdsAmong) instead of filtering
    // the tab by the rule over every order. Its count and countries stay those of the list's own micro-export filter (the
    // one query the card ran before) for every tab and filter on the same orders.
    [PostgreSqlFact]
    public async Task MicroExportCardCountsTheSameOrdersAsTheListFilterInEveryTab()
    {
        var tenantId = await SeedAsync("ol-mi2");
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                var connectionId = await seedDb.PlatformConnections.Where(x => x.TenantId == tenantId).Select(x => x.Id).SingleAsync();
                var now = DateTimeOffset.UtcNow;
                void Add(string suffix, string derived, string customerJson, string invoiceJson, string? storefront, int minutesAgo)
                    => seedDb.Orders.Add(new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"mi2-{suffix}", OrderNumber = $"mi2-{suffix}", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-minutesAgo), LastRemoteModifiedAt = now, CustomerSnapshotJson = customerJson, ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = invoiceJson, StoreFrontCode = storefront, DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived());
                Add("sa1", "NEW", "{\"micro\":true}", "{\"countryCode\":\"SA\"}", null, 20);
                Add("sa2", "READY_TO_SHIP", "{\"micro\": true}", "{\"countryCode\":\"SA\"}", "SA", 30);
                Add("az", "NEW", "{\"3pByTrendyol\":true}", "{}", "AZ", 300);
                Add("bg", "DELIVERED", "{\"micro\":true}", "{}", "BG", 20);
                Add("cx", "CANCELLED", "{\"micro\":true}", "{\"countryCode\":\"RO\"}", "RO", 20);
                Add("tr", "NEW", "{\"micro\":true}", "{}", "TR", 20);
                Add("no1", "NEW", "{\"micro\":false}", "{\"countryCode\":\"DE\"}", "DE", 20);
                Add("no2", "NEW", "{}", "{\"countryCode\":\"SA\"}", "SA", 20);
                await seedDb.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var filters = new[]
            {
                new OrderListQuery(MicroExport: true),
                new OrderListQuery(Search: "mi2-sa", MicroExport: true),
                new OrderListQuery(DateFrom: DateTimeOffset.UtcNow.AddHours(-1), DateTo: DateTimeOffset.UtcNow.AddHours(1), MicroExport: true),
                new OrderListQuery(Platform: "TRENDYOL", MicroExport: true),
            };
            var compared = 0;
            foreach (var filter in filters)
                foreach (var tab in new[] { "PENDING", "NEW", "PROCESSING", "DELIVERED", "CANCELLED", "ALL" })
                {
                    // Before: the list's micro-export filter, one query over the tab.
                    var expected = await service.FilteredOrders(tenantId, filter with { Status = tab })
                        .Select(order => new { order.InvoiceAddressSnapshotJson, order.StoreFrontCode }).ToListAsync();
                    var card = await service.OrderSummaryAsync(tenantId, filter, CancellationToken.None, [tab]);
                    Assert.True(expected.Count == card.MicroExport, $"{tab} {filter}: card {card.MicroExport}, list filter {expected.Count}");
                    Assert.Equal(OrderQueryService.MicroExportCountryCounts(expected.Select(row => (row.InvoiceAddressSnapshotJson, row.StoreFrontCode))), card.MicroExportCountries);
                    if (tab == "PENDING") Assert.Equal(expected.Count, card.Pending);
                    if (tab == "ALL") Assert.Equal(expected.Count, card.All);
                    compared += expected.Count;
                }
            // The fixture is not trivially empty: the micro-export orders show up in the tabs above.
            Assert.True(compared > 10, $"only {compared} micro-export orders compared");
            var pending = await service.OrderSummaryAsync(tenantId, new OrderListQuery(MicroExport: true), CancellationToken.None, ["PENDING"]);
            Assert.Equal(new Dictionary<string, int> { ["SA"] = 2, ["AZ"] = 1 }, pending.MicroExportCountries);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // The Yeniden Gönderim card counts the resent orders whose new package the carrier has not taken: created, being
    // picked or ready to ship. A shipped, delivered or held package, or one of unknown standing, is not counted.
    [PostgreSqlFact]
    public async Task ResentNotShippedListsOnlyTheResendsWhosePackageIsStillWithTheSeller()
    {
        var tenantId = await SeedAsync("ol-rsn");
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                var connectionId = await seedDb.PlatformConnections.Where(x => x.TenantId == tenantId).Select(x => x.Id).SingleAsync();
                var now = DateTimeOffset.UtcNow;
                void Add(string suffix, ShipmentPackageStatus status)
                {
                    var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"rsn-{suffix}", OrderNumber = $"rsn-{suffix}", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-30), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = status.ToString().ToUpperInvariant(), CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
                    seedDb.Orders.Add(order);
                    seedDb.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, OrderId = order.Id, ExternalPackageId = $"rsn-{suffix}", OriginExternalPackageId = $"origin-{suffix}", CreatedBy = "resend", Status = status, RawStatus = status.ToString(), StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
                }
                Add("new", ShipmentPackageStatus.New);
                Add("picking", ShipmentPackageStatus.Processing);
                Add("ready", ShipmentPackageStatus.ReadyToShip);
                Add("shipped", ShipmentPackageStatus.Shipped);
                Add("hold", ShipmentPackageStatus.OnHold);
                Add("delivered", ShipmentPackageStatus.Delivered);
                await seedDb.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var service = NewService(db);
            async Task<List<string>> Numbers(OrderListQuery query) => (await service.OrdersAsync(tenantId, 50, 1, null, query, CancellationToken.None)).Items.Select(x => x.OrderNumber).OrderBy(x => x).ToList();

            Assert.Equal(6, (await Numbers(new OrderListQuery(Status: "RESENT"))).Count);
            Assert.Equal(["rsn-new", "rsn-picking", "rsn-ready"], await Numbers(new OrderListQuery(Status: "RESENT", ResentNotShipped: true)));
            // The filter belongs to the Yeniden Gönderimler tab; it does not narrow another tab.
            Assert.Equal(1, (await Numbers(new OrderListQuery(Status: "DELIVERED", ResentNotShipped: true))).Count(number => number.StartsWith("rsn-")));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // The dashboard's "Geciken Siparişler" card links to /orders?status=LATE; the list had no such view and opened
    // empty. It lists exactly the orders the card counts.
    [PostgreSqlFact]
    public async Task LateViewListsTheOrdersTheDashboardCountsAsLate()
    {
        var tenantId = await SeedAsync("ol-late");
        try
        {
            await using (var seedDb = fixture.CreateContext())
            {
                var newOrder = await seedDb.Orders.Where(x => x.TenantId == tenantId && x.DerivedStatus == "NEW").OrderBy(x => x.Id).FirstAsync();
                newOrder.ShipmentDueAt = fixture.Now.AddHours(-30);
                await seedDb.SaveChangesAsync();
            }

            await using var db = fixture.CreateContext();
            var late = await DashboardReadService.LateOrderMetricsQuery(db, tenantId, fixture.Now).Select(x => x.Id).OrderBy(x => x).ToListAsync();
            var page = await NewService(db).OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Status: "LATE"), CancellationToken.None);

            Assert.NotEmpty(late);
            Assert.Equal(late, page.Items.Select(x => x.Id).OrderBy(x => x).ToList());
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task SearchIgnoresCaseTheTurkishWayAndSplitOrderShowsItsLivePackage()
    {
        var tenantId = await SeedAsync("ol-srch");
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);

            // "IŞIK LAMBA" and "Işıklı Ayna" both hold "ışık", whatever the case or i letter typed.
            foreach (var (term, expected) in new[] { ("ışık", 2), ("IŞIK", 2), ("Işık", 2), ("işik", 2), ("ışıklı", 1), ("IŞIKLI", 1), ("ayna", 1), ("lamba", 1), ("ol-srch-a", 1) })
            {
                var page = await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Search: term), CancellationToken.None);
                Assert.True(page.TotalCount == expected, $"{term}: {page.TotalCount}");
            }
            // The buyer in any case and i letter, from the escaped snapshot and the invoice address alike (7 Dec 2026: "çağlayan"
            // found no "ÇAĞLAYAN"); a different letter is not the same, and an e-mail is never searched.
            foreach (var (term, expected) in new[] { ("çağlayan", 1), ("ÇAĞLAYAN", 1), ("Çağlayan", 1), ("şükrü çağ", 1), ("istanbul", 1), ("İSTANBUL", 1), ("ilknur", 1), ("İLKNUR", 1), ("ILKNUR", 1), ("güldoğan", 1), ("caglayan", 0), ("gizli", 0) })
            {
                var page = await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Search: term), CancellationToken.None);
                Assert.True(page.TotalCount == expected, $"{term}: {page.TotalCount}");
            }
            var percent = await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Search: "%"), CancellationToken.None);
            Assert.Equal(0, percent.TotalCount);

            var split = Assert.Single((await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Search: "ol-srch-split"), CancellationToken.None)).Items);
            Assert.Equal("NEW", split.DerivedStatus);
            // The cancelled package is the newest, yet the live ones come first, and the one still to be sent before the delivered one:
            // the row's label and cargo actions take the first.
            Assert.Equal(["ol-srch-split-new", "ol-srch-split-done", "ol-srch-split-cancel"], split.Packages!.Select(package => package.ExternalPackageId));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // O13, O14 and the unverified tab: a Shopify order with a panel status is in that status's tab
    // only, a Hepsiburada order whose package the panel unpacked is back in Yeni, an unverified one
    // has its own tab, and every counter still equals its list.
    [PostgreSqlFact]
    public async Task EveryOrderSitsInTheTabItsBadgeShows()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ol-tab-{Guid.NewGuid():N}"[..20], DisplayName = "ol-tab", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        PlatformConnection Connection(string platform) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "STAGE", DisplayName = platform, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        var shopify = Connection("SHOPIFY");
        var hepsiburada = Connection("HEPSIBURADA");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(shopify, hepsiburada);
            var minute = 0;
            Order AddOrder(PlatformConnection connection, string number, string derived, params (ShipmentPackageStatus Status, string Raw)[] packages)
            {
                minute++;
                var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-minute), LastRemoteModifiedAt = now.AddHours(-1), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
                seed.Orders.Add(order);
                seed.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = $"SKU-{number}", TitleSnapshot = number, OrderedQuantity = 1, UnitPrice = 10m, VatRate = 20m, RawStatus = "Created" });
                var index = 0;
                foreach (var (status, raw) in packages)
                    seed.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"{number}-{index++}", Status = status, RawStatus = raw, StatusOccurredAt = now.AddHours(-2), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
                return order;
            }
            void Manual(Order order, string status) => seed.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, CanonicalStatus = status, RawStatus = $"MANUAL_SHOPIFY_STATUS:{status}", SourceEventId = $"manual:shopify-status:NEW:{Guid.NewGuid():N}", OccurredAt = now, RecordedAt = now });
            // The marketplace says new; the operator marked it shipped.
            Manual(AddOrder(shopify, "ol-tab-ship", "SHIPPED", (ShipmentPackageStatus.New, "unfulfilled")), "SHIPPED");
            // The marketplace says shipped; the operator marked it processing.
            Manual(AddOrder(shopify, "ol-tab-proc", "PROCESSING", (ShipmentPackageStatus.Shipped, "fulfilled")), "PROCESSING");
            // The marketplace says new; the operator marked it undelivered.
            Manual(AddOrder(shopify, "ol-tab-und", "UNDELIVERED", (ShipmentPackageStatus.New, "unfulfilled")), "UNDELIVERED");
            // Without a panel status the packages decide.
            AddOrder(shopify, "ol-tab-plain", "NEW", (ShipmentPackageStatus.New, "unfulfilled"));
            // The panel unpacked the only package: the order is new and unpackaged again.
            AddOrder(hepsiburada, "ol-tab-unpacked", "NEW", (ShipmentPackageStatus.Cancelled, ShipmentPackageSupersession.LocallyUnpackedRawStatus));
            AddOrder(hepsiburada, "ol-tab-unverified", "UNVERIFIED");
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var summary = await service.OrderSummaryAsync(tenant.Id, new OrderListQuery(), CancellationToken.None);
            async Task<string[]> Tab(string tab) => (await service.OrdersAsync(tenant.Id, 50, 1, null, new OrderListQuery(Status: tab), CancellationToken.None)).Items.Select(item => item.OrderNumber).Order().ToArray();

            Assert.Equal(["ol-tab-plain", "ol-tab-unpacked"], await Tab("NEW"));
            Assert.Equal(["ol-tab-ship"], await Tab("SHIPPED"));
            Assert.Equal(["ol-tab-proc"], await Tab("PROCESSING"));
            Assert.Equal(["ol-tab-und"], await Tab("UNDELIVERED"));
            Assert.Equal(["ol-tab-unverified"], await Tab("UNVERIFIED"));
            Assert.Empty(await Tab("CANCELLED"));
            Assert.Equal(["ol-tab-plain", "ol-tab-proc", "ol-tab-unpacked"], await Tab("PENDING"));
            Assert.Equal(6, summary.All);
            Assert.Equal(1, summary.Unverified);

            foreach (var tab in MarketplaceSalesService.OrderSummaryTabs)
            {
                var page = await service.OrdersAsync(tenant.Id, 50, 1, null, new OrderListQuery(Status: tab), CancellationToken.None);
                var count = (int)typeof(OrderSummaryView).GetProperties().Single(property => string.Equals(property.Name.ToUpperInvariant(), tab.Replace("_", string.Empty), StringComparison.Ordinal)).GetValue(summary)!;
                Assert.True(page.TotalCount == count, $"{tab}: list {page.TotalCount}, counter {count}");
                // Each badge is the tab's status (or one of its statuses).
                if (tab is "NEW" or "SHIPPED" or "UNDELIVERED" or "UNVERIFIED")
                    Assert.All(page.Items, item => Assert.Equal(tab, item.DerivedStatus));
            }
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Trendyol order #11700000008: the line's barcode and stock code (MZ052BOD-16) were changed on Trendyol only, so no
    // panel variant carries them; its listing id (productCode 1696621714) is linked to the variant still coded
    // MZ051BYC-16. The list and the detail find that variant by the listing and show its photo and model code.
    [PostgreSqlFact]
    public async Task ALineWhoseCodesChangedOnTheMarketplaceIsFoundByItsListingId()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ol-img-{Guid.NewGuid():N}"[..20], DisplayName = "ol-img", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "ol-img", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Triko Bluz", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "MZ051BYC-16", SkuNormalized = "MZ051BYC-16", Barcode = "MZ051BYC-16", BarcodeNormalized = "MZ051BYC-16", ModelCode = "MZ052BOD", OptionSignature = "Renk: Kahverengi | Beden: L", CreatedAt = now, UpdatedAt = now };
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = "https://cdn.example.com/mz052bod-kahverengi.jpg", MimeType = "image/jpeg", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = now };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "ol-img-1", OrderNumber = "ol-img-1", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now, LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.FileAssets.Add(asset);
            seed.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = 0, Status = "ACTIVE" });
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = "1696621714", ExternalBarcode = "MZ051BYC-16", ExternalSku = "MZ051BYC-16" });
            seed.Orders.Add(order);
            seed.OrderLines.Add(new OrderLine
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                OrderId = order.Id,
                ExternalLineId = "6130000001",
                Sku = "MZ052BOD-16",
                Barcode = "MZ052BOD-16",
                TitleSnapshot = "Kışlık Saç Örgü Triko Düğmeli Yumuşak Bluz MZ052BOD, L",
                OrderedQuantity = 1,
                UnitPrice = 559.68m,
                VatRate = 10m,
                RawStatus = "ReadyToShip",
                SourceSnapshotJson = """{"sku":"MZ052BOD-16","barcode":"MZ052BOD-16","productCode":1696621714,"contentId":1696621714,"productColor":"Kahverengi","productSize":"L"}"""
            });
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var listed = Assert.Single(Assert.Single((await service.OrdersAsync(tenant.Id, 50, 1, null, new OrderListQuery(), CancellationToken.None)).Items).Lines!);
            Assert.Equal("https://cdn.example.com/mz052bod-kahverengi.jpg", listed.ImageUrl);
            Assert.Equal("MZ052BOD", listed.ModelCode);
            Assert.Equal(variant.Id, listed.VariantId);
            var detail = await service.OrderAsync(tenant.Id, order.Id, CancellationToken.None);
            var detailLine = Assert.Single(detail.Value!.Lines);
            Assert.Equal("https://cdn.example.com/mz052bod-kahverengi.jpg", detailLine.ImageUrl);
            Assert.Equal("MZ052BOD", detailLine.ModelCode);
            // The invoice workspace and its detail modal read the same catalog match.
            var lines = await db.OrderLines.AsNoTracking().Where(line => line.TenantId == tenant.Id).ToListAsync();
            var catalog = await OrderLineCatalog.LoadAsync(db, tenant.Id, lines, _ => connection.Id, CancellationToken.None);
            var line = Assert.Single(lines);
            Assert.Equal(variant.Id, catalog.Variant(line)?.Id);
            Assert.Equal("https://cdn.example.com/mz052bod-kahverengi.jpg", catalog.CatalogImageUrl(catalog.Variant(line)));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.MarketplaceVariantLinks.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductMedia.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.FileAssets.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Products.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await CleanupAsync(tenant.Id);
        }
    }

    // Owner, 17 Nov 2026: a parcel the carrier could not deliver and brought back (RETURNED, raw UnDeliveredAndReturned on
    // its lines, live 11800000002, or on its package) is listed and counted under Teslim Edilemedi and stays under İade
    // Edildi; a customer return is not Teslim Edilemedi; a plain undelivered order still is; paging walks the same rows.
    [PostgreSqlFact]
    public async Task TeslimEdilemediListsAndCountsAnUndeliveredAndReturnedOrderButNotACustomerReturn()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ol-uar-{Guid.NewGuid():N}"[..20], DisplayName = "uar", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "uar", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            var minute = 0;
            void AddOrder(string number, string derived, ShipmentPackageStatus packageStatus, string packageRaw, params string[] lineRaws)
            {
                var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-++minute), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
                seed.Orders.Add(order);
                var line = 0;
                foreach (var raw in lineRaws)
                    seed.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = $"{++line}", Sku = $"SKU-{number}-{line}", TitleSnapshot = "Ürün", OrderedQuantity = 1, UnitPrice = 10m, VatRate = 20m, RawStatus = raw });
                seed.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"p-{number}", Status = packageStatus, RawStatus = packageRaw, StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            }
            AddOrder("uar-lines", "RETURNED", ShipmentPackageStatus.Returned, "Returned", "UnDeliveredAndReturned", "UnDeliveredAndReturned", "UnDeliveredAndReturned");
            AddOrder("uar-package", "RETURNED", ShipmentPackageStatus.Returned, "UndeliveredAndReturned", "Returned");
            AddOrder("customer-return", "RETURNED", ShipmentPackageStatus.Returned, "Returned", "Returned");
            AddOrder("undelivered", "UNDELIVERED", ShipmentPackageStatus.Undelivered, "UnDelivered", "UnDelivered");
            AddOrder("delivered", "DELIVERED", ShipmentPackageStatus.Delivered, "Delivered", "Delivered");
            // Not returned (yet): the raw status alone does not make it Teslim Edilemedi.
            AddOrder("uar-shipped", "SHIPPED", ShipmentPackageStatus.Shipped, "Shipped", "UnDeliveredAndReturned");
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var all = new OrderListQuery();
            var summary = await service.OrderSummaryAsync(tenant.Id, all, CancellationToken.None);
            var undelivered = await service.OrdersAsync(tenant.Id, 50, 1, null, all with { Status = "UNDELIVERED" }, CancellationToken.None);
            Assert.Equal(["uar-lines", "uar-package", "undelivered"], undelivered.Items.Select(x => x.OrderNumber).Order().ToArray());
            Assert.Equal(3, summary.Undelivered);
            Assert.Equal(summary.Undelivered, undelivered.TotalCount);
            // Still İade Edildi: the tabs are counted one by one, Tümü is its own count (no tab sum doubles).
            var returned = await service.OrdersAsync(tenant.Id, 50, 1, null, all with { Status = "RETURNED" }, CancellationToken.None);
            Assert.Equal(["customer-return", "uar-lines", "uar-package"], returned.Items.Select(x => x.OrderNumber).Order().ToArray());
            Assert.Equal(3, summary.Returned);
            Assert.Equal(6, summary.All);

            // One row per page through the cursor: the same three orders, each once, and the total on every page.
            var walked = new List<string>();
            string? after = null;
            do
            {
                var page = await service.OrdersAsync(tenant.Id, 1, 1, after, all with { Status = "UNDELIVERED" }, CancellationToken.None);
                Assert.Equal(3, page.TotalCount);
                walked.AddRange(page.Items.Select(x => x.OrderNumber));
                after = page.HasMore ? page.NextCursor : null;
            } while (after is not null);
            Assert.Equal(["uar-lines", "uar-package", "undelivered"], walked.Order().ToArray());
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // Scan, 23 Nov 2026: the Teslim Edilemedi tab read every current package while the row (and the web's undeliveredReturn,
    // which reads the row's packages and lines) leaves out Shopify's remainder placeholder: an order could be listed there
    // with a row that did not say Teslim Edilemedi. One package set now: every order the tab lists as returned carries the
    // raw status on a listed package or line.
    [PostgreSqlFact]
    public async Task TeslimEdilemediReadsTheSamePackagesAsTheRow()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ol-uar2-{Guid.NewGuid():N}"[..20], DisplayName = "uar2", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var shopify = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "SHOPIFY", Environment = "STAGE", DisplayName = "uar2", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, ExternalOrderId = "sh-uar", OrderNumber = "sh-uar", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-1), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "RETURNED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
            seed.Orders.Add(order);
            seed.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = "SKU-sh", TitleSnapshot = "Ürün", OrderedQuantity = 1, UnitPrice = 10m, VatRate = 20m, RawStatus = "Returned" });
            seed.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, OrderId = order.Id, ExternalPackageId = "p-sh", Status = ShipmentPackageStatus.Returned, RawStatus = "Returned", StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, OrderId = order.Id, ExternalPackageId = "order:sh-uar:remainder", Status = ShipmentPackageStatus.Returned, RawStatus = "UndeliveredAndReturned", StatusOccurredAt = now.AddMinutes(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var all = await service.OrdersAsync(tenant.Id, 50, 1, null, new OrderListQuery(), CancellationToken.None);
            var row = Assert.Single(all.Items);
            Assert.DoesNotContain(row.Packages ?? [], package => package.RawStatus == "UndeliveredAndReturned");
            var undelivered = await service.OrdersAsync(tenant.Id, 50, 1, null, new OrderListQuery(Status: "UNDELIVERED"), CancellationToken.None);
            Assert.Empty(undelivered.Items);
            Assert.Equal(0, (await service.OrderSummaryAsync(tenant.Id, new OrderListQuery(), CancellationToken.None)).Undelivered);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    // A term of thousands of characters is read by its first TurkishSearchText.MaximumTermLength, in the list, its
    // counters and its summary alike: they answer at once and agree (each letter grows into 4-8 alternatives of the
    // customer pattern: 3 500 "i" made PostgreSQL refuse the expression and the API answer 500).
    [PostgreSqlFact]
    public async Task AHugeSearchTermIsBounded_AndTheListAndCountersAgree()
    {
        var tenantId = await SeedAsync("ol-long");
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            // A product title longer than the bound: a term that starts with it and goes on for pages finds it.
            var longTitle = "IŞIKLI " + new string('ç', 130);
            await db.OrderLines.Where(x => x.TenantId == tenantId && x.Sku == "SKU-a").ExecuteUpdateAsync(set => set.SetProperty(x => x.TitleSnapshot, longTitle));
            foreach (var (term, expected) in new[] { (new string('i', 5000), 0), (new string('İ', 2500) + new string('ı', 2500), 0), ("ışıklı " + new string('Ç', 4993), 1), ("ŞÜKRÜ" + new string(' ', 4990) + "zz", 1) })
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var page = await service.OrdersAsync(tenantId, 50, 1, null, new OrderListQuery(Search: term), CancellationToken.None);
                var summary = await service.OrderSummaryAsync(tenantId, new OrderListQuery(Search: term), CancellationToken.None);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{term.Length} characters: {watch.Elapsed}");
                Assert.True(page.TotalCount == expected, $"{term[..10]}: {page.TotalCount}");
                Assert.Equal(page.TotalCount, summary.All);
            }
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    private MarketplaceSalesService NewService(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);

    // Five orders: a new one whose product is "IŞIK LAMBA", a split order (delivered + new package),
    // one in manual review, one undelivered, and one cancelled.
    private async Task<Guid> SeedAsync(string code)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        var minute = 0;
        void AddOrder(string suffix, string derived, string title, params (string Id, ShipmentPackageStatus Status, string Raw)[] packages)
        {
            minute++;
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"{code}-{suffix}", OrderNumber = $"{code}-{suffix}", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-minute), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = derived, CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
            db.Orders.Add(order);
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = $"SKU-{suffix}", TitleSnapshot = title, OrderedQuantity = packages.Length, UnitPrice = 10m, VatRate = 20m, RawStatus = "Created" });
            var at = 0;
            foreach (var (id, status, raw) in packages)
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"{code}-{id}", Status = status, RawStatus = raw, StatusOccurredAt = now.AddMinutes(-60 + at++), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
        }
        AddOrder("a", "NEW", "IŞIK LAMBA", ("a", ShipmentPackageStatus.New, "Created"));
        // A title in normal case: the database (en_US) lowers "I" to "i", never to "ı" (O3).
        AddOrder("b", "NEW", "Işıklı Ayna", ("b", ShipmentPackageStatus.New, "Created"));
        // The newer delivered package is listed first by time; the live new one must still be shown.
        AddOrder("split", "NEW", "Kitap", ("split-new", ShipmentPackageStatus.New, "Created"), ("split-done", ShipmentPackageStatus.Delivered, "Delivered"), ("split-cancel", ShipmentPackageStatus.Cancelled, "Cancelled"));
        AddOrder("review", "MANUAL_REVIEW", "Kalem", ("review", ShipmentPackageStatus.ManualReview, "Weird"));
        AddOrder("und", "UNDELIVERED", "Defter", ("und", ShipmentPackageStatus.Undelivered, "UnDelivered"));
        AddOrder("cnl", "CANCELLED", "Silgi", ("cnl", ShipmentPackageStatus.Cancelled, "Cancelled"));
        // Buyers as the live snapshots are stored (System.Text.Json's default writer escapes every non-ASCII letter): one in
        // the customer snapshot, one only in the invoice address (the name the list shows, Order.CustomerSearchName).
        db.Orders.Local.Single(x => x.OrderNumber == $"{code}-a").CustomerSnapshotJson = System.Text.Json.JsonSerializer.Serialize(new { customerFirstName = "ŞÜKRÜ", customerLastName = "ÇAĞLAYAN", city = "İSTANBUL", customerEmail = "gizli@example.com" }); db.Orders.Local.Single(x => x.OrderNumber == $"{code}-a").Derived();
        db.Orders.Local.Single(x => x.OrderNumber == $"{code}-b").InvoiceAddressSnapshotJson = System.Text.Json.JsonSerializer.Serialize(new { firstName = "İlknur", lastName = "GÜLDOĞAN" }); db.Orders.Local.Single(x => x.OrderNumber == $"{code}-b").Derived();
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    // Scan C-11: the e-Archive's sent date is the package's first "shipped" status (handed to the carrier), not the time
    // of its latest status; a package without a recorded shipped status keeps the latest status time.
    [PostgreSqlFact]
    public async Task TheEArchiveSentDateIsTheFirstShippedStatusOfThePackage()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ol-sent-{Guid.NewGuid():N}"[..20], DisplayName = "ol-sent", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "TRENDYOL", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "ol-sent-1", OrderNumber = "ol-sent-1", Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddDays(-5), LastRemoteModifiedAt = now.AddHours(-1), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        ShipmentPackage Package(string id) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = id, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now.AddHours(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var shipped = Package("ol-sent-shipped");
        var unknown = Package("ol-sent-unknown");
        OrderStatusHistory History(ShipmentPackage package, string status, DateTimeOffset at) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, PackageId = package.Id, CanonicalStatus = status, RawStatus = status, SourceEventId = $"ol-sent:{Guid.NewGuid():N}", OccurredAt = at, RecordedAt = at };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.Orders.Add(order);
            seed.ShipmentPackages.AddRange(shipped, unknown);
            seed.OrderStatusHistory.AddRange(
                History(shipped, "PROCESSING", now.AddDays(-4)),
                History(shipped, "SHIPPED", now.AddDays(-3)),
                History(shipped, "SHIPPED", now.AddDays(-2)),
                History(shipped, "DELIVERED", now.AddHours(-1)),
                History(unknown, "DELIVERED", now.AddHours(-1)));
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var sentAt = await InvoiceDeliveryPolicies.FiscalSentAtAsync(db, tenant.Id, shipped.Id, shipped.StatusOccurredAt, CancellationToken.None);
            Assert.True(Math.Abs((sentAt - now.AddDays(-3)).TotalMilliseconds) < 1, $"sentAt {sentAt:O}");
            var fallback = await InvoiceDeliveryPolicies.FiscalSentAtAsync(db, tenant.Id, unknown.Id, unknown.StatusOccurredAt, CancellationToken.None);
            Assert.Equal(unknown.StatusOccurredAt, fallback);
        }
        finally
        {
            await CleanupAsync(tenant.Id);
        }
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
