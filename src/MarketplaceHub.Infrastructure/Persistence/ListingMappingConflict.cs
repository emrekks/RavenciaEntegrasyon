using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a send or an update says when the card went to the marketplace under one category or brand and the panel's mapping now
// names another (LISTING_MAPPING_CONFLICT). No send moves a card to another category or brand there, so the way on is to put the
// product's own field or the mapping back; both names are read from the marketplace's list, an entry no longer on it goes by its number.
internal static class ListingMappingConflict
{
    internal static Task<string> CategoryAsync(AppDbContext db, CategoryMapping mapping, string sentId, string platformName, CancellationToken cancellationToken) =>
        MessageAsync(db, mapping.TenantId, mapping.SnapshotId, "CATEGORIES", sentId, mapping.ExternalId, platformName, cancellationToken);

    internal static Task<string> BrandAsync(AppDbContext db, BrandMapping mapping, string sentId, string platformName, CancellationToken cancellationToken) =>
        MessageAsync(db, mapping.TenantId, mapping.SnapshotId, "BRANDS", sentId, mapping.ExternalId, platformName, cancellationToken);

    private static async Task<string> MessageAsync(AppDbContext db, Guid tenantId, Guid snapshotId, string resourceType, string sentId, string mappedId, string platformName, CancellationToken cancellationToken)
    {
        string[] ids = [sentId, mappedId];
        var names = (await db.ReferenceEntriesOf(tenantId).Where(x => x.TenantId == tenantId && x.SnapshotId == snapshotId && x.ResourceType == resourceType && ids.Contains(x.ExternalId))
            .Select(x => new { x.ExternalId, x.Name }).ToListAsync(cancellationToken)).ToLookup(x => x.ExternalId, x => x.Name);
        return Message(resourceType == "BRANDS", platformName, names[sentId].FirstOrDefault() ?? sentId, names[mappedId].FirstOrDefault() ?? mappedId);
    }

    internal static string Message(bool brand, string platformName, string sent, string mapped)
    {
        var (with, own, tab) = brand ? ("markasıyla", "markasını", "Marka Eşleme") : ("kategorisiyle", "kategorisini", "Kategori Eşleme");
        return $"Ürün {platformName} mağazasına '{sent}' {with} gönderilmişti, eşleme şimdi '{mapped}' diyor; panel gönderilmiş ürünü başkasına taşımaz, bu yüzden göndermedi. "
            + $"Ürünün {own} ya da Eşleştirmeler › {tab} › {platformName} sekmesindeki eşlemeyi eskisine döndürün.";
    }
}
