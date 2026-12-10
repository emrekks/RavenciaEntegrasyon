using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Imports;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (big job 7, F3/F4): the order's derived columns (BuyerType; CustomerSearchName with its stamp) as every writer of an
// order's snapshots leaves them in the database after the save. They were filled by two SaveChanges hooks from the tracker's
// view of the snapshots; the writers now call OrderSnapshots (and AppDbContext only checks). The rows each writer leaves must read
// the same before and after that move. The order-ingestion writers are pinned by the OrderUpserts goldens (they store both columns);
// these are the others: the Hepsiburada enrichment of a stale order, the Shopify CSV import, the Hepsiburada address event, and
// a save that changes no snapshot (which must leave both columns and the stamp alone).
[Collection("postgres-integration")]
public sealed class OrderDerivedColumnsWritersCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Modified = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private sealed record Seeded(Tenant Tenant, PlatformConnection Connection, Order Order);

    private async Task<Seeded> SeedAsync(string customer, string shipment, string invoice)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"derived-{Guid.NewGuid():N}", DisplayName = "derived", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "HEPSIBURADA",
            Environment = "PRODUCTION",
            DisplayName = "Hepsiburada",
            ExternalStoreId = $"s-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            Version = 1
        };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "HB-1",
            OrderNumber = "HB-1",
            Currency = "TRY",
            OrderedAt = Modified.AddDays(-2),
            LastRemoteModifiedAt = Modified,
            CustomerSnapshotJson = customer,
            ShipmentAddressSnapshotJson = shipment,
            InvoiceAddressSnapshotJson = invoice,
            DerivedStatus = "SHIPPED",
            CreatedAt = Modified.AddDays(-2),
            UpdatedAt = Modified,
            Version = 4
        }.Derived();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        return new Seeded(tenant, connection, order);
    }

    private async Task CleanupAsync(Seeded seeded)
    {
        await using var db = fixture.CreateContext();
        await db.OrderLines.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
        await db.InboxMessages.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.Id == seeded.Connection.Id).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == seeded.Tenant.Id).ExecuteDeleteAsync();
    }

    private async Task<(string? Buyer, string? Name, bool StampKept, bool StampSet)> StoredAsync(Seeded seeded)
    {
        await using var db = fixture.CreateContext();
        var row = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == seeded.Order.Id);
        return (row.BuyerType, row.CustomerSearchName, row.CustomerSearchStamp == seeded.Order.CustomerSearchStamp, row.CustomerSearchStamp is not null);
    }

    // Seeds an order, lets a writer change the tracked order and saves; returns the columns before and after.
    private async Task<((string? Buyer, string? Name, bool StampKept, bool StampSet) Before, (string? Buyer, string? Name, bool StampKept, bool StampSet) After)> RunAsync(
        string customer, string shipment, string invoice, Func<AppDbContext, Order, Task> write)
    {
        var seeded = await SeedAsync(customer, shipment, invoice);
        try
        {
            var before = await StoredAsync(seeded);
            await using (var db = fixture.CreateContext())
            {
                var order = await db.Orders.SingleAsync(x => x.Id == seeded.Order.Id);
                await write(db, order);
                await db.SaveChangesAsync();
            }
            return (before, await StoredAsync(seeded));
        }
        finally
        {
            await CleanupAsync(seeded);
        }
    }

    [PostgreSqlFact]
    public async Task TheHepsiburadaEnrichmentOfAStaleOrder_RefreshesBothColumns()
    {
        var (before, after) = await RunAsync("""{"name":"Existing buyer","marketplaceInvoiceStatus":"UNKNOWN"}""", "{}", "{}", (db, order) =>
        {
            var remote = new RemoteOrder("HB-1", "HB-1", order.OrderedAt, Modified.AddHours(-1), "TRY", 999m, 20m, 979m,
                """{"name":"Older buyer","marketplaceInvoiceStatus":"NOT_INVOICED"}""", """{"city":"Istanbul","fullName":"Teslim Alan"}""", """{"taxOffice":"Test office","taxNumber":"1234567890","company":"Örnek Ltd"}""",
                [], [], "{}", null);
            Assert.True(HepsiburadaStaleOrderEnrichmentPolicy.Apply(order, [], remote, Modified.AddDays(1)) >= 0);
            return Task.CompletedTask;
        });

        Assert.Equal("Existing buyer", before.Name);
        Assert.Equal(("Corporate", "Existing buyer", false, true), (after.Buyer, after.Name, after.StampKept, after.StampSet));
    }

    [PostgreSqlFact]
    public async Task TheShopifyCsvImport_RefreshesBothColumns()
    {
        var (_, after) = await RunAsync("""{"name":"Existing buyer"}""", "{}", "{}", (db, order) =>
        {
            var empty = new ShopifyOrderCsvAddress(null, null, null, null, null, null, null, null, null, null);
            var imported = new ShopifyOrderCsvOrder("#1001", Modified, "TRY", 100m, 0m, 0m, 100m, 0m, "buyer@example.test", "5550000000", "paid", "fulfilled", "manual",
                empty with { Name = "Mehmet Demir", City = "Ankara" }, empty with { Name = "Mehmet Demir", City = "Ankara" }, [], null);
            Assert.True(ShopifyOrderCsvImportService.ApplyOrder(order, imported, Modified.AddHours(1)));
            return Task.CompletedTask;
        });

        Assert.Equal(("Individual", "Existing buyer", false, true), (after.Buyer, after.Name, after.StampKept, after.StampSet));
    }

    [PostgreSqlFact]
    public async Task TheHepsiburadaAddressEvent_RefreshesTheSearchNameFromTheShipmentAddress()
    {
        var (before, after) = await RunAsync("{}", "{}", "{}", async (db, order) =>
        {
            using var body = System.Text.Json.JsonDocument.Parse("""{"orderNumber":"HB-1","fullName":"Zeynep Kaya","address":"X Sokak 1"}""");
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            db.InboxMessages.Add(new InboxMessage { Id = Guid.CreateVersion7(), TenantId = order.TenantId, Source = "HEPSIBURADA_WEBHOOK", ExternalMessageId = "m-1", PayloadHash = "h", ReceivedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            await processor.ApplyHepsiburadaShippingAddressAsync(order.TenantId, order.ConnectionId, "HB-1", body.RootElement, "m-1", CancellationToken.None);
        });

        Assert.Equal("—", before.Name);
        Assert.Equal(("Individual", "Zeynep Kaya", false, true), (after.Buyer, after.Name, after.StampKept, after.StampSet));
    }

    // A save that changes no snapshot leaves the derived columns and the stamp as they were.
    [PostgreSqlFact]
    public async Task ASaveThatChangesNoSnapshot_LeavesBothColumnsAndTheStampAlone()
    {
        var (before, after) = await RunAsync("""{"name":"Existing buyer"}""", "{}", "{}", (db, order) =>
        {
            order.DerivedStatus = "DELIVERED";
            order.UpdatedAt = Modified.AddDays(2);
            return Task.CompletedTask;
        });

        Assert.Equal((before.Buyer, before.Name), (after.Buyer, after.Name));
        Assert.True(after.StampKept);
    }
}
