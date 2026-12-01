using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// The stored order data InvoiceNoInvoiceDuePolicy.OrderKind reads (owner's rule of 1 Dec 2026): the Faturalar lists, the
/// invoice dialogs and the bell's invoice notices all read it here, so an order needs no invoice by one rule everywhere.
/// </summary>
internal static class InvoiceNoInvoiceDueReader
{
    /// <summary>
    /// The orders (of the given ones) the policy calls cancelled from their lines and packages: lines exist and none is
    /// still ordered, or no current package is left that is not cancelled. The order status is read by the caller.
    /// </summary>
    public static async Task<HashSet<Guid>> CancelledOrderIdsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken cancellationToken)
    {
        if (orderIds.Count == 0) return [];
        var ids = orderIds.Distinct().ToArray();
        var everyLineCancelled = await db.Orders.AsNoTracking()
            .Where(order => order.TenantId == tenantId && ids.Contains(order.Id)
                && db.OrderLines.Any(line => line.TenantId == tenantId && line.OrderId == order.Id)
                && !db.OrderLines.Any(line => line.TenantId == tenantId && line.OrderId == order.Id && line.OrderedQuantity - line.CancelledQuantity > 0))
            .Select(order => order.Id)
            .ToListAsync(cancellationToken);
        var withActivePackage = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(package => package.TenantId == tenantId && ids.Contains(package.OrderId) && package.Status != ShipmentPackageStatus.Cancelled)
            .Select(package => package.OrderId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var result = everyLineCancelled.ToHashSet();
        result.UnionWith(ids.Except(withActivePackage));
        return result;
    }

    /// <summary>What the orders say now (InvoiceNoInvoiceDuePolicy.OrderKind), before any invoice is looked at.</summary>
    public static async Task<Dictionary<Guid, NoInvoiceDueKind>> OrderKindsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> orderIds, CancellationToken cancellationToken)
    {
        if (orderIds.Count == 0) return [];
        var ids = orderIds.Distinct().ToArray();
        var statuses = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && ids.Contains(order.Id))
            .Select(order => new { order.Id, order.DerivedStatus }).ToListAsync(cancellationToken);
        var cancelled = await CancelledOrderIdsAsync(db, tenantId, ids, cancellationToken);
        var returns = await InvoiceSaleReturns.StatesAsync(db, tenantId, ids, cancellationToken);
        return statuses.ToDictionary(order => order.Id, order => InvoiceNoInvoiceDuePolicy.OrderKind(order.DerivedStatus,
            hasCurrentActivePackage: !cancelled.Contains(order.Id), everyLineCancelled: cancelled.Contains(order.Id),
            returns.GetValueOrDefault(order.Id)?.Scope ?? InvoiceSaleReturnScope.None));
    }
}
