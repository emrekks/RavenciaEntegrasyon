using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// GET /reports/sales from the database: a Hepsiburada order's recorded cargo, service fee and withholding tax replace the
// tariff (L22-1), an order without them takes the share the store's other records show, and a Shopify order goes to the country its address names (L91-1).
[Collection("postgres-integration")]
public sealed class ReportMarketplaceChargesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task The_sales_report_reads_the_recorded_charges_and_the_shopify_country()
    {
        var now = DateTimeOffset.UtcNow;
        var at = now.AddDays(-5);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"mc-{Guid.NewGuid():N}"[..24], DisplayName = "mc", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        PlatformConnection Connection(string platform) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var hepsiburada = Connection("HEPSIBURADA");
        var shopify = Connection("SHOPIFY");
        Order Sale(PlatformConnection connection, string address) => new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = $"mc-{Guid.NewGuid():N}"[..20],
            OrderNumber = $"mc-{Guid.NewGuid():N}"[..20],
            Currency = "TRY",
            GrossAmount = 880m,
            NetAmount = 880m,
            OrderedAt = at,
            LastRemoteModifiedAt = at,
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = address,
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        OrderLine Line(Order order) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = $"{order.OrderNumber}-1", Sku = "MC", TitleSnapshot = "Bluz", SourceSnapshotJson = "{}", OrderedQuantity = 1m, UnitPrice = 880m, VatRate = 10m, RawStatus = "Delivered" };
        var billed = Sale(hepsiburada, "{}");
        var waiting = Sale(hepsiburada, "{}");
        var abroad = Sale(shopify, """{"country":"Germany"}""");
        MarketplaceFinanceTransaction Record(string type, string category, decimal debt, decimal credit = 0m, string? number = null) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = hepsiburada.Id,
            PlatformCode = "HEPSIBURADA",
            Source = "HEPSIBURADA_TRANSACTIONS",
            ExternalId = Guid.NewGuid().ToString("N"),
            RequestedType = "OrderBased",
            TransactionType = type,
            Category = category,
            TransactionDate = at,
            OrderNumber = number ?? billed.OrderNumber,
            Currency = "TRY",
            Debt = debt,
            Credit = credit,
            RawJson = "{}",
            FirstSeenAt = now,
            UpdatedAt = now
        };

        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.AddRange(hepsiburada, shopify);
            db.Orders.AddRange(billed, waiting, abroad);
            db.OrderLines.AddRange(Line(billed), Line(waiting), Line(abroad));
            db.MarketplaceFinanceTransactions.AddRange(Record("ShipmentCostSharingExpense", MarketplaceFinanceCategories.Cargo, 91.19m),
                Record("PaymentServiceCostReflection", MarketplaceFinanceCategories.Other, 7.57m), Record("Stoppage", MarketplaceFinanceCategories.Stoppage, 8m));
            // Five settled sales: 9 TL of every 1,000 TL paid. A returned one, whose fee was given back, says nothing of it.
            foreach (var number in Enumerable.Range(1, 6).Select(index => $"S-{index}"))
            {
                db.MarketplaceFinanceTransactions.AddRange(Record("Payment", MarketplaceFinanceCategories.Sale, 0m, 1000m, number), Record("PaymentServiceCostReflection", MarketplaceFinanceCategories.Other, 9m, 0m, number));
                if (number == "S-6")
                    db.MarketplaceFinanceTransactions.AddRange(Record("Return", MarketplaceFinanceCategories.Return, 1000m, 0m, number), Record("ProcessingFeeExpense", MarketplaceFinanceCategories.ServiceFee, 13.19m, 0m, number));
            }
            await db.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var day = DateOnly.FromDateTime(at.UtcDateTime);
            var result = await new ReportsService(db, TimeProvider.System).SalesAsync(tenant.Id, new ReportSalesQuery(day.AddDays(-1), day.AddDays(1), null, null, null, false), CancellationToken.None);
            Assert.True(result.Succeeded);
            var costs = result.Value!.Costs!;
            Assert.Equal((3, 1, 91.19m), (costs.Cargo!.PlatformOrders, costs.Cargo.PlatformBilledOrders, costs.Cargo.PlatformReal));
            // The other Hepsiburada order at the 1 desi price; the Shopify shop entered no costs, so its order's are unknown.
            Assert.Equal((98.39m, 1), (costs.Cargo.PlatformEstimated, costs.Cargo.StoreCostsMissingOrders));
            var fee = costs.Lines.Single(line => line.Category == MarketplaceFinanceCategories.ServiceFee);
            Assert.Equal((7.57m, 7.92m), (fee.OrderLinked, fee.Estimated));
            // The store's Masraflar page shows the mean of the same records.
            Assert.Equal(9m, (await new StoreCostFiguresService(db, new ConnectionAuditTrail(db, TimeProvider.System), TimeProvider.System, null).GetAsync(tenant.Id, hepsiburada.Id, CancellationToken.None)).Value!.Panel.ServiceFee);
            // The two Hepsiburada sales carry VAT; the one sent to Germany none.
            Assert.Equal(160m, costs.NetVat!.SalesVat);
        }
    }
}
