using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What "İade Belgesi Gerekli" says about the invoice's delivery, and that the delivery finishing is no new situation.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    private const string OnItsWay = "faturası iptal edilmedi ve pazaryerine iletilmeye devam ediyor;";
    private const string Delivered = "faturası iptal edilmedi ve pazaryerine iletildi;";

    // The two jobs no longer close by age, so a cancelled invoice closes both itself.
    [PostgreSqlFact]
    public async Task ACancelledInvoice_ClosesItsAdjustmentAndItsReturnNote()
    {
        var seed = NewSeed("note-cancelled", InvoiceStatus.Cancelled);
        OperationalIssue Issue(string key, string code) => new() { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, DedupeKey = key, Code = code, Summary = "x", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 };
        await SeedAsync(seed, db => db.OperationalIssues.AddRange(
            Issue(InvoiceAdjustmentTracking.AdjustmentIssueKey(seed.Invoice.Id), InvoiceAdjustmentTracking.AdjustmentRequiredCode),
            Issue(InvoiceAdjustmentTracking.ReturnDocumentIssueKey(seed.Invoice.Id), InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode)));
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await InvoiceAdjustmentTracking.MarkLinkRevocationRequiredAsync(db, await db.Invoices.SingleAsync(item => item.Id == seed.Invoice.Id), fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using var verify = fixture.CreateContext();
            Assert.Equal(2, await verify.OperationalIssues.CountAsync(issue => issue.TenantId == seed.Tenant.Id && issue.Status == IssueStatus.Resolved));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheReturnNote_SaysDeliveredOnceDelivered_AndIsNotANewSituation(bool markedHandled)
    {
        var seed = NewSeed($"note-{markedHandled}", InvoiceStatus.MarketplacePending);
        var lineA = NewOrderLine(seed, "A", 60m);
        var lineB = NewOrderLine(seed, "B", 60m);
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Marketplace.Id, OrderId = seed.Order.Id, ExternalClaimId = $"claim-{Guid.NewGuid():N}", Status = ReturnClaimStatus.Approved, RawStatus = "Accepted", LastRemoteModifiedAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        await SeedAsync(seed, db =>
        {
            db.OrderLines.AddRange(lineA, lineB);
            db.InvoiceLines.AddRange(NewInvoiceLine(seed, lineA, 1), NewInvoiceLine(seed, lineB, 2));
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = claim.Id, OrderLineId = lineA.Id, ExternalLineId = "A", Quantity = 1, RawStatus = "Accepted" });
        });
        var key = InvoiceAdjustmentTracking.ReturnDocumentIssueKey(seed.Invoice.Id);
        async Task<OperationalIssue> ScanAsync()
        {
            await using var db = fixture.CreateContext();
            await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None);
            await db.SaveChangesAsync();
            return await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.TenantId == seed.Tenant.Id && issue.DedupeKey == key);
        }
        try
        {
            var first = await ScanAsync();
            Assert.Contains(OnItsWay, first.Summary, StringComparison.Ordinal);
            await using (var db = fixture.CreateContext())
            {
                if (markedHandled)
                {
                    db.InvoiceReviewMarks.Add(new InvoiceReviewMark { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, PackageId = seed.Package.Id, InvoiceId = seed.Invoice.Id, ReasonKey = InvoiceWorkspaceReader.ReturnDocumentKey(first.Summary), MarkedAt = fixture.Now });
                    await db.SaveChangesAsync();
                    await db.OperationalIssues.Where(issue => issue.Id == first.Id).ExecuteUpdateAsync(set => set.SetProperty(issue => issue.Status, IssueStatus.Resolved));
                }
                await db.Invoices.Where(invoice => invoice.Id == seed.Invoice.Id).ExecuteUpdateAsync(set => set.SetProperty(invoice => invoice.Status, InvoiceStatus.Completed));
            }

            var second = await ScanAsync();
            Assert.Equal((first.Id, first.OccurrenceCount), (second.Id, second.OccurrenceCount));
            Assert.Equal(InvoiceWorkspaceReader.ReturnDocumentKey(first.Summary), InvoiceWorkspaceReader.ReturnDocumentKey(second.Summary));
            Assert.Equal(markedHandled ? IssueStatus.Resolved : IssueStatus.Open, second.Status);
            if (!markedHandled) Assert.Contains(Delivered, second.Summary, StringComparison.Ordinal);

            // VLT-1: retention deletes the resolved note after a month; the note the owner handled is not written again.
            if (markedHandled)
            {
                await using var db = fixture.CreateContext();
                await db.OperationalIssues.Where(issue => issue.Id == first.Id).ExecuteDeleteAsync();
                await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
                Assert.False(await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == seed.Tenant.Id && issue.DedupeKey == key));
            }
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.InvoiceReviewMarks.Where(mark => mark.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }
}
