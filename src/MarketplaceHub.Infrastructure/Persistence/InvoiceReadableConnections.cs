using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// Whether an invoice's two connections (the order's store and E-Faturam) let it be worked with, and whether they let it be read. An
/// issued invoice stays readable, its document too, while either is out of use or waits for its test; one whose data the owner
/// hid, or a deleted one, keeps it closed (DashboardRevenuePolicy.ExcludedConnectionStatuses, the reports' rule).
/// </summary>
internal static class InvoiceReadableConnections
{
    public static async Task<(bool Working, bool Readable)> OfAsync(AppDbContext db, Invoice invoice, CancellationToken cancellationToken)
    {
        var store = await (from order in db.Orders.AsNoTracking()
                           join connection in db.PlatformConnections.AsNoTracking() on new { order.TenantId, Id = order.ConnectionId } equals new { connection.TenantId, connection.Id }
                           where order.TenantId == invoice.TenantId && order.Id == invoice.OrderId
                           select connection.Status).SingleOrDefaultAsync(cancellationToken);
        var provider = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == invoice.TenantId && x.Id == invoice.ProviderConnectionId)
            .Select(x => x.Status).SingleOrDefaultAsync(cancellationToken);
        return (ConnectionStatus.IsOperational(store) && ConnectionStatus.IsOperational(provider), IsReadable(store) && IsReadable(provider));
    }

    private static bool IsReadable(string? status) => status is not null && !DashboardRevenuePolicy.ExcludedConnectionStatuses.Contains(status);
}
