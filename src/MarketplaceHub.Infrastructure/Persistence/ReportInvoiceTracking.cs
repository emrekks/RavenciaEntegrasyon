using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The report's packages without a panel or uploaded invoice of the stores whose "Fatura Takibi" is off (InvoiceLabelPolicy.ForTracking).
// Where every store is tracked this is one small read of the connections.
internal static class ReportInvoiceTracking
{
    internal static async Task MarkOutsidePanelAsync(AppDbContext db, Guid tenantId, Guid[] allowedIds, Func<Guid[], IQueryable<ReportsService.PeriodOrder>> periodOrders,
        List<ReportPackageRow> rows, CancellationToken cancellationToken)
    {
        var untracked = await db.PlatformConnections.AsNoTracking().Where(connection => connection.TenantId == tenantId && allowedIds.Contains(connection.Id))
            .Where(InvoiceLabelPolicy.Untracked).Select(connection => connection.Id).ToArrayAsync(cancellationToken);
        if (untracked.Length == 0) return;
        var orders = (await periodOrders(untracked).Select(row => row.Order.Id).ToListAsync(cancellationToken)).ToHashSet();
        var invoices = await (from row in periodOrders(untracked)
                              join invoice in db.Invoices.AsNoTracking() on new { row.Order.TenantId, OrderId = row.Order.Id } equals new { invoice.TenantId, invoice.OrderId }
                              where invoice.OriginalInvoiceId == null
                              select new { invoice.OrderId, invoice.PackageId }).ToListAsync(cancellationToken);
        orders.ExceptWith(await PanelUploadedInvoices.AmongAsync(db, tenantId, orders, anyUntracked: true, cancellationToken));
        var held = invoices.ToLookup(invoice => invoice.OrderId, invoice => invoice.PackageId);
        foreach (var package in rows)
            package.OutsidePanel = orders.Contains(package.OrderId) && !held[package.OrderId].Any(packageId => packageId is null || packageId == package.Id);
    }
}
