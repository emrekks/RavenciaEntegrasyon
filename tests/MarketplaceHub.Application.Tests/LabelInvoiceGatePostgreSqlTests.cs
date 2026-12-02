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
        var (tenant, order, _) = await SeedAsync(customerJson, invoiceStatus);
        await using var db = fixture.CreateContext();
        var printed = await Service(db).MarkLabelPrintedAsync(tenant.Id, order.Id, CancellationToken.None);
        Assert.True(printed.Succeeded, printed.Error?.Message);
        Assert.True(printed.Value);
        Assert.NotNull((await db.Orders.AsNoTracking().SingleAsync(x => x.Id == order.Id)).LabelPrintedAt);
    }

    private MarketplaceSalesService Service(AppDbContext db) =>
        new(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

    private async Task<(Tenant Tenant, Order Order, ShipmentPackage Package)> SeedAsync(string customerJson, MarketplaceInvoiceStatus invoiceStatus = MarketplaceInvoiceStatus.NotInvoiced)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"lg-{Guid.NewGuid():N}"[..16], DisplayName = "lg", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "lg", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"LG{Guid.NewGuid():N}"[..14], OrderNumber = $"LG{Guid.NewGuid():N}"[..14], Currency = "TRY", OrderedAt = now, LastRemoteModifiedAt = now, CustomerSnapshotJson = customerJson, ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"P{Guid.NewGuid():N}"[..12], RawStatus = "Picking", Status = ShipmentPackageStatus.Processing, StatusOccurredAt = now, CargoProviderExternalId = "ARASMP", CargoTrackingNumber = "7330000000001", MarketplaceInvoiceStatus = invoiceStatus, CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        await db.SaveChangesAsync();
        return (tenant, order, package);
    }
}
