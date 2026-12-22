using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marketplace brand a product goes with, where the marketplace takes a brand id (Trendyol, Pazarama): a verified mapping on
// the current brand list, or the refusal that names the brand and where to map it. The owner maps brands himself (no name
// lookup, no automatic mapping); this only reads what is there. One read for the send, its pre-check and a form not saved yet.
internal static class BrandMappingRequirement
{
    public const string Code = "BRAND_MAPPING_REQUIRED";

    public static async Task<(BrandMapping? Mapping, string? Refusal)> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid? brandId, string platformName, CancellationToken cancellationToken)
    {
        if (brandId is not Guid id) return (null, "Ürünün markası seçilmemiş; ürün kartında marka seçin.");
        var mapping = await db.BrandMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == id && x.Status == "VERIFIED")
            .Join(db.ReferenceSnapshots.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "BRANDS" && x.IsCurrent),
                mapping => mapping.SnapshotId, snapshot => snapshot.Id, (mapping, _) => mapping)
            .SingleOrDefaultAsync(cancellationToken);
        if (mapping is not null) return (mapping, null);
        var name = await db.Brands.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == id).Select(x => x.Name).SingleOrDefaultAsync(cancellationToken);
        // A mapping that is there but not verified, or tied to an earlier brand list, is not current.
        var mapped = await db.BrandMappings.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == id, cancellationToken);
        return (null, Message(platformName, name, mapped));
    }

    internal static string Message(string platformName, string? brandName, bool mapped)
    {
        var brand = string.IsNullOrWhiteSpace(brandName) ? "ürünün markasını" : $"'{brandName.Trim()}' markasını";
        var place = $"Eşleştirmeler › Marka Eşleme'de {platformName} bağlantısında";
        return mapped
            ? $"{platformName} marka eşlemesi güncel değil: {place} {brand} yeniden eşleyin."
            : $"{platformName} markası eşlenmemiş: {place} {brand} eşleyin; marka listesi boşsa önce listeyi yenileyin.";
    }
}
