using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a send or an update says when the product's category has no current verified mapping on the marketplace
// (CATEGORY_MAPPING_REQUIRED): the same refusal stops a publication and an update, so it names neither, and it says what
// to do and where. The owner maps categories himself (no automatic mapping); this only reads what is there.
internal static class CategoryMappingRequirement
{
    public const string Code = "CATEGORY_MAPPING_REQUIRED";

    public static async Task<string> MessageAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid? categoryId, string platformName, CancellationToken cancellationToken, PublicationSharedReads? shared = null)
    {
        if (categoryId is not Guid id) return "Ürünün kategorisi seçilmemiş; ürün kartında kategori seçin.";
        var name = await db.Categories.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == id).Select(x => x.Name).SingleOrDefaultAsync(shared, cancellationToken);
        // A mapping that is there but not verified, or tied to an earlier category list, is not current.
        var mapped = await db.CategoryMappings.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.LocalId == id, shared, cancellationToken);
        return Message(platformName, name, mapped);
    }

    internal static string Message(string platformName, string? categoryName, bool mapped)
    {
        var category = string.IsNullOrWhiteSpace(categoryName) ? "ürünün kategorisini" : $"'{categoryName.Trim()}' kategorisini";
        var place = $"Eşleştirmeler › Kategori Eşleme › {platformName}";
        return mapped
            ? $"{platformName} kategori eşlemesi güncel değil (doğrulanmamış ya da eski kategori listesine bağlı): {place} sekmesinde {category} yeniden eşleyin."
            : $"{platformName} kategori eşlemesi yok: {place} sekmesinde {category} eşleyin.";
    }
}
