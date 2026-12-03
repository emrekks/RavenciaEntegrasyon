using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan 4 Dec 2026 (B7, B2): the order invoice check (Hepsiburada, Shopify) re-read invoiced and settled orders every
// hour (13,436 Hepsiburada reads in 7 days, 1 change), and a run whose orders failed still ended "başarılı". Invoiced and
// settled packages are read once a day now; not invoiced, unknown or never read ones on every run. A run with failed
// order reads ends awaiting review (JOB_PARTIAL).
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task InvoiceCheck_ReadsSettledPackagesDaily_KeepsPendingAndUnknownFrequent_AndAFailedReadIsPartial()
    {
        var now = fixture.Now;
        var (tenant, connection) = await SeedInvoiceCadenceOrdersAsync("b7-cadence",
            (MarketplaceInvoiceStatus.Invoiced, now.AddHours(-2)),
            (MarketplaceInvoiceStatus.Invoiced, now.AddHours(-25)),
            (MarketplaceInvoiceStatus.NotInvoiced, now.AddMinutes(-1)),
            (MarketplaceInvoiceStatus.Unknown, null));
        var orderPort = new ReadOnlyOrderTestPort(CadencePackage(),
            directOrderError: new AdapterError(AdapterErrorClass.Remote5xx, "SHOPIFY_UNAVAILABLE", "Shopify geçici olarak yanıt vermedi.", 503, null, null));
        try
        {
            var result = await RunShopifyInvoiceCheckAsync(tenant.Id, connection.Id, orderPort, "b7-cadence-run");

            // The invoiced package read two hours ago waits for its daily read; the other three are read.
            Assert.Equal(3, orderPort.OrderReadCalls);
            Assert.Equal(JobCompletionKind.ManualReview, result.Kind);
            Assert.Equal(InvoiceCheckRun.PartialFailureCode, result.ErrorCode);
            Assert.Contains("3 siparişten 3", result.ErrorSummary);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task InvoiceCheck_WithNothingDue_SucceedsWithoutReading()
    {
        var (tenant, connection) = await SeedInvoiceCadenceOrdersAsync("b7-settled", (MarketplaceInvoiceStatus.Invoiced, fixture.Now.AddHours(-23)));
        var orderPort = new ReadOnlyOrderTestPort(CadencePackage());
        try
        {
            var result = await RunShopifyInvoiceCheckAsync(tenant.Id, connection.Id, orderPort, "b7-settled-run");

            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.Equal(0, orderPort.OrderReadCalls);
        }
        finally
        {
            await DeleteInvoiceTestTenantAsync(tenant.Id);
        }
    }

    private RemotePackage CadencePackage() => new("b7-package", null, "Delivered", fixture.Now, null, null, [], GrossAmount: 100m, NetAmount: 100m);

    private async Task<JobExecutionResult> RunShopifyInvoiceCheckAsync(Guid tenantId, Guid connectionId, ReadOnlyOrderTestPort orderPort, string correlationId)
    {
        await using var processorDb = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(
            processorDb,
            null!, null!, null!, null!, orderPort, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(tenantId, connectionId, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, "{}", correlationId, CancellationToken.None);
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedInvoiceCadenceOrdersAsync(string code, params (MarketplaceInvoiceStatus Status, DateTimeOffset? ObservedAt)[] packages)
    {
        var tenant = NewTenant(code);
        var connection = NewQuestionConnection(tenant);
        connection.PlatformCode = "SHOPIFY";
        connection.ExternalStoreId = $"{code}.myshopify.com";
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        for (var index = 0; index < packages.Length; index++)
        {
            var orderId = Guid.CreateVersion7();
            db.Orders.Add(NewInvoiceTestOrder(tenant.Id, connection.Id, orderId, $"{code}-order-{index}", isReturnClaim: false, fixture.Now));
            var package = NewInvoiceTestPackage(tenant.Id, connection.Id, orderId, Guid.CreateVersion7(), $"{code}-package-{index}", fixture.Now);
            package.MarketplaceInvoiceStatus = packages[index].Status;
            package.MarketplaceInvoiceObservedAt = packages[index].ObservedAt;
            db.ShipmentPackages.Add(package);
        }
        await db.SaveChangesAsync();
        return (tenant, connection);
    }
}
