using System.Linq.Expressions;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one rule of the Siparişler page's İptal and Kısmi İptal tabs, their counters and the Kısmi İptali Olanlar filter: an
// order cancelled whole is in İptal, one with something cancelled whose rest goes on in Kısmi İptal, none in both.
internal static class OrderCancellationTabs
{
    // The raw status of a package split into others or broken up, as ShipmentPackageSupersession.IsSplitParentRawStatus reads
    // it. It is stored Cancelled because it never ships, but no product of it was cancelled.
    private const string SplitRawStatus = "UNPACKED";

    internal static Expression<Func<Order, bool>> Whole => order => order.DerivedStatus == "CANCELLED";

    // Something cancelled: a cancelled quantity on a line, a partly cancelled package, or a cancelled package, also one whose
    // products could not be read (which products it held stays unknown). A cancelled Shopify fulfillment is none: its products
    // go back to the order (shopifyStores: the tenant's Shopify connections).
    internal static Expression<Func<Order, bool>> Partial(AppDbContext db, IQueryable<ShipmentPackage> currentPackages, IQueryable<Guid> shopifyStores) =>
        order => order.DerivedStatus != "CANCELLED"
            && (db.OrderLines.Any(line => line.TenantId == order.TenantId && line.OrderId == order.Id && line.CancelledQuantity > 0)
                || currentPackages.Any(package => package.TenantId == order.TenantId && package.OrderId == order.Id && package.Status == ShipmentPackageStatus.PartiallyCancelled)
                || (currentPackages.Any(package => package.TenantId == order.TenantId && package.OrderId == order.Id && package.Status == ShipmentPackageStatus.Cancelled
                        && package.RawStatus.Replace("_", "").Trim().ToUpper() != SplitRawStatus)
                    && !shopifyStores.Contains(order.ConnectionId)));
}
