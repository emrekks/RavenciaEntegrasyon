using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Hepsiburada's uploads (price and stock, product update, dispatch time) take stock codes without a space, each once, and are refused whole
// for one that breaks it: 499 sound listings stopped with it (scan 1 Jan 2027). The variants such a code belongs to stay out and the others go;
// both of two with one code, since which listing the upload would write is not known.
internal static class HepsiburadaListedCodes
{
    internal static HashSet<Guid> Unsendable(IEnumerable<(Guid VariantId, string? Code)> codes) =>
        [.. codes.Where(row => !string.IsNullOrWhiteSpace(row.Code))
            .GroupBy(row => row.Code!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key.Any(char.IsWhiteSpace) || group.Select(row => row.VariantId).Distinct().Count() > 1)
            .SelectMany(group => group.Select(row => row.VariantId))];

    // The same over the store's links a send would go by (an HB code, a health that lets it out, an active offer): a send of one variant alone
    // meets the other listing of its code too, as the store's full pass does.
    internal static async Task<HashSet<Guid>> UnsendableAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<(Guid VariantId, string? Code)> rows, CancellationToken cancellationToken)
    {
        var codes = rows.Where(row => !string.IsNullOrWhiteSpace(row.Code)).Select(row => row.Code!.Trim().ToUpperInvariant()).Distinct().ToArray();
        if (codes.Length == 0) return [];
        var held = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.ExternalId.StartsWith("HB") && link.ExternalSku != null && codes.Contains(link.ExternalSku.Trim().ToUpper())
                && link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.ListingPending
                && link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected
                && db.ChannelOffers.Any(offer => offer.TenantId == tenantId && offer.ConnectionId == connectionId && offer.VariantId == link.VariantId && offer.Status == "ACTIVE"))
            .Select(link => new { link.VariantId, link.ExternalSku })
            .ToListAsync(cancellationToken);
        return Unsendable(rows.Concat(held.Select(link => (link.VariantId, link.ExternalSku))));
    }
}
