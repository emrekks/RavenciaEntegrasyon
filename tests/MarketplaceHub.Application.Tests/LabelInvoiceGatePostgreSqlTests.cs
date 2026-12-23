using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan 2 Dec 2026, SK-1: "no cargo label before the invoice" for a micro-export order and for one whose export state the
// rule cannot tell held in the web only; a direct call opened a common-label job or marked the label printed. The API now
// refuses both with 409 LABEL_BLOCKED_BY_INVOICE while the invoice waits; a domestic order is not held.
[Collection("postgres-integration")]
public sealed class LabelInvoiceGatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("""{"micro":true}""", LabelInvoiceGatePolicy.MicroExportText)]
    [InlineData("{}", LabelInvoiceGatePolicy.UnknownExportText)]
    public async Task ALabelOfAnOrderWhoseInvoiceMustComeFirstIsRefusedWhileTheInvoiceWaits(string customerJson, string expected)
    {
        var (tenant, order, package) = await SeedAsync(customerJson);
        await using var db = fixture.CreateContext();
        var sales = Service(db);

        var printed = await sales.MarkLabelPrintedAsync(tenant.Id, order.Id, CancellationToken.None);
        Assert.Equal((LabelInvoiceGatePolicy.Code, 409, expected), (printed.Error?.Code, printed.Error?.Status, printed.Error?.Message));
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id)).LabelPrintedAt);

        var job = await sales.EnqueueCommonLabelAsync(tenant.Id, package.Id, package.Version, 1, 1, $"label-gate-{Guid.NewGuid():N}", "label-gate", CancellationToken.None);
        Assert.Equal((LabelInvoiceGatePolicy.Code, 409, expected), (job.Error?.Code, job.Error?.Status, job.Error?.Message));
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.CommonLabel));
    }

    [PostgreSqlTheory]
    [InlineData("""{"micro":false}""", MarketplaceInvoiceStatus.NotInvoiced)]
    [InlineData("""{"micro":true}""", MarketplaceInvoiceStatus.Invoiced)]
    public async Task ADomesticOrderOrAnInvoicedMicroExportIsNotHeld(string customerJson, MarketplaceInvoiceStatus invoiceStatus)
    {
        var (tenant, order, package) = await SeedAsync(customerJson, invoiceStatus);
        await using var db = fixture.CreateContext();
        var sales = Service(db);
        await AssertLabelRequestedAsync(db, sales, package);
        var printed = await sales.MarkLabelPrintedAsync(tenant.Id, order.Id, CancellationToken.None);
        Assert.True(printed.Succeeded, printed.Error?.Message);
        Assert.True(printed.Value);
        Assert.NotNull((await db.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id)).LabelPrintedAt);
    }

    // Review of 3 Dec 2026: a common-label job is judged by its own package (the invoice state of that package), and "label
    // printed" by the package the order list shows, so the server answers what the list row says.
    [PostgreSqlTheory]
    [InlineData(MarketplaceInvoiceStatus.Invoiced, MarketplaceInvoiceStatus.NotInvoiced)]
    [InlineData(MarketplaceInvoiceStatus.NotInvoiced, MarketplaceInvoiceStatus.Invoiced)]
    public async Task EachLabelIsJudgedByItsPackageAndLabelPrintedByTheListsRow(MarketplaceInvoiceStatus first, MarketplaceInvoiceStatus second)
    {
        var (tenant, order, package) = await SeedAsync("""{"micro":true}""", first);
        var other = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = package.ConnectionId, OrderId = order.Id, ExternalPackageId = $"P{Guid.NewGuid():N}"[..12], RawStatus = "Picking", Status = ShipmentPackageStatus.Processing, StatusOccurredAt = package.StatusOccurredAt.AddMinutes(5), CargoProviderExternalId = "ARASMP", CargoTrackingNumber = "7330000000002", MarketplaceInvoiceStatus = second, CreatedAt = package.CreatedAt, UpdatedAt = package.UpdatedAt, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.ShipmentPackages.Add(other);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var sales = Service(db);
        foreach (var (target, status) in new[] { (package, first), (other, second) })
        {
            if (status == MarketplaceInvoiceStatus.Invoiced)
            {
                await AssertLabelRequestedAsync(db, sales, target);
                continue;
            }
            var job = await sales.EnqueueCommonLabelAsync(tenant.Id, target.Id, target.Version, 1, 1, $"label-gate-{Guid.NewGuid():N}", "label-gate", CancellationToken.None);
            Assert.Equal(LabelInvoiceGatePolicy.Code, job.Error?.Code);
        }
        var row = Assert.Single((await sales.OrdersAsync(tenant.Id, 50, 1, null, new OrderListQuery(), CancellationToken.None)).Items);
        var printed = await sales.MarkLabelPrintedAsync(tenant.Id, order.Id, CancellationToken.None);
        Assert.Equal(LabelInvoiceGatePolicy.IsInvoicePending(row.InvoiceStatus), printed.Error?.Code == LabelInvoiceGatePolicy.Code);
    }

    // Review of 3 Dec 2026: a bulk print is recorded in one call whose gate reads all its orders at once; the held order is
    // refused with its reason and keeps no print, the others are marked with one outbox event each.
    [PostgreSqlFact]
    public async Task ABulkPrintRefusesTheHeldOrdersAndMarksTheRest()
    {
        var (tenant, held, package) = await SeedAsync("""{"micro":true}""");
        var domestic = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = held.ConnectionId, ExternalOrderId = $"LG{Guid.NewGuid():N}"[..14], OrderNumber = $"LG{Guid.NewGuid():N}"[..14], Currency = "TRY", OrderedAt = held.OrderedAt, LastRemoteModifiedAt = held.OrderedAt, CustomerSnapshotJson = """{"micro":false}""", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = held.CreatedAt, UpdatedAt = held.UpdatedAt, Version = 1 }.Derived();
        await using (var seed = fixture.CreateContext())
        {
            seed.Orders.Add(domestic);
            seed.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = held.ConnectionId, OrderId = domestic.Id, ExternalPackageId = $"P{Guid.NewGuid():N}"[..12], RawStatus = "Picking", Status = ShipmentPackageStatus.Processing, StatusOccurredAt = package.StatusOccurredAt, CargoProviderExternalId = "ARASMP", CargoTrackingNumber = "7330000000003", MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, CreatedAt = package.CreatedAt, UpdatedAt = package.UpdatedAt, Version = 1 });
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var eventsBefore = await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == tenant.Id && x.ResourceType == "orders");
        var result = await Service(db).MarkLabelsPrintedAsync(tenant.Id, new LabelsPrintedCommand([held.Id, domestic.Id, Guid.CreateVersion7()]), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(1, result.Value!.Marked);
        var refusal = Assert.Single(result.Value.Refused);
        Assert.Equal((held.Id, LabelInvoiceGatePolicy.Code, LabelInvoiceGatePolicy.MicroExportText), (refusal.OrderId, refusal.Code, refusal.Message));
        Assert.Null((await db.Orders.AsNoTracking().SingleAsync(x => x.Id == held.Id)).LabelPrintedAt);
        Assert.NotNull((await db.Orders.AsNoTracking().SingleAsync(x => x.Id == domestic.Id)).LabelPrintedAt);
        Assert.Equal(eventsBefore + 1, await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == tenant.Id && x.ResourceType == "orders"));
        Assert.Equal(400, (await Service(db).MarkLabelsPrintedAsync(tenant.Id, new LabelsPrintedCommand([]), CancellationToken.None)).Error?.Status);
    }

    // The label request goes through: one queued common-label job of the package's connection.
    private static async Task AssertLabelRequestedAsync(AppDbContext db, MarketplaceSalesService sales, ShipmentPackage package)
    {
        var job = await sales.EnqueueCommonLabelAsync(package.TenantId, package.Id, package.Version, 1, 1, $"label-gate-{Guid.NewGuid():N}", "label-gate", CancellationToken.None);
        Assert.True(job.Succeeded, job.Error?.Message);
        var queued = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == package.TenantId && x.JobType == MarketplaceJobTypes.CommonLabel);
        Assert.Equal((job.Value, package.ConnectionId), (queued.Id, queued.ConnectionId));
        Assert.Contains(package.Id.ToString(), queued.PayloadJson, StringComparison.OrdinalIgnoreCase);
        await db.IntegrationJobs.Where(x => x.Id == queued.Id).ExecuteDeleteAsync();
    }

    private MarketplaceSalesService Service(AppDbContext db) =>
        new(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), null!, null!, null!, null!, TimeProvider.System);

    private async Task<(Tenant Tenant, Order Order, ShipmentPackage Package)> SeedAsync(string customerJson, MarketplaceInvoiceStatus invoiceStatus = MarketplaceInvoiceStatus.NotInvoiced)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"lg-{Guid.NewGuid():N}"[..16], DisplayName = "lg", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "lg", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"LG{Guid.NewGuid():N}"[..14], OrderNumber = $"LG{Guid.NewGuid():N}"[..14], Currency = "TRY", OrderedAt = now, LastRemoteModifiedAt = now, CustomerSnapshotJson = customerJson, ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"P{Guid.NewGuid():N}"[..12], RawStatus = "Picking", Status = ShipmentPackageStatus.Processing, StatusOccurredAt = now, CargoProviderExternalId = "ARASMP", CargoTrackingNumber = "7330000000001", MarketplaceInvoiceStatus = invoiceStatus, CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = MarketplaceExternalWritePolicies.Shipment, IntervalSeconds = 0, Enabled = true, Version = 1 });
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        await db.SaveChangesAsync();
        return (tenant, order, package);
    }
}
