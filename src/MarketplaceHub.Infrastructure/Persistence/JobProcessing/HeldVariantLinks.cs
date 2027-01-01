using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The listings an order read's lines may be matched by, each with whether it holds its variant: for a line that names its own listing, the
// panel's stock code takes no variant another listing holds (OrderLineVariantMatcher.Match; owner, 1 Jan 2027: a code typed by hand comes first).
internal static class HeldVariantLinks
{
    // links: the ones a line's codes name. The ones the panel's candidates are tied to are read beside them.
    internal static async Task<List<OrderLineLinkCandidate>> CandidatesAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<OrderLineCodes> lines,
        List<MarketplaceVariantLink> links, List<OrderLinePanelCandidate> variants, CancellationToken cancellationToken)
    {
        if (variants.Count > 0 && lines.Any(line => line.MarketplaceVariantId is not null))
        {
            var (variantIds, known) = (variants.Select(x => x.VariantId).ToArray(), links.Select(x => x.Id).ToHashSet());
            var tied = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId))
                .OrderBy(x => x.Id).ToListAsync(cancellationToken);
            links = [.. links, .. tied.Where(x => !known.Contains(x.Id))];
        }
        // A link the panel's own publication wrote carries the listing's id and, until a pull reads them, none of its codes: when the marketplace
        // reopens that listing under a new id, the stock code is all that finds the variant. Such a link holds nothing; one typed since does.
        var unread = links.Where(x => x.ExternalSku is null && x.ExternalBarcode is null && x.HealthStatus != MarketplaceVariantLinkHealth.Unverified).Select(x => x.VariantId).Distinct().ToArray();
        var sentByPanel = unread.Length == 0 ? [] : await (from listing in db.ChannelListingVariants.AsNoTracking()
                                                           join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                                                           where listing.TenantId == tenantId && profile.ConnectionId == connectionId && unread.Contains(listing.VariantId)
                                                               && (profile.Source == null || profile.Source != ChannelListingProfileSource.MarketplaceImport)
                                                           select listing.VariantId).Distinct().ToListAsync(cancellationToken);
        return links.ConvertAll(x => new OrderLineLinkCandidate(x.VariantId, x.ExternalId, x.ExternalBarcode, x.ExternalSku, OrderLineLinkCandidate.Holds(x.ExternalId, x.HealthStatus)
            && !(x.ExternalSku is null && x.ExternalBarcode is null && x.HealthStatus != MarketplaceVariantLinkHealth.Unverified && sentByPanel.Contains(x.VariantId))));
    }
}
