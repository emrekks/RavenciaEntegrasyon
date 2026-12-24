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

    /// <summary>
    /// Owner, 23 Dec 2026 ("Hiç Fatura Olmasın"): the order was certainly cancelled with every package, so it gets no invoice at
    /// all, not even with "Yine de Kes". Every current package is stored as cancelled; without a current package the order's own
    /// status must say cancelled. Never while a split package's successor is not read yet, and never from cancelled lines alone.
    /// </summary>
    public static async Task<bool> EveryPackageCancelledAsync(AppDbContext db, Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var statuses = await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(package => package.TenantId == tenantId && package.OrderId == orderId)
            .Select(package => package.Status).ToListAsync(cancellationToken);
        if (statuses.Any(status => status != ShipmentPackageStatus.Cancelled)) return false;
        if (statuses.Count == 0)
        {
            var orderStatus = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == orderId)
                .Select(order => order.DerivedStatus).SingleOrDefaultAsync(cancellationToken);
            if (DashboardMetricPolicy.IsInvoiceEligibleOrder(orderStatus)) return false;
        }
        return !await SplitChildPendingAsync(db, tenantId, orderId, cancellationToken);
    }

    // The order holds a package the marketplace reports as a split parent (ShipmentPackageSupersession: Trendyol / n11
    // "UnPacked", stored as Cancelled) that no read package names as its origin yet: the new package of the split is not
    // synced, so "every line cancelled" may only be temporary. Read from the stored statuses only, never inferred.
    public static async Task<bool> SplitChildPendingAsync(AppDbContext db, Guid tenantId, Guid orderId, CancellationToken cancellationToken)
    {
        var packages = await db.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId && x.OrderId == orderId)
            .Select(x => new { x.ExternalPackageId, x.RawStatus, x.OriginExternalPackageId }).ToListAsync(cancellationToken);
        return packages.Any(parent => ShipmentPackageSupersession.IsSplitParentRawStatus(parent.RawStatus)
            && !packages.Any(child => child.OriginExternalPackageId == parent.ExternalPackageId && child.ExternalPackageId != parent.ExternalPackageId));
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
