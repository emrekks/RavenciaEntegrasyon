using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// O10 (scan of 23 Nov 2026): the order summary took 9-12 s right after a deploy. Its 16 tab queries were one query joined
// by UNION ALL, which EF compiles on first use far more slowly than the tab queries one by one (18 s against under 0.5 s
// on a seeded copy). The counters stay the tab lists' totals.
[Collection("postgres-integration")]
public sealed class OrderSummaryQueryShapePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly string[] Tabs = ["ALL", "NEW", "PROCESSING", "SHIPPED", "DELIVERED", "RESENT", "ON_HOLD", "CANCELLED", "RETURNED", "RETURN_IN_TRANSIT", "PARTIALLY_CANCELLED", "MANUAL_REVIEW", "PENDING", "UNVERIFIED", "PAYMENT_PENDING", "UNDELIVERED", "LATE"];

    [PostgreSqlFact]
    public async Task EachTabIsCountedByItsOwnQuery_AndEveryCounterIsItsListTotal()
    {
        var seed = await SeedAsync();
        try
        {
            var capture = new CommandCapture();
            await using var db = Context(capture);
            var service = Service(db);
            var summary = await service.OrderSummaryAsync(seed.TenantId, new OrderListQuery(), CancellationToken.None);

            Assert.DoesNotContain(capture.Commands, command => Occurrences(command, "UNION ALL") > 0);
            await AssertCountersAreListTotals(service, seed.TenantId, new OrderListQuery(), summary);
            Assert.True(summary.All > 0 && summary.New > 0 && summary.Delivered > 0 && summary.Cancelled > 0 && summary.Resent > 0 && summary.Late > 0);
            // Per store: the marketplace resend and both hand-added ones (waiting and shipped).
            Assert.Equal(6, summary.Resent);
        }
        finally { await CleanAsync(seed); }
    }

    // The Yeniden Gönderim card (resends not handed to the carrier) counts a hand-added re-shipment until it is marked
    // shipped, with and without a search term, as its list does.
    [PostgreSqlFact]
    public async Task TheResendCardCountsWaitingHandAddedResends_WithAndWithoutASearch()
    {
        var seed = await SeedAsync();
        try
        {
            foreach (var (query, expected) in new[] { (new OrderListQuery(ResentNotShipped: true), 4), (new OrderListQuery(Search: "Ayşe", ResentNotShipped: true), 4), (new OrderListQuery(Search: "Mehmet", ResentNotShipped: true), 0), (new OrderListQuery(Search: "Mehmet"), 2) })
            {
                await using var db = Context(new CommandCapture());
                var service = Service(db);
                var summary = await service.OrderSummaryAsync(seed.TenantId, query, CancellationToken.None, ["RESENT"]);
                var list = await service.OrdersAsync(seed.TenantId, 100, 1, null, query with { Status = "RESENT" }, CancellationToken.None);
                Assert.Equal((expected, expected), (summary.Resent, list.TotalCount));
                if (query.ResentNotShipped == true) Assert.DoesNotContain(list.Items, row => row.ManualResend is { Shipped: true });
                else Assert.All(list.Items, row => Assert.True(row.ManualResend is { Shipped: true }));
            }
        }
        finally { await CleanAsync(seed); }
    }

    // A search term is matched once per summary (the customer-snapshot pattern, ~ since 7 Dec 2026 and ~* before, ran over every order once per tab),
    // and every counter stays its list's total under the same search, the filtered cards' figures included.
    [PostgreSqlFact]
    public async Task ASearchIsMatchedOnce_AndTheCountersStayTheListTotals()
    {
        var seed = await SeedAsync();
        try
        {
            foreach (var query in new[] { new OrderListQuery(Search: "Ayşe"), new OrderListQuery(Search: "elbise", Cargo: "ARAS"), new OrderListQuery(Search: "Mehmet", Platform: "TRENDYOL"), new OrderListQuery(Search: "Ayşe", ResentNotShipped: true) })
            {
                var capture = new CommandCapture();
                await using var db = Context(capture);
                var service = Service(db);
                var summary = await service.OrderSummaryAsync(seed.TenantId, query, CancellationToken.None);
                Assert.Single(capture.Commands, command => command.Contains("\"CustomerSnapshotJson\" ~", StringComparison.Ordinal));
                await AssertCountersAreListTotals(service, seed.TenantId, query, summary);
                // The cards' store figures under the same search are the tab lists' orders per store.
                var expected = await ExpectedCardsAsync(service, seed.TenantId, query);
                Assert.Equal(expected.NewByConnection, summary.NewByConnection);
                if (query.ResentNotShipped == true) Assert.Equal(expected.ResentByConnection, summary.ResentByConnection);
            }
        }
        finally { await CleanAsync(seed); }
    }

    // The menu's cached summary counts the Geciken tab fresh beside the cached tabs: both share one match of the search.
    [PostgreSqlFact]
    public async Task TheCachedSummaryWithTheLateTab_MatchesTheSearchOnce()
    {
        var seed = await SeedAsync();
        try
        {
            var query = new OrderListQuery(Search: "Mehmet");
            var capture = new CommandCapture();
            await using var db = Context(capture);
            var service = Service(db);
            var summary = await service.OrderSummaryAsync(seed.TenantId, query, CancellationToken.None, Tabs, allowCached: true);
            Assert.Single(capture.Commands, command => command.Contains("\"CustomerSnapshotJson\" ~", StringComparison.Ordinal));
            await AssertCountersAreListTotals(service, seed.TenantId, query, summary);
            Assert.True(summary.Late > 0);
        }
        finally { await CleanAsync(seed); }
    }

    // PRF-002: the Siparişler page reads its counters and its two unfiltered cards in one request (cards=true). Under any
    // list filter the counters stay the list totals, each card equals its own request counted afresh (tabs=RESENT with
    // resentNotShipped, tabs=PENDING with micro) and its list's total, and the change stamp is read once for the three.
    [PostgreSqlFact]
    public async Task TheMergedSummaryCards_EqualTheirOwnRequests_AndShareOneStampRead()
    {
        var seed = await SeedAsync();
        try
        {
            var resentCard = new OrderListQuery(ResentNotShipped: true);
            var microCard = new OrderListQuery(MicroExport: true);
            foreach (var query in new[] { new OrderListQuery(), new OrderListQuery(Search: "Ayşe"), new OrderListQuery(Platforms: ["HEPSIBURADA"]), new OrderListQuery(Cargo: "ARAS", LabelPrinted: false) })
            {
                var capture = new CommandCapture();
                await using var db = Context(capture);
                var service = Service(db);
                var merged = await service.OrderSummaryWithCardsAsync(seed.TenantId, query, null, resentCard, microCard, CancellationToken.None);
                Assert.Single(capture.Commands, IsStampRead);

                await AssertCountersAreListTotals(service, seed.TenantId, query, merged);
                var resent = await service.OrderSummaryAsync(seed.TenantId, resentCard, CancellationToken.None, ["RESENT"]);
                var micro = await service.OrderSummaryAsync(seed.TenantId, microCard, CancellationToken.None, ["PENDING"]);
                var cards = Assert.IsType<OrderSummaryCardsView>(merged.Cards);
                Assert.Equal((resent.Resent, micro.MicroExport), (cards.Resent, cards.MicroExport));
                Assert.Equal(resent.ResentByConnection, cards.ResentByConnection);
                Assert.Equal(resent.ResentExchangeByConnection, cards.ResentExchangeByConnection);
                Assert.Equal(micro.MicroExportCountries, cards.MicroExportCountries);
                // The cards ignore the list's filters: the same figures for every query, and they are their lists' totals.
                Assert.Equal((4, 1), (cards.Resent, cards.MicroExport));
                Assert.Equal(cards.Resent, (await service.OrdersAsync(seed.TenantId, 100, 1, null, resentCard with { Status = "RESENT" }, CancellationToken.None)).TotalCount);
                Assert.Equal(cards.MicroExport, (await service.OrdersAsync(seed.TenantId, 100, 1, null, microCard with { Status = "PENDING" }, CancellationToken.None)).TotalCount);
                Assert.Equal(new Dictionary<string, int> { ["AZ"] = 1 }, cards.MicroExportCountries);
            }
        }
        finally { await CleanAsync(seed); }
    }

    // The change stamp is one read (it was eight, one per table, on every summary and facets request), and it moves exactly
    // when the table-by-table stamp it replaced moves: for a change of the tenant's orders (a label print too), packages,
    // stores and hand-added resends, and for no change of another tenant.
    [PostgreSqlFact]
    public async Task TheChangeStampIsOneRead_AndMovesExactlyWhenTheTableByTableStampMoves()
    {
        var seed = await SeedAsync();
        var other = await SeedAsync();
        try
        {
            // A fixed clock: the stamp names the hour, which must not turn between two reads here.
            var clock = new FixedClock(DateTimeOffset.UtcNow);
            async Task<(string One, string ByTable)> StampsAsync()
            {
                var capture = new CommandCapture();
                await using var db = Context(capture);
                var queries = new MarketplaceSalesService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider),
                    new ConfigurationBuilder().Build(), null!, null!, null!, null!, clock).OrderQueries;
                var one = await queries.OrderSummaryStampAsync(seed.TenantId, CancellationToken.None);
                Assert.Single(capture.Commands);
                Assert.True(IsStampRead(capture.Commands[0]));
                return (one, await queries.OrderSummaryStampByTableAsync(seed.TenantId, CancellationToken.None));
            }

            var before = await StampsAsync();
            Assert.Equal(before, await StampsAsync());

            var later = DateTimeOffset.UtcNow.AddMinutes(5);
            Guid orderId, storeId;
            await using (var db = fixture.CreateContext())
            {
                orderId = await db.Orders.Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.ExternalOrderId).Select(row => row.Id).FirstAsync();
                storeId = await db.PlatformConnections.Where(row => row.TenantId == seed.TenantId).OrderBy(row => row.Id).Select(row => row.Id).FirstAsync();
            }
            var changes = new (string Name, Guid TenantId, Func<AppDbContext, Guid, Task> Apply)[]
            {
                ("an order's change time", seed.TenantId, (db, tenantId) => db.Orders.Where(row => row.TenantId == tenantId && row.Id == orderId).ExecuteUpdateAsync(set => set.SetProperty(row => row.UpdatedAt, later))),
                ("a label print", seed.TenantId, (db, tenantId) => db.Orders.Where(row => row.TenantId == tenantId && row.Id == orderId).ExecuteUpdateAsync(set => set.SetProperty(row => row.LabelPrintedAt, later))),
                ("a package's change time", seed.TenantId, (db, tenantId) => db.ShipmentPackages.Where(row => row.TenantId == tenantId && row.OrderId == orderId).ExecuteUpdateAsync(set => set.SetProperty(row => row.UpdatedAt, later))),
                ("a removed package", seed.TenantId, (db, tenantId) => db.ShipmentPackages.Where(row => row.TenantId == tenantId && row.OriginExternalPackageId != null).ExecuteDeleteAsync()),
                ("a store's version", seed.TenantId, (db, tenantId) => db.PlatformConnections.Where(row => row.TenantId == tenantId && row.Id == storeId).ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, row => row.Version + 1))),
                ("a hand-added resend's version", seed.TenantId, (db, tenantId) => db.ManualResends.Where(row => row.TenantId == tenantId && row.ShippedAt == null).ExecuteUpdateAsync(set => set.SetProperty(row => row.Version, row => row.Version + 1))),
                ("a removed hand-added resend", seed.TenantId, (db, tenantId) => db.ManualResends.Where(row => row.TenantId == tenantId && row.ShippedAt != null).ExecuteDeleteAsync()),
                // Another tenant's rows move neither stamp.
                ("another tenant's orders", other.TenantId, (db, tenantId) => db.Orders.Where(row => row.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(row => row.UpdatedAt, later.AddMinutes(1)))),
                ("another tenant's resends", other.TenantId, (db, tenantId) => db.ManualResends.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync())
            };
            foreach (var change in changes)
            {
                await using (var db = fixture.CreateContext()) await change.Apply(db, change.TenantId);
                var after = await StampsAsync();
                var moves = change.TenantId == seed.TenantId;
                Assert.True(after.ByTable != before.ByTable == moves, $"the table-by-table stamp after {change.Name}");
                Assert.True(after.One != before.One == moves, $"the one-read stamp after {change.Name}");
                before = after;
            }
        }
        finally
        {
            await CleanAsync(seed);
            await CleanAsync(other);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The change stamp's last read (OrderSummaryStampAsync): the hand-added resends' version sum.
    private static bool IsStampRead(string command) =>
        command.Contains("manual_resends", StringComparison.Ordinal) && command.Contains("sum(", StringComparison.OrdinalIgnoreCase);

    // Per store, the orders each tab lists under the query: what the cards show.
    private static async Task<(IReadOnlyDictionary<string, int> NewByConnection, IReadOnlyDictionary<string, int> ResentByConnection)> ExpectedCardsAsync(MarketplaceSalesService service, Guid tenantId, OrderListQuery query)
    {
        async Task<IReadOnlyDictionary<string, int>> PerStore(string tab) =>
            (await service.OrdersAsync(tenantId, 100, 1, null, query with { Status = tab }, CancellationToken.None)).Items
                .GroupBy(order => order.ConnectionId).ToDictionary(group => group.Key.ToString()!, group => group.Count());
        return (await PerStore("NEW"), await PerStore("RESENT"));
    }

    private static async Task AssertCountersAreListTotals(MarketplaceSalesService service, Guid tenantId, OrderListQuery query, OrderSummaryView summary)
    {
        var byTab = new Dictionary<string, int>
        {
            ["ALL"] = summary.All,
            ["NEW"] = summary.New,
            ["PROCESSING"] = summary.Processing,
            ["SHIPPED"] = summary.Shipped,
            ["DELIVERED"] = summary.Delivered,
            ["RESENT"] = summary.Resent,
            ["ON_HOLD"] = summary.OnHold,
            ["CANCELLED"] = summary.Cancelled,
            ["RETURNED"] = summary.Returned,
            ["RETURN_IN_TRANSIT"] = summary.ReturnInTransit,
            ["PARTIALLY_CANCELLED"] = summary.PartiallyCancelled,
            ["MANUAL_REVIEW"] = summary.ManualReview,
            ["PENDING"] = summary.Pending,
            ["UNVERIFIED"] = summary.Unverified,
            ["PAYMENT_PENDING"] = summary.PaymentPending,
            ["UNDELIVERED"] = summary.Undelivered,
            ["LATE"] = summary.Late
        };
        foreach (var tab in Tabs)
            Assert.True(byTab[tab] == (await service.OrdersAsync(tenantId, 100, 1, null, query with { Status = tab }, CancellationToken.None)).TotalCount, $"{tab} counter differs from its list total");
    }

    private static int Occurrences(string text, string part)
    {
        var count = 0;
        for (var index = text.IndexOf(part, StringComparison.Ordinal); index >= 0; index = text.IndexOf(part, index + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    internal sealed record Seeded(Guid TenantId);

    // Orders of two stores in most tabs: new (one late), shipped, delivered, cancelled, returned, a resend, and a partly
    // cancelled one; some named "Ayşe" and some with an "ELBISE" product, for the search. Each store also has two resends
    // the owner added by hand: one waiting ("Ayşe", shipped tab) and one marked handed to the carrier ("Mehmet").
    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"sq-{Guid.NewGuid():N}"[..16], DisplayName = "sq", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var stores = new[] { "TRENDYOL", "HEPSIBURADA" }.Select(code => new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = code, Environment = "STAGE", DisplayName = code, ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" }).ToArray();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.AddRange(stores);
        var index = 0;
        void Add(PlatformConnection store, string derived, ShipmentPackageStatus status, string name, string title, bool late = false, bool resend = false, bool partlyCancelled = false, bool? manualResendShipped = null, bool micro = false)
        {
            index++;
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = store.Id,
                ExternalOrderId = $"sq-{index}",
                OrderNumber = $"SQ{index}",
                Currency = "TRY",
                OrderedAt = now.AddHours(-index),
                LastRemoteModifiedAt = now,
                ShipmentDueAt = late ? now.AddHours(-1) : derived == "NEW" ? now.AddDays(1) : null,
                // A Trendyol micro-export order: the micro flag and a foreign storefront (MicroExportRule).
                CustomerSnapshotJson = micro ? $"{{\"customerFirstName\":\"{name}\",\"micro\":true}}" : $"{{\"customerFirstName\":\"{name}\"}}",
                StoreFrontCode = micro ? "AZ" : null,
                ShipmentAddressSnapshotJson = $"{{\"fullName\":\"{name}\"}}",
                InvoiceAddressSnapshotJson = $"{{\"fullName\":\"{name}\"}}",
                DerivedStatus = derived,
                CreatedAt = now,
                UpdatedAt = now,
                Version = 1
            }.Derived();
            db.Orders.Add(order);
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = $"SQ-{index}", TitleSnapshot = title, OrderedQuantity = 2, CancelledQuantity = partlyCancelled ? 1 : derived == "CANCELLED" ? 2 : 0, UnitPrice = 10m, VatRate = 20m, RawStatus = derived });
            db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, OrderId = order.Id, ExternalPackageId = $"sq-{index}", Status = status, RawStatus = status.ToString(), CargoProviderExternalId = index % 2 == 0 ? "ARAS" : "YURTICI", StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            if (resend)
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, OrderId = order.Id, ExternalPackageId = $"sq-{index}-r", OriginExternalPackageId = $"sq-{index}", CreatedBy = "resend", Status = ShipmentPackageStatus.New, RawStatus = "Created", StatusOccurredAt = now, MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            // A re-shipment the owner added by hand (ManualResendService): under Yeniden Gönderimler, and on the card until shipped.
            if (manualResendShipped is { } shipped)
                db.ManualResends.Add(new ManualResend { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, CreatedAt = now, ShippedAt = shipped ? now : null, UpdatedAt = now, Version = 1 });
        }
        foreach (var store in stores)
        {
            Add(store, "NEW", ShipmentPackageStatus.New, "Ayşe", "Kadın Elbise");
            Add(store, "NEW", ShipmentPackageStatus.New, "Mehmet", "Gömlek", late: true);
            Add(store, "NEW", ShipmentPackageStatus.New, "Mehmet", "Kadın Elbise", partlyCancelled: true);
            Add(store, "SHIPPED", ShipmentPackageStatus.Shipped, "Ayşe", "Gömlek", manualResendShipped: false);
            Add(store, "DELIVERED", ShipmentPackageStatus.Delivered, "Zeynep", "Kadın Elbise");
            Add(store, "DELIVERED", ShipmentPackageStatus.Delivered, "Mehmet", "Kadın Elbise", manualResendShipped: true);
            Add(store, "DELIVERED", ShipmentPackageStatus.Delivered, "Ayşe", "Pantolon", resend: true);
            Add(store, "CANCELLED", ShipmentPackageStatus.Cancelled, "Ayşe", "Kadın Elbise");
            Add(store, "RETURNED", ShipmentPackageStatus.Returned, "Zeynep", "Gömlek");
        }
        // Two micro-export orders of the Trendyol store: one pending (the Mikro İhracat card counts it), one delivered.
        Add(stores[0], "NEW", ShipmentPackageStatus.New, "Leyla", "Gömlek", micro: true);
        Add(stores[0], "DELIVERED", ShipmentPackageStatus.Delivered, "Leyla", "Gömlek", micro: true);
        await db.SaveChangesAsync();
        return new(tenant.Id);
    }

    private async Task CleanAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.ManualResends.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == seed.TenantId).ExecuteDeleteAsync();
    }

    private static AppDbContext Context(CommandCapture capture) =>
        TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(capture).Options);

    private MarketplaceSalesService Service(AppDbContext db) =>
        new(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

    private sealed class CommandCapture : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
