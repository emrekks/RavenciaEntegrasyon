using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The package the panel builds for a Shopify order's items no fulfillment holds, as an order read leaves it.
internal static class ShopifyRemainderPackage
{
    // A Shopify read is the whole order: a remainder it no longer names holds nothing (scan 1 Jan 2027: it stayed New beside the shipped
    // package, kept the order in Yeni and counted its items twice, which refused the invoice). Only beside a package that took its items: with
    // none the order would be left without a package. One the read names again is back. Returns how many packages changed.
    internal static int SetAside(AppDbContext db, IReadOnlyList<RemotePackage> read, IReadOnlyCollection<ShipmentPackage> stored, DateTimeOffset now)
    {
        if (read.All(package => package.IsStatusObservation)) return 0;
        var fulfilled = stored.Any(package => package.Status != ShipmentPackageStatus.Cancelled && !ShipmentPackageSupersession.IsShopifyRemainder(package.ExternalPackageId));
        var changed = 0;
        foreach (var package in stored.Where(package => ShipmentPackageSupersession.IsShopifyRemainder(package.ExternalPackageId)))
        {
            var listed = read.FirstOrDefault(item => string.Equals(item.ExternalPackageId, package.ExternalPackageId, StringComparison.Ordinal));
            var setAside = ShipmentPackageSupersession.IsFulfilledRemainder(package.RawStatus);
            if (listed is null ? setAside || !fulfilled || package.Status == ShipmentPackageStatus.Cancelled : !setAside) continue;
            package.RawStatus = listed?.RawStatus ?? ShipmentPackageSupersession.FulfilledRemainderRawStatus;
            package.UpdatedAt = now;
            if (db.Entry(package).State != EntityState.Added) package.BumpVersion();
            changed++;
        }
        return changed;
    }

    // The remainder names only the lines it still holds: a line that went out since keeps no quantity in it, or the whole-order invoice
    // counted it in the remainder and in its fulfillment. A line the read could not name may still be there, so such a read clears nothing.
    internal static void ClearLostLines(AppDbContext db, ShipmentPackage package, RemotePackage remote, RemotePackage observation, string eventId,
        Dictionary<string, PackageLineAllocation> allocationsByKey, IReadOnlyDictionary<Guid, string> externalLineIdsById)
    {
        if (remote.IsStatusObservation || remote.UnreadableLineCount > 0 || !ShipmentPackageSupersession.IsShopifyRemainder(package.ExternalPackageId)) return;
        var held = allocationsByKey.Values.Where(allocation => allocation.PackageId == package.Id && (allocation.AllocatedQuantity != 0 || allocation.CancelledQuantity != 0))
            .Select(allocation => allocation.OrderLineId).Distinct().ToList();
        foreach (var lineId in held)
            if (externalLineIdsById.TryGetValue(lineId, out var externalLineId) && observation.Allocations.All(allocation => allocation.ExternalLineId != externalLineId))
                PackageLineAllocationWriter.Upsert(db, package.TenantId, package.Id, lineId, eventId, 0, 0, 0, 0, 0, allocationsByKey);
    }
}
