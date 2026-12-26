using System.Text.Json;
using MarketplaceHub.Domain;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // L83-T: an order whose package is gone, or cancelled, since its invoice was approved. The draft froze the carrier, so nothing
    // before the marketplace check stops it; that check finds no package to read, and E-Faturam is never called.
    [PostgreSqlTheory]
    [InlineData(false, "MARKETPLACE_INVOICE_PRECHECK_FAILED")]
    [InlineData(true, "INVOICE_ORDER_FULLY_CANCELLED")]
    public async Task ASubmitOfAnOrderWithoutAnActivePackageNeverReachesTheProvider(bool cancelled, string code)
    {
        var seed = NewUnsentSeed($"no-package-{cancelled}");
        seed.Invoice.PackageId = null;
        var line = NewOrderLine(seed, "A", 120m);
        line.SourceSnapshotJson = """{"product":{"vatRate":20}}""";
        var invoiceLine = NewInvoiceLine(seed, line, 1);
        (invoiceLine.UnitPrice, invoiceLine.VatAmount) = (100m, 20m);
        var protection = new EphemeralDataProtectionProvider();
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.InvoiceLines.Add(invoiceLine);
            db.InvoicePartySnapshots.Add(new InvoicePartySnapshot
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Tenant.Id,
                InvoiceId = seed.Invoice.Id,
                Role = "RECEIVER",
                ProtectedContent = protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1").Protect(JsonSerializer.Serialize(new
                {
                    FiscalDeliveryPackage = new { seed.Package.ExternalPackageId, seed.Package.CargoProviderExternalId, seed.Package.StatusOccurredAt }
                })),
                ContentHash = "no-package",
                CreatedAt = fixture.Now
            });
        });
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var package = db.ShipmentPackages.Where(item => item.Id == seed.Package.Id);
                Assert.Equal(1, cancelled ? await package.ExecuteUpdateAsync(set => set.SetProperty(item => item.Status, ShipmentPackageStatus.Cancelled)) : await package.ExecuteDeleteAsync());
            }
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "req-no-package")) };
            JobExecutionResult result;
            await using (var db = fixture.CreateContext())
                result = await InvoicingJobProcessorGraph.Create(db, provider, UnverifiedRead(), null!, fixture.TimeProvider, new ConfigurationBuilder().Build(), protection).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "no-package", CancellationToken.None);

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            Assert.False(result.Succeeded);
            Assert.Equal((code, 0, (string?)null, (string?)null), (invoice.LastErrorCode, provider.SubmitCalls, invoice.ExternalReference, invoice.InvoiceNumber));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}
