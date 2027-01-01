using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The codes a product update carried for each variant (HepsiburadaProductUpdateComposer): the HB code and the stock code Hepsiburada lists the
// variant under, kept on its link where it is not the panel's.
internal sealed class HepsiburadaSentCodes
{
    private readonly Dictionary<Guid, (string HbSku, string? ListedSku)> _byVariant;

    private HepsiburadaSentCodes(Dictionary<Guid, (string HbSku, string? ListedSku)> byVariant) => _byVariant = byVariant;

    internal static async Task<HepsiburadaSentCodes> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, CancellationToken cancellationToken)
    {
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId))
            .Select(x => new { x.VariantId, x.ExternalId, x.ExternalSku })
            .ToListAsync(cancellationToken);
        return new(links.ToDictionary(x => x.VariantId, x => (x.ExternalId, x.ExternalSku)));
    }

    internal string? ListedSku(Guid variantId) => _byVariant.GetValueOrDefault(variantId).ListedSku;

    // The listing an answer's line names. A listed code can be another variant's code in the panel, so the codes sent are read first.
    internal ChannelListingVariant? ListingOf(IReadOnlyList<ChannelListingVariant> listings, string? key) =>
        listings.FirstOrDefault(x => _byVariant.TryGetValue(x.VariantId, out var sent) && (Same(sent.ListedSku, key) || Same(sent.HbSku, key)))
        ?? listings.FirstOrDefault(x => Same(x.ExternalSku, key));

    private static bool Same(string? left, string? right) => !string.IsNullOrWhiteSpace(left) && string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
}
