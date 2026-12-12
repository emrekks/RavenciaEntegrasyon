using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class HepsiburadaOrderVisibility
{
    internal static IQueryable<Order> ExcludeStaleUnpackaged(
        this IQueryable<Order> query,
        AppDbContext db,
        Guid tenantId,
        DateTimeOffset now,
        bool keepManualResends = false)
    {
        var verificationCutoff = OpenOrderLifecyclePolicy.HepsiburadaUnpackagedOrderVerificationCutoff(now);
        // Only an unpackaged order that still looks open can no longer be
        // verified after a month; one cancelled or delivered before packing
        // keeps its final status and stays listed. A fresh claim-only order
        // (UNVERIFIED) stays listed too until that month has passed. Unpackaged means without a live
        // package: one the panel unpacked (UNPACKED_BY_PANEL) or a cancelled one does not count (O14),
        // the same rule as the order tabs. keepManualResends (the Yeniden Gönderimler tab and the summary's search match): an
        // order the owner added by hand as a resend (ManualResendService) stays listed there whatever its state.
        var currentPackages = MarketplaceSalesService.CurrentShipmentPackages(db);
        return query.Where(order =>
            keepManualResends && db.ManualResends.Any(record => record.TenantId == tenantId && record.OrderId == order.Id)
            || !db.PlatformConnections.Any(connection => connection.TenantId == tenantId
                && connection.Id == order.ConnectionId
                && connection.PlatformCode == PlatformCodes.Hepsiburada)
            || !(order.OrderedAt < verificationCutoff
                    && (order.DerivedStatus == "UNVERIFIED" || order.DerivedStatus == "NEW" || order.DerivedStatus == "ON_HOLD")
                && !currentPackages.Any(package => package.TenantId == tenantId && package.OrderId == order.Id && package.Status != ShipmentPackageStatus.Cancelled)));
    }
}
