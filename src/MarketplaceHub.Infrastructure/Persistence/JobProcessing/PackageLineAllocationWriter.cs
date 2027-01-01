using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// One package line's allocation row, out of OrderIngestionService (at its size limit) unchanged.
internal static class PackageLineAllocationWriter
{
    // A package line has one allocation (T2-DO1): every later event of the package updates it in place. Before, each event
    // added a row of its own (live 5 Nov 2026: 874 extra rows on 371 package lines, up to 7 for a one-unit line), so a sum
    // over the rows counted a line several times.
    internal static string Key(Guid packageId, Guid orderLineId) => $"{packageId:D}:{orderLineId:D}";

    // Writes an event's quantities to the package line's one allocation, adding it when the line has none. Callers
    // write the event the package's status was just set to (or one the line has no allocation for yet), so the row
    // always names the package's current event, the one the line projection reads (PackageLineProjectionPolicy).
    // Returns true when a row was added.
    internal static bool Upsert(AppDbContext db, Guid tenantId, Guid packageId, Guid orderLineId, string eventId, decimal allocated, decimal cancelled,
        decimal shipped, decimal delivered, decimal returned, Dictionary<string, PackageLineAllocation> allocationsByKey)
    {
        var key = Key(packageId, orderLineId);
        if (allocationsByKey.GetValueOrDefault(key) is not { } held)
        {
            var added = new PackageLineAllocation
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                PackageId = packageId,
                OrderLineId = orderLineId,
                SourceEventId = eventId,
                AllocatedQuantity = allocated,
                CancelledQuantity = cancelled,
                ShippedQuantity = shipped,
                DeliveredQuantity = delivered,
                ReturnedQuantity = returned
            };
            db.PackageLineAllocations.Add(added);
            allocationsByKey[key] = added;
            return true;
        }
        // Rows are read without tracking; the one written is attached (or its tracked twin taken) so the update is saved.
        var allocation = db.PackageLineAllocations.Local.FirstOrDefault(x => x.Id == held.Id) ?? db.PackageLineAllocations.Attach(held).Entity;
        allocationsByKey[key] = allocation;
        if (allocation.SourceEventId == eventId && allocation.AllocatedQuantity == allocated && allocation.CancelledQuantity == cancelled
            && allocation.ShippedQuantity == shipped && allocation.DeliveredQuantity == delivered && allocation.ReturnedQuantity == returned) return false;
        allocation.SourceEventId = eventId;
        allocation.AllocatedQuantity = allocated;
        allocation.CancelledQuantity = cancelled;
        allocation.ShippedQuantity = shipped;
        allocation.DeliveredQuantity = delivered;
        allocation.ReturnedQuantity = returned;
        return false;
    }
}
