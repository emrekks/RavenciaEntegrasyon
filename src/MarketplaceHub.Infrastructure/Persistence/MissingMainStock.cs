using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A variant whose MAIN stock row is gone (Ayarlar > Veri, "Stok ve Fiyatlar" alone) gets a new one when the owner types its stock: without it
// every stock typed in the panel was refused with "Kayıt bulunamadı" and only an import could bring the row back (scan 1 Jan 2027).
internal static class MissingMainStock
{
    // The rows opened at 0, by variant; a variant that is not the tenant's or is archived gets none. Saved in the caller's transaction: two
    // writes at once meet at the unique index, and the caller runs the later one again.
    internal static async Task<Dictionary<Guid, InventoryItem>> OpenAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return [];
        var known = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id) && x.Status != ProductStatus.Archived).Select(x => x.Id).ToListAsync(cancellationToken);
        if (known.Count == 0) return [];
        if (!await db.InventoryLocations.AnyAsync(x => x.TenantId == tenantId && x.Code == "MAIN", cancellationToken))
            db.InventoryLocations.Add(new InventoryLocation { Id = Guid.CreateVersion7(), TenantId = tenantId, Code = "MAIN", Name = "Ana Depo", Status = "ACTIVE", Priority = 1 });
        // Version 2: a row at version 1 with no stock is one nobody typed yet, which an import fills with the marketplace's count.
        var opened = known.ToDictionary(id => id, id => new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = id, LocationCode = "MAIN", Version = 2 });
        db.InventoryItems.AddRange(opened.Values);
        await db.SaveChangesAsync(cancellationToken);
        return opened;
    }
}
