using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026, after an independent review of AdjustmentOrderRead.cs: the link that was held back because the whole order came back, once
// the return is taken back; a delivery job that runs while its order read is still being stored; and an invoice of the units that were
// left after an earlier return.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // Two units ordered, one came back before the invoice: the invoice holds the one that was kept and is valid. Only that one's return
    // ends it.
    [PostgreSqlFact]
    public async Task AnInvoiceOfTheUnitsLeftAfterAnEarlierReturn_IsNotCalledReturned()
    {
        var seed = NewDeliveredSeed("earlier-return", InvoiceStatus.Completed);
        var line = NewOrderLine(seed, "B", 40m);
        var invoiceLine = NewInvoiceLine(seed, line, 1);
        invoiceLine.Quantity = 1m;
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        delivered.InvoiceLink = DeliveredLink(seed);
        await SeedAsync(seed, db =>
        {
            AddDelivered(db, seed, delivered);
            db.OrderLines.Add(line);
            db.InvoiceLines.Add(invoiceLine);
            AddApprovedReturn(db, seed, (line, 1m));
        });
        try
        {
            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
            await using (var db = fixture.CreateContext())
                Assert.Equal(0, await db.OperationalIssues.CountAsync(issue => issue.TenantId == seed.Tenant.Id));
            await ReadOrderWithoutTheInvoiceAsync(seed, "B", 2m);
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));

            await using (var db = fixture.CreateContext())
            {
                AddApprovedReturn(db, seed, (line, 1m));
                await db.SaveChangesAsync();
            }
            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.AdjustmentRequired, AdjustmentCode), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The same beside another product: the earlier return is not on the note, the later one is; a note the old measure left open closes.
    [PostgreSqlFact]
    public async Task AnEarlierReturnOfOneProduct_IsNotOnTheReturnNote()
    {
        var seed = NewDeliveredSeed("earlier-return-note", InvoiceStatus.Completed);
        var (lineA, lineB) = (NewOrderLine(seed, "A", 40m), NewOrderLine(seed, "B", 40m));
        var invoiceLineB = NewInvoiceLine(seed, lineB, 2);
        invoiceLineB.Quantity = 1m;
        await SeedAsync(seed, db =>
        {
            AddDelivered(db, seed, NewDeliveryState(seed, "CONFIRMED"));
            db.OrderLines.AddRange(lineA, lineB);
            db.InvoiceLines.AddRange(NewInvoiceLine(seed, lineA, 1), invoiceLineB);
            AddApprovedReturn(db, seed, (lineB, 1m));
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Tenant.Id,
                DedupeKey = InvoiceAdjustmentTracking.ReturnDocumentIssueKey(seed.Invoice.Id),
                Code = InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode,
                Summary = "1 ürünün iadesi kabul edildi (line-B).",
                Status = IssueStatus.Open,
                FirstSeenAt = fixture.Now,
                LastSeenAt = fixture.Now,
                OccurrenceCount = 1
            });
        });
        try
        {
            await ScanAsync(seed);
            Assert.Equal("", await ReturnNoteAsync(seed));

            await using (var db = fixture.CreateContext())
            {
                AddApprovedReturn(db, seed, (lineA, 1m));
                await db.SaveChangesAsync();
            }
            await ScanAsync(seed);
            Assert.Contains("1 ürünün iadesi kabul edildi (line-A)", await ReturnNoteAsync(seed), StringComparison.Ordinal);
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    private async Task<string> ReturnNoteAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return (await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(db, seed.Tenant.Id, [seed.Invoice.Id], CancellationToken.None)).GetValueOrDefault(seed.Invoice.Id) ?? "";
    }
}
