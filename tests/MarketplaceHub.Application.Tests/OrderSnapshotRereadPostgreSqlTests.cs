using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-002 (big job 7, F3/F4), review of the order hooks' move: an order read that brings the order again with the same content but
// another JSON key order or spacing (the Hepsiburada and Shopify merges write their own formatting) must rewrite nothing and send no
// event (SyncNoOpWrites, live 10 Nov 2026), and a read that really changes a snapshot refreshes the derived columns with a new stamp.
// The test builds the order through the real ingestion (UpsertOrder), so it reads the same on the code that filled the columns in a SaveChanges
// hook and on the code that fills them where the snapshots are written (OrderSnapshots).
[Collection("postgres-integration")]
public sealed class OrderSnapshotRereadPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Customer = """{"customerFirstName":"Ayşe","customerLastName":"Yılmaz","customerEmail":"a@example.com"}""";
    private const string CustomerReformatted = """{ "customerEmail": "a@example.com", "customerLastName": "Yılmaz", "customerFirstName": "Ayşe" }""";
    private const string Address = """{"firstName":"Ayşe","lastName":"Yılmaz","address1":"Çiçek Sok. 4","city":"İstanbul"}""";
    private const string AddressReformatted = """{ "city": "İstanbul", "address1": "Çiçek Sok. 4", "lastName": "Yılmaz", "firstName": "Ayşe" }""";

    private sealed record Stored(long Version, DateTimeOffset UpdatedAt, Guid? Stamp, string? Name, string? Buyer, int Events);

    private static RemoteOrder Remote(string customer, string address, string externalOrderId)
    {
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        return new RemoteOrder(externalOrderId, externalOrderId, at.AddHours(-1), at, "TRY", 100m, 0m, 100m, customer, address, address,
            [new RemoteOrderLine("line-1", "SKU-1", "868000000001", "Test ürün", 1m, 100m, 10m, "Created", """{"id":1,"productName":"Test ürün","barcode":"868000000001"}""")],
            [new RemotePackage($"pkg-{externalOrderId}", null, "Created", at, "10", "7330000001", [new RemotePackageAllocation("line-1", 1m, 0m, 0m, 0m, 0m)], GrossAmount: 100m, NetAmount: 100m)],
            "{}");
    }

    private async Task<Stored> StoredAsync(Guid tenantId, Guid orderId)
    {
        await using var db = fixture.CreateContext();
        var order = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == orderId);
        var events = await db.IntegrationOutboxEvents.AsNoTracking().CountAsync(x => x.TenantId == tenantId && x.AggregateId == orderId);
        return new Stored(order.Version, order.UpdatedAt, order.CustomerSearchStamp, order.CustomerSearchName, order.BuyerType, events);
    }

    private async Task UpsertAsync(Guid tenantId, Guid connectionId, RemoteOrder remote)
    {
        await using var db = fixture.CreateContext();
        var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext());
        Assert.True(await service.UpsertOrder(tenantId, connectionId, remote, CancellationToken.None));
    }

    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA")]
    [InlineData("TRENDYOL")]
    public async Task ReadingTheSameOrderAgainWithAnotherJsonFormat_RewritesNothingAndSendsNoEvent(string platform)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"reread-{Guid.NewGuid():N}", DisplayName = "reread", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = platform,
            ExternalStoreId = $"s-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            Version = 1
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            await seed.SaveChangesAsync();
        }
        const string externalOrderId = "RR-1";
        try
        {
            await UpsertAsync(tenant.Id, connection.Id, Remote(Customer, Address, externalOrderId));
            Guid orderId;
            await using (var db = fixture.CreateContext())
            {
                orderId = await db.Orders.Where(x => x.TenantId == tenant.Id).Select(x => x.Id).SingleAsync();
                // The stored text takes another key order and spacing outside the tracker; the name and stamp are kept (a snapshot
                // write without a new stamp empties the name: the database trigger).
                var stamp = Guid.CreateVersion7();
                await db.Orders.Where(x => x.Id == orderId).ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.CustomerSnapshotJson, CustomerReformatted)
                    .SetProperty(x => x.ShipmentAddressSnapshotJson, AddressReformatted)
                    .SetProperty(x => x.InvoiceAddressSnapshotJson, AddressReformatted)
                    .SetProperty(x => x.CustomerSearchStamp, stamp));
            }
            var before = await StoredAsync(tenant.Id, orderId);
            Assert.Equal("Ayşe Yılmaz", before.Name);

            await UpsertAsync(tenant.Id, connection.Id, Remote(Customer, Address, externalOrderId));
            await UpsertAsync(tenant.Id, connection.Id, Remote(Customer, Address, externalOrderId));

            Assert.Equal(before, await StoredAsync(tenant.Id, orderId));
            await using var check = fixture.CreateContext();
            Assert.Equal(CustomerReformatted, await check.Orders.AsNoTracking().Where(x => x.Id == orderId).Select(x => x.CustomerSnapshotJson).SingleAsync());
        }
        finally
        {
            // The tenant and its rows stay in the test database (many tables point at a tenant); every read is scoped by it.
        }
    }

    // A read that really changes a snapshot rewrites the order, refreshes the name, the buyer type and the stamp, and tells the screens.
    [PostgreSqlFact]
    public async Task ReadingAnOrderWhoseCustomerReallyChanged_RefreshesTheDerivedColumnsWithANewStamp()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"reread-{Guid.NewGuid():N}", DisplayName = "reread", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = "Trendyol",
            ExternalStoreId = $"s-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            ApiVersion = "V1",
            Version = 1
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            await seed.SaveChangesAsync();
        }
        try
        {
            await UpsertAsync(tenant.Id, connection.Id, Remote(Customer, Address, "RR-2"));
            Guid orderId;
            await using (var db = fixture.CreateContext()) orderId = await db.Orders.Where(x => x.TenantId == tenant.Id).Select(x => x.Id).SingleAsync();
            var before = await StoredAsync(tenant.Id, orderId);
            Assert.Equal(("Ayşe Yılmaz", "Individual"), (before.Name, before.Buyer));

            var changed = Remote("""{"customerFirstName":"Zeynep","customerLastName":"Kaya","taxNumber":"1234567890","commercial":true}""", Address, "RR-2");
            await UpsertAsync(tenant.Id, connection.Id, changed with { LastModifiedAt = changed.LastModifiedAt.AddMinutes(5) });

            var after = await StoredAsync(tenant.Id, orderId);
            Assert.Equal("Zeynep Kaya", after.Name);
            Assert.NotEqual(before.Stamp, after.Stamp);
            Assert.NotNull(after.Stamp);
            Assert.True(after.Version > before.Version);
            Assert.True(after.Events > before.Events);
            Assert.Equal("Corporate", after.Buyer);
        }
        finally
        {
            // The tenant and its rows stay in the test database (many tables point at a tenant); every read is scoped by it.
        }
    }
}
