using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The fiscal checks of a draft (InvoiceDraftService.ValidateAsync): a draft whose stored lines do not carry a complete VAT
// calculation, or do not add up to its totals, keeps the reason and never becomes Ready, so no submission is queued for it.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // The world's draft is one line of 1 x 100 with 20% VAT: 100 + 20 = 120. Each row breaks one rule and keeps the others.
    [PostgreSqlTheory]
    [InlineData("no-unit", "UNSPECIFIED", 20, 20, 120, 100, 20, "FISCAL_CALCULATION_AUTHORITY_REQUIRED")]
    [InlineData("no-vat", "ADET", 20, 0, 120, 120, 0, "FISCAL_CALCULATION_AUTHORITY_REQUIRED")]
    [InlineData("zero-rate-vat", "ADET", 0, 20, 120, 100, 20, "INVOICE_ZERO_RATE_VAT_INVALID")]
    [InlineData("lines-total", "ADET", 20, 20, 119, 100, 20, "INVOICE_TOTAL_MISMATCH")]
    [InlineData("tax-total", "ADET", 20, 20, 120, 100, 19, "INVOICE_TOTAL_MISMATCH")]
    public async Task Validate_RefusesADraftWhoseFiscalCalculationIsIncomplete(string code, string unit, int rate, int vat, int lineTotal, int taxExclusive, int taxTotal, string reason)
    {
        var world = NewWorld($"fiscal-{code}");
        await WithWorldAsync(world, async () =>
        {
            Guid id;
            await using (var db = fixture.CreateContext())
            {
                var created = await Service(db, world).CreateDraftAsync(world.Tenant.Id, new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null), $"fiscal-{code}", CancellationToken.None);
                Assert.True(created.Succeeded, created.Error?.Message);
                id = created.Value!.Id;
                await db.InvoiceLines.Where(x => x.InvoiceId == id).ExecuteUpdateAsync(x => x.SetProperty(line => line.UnitSnapshot, unit)
                    .SetProperty(line => line.VatRate, (decimal)rate).SetProperty(line => line.VatAmount, (decimal)vat).SetProperty(line => line.LineTotal, (decimal)lineTotal));
                await db.Invoices.Where(x => x.Id == id).ExecuteUpdateAsync(x => x.SetProperty(invoice => invoice.TaxExclusiveTotal, (decimal)taxExclusive)
                    .SetProperty(invoice => invoice.TaxTotal, (decimal)taxTotal));
            }

            await using (var db = fixture.CreateContext())
            {
                var validated = await Service(db, world).ValidateAsync(world.Tenant.Id, id, 1, CancellationToken.None);
                Assert.True(validated.Succeeded, validated.Error?.Message);
                Assert.Equal(("VALIDATIONFAILED", reason), (validated.Value!.Status, validated.Value.LastErrorCode));
                var submitted = await Service(db, world).EnqueueSubmitAsync(world.Tenant.Id, id, validated.Value.Version, $"fiscal-{code}-submit", "fiscal", CancellationToken.None);
                Assert.False(submitted.Succeeded);
            }
            Assert.Equal(InvoiceStatus.ValidationFailed, (await StoredInvoiceAsync(id)).Status);
            Assert.False(await ReadAsync(read => read.IntegrationJobs.AnyAsync(x => x.TenantId == world.Tenant.Id)));
        });
    }
}
