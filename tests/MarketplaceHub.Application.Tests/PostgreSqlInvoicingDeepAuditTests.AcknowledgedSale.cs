using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The owner's "Yine de Kes" at the submit job itself: the last check before the provider is called.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // An order returned in full goes to E-Faturam only when the owner's acknowledgement is on its invoice, and then once;
    // without it nothing is sent.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASubmitOfAFullyReturnedOrderReachesTheProviderOnlyWithTheOwnersAcknowledgement(bool acknowledged)
    {
        var seed = NewUnsentSeed($"ack-submit-{acknowledged}");
        // The whole order's invoice, as "Yine de Kes" drafts it.
        seed.Invoice.PackageId = null;
        seed.Invoice.NoInvoiceDueAcknowledgedAt = acknowledged ? fixture.Now : null;
        var line = NewOrderLine(seed, "A", 120m);
        // Pazarama's own VAT field: the line's rate is known.
        line.SourceSnapshotJson = """{"product":{"vatRate":20}}""";
        var invoiceLine = NewInvoiceLine(seed, line, 1);
        (invoiceLine.UnitPrice, invoiceLine.VatAmount) = (100m, 20m);
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Marketplace.Id, OrderId = seed.Order.Id, ExternalClaimId = $"claim-{Guid.NewGuid():N}", Status = ReturnClaimStatus.Approved, RawStatus = "Accepted", LastRemoteModifiedAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        // The carrier and shipping date an e-Archive names, as the draft froze them.
        var protection = new EphemeralDataProtectionProvider();
        var receiver = new InvoicePartySnapshot
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            InvoiceId = seed.Invoice.Id,
            Role = "RECEIVER",
            ProtectedContent = protection.CreateProtector("MarketplaceHub.InvoicePartySnapshot.v1").Protect(JsonSerializer.Serialize(new
            {
                FiscalDeliveryPackage = new { seed.Package.ExternalPackageId, seed.Package.CargoProviderExternalId, seed.Package.StatusOccurredAt }
            })),
            ContentHash = "ack-submit",
            CreatedAt = fixture.Now
        };
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.InvoiceLines.Add(invoiceLine);
            db.InvoicePartySnapshots.Add(receiver);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = "A", Quantity = line.OrderedQuantity, RawStatus = "Accepted" });
        });
        try
        {
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(seed.Invoice.Id).ToString("D");
            var provider = new ScriptedProvider { SubmitResult = AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "req-ack")) };
            JobExecutionResult result;
            await using (var db = fixture.CreateContext())
                result = await InvoicingJobProcessorGraph.Create(db, provider, UnverifiedRead(), null!, fixture.TimeProvider, new ConfigurationBuilder().Build(), protection).ProcessAsync(seed.Tenant.Id, seed.Provider.Id, InvoicingJobTypes.InvoiceSubmit, InvoicePayload(seed), "ack-submit", CancellationToken.None);

            await using var verification = fixture.CreateContext();
            var invoice = await verification.Invoices.AsNoTracking().SingleAsync(item => item.Id == seed.Invoice.Id);
            if (acknowledged)
            {
                Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
                Assert.Equal((1, uuid), (provider.SubmitCalls, invoice.ExternalReference));
            }
            else
            {
                Assert.False(result.Succeeded);
                Assert.Equal(InvoiceSaleReturnPolicy.FullyReturnedCode, invoice.LastErrorCode);
                Assert.Equal((0, (string?)null), (provider.SubmitCalls, invoice.ExternalReference));
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}
