using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether a publication whose content is that of an earlier, succeeded send is that send (nothing to do) or has to go again. The
// earlier job proves only what the marketplace took then: a refusal after it, or another send of the card since, leaves the
// marketplace without this content, and answering with the old job said "sıraya alındı" while nothing went (L05-2, L12-02).
internal static class PublicationResend
{
    internal static bool Refused(string? cardStatus) => cardStatus?.Trim().ToUpperInvariant() is "REJECTED" or "PARTIAL_REJECTED";

    internal static async Task<bool> StillStandsAsync(AppDbContext db, IntegrationJob sent, Guid productId, Guid connectionId, CancellationToken cancellationToken)
    {
        var status = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == sent.TenantId && x.ProductId == productId && x.ConnectionId == connectionId)
            .Select(x => x.ActualStatus)
            .SingleOrDefaultAsync(cancellationToken);
        if (Refused(status)) return false;
        var card = $"{connectionId:N}:{productId:N}:";
        return !await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == sent.TenantId && x.ConnectionId == connectionId && x.Id != sent.Id && x.CreatedAt > sent.CreatedAt
            && (x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith("product-create:" + card)
                || x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey.StartsWith("product-update:" + card)), cancellationToken);
    }
}
