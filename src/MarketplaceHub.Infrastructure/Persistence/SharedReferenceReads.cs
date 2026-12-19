using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 / PRF-005, phase 3 (19 Dec 2026): the readers that may take a list from the shared reference store instead of the
// connection's own copy. Brands first (the brand picker of Eşleştirmeler: BrandReferenceReader.cs); categories, fields
// and values, and the publication composers, keep reading the connection's lists.
// The switch References:SharedStore:Reads is OFF by code default: it goes on once the verifier (SharedReferenceVerifier) has
// shown 0 different lists on live for at least one full read round (docs/ISLEYIS-KILAVUZU.md 2.13). Even on, a reader takes
// the shared list only when it holds exactly the connection's current list: the same platform, environment, kind and scope,
// the same ContentHash and the same entry count (the copy writes both from the connection's snapshot in the read's own
// transaction). Any other case (no shared list yet, a list copied from another connection of the marketplace, a copy that
// failed) reads the connection's own list, as with the switch off. What a reader returns names the connection's snapshot
// either way, so a mapping keeps pointing at it.
internal static class SharedReferenceReads
{
    public const string Key = "References:SharedStore:Reads";
    public const bool OnByDefault = false;

    // No configuration (a service built by hand, a test) is the code default.
    public static bool IsOn(IConfiguration? configuration) =>
        configuration is not null && SharedReferenceStore.IsOn(configuration, Key, OnByDefault);

    // The shared list holding exactly the connection's current list, or null (then the caller reads the connection's own).
    public static async Task<Guid?> ListForAsync(AppDbContext db, Guid tenantId, Guid connectionId, string resourceType, string scopeExternalId,
        string contentHash, int itemCount, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.PlatformCode, x.Environment })
            .FirstOrDefaultAsync(cancellationToken);
        if (connection is null || !SharedReferenceScopes.IsShared(connection.PlatformCode, resourceType)) return null;
        var region = SharedReferenceScopes.NoRegion;
        var list = await db.Set<SharedReferenceList>().AsNoTracking()
            .Where(x => x.PlatformCode == connection.PlatformCode && x.Environment == connection.Environment && x.Region == region
                && x.ResourceType == resourceType && x.ScopeExternalId == scopeExternalId && x.ContentHash == contentHash && x.ItemCount == itemCount)
            .Select(x => new { x.Id })
            .FirstOrDefaultAsync(cancellationToken);
        return list?.Id;
    }
}
