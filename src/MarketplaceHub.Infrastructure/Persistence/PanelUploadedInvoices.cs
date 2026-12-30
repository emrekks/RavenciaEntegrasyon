using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The orders whose invoice was uploaded to the panel ("Fatura Yükle": an active ManualOrderInvoiceDocument). The shop handles that
// invoice here, whatever became of its delivery, so the order reads exactly as if its store's "Fatura Takibi" were on: the one rule
// beside InvoiceLabelPolicy.ForTracking for Faturalar, the orders, the returns and the reports.
internal static class PanelUploadedInvoices
{
    internal static IQueryable<Guid> OrderIds(AppDbContext db, Guid tenantId) =>
        db.ManualOrderInvoiceDocuments.Where(document => document.TenantId == tenantId && document.Status == "ACTIVE").Select(document => document.OrderId);

    // Those among the given orders. Nothing is read where every store is tracked: no label depends on it there.
    internal static async Task<HashSet<Guid>> AmongAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> orderIds, bool anyUntracked, CancellationToken cancellationToken)
    {
        if (!anyUntracked) return [];
        var asked = orderIds.Distinct().ToArray();
        return (await OrderIds(db, tenantId).Where(orderId => asked.Contains(orderId)).ToListAsync(cancellationToken)).ToHashSet();
    }

    internal static Task<HashSet<Guid>> AmongAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> orderIds, IEnumerable<PlatformConnection> connections, CancellationToken cancellationToken) =>
        AmongAsync(db, tenantId, orderIds, connections.Any(connection => !InvoiceLabelPolicy.IsTracked(connection)), cancellationToken);
}
