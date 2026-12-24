using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The workspace's read side (the full list and the menu counters) before it leaves the facade (B2): the list row of an
// uninvoiced delivered package, its deadline (delivery + 7 days, "Süresi Yaklaşanlar" after 4), and the counters that
// follow an issued invoice. The page itself is pinned by the workspace tests of other classes (WorkspacePageAsync).
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private async Task<IReadOnlyList<InvoiceWorkspaceItemView>> ListAsync(World world)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world).WorkspaceAsync(world.Tenant.Id, CancellationToken.None);
    }

    private async Task<InvoiceWorkspaceSummaryView> CountersAsync(World world)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, world).WorkspaceSummaryAsync(world.Tenant.Id, CancellationToken.None);
    }

    [PostgreSqlFact]
    public async Task Reader_ListsAnUninvoicedDeliveredPackageWithItsDeadline()
    {
        var world = NewWorld("wf-reader-list");
        world.Package.StatusOccurredAt = fixture.Now.AddDays(-5);
        await WithWorldAsync(world, async () =>
        {
            var row = Assert.Single(await ListAsync(world));
            Assert.Equal((world.Order.Id, world.Package.Id, world.Order.OrderNumber, "DELIVERED", "TRY", 120m, 1),
                (row.OrderId, row.PackageId, row.OrderNumber, row.ShipmentStatus, row.Currency, row.Amount, row.ProductCount));
            Assert.Equal(world.Package.StatusOccurredAt.AddDays(DashboardMetricPolicy.InvoiceDueDays), row.InvoiceDueAt!.Value, TimeSpan.FromMilliseconds(1));
            Assert.True(row.IsDueSoon);
            Assert.Null(row.InvoiceId);
        });
    }

    // L01-10: the invoice list by status takes the status by its name; one it does not know is refused, not answered with every invoice.
    [PostgreSqlFact]
    public async Task InvoiceList_ByStatus_RefusesAWordItDoesNotKnow()
    {
        var world = NewWorld("wf-list-status");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var service = Service(db, world);
            foreach (var known in new[] { "MANUAL_REVIEW", "MANUALREVIEW" })
                Assert.Equal("MANUALREVIEW", Assert.Single((await service.ListAsync(world.Tenant.Id, 50, null, known, CancellationToken.None)).Items).Status);
            Assert.Empty((await service.ListAsync(world.Tenant.Id, 50, null, "DRAFT", CancellationToken.None)).Items);
            await Assert.ThrowsAsync<ArgumentException>(() => service.ListAsync(world.Tenant.Id, 50, null, "NO_SUCH_STATUS", CancellationToken.None));
        }, db => db.Invoices.Add(NewInvoice(world, InvoiceStatus.ManualReview, "characterization", issued: false)));
    }

    // L16-6: an order moved to Faturalar › İadeler (and taken back) shows in the counters at once.
    [PostgreSqlFact]
    public async Task Reader_CountersFollowAnOrderMovedToReturns()
    {
        var world = NewWorld("wf-reader-moved");
        world.Package.StatusOccurredAt = fixture.Now.AddDays(-5);
        await WithWorldAsync(world, async () =>
        {
            Assert.Equal(new InvoiceWorkspaceSummaryView(1, 1), await CountersAsync(world));
            await using (var db = fixture.CreateContext())
            {
                db.InvoiceReturnMoves.Add(new InvoiceReturnMove { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, OrderId = world.Order.Id, MovedByUserId = ActorId, MovedAt = fixture.Now });
                await db.SaveChangesAsync();
            }
            Assert.Equal(new InvoiceWorkspaceSummaryView(0, 0), await CountersAsync(world));
            await using (var db = fixture.CreateContext())
                await db.InvoiceReturnMoves.Where(x => x.TenantId == world.Tenant.Id).ExecuteDeleteAsync();
            Assert.Equal(new InvoiceWorkspaceSummaryView(1, 1), await CountersAsync(world));
        });
    }

    // The counters: one package waits for its invoice and is due soon; its issued invoice ends the deadline, and the
    // marketplace showing it ends the wait (the counters' stamp changes with each).
    [PostgreSqlFact]
    public async Task Reader_CountersFollowTheIssuedInvoice()
    {
        var world = NewWorld("wf-reader-counters");
        world.Package.StatusOccurredAt = fixture.Now.AddDays(-5);
        await WithWorldAsync(world, async () =>
        {
            Assert.Equal(new InvoiceWorkspaceSummaryView(1, 1), await CountersAsync(world));
            Assert.Equal(new InvoiceWorkspaceSummaryView(1, 1), await CountersAsync(world));
            await using (var db = fixture.CreateContext())
            {
                db.Invoices.Add(NewInvoice(world, InvoiceStatus.Completed));
                await db.SaveChangesAsync();
            }
            // Issued, the marketplace has not shown it yet: "kontrol bekleyen" stays in Fatura Bekleyen (§4.4) but is no
            // longer due.
            var row = Assert.Single(await ListAsync(world));
            Assert.Equal("FATURA_KONTROLDE", row.InvoiceStatus);
            Assert.Equal(new InvoiceWorkspaceSummaryView(0, 1), await CountersAsync(world));
            // The order sync that brings the marketplace's invoice writes the package as every save does (UpdatedAt,
            // Version), which is what the counters' stamp reads.
            await SetPackageAsync(world, p => p.SetProperty(x => x.MarketplaceInvoiceStatus, MarketplaceInvoiceStatus.Invoiced)
                .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow).SetProperty(x => x.Version, x => x.Version + 1));
            Assert.Equal(new InvoiceWorkspaceSummaryView(0, 0), await CountersAsync(world));
            Assert.NotNull(row.InvoiceId);
            Assert.False(row.IsDueSoon);
        });
    }
}
