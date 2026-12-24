using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Shopify publications made from the panel had no variant link (live 2026-10-29: 72 LIVE Shopify listing variants, none
// linked), and link health lives on links, so the verification could never judge them. Every LIVE Shopify listing
// variant without a link gets one: a placeholder id carrying the listing's SKU and barcode (never sent as a Shopify
// variant id), UNVERIFIED, so nothing reads missing until a scan says so. The status check that next answers the
// variant replaces the placeholder with Shopify's own id. Idempotent; run with the hourly policy pass.
internal static class ShopifyListingLinkBackfill
{
    private const int BatchSize = 500;

    // Every row without a link is read, and the batch is cut from those a link can be made for: the rest (two variants of one
    // code, a code another variant's link holds) stay without one, and a batch full of them kept the rows behind it waiting.
    public static async Task<int> EnsureAsync(AppDbContext db, TimeProvider timeProvider, CancellationToken cancellationToken, int batchSize = BatchSize)
    {
        var missing = await (from listing in db.ChannelListingVariants.AcrossTenants("MarketplaceVariantLink@ShopifyListingLinkBackfill.EnsureAsync").AsNoTracking()
                             join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, listing.ProfileId } equals new { profile.TenantId, ProfileId = profile.Id }
                             join connection in db.PlatformConnections.AsNoTracking() on new { profile.TenantId, Id = profile.ConnectionId } equals new { connection.TenantId, connection.Id }
                             where connection.PlatformCode == PlatformCodes.Shopify && listing.ActualStatus == "LIVE"
                                 && (listing.ExternalSku != null || listing.ExternalBarcode != null)
                                 && !db.MarketplaceVariantLinks.Any(link => link.TenantId == listing.TenantId && link.ConnectionId == profile.ConnectionId && link.VariantId == listing.VariantId)
                             orderby listing.Id
                             select new { listing.TenantId, profile.ConnectionId, listing.VariantId, listing.ExternalSku, listing.ExternalBarcode })
            .ToListAsync(cancellationToken);
        if (missing.Count == 0) return 0;
        var now = timeProvider.GetUtcNow();
        var rows = missing
            .Select(row => new
            {
                row.TenantId,
                row.ConnectionId,
                row.VariantId,
                row.ExternalSku,
                row.ExternalBarcode,
                ExternalId = MarketplaceVariantLinkHealth.ListingPlaceholderPrefix + Trim(string.IsNullOrWhiteSpace(row.ExternalSku) ? row.ExternalBarcode! : row.ExternalSku, 240)
            })
            .GroupBy(row => (row.TenantId, row.ConnectionId, row.VariantId)).Select(group => group.First())
            .GroupBy(row => (row.TenantId, row.ConnectionId, row.ExternalId)).Where(group => group.Count() == 1).Select(group => group.First())
            .ToList();
        var externalIds = rows.Select(row => row.ExternalId).Distinct().ToArray();
        var taken = (await db.MarketplaceVariantLinks.AcrossTenants("MarketplaceVariantLink@ShopifyListingLinkBackfill.EnsureAsync").AsNoTracking()
                .Where(link => externalIds.Contains(link.ExternalId))
                .Select(link => new { link.TenantId, link.ConnectionId, link.ExternalId })
                .ToListAsync(cancellationToken))
            .Select(link => (link.TenantId, link.ConnectionId, link.ExternalId))
            .ToHashSet();
        var links = rows.Where(row => !taken.Contains((row.TenantId, row.ConnectionId, row.ExternalId)))
            .Take(batchSize)
            .Select(row => new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = row.TenantId,
                ConnectionId = row.ConnectionId,
                VariantId = row.VariantId,
                ExternalId = row.ExternalId,
                ExternalSku = string.IsNullOrWhiteSpace(row.ExternalSku) ? null : Trim(row.ExternalSku, 160),
                ExternalBarcode = string.IsNullOrWhiteSpace(row.ExternalBarcode) ? null : Trim(row.ExternalBarcode, 160),
                HealthStatus = MarketplaceVariantLinkHealth.Unverified,
                HealthChangedAt = now,
                Version = 1
            })
            .ToList();
        if (links.Count == 0) return 0;
        db.MarketplaceVariantLinks.AddRange(links);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return links.Count;
        }
        catch (DbUpdateException)
        {
            // One row of the batch could not be written (a publication check linked it meanwhile, or a row the
            // database refuses): the others are written one by one, so a failing row never holds the batch back.
            db.ChangeTracker.Clear();
        }
        var added = 0;
        foreach (var link in links)
        {
            db.MarketplaceVariantLinks.Add(link);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                added++;
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
            }
        }
        return added;
    }

    private static string Trim(string value, int maximum)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= maximum ? trimmed : trimmed[..maximum];
    }
}
